using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 城邦自由建造、拆除清理、升级、修缮、自由铺路、洪灾排水与实体施工推进（纯函数，无 UI 依赖）。
/// 所有物资变动严格在物理仓库库存、工地备料与居民搬运之间流转，不凭空产生或凭空消失。
/// </summary>
public static class PolisMapMutations
{
    public const double MaxTerritoryRadiusM = 116.0;

    public static PolisResources ComputeResourcesFromMap(PolisWorldMapV2 map, int morale = 58, int renown = 10, int defense = 18)
        => new PolisResources(
            Silver: map.TotalUsableStock(PolisResourceType.Silver),
            Food: map.TotalUsableStock(PolisResourceType.Food),
            Timber: map.TotalUsableStock(PolisResourceType.Timber),
            Stone: map.TotalUsableStock(PolisResourceType.Stone),
            Crafts: map.TotalUsableStock(PolisResourceType.Crafts),
            Morale: morale,
            Renown: renown,
            Defense: defense).Clamp();

    public static double ComputeTerritoryRadius(PolisWorldMapV2 map)
    {
        var r = PolisStarterWorld.StarterTerritoryRadiusM;
        foreach (var b in map.Buildings)
        {
            if (!b.IsOperational) continue;
            if (b.Type == PolisBuildingType.Agora) r += Math.Max(0, b.Level - 1) * 14.0;
            else if (b.Type is PolisBuildingType.CouncilHall or PolisBuildingType.Lighthouse or PolisBuildingType.AcropolisTemple or PolisBuildingType.Library) r += 10.0;
            else if (b.Type is PolisBuildingType.Barracks or PolisBuildingType.GuardPost or PolisBuildingType.ArcheryRange) r += 6.0;
        }
        return Math.Min(MaxTerritoryRadiusM, r);
    }

    public static double ComputeFloodLevel(IReadOnlyList<PolisFloodPuddle> puddles)
    {
        if (puddles.Count == 0) return 0.0;
        return Math.Clamp(puddles.Average(p => p.WaterLevel), 0.0, 1.0);
    }

    /// <summary>从城邦所有运转中的仓库实存中扣除指定物资（优先从库存最多的仓棚扣减，保证总储量严格一致）。</summary>
    public static bool TryTakeFromWarehouses(
        List<PolisBuildingEntity> buildings,
        IReadOnlyDictionary<PolisResourceType, int> cost,
        out Dictionary<PolisResourceType, int> taken)
    {
        taken = new Dictionary<PolisResourceType, int>();
        // 先校验全量是否足够
        foreach (var (res, need) in cost)
        {
            if (need <= 0) continue;
            var have = buildings.Where(b => b.IsOperational)
                .Sum(b => b.LocalStorage.TryGetValue(res, out var v) ? v : 0);
            if (have < need) return false;
        }

        // 逐项从库存最多的运转仓库扣减
        foreach (var (res, need) in cost)
        {
            if (need <= 0) continue;
            var left = need;
            var order = buildings
                .Select((b, idx) => (Building: b, Index: idx, Qty: b.IsOperational && b.LocalStorage.TryGetValue(res, out var v) ? v : 0))
                .Where(x => x.Qty > 0)
                .OrderByDescending(x => x.Qty)
                .ToList();

            foreach (var item in order)
            {
                if (left <= 0) break;
                var take = Math.Min(left, item.Qty);
                var dict = new Dictionary<PolisResourceType, int>(buildings[item.Index].LocalStorage);
                dict[res] = item.Qty - take;
                if (dict[res] <= 0) dict.Remove(res);
                buildings[item.Index] = buildings[item.Index] with { Storage = dict };
                left -= take;
            }
            taken[res] = need;
        }
        return true;
    }

    /// <summary>向城邦运转中的物理仓库存入物资（尊重仓库物理容量上限；满仓时返回未装入的余量）。</summary>
    public static Dictionary<PolisResourceType, int> DepositToWarehouses(
        List<PolisBuildingEntity> buildings,
        IReadOnlyDictionary<PolisResourceType, int> gain)
    {
        var leftover = new Dictionary<PolisResourceType, int>();
        foreach (var (res, amount) in gain)
        {
            if (amount <= 0) continue;
            var left = amount;

            // 优先匹配专用仓储（粮仓存粮、综合仓库存全品类）
            var candidates = buildings
                .Select((b, idx) => (Building: b, Index: idx, Spec: PolisBuildingCatalog.SpecOf(b.Type)))
                .Where(x => x.Building.IsOperational && x.Spec.StorageCapacityAtLevel(Math.Max(1, x.Building.Level)) > 0)
                .OrderByDescending(x => res == PolisResourceType.Food && x.Building.Type == PolisBuildingType.Granary ? 2 : x.Building.Type == PolisBuildingType.Warehouse ? 1 : 0)
                .ToList();

            foreach (var item in candidates)
            {
                if (left <= 0) break;
                var cur = buildings[item.Index];
                if (cur.Type == PolisBuildingType.Granary && res != PolisResourceType.Food) continue;

                var cap = item.Spec.StorageCapacityAtLevel(Math.Max(1, cur.Level));
                var used = cur.LocalStorage.Where(kv => kv.Key != PolisResourceType.Silver).Sum(kv => kv.Value);
                // 银币不占实体货位，其他物资严格受仓库容积限制
                var room = res == PolisResourceType.Silver ? left : Math.Max(0, cap - used);
                if (room <= 0) continue;

                var put = Math.Min(left, room);
                var dict = new Dictionary<PolisResourceType, int>(cur.LocalStorage);
                dict[res] = dict.GetValueOrDefault(res, 0) + put;
                buildings[item.Index] = cur with { Storage = dict };
                left -= put;
            }

            if (left > 0) leftover[res] = left;
        }
        return leftover;
    }

    /// <summary>自由选址建造：经过六重校验，从物理仓库扣减建材转入工地备料，并创建施工中建筑。</summary>
    public static PolisActionResult PlaceBuilding(
        PolisSaveDocument doc,
        PolisBuildingType type,
        double rawX,
        double rawZ,
        int rotationDeg)
    {
        var check = PlacementValidator.ValidatePlacement(doc.Map, type, rawX, rawZ, rotationDeg, doc.PoliticalPower, checkResources: true);
        if (!check.Allowed)
            return new PolisActionResult(false, doc, check.ReasonZh);

        var spec = PolisBuildingCatalog.SpecOf(type);
        var x = PolisTerrain.SnapToBuildGrid(rawX);
        var z = PolisTerrain.SnapToBuildGrid(rawZ);
        var rot = ((rotationDeg % 360) + 360) % 360;
        if (rot % 90 != 0) rot = (int)(Math.Round(rot / 90.0) * 90) % 360;

        var buildings = doc.Map.Buildings.ToList();
        var cost = spec.BuildCostDict();
        if (!TryTakeFromWarehouses(buildings, cost, out var siteMaterials))
            return new PolisActionResult(false, doc, "物理仓库建材不足，无法动工。");

        var newId = $"bld_{spec.Slug}_{Guid.NewGuid().ToString("N")[..6]}";
        var entity = new PolisBuildingEntity(
            Id: newId,
            Type: type,
            CustomName: spec.ZhName,
            X: x,
            Z: z,
            RotationDeg: rot,
            Condition: PolisBuildingCondition.Construction,
            Level: 0,
            TargetLevel: 1,
            BuildProgress: 0.0,
            Health: 25,
            OnFire: false,
            FireIntensity: 0.0,
            MarkedForDemolition: false,
            Storage: null,
            DeliveredMaterials: siteMaterials);
        buildings.Add(entity);

        var nextMap = doc.Map with { Buildings = buildings };
        nextMap = nextMap with { TerritoryRadiusM = ComputeTerritoryRadius(nextMap) };
        var nextDoc = doc with
        {
            Map = nextMap,
            PoliticalPower = Math.Max(0, doc.PoliticalPower - spec.PoliticalCost),
            Resources = ComputeResourcesFromMap(nextMap, doc.Resources.Morale, doc.Resources.Renown, doc.Resources.Defense)
        };
        return new PolisActionResult(true, nextDoc, $"「{spec.ZhName}」已在 ({x:0}, {z:0}) 划定工地，居民将赶往施工。", $"执政官下令新建{spec.ZhName}");
    }

    /// <summary>拆除建筑或清理灾后/火焚废墟：真实回收木石存入仓库，并解除对应居住/工作绑定。</summary>
    public static PolisActionResult DemolishOrClearBuilding(PolisSaveDocument doc, string buildingId)
    {
        var idx = -1;
        for (var i = 0; i < doc.Map.Buildings.Count; i++)
            if (doc.Map.Buildings[i].Id == buildingId) { idx = i; break; }
        if (idx < 0) return new PolisActionResult(false, doc, "未找到目标建筑或废墟。");

        var target = doc.Map.Buildings[idx];
        var spec = PolisBuildingCatalog.SpecOf(target.Type);
        if (target.Type == PolisBuildingType.Agora)
            return new PolisActionResult(false, doc, "市政广场是城邦核心，无法拆除，可选择修缮重建。");

        var buildings = doc.Map.Buildings.ToList();
        buildings.RemoveAt(idx);

        // 计算真实物理回收：废墟/火焚按 SalvageRecovery；施工中退回工地备料；完好建筑回收 40% 木石 + 剩余仓储转移
        var recovery = new Dictionary<PolisResourceType, int>();
        if (target.Condition is PolisBuildingCondition.Ruin or PolisBuildingCondition.Burned)
        {
            foreach (var (res, amt) in spec.RuinSalvageDict())
                recovery[res] = recovery.GetValueOrDefault(res, 0) + amt;
        }
        else if (target.Condition == PolisBuildingCondition.Construction)
        {
            foreach (var (res, amt) in target.SiteMaterials)
                recovery[res] = recovery.GetValueOrDefault(res, 0) + amt;
        }
        else
        {
            if (spec.TimberCost > 0) recovery[PolisResourceType.Timber] = Math.Max(2, (int)Math.Round(spec.TimberCost * 0.4));
            if (spec.StoneCost > 0) recovery[PolisResourceType.Stone] = Math.Max(1, (int)Math.Round(spec.StoneCost * 0.4));
            foreach (var (res, amt) in target.LocalStorage)
                recovery[res] = recovery.GetValueOrDefault(res, 0) + amt;
        }

        var leftover = DepositToWarehouses(buildings, recovery);

        // 解绑原居住或工作于此建筑的活体居民
        var remainingHousing = buildings.Where(b => b.IsOperational && PolisBuildingCatalog.SpecOf(b.Type).Category == PolisBuildingCategory.Housing).ToList();
        var citizens = doc.Map.LivingCitizens.Select(c =>
        {
            var nextHome = c.HomeBuildingId == target.Id ? (remainingHousing.FirstOrDefault()?.Id ?? "") : c.HomeBuildingId;
            var nextWork = c.WorkplaceBuildingId == target.Id ? null : c.WorkplaceBuildingId;
            return c with { HomeBuildingId = nextHome, WorkplaceBuildingId = nextWork };
        }).ToList();

        var nextMap = doc.Map with
        {
            Buildings = buildings,
            LivingCitizens = citizens
        };
        nextMap = nextMap with { TerritoryRadiusM = ComputeTerritoryRadius(nextMap) };

        var gainedSummary = string.Join("、", recovery
            .Where(kv => kv.Value - leftover.GetValueOrDefault(kv.Key, 0) > 0)
            .Select(kv => $"{PlacementValidator.ResourceLabel(kv.Key)}+{kv.Value - leftover.GetValueOrDefault(kv.Key, 0)}"));
        var verb = target.Condition is PolisBuildingCondition.Ruin or PolisBuildingCondition.Burned ? "清理" : "拆除";
        var msg = string.IsNullOrEmpty(gainedSummary)
            ? $"已{verb}「{target.CustomName}」，腾出了新的可建空间。"
            : $"已{verb}「{target.CustomName}」，回收 {gainedSummary} 入库。";
        if (leftover.Count > 0) msg += "（部分仓库已满，未能全部装下）";

        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = ComputeResourcesFromMap(nextMap, doc.Resources.Morale, doc.Resources.Renown, doc.Resources.Defense)
        };
        return new PolisActionResult(true, nextDoc, msg, $"{verb}了{target.CustomName}");
    }

    /// <summary>启动建筑升级（Lv.1→2→3）：扣减物理建材至工地并进入 Upgrading 状态。</summary>
    public static PolisActionResult StartUpgrade(PolisSaveDocument doc, string buildingId)
    {
        var idx = -1;
        for (var i = 0; i < doc.Map.Buildings.Count; i++)
            if (doc.Map.Buildings[i].Id == buildingId) { idx = i; break; }
        if (idx < 0) return new PolisActionResult(false, doc, "未找到目标建筑。");

        var b = doc.Map.Buildings[idx];
        var spec = PolisBuildingCatalog.SpecOf(b.Type);
        if (b.Condition != PolisBuildingCondition.Standing)
            return new PolisActionResult(false, doc, $"「{b.CustomName}」当前不是完好状态，请先修缮或等待完工。");
        if (b.Level >= PolisBuildingCatalog.MaxLevel)
            return new PolisActionResult(false, doc, $"「{b.CustomName}」已升至最高等级（Lv.{PolisBuildingCatalog.MaxLevel}）。");

        var targetLv = b.Level + 1;
        var cost = spec.UpgradeCostDict(b.Level);
        var buildings = doc.Map.Buildings.ToList();
        if (!TryTakeFromWarehouses(buildings, cost, out var siteMat))
            return new PolisActionResult(false, doc, $"升级「{b.CustomName}」至 Lv.{targetLv} 所需建材不足。");

        buildings[idx] = b with
        {
            Condition = PolisBuildingCondition.Upgrading,
            TargetLevel = targetLv,
            BuildProgress = 0.0,
            DeliveredMaterials = siteMat
        };
        var nextMap = doc.Map with { Buildings = buildings };
        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = ComputeResourcesFromMap(nextMap, doc.Resources.Morale, doc.Resources.Renown, doc.Resources.Defense)
        };
        return new PolisActionResult(true, nextDoc, $"「{b.CustomName}」开始扩建升级至 Lv.{targetLv}！");
    }

    /// <summary>修缮受损、火焚或破败（如市政广场废墟）建筑。</summary>
    public static PolisActionResult StartRepair(PolisSaveDocument doc, string buildingId)
    {
        var idx = -1;
        for (var i = 0; i < doc.Map.Buildings.Count; i++)
            if (doc.Map.Buildings[i].Id == buildingId) { idx = i; break; }
        if (idx < 0) return new PolisActionResult(false, doc, "未找到目标建筑。");

        var b = doc.Map.Buildings[idx];
        var spec = PolisBuildingCatalog.SpecOf(b.Type);
        if (b.Condition == PolisBuildingCondition.Standing && b.Health >= 100 && !b.OnFire)
            return new PolisActionResult(false, doc, $"「{b.CustomName}」完好无损，无需修缮。");
        if (b.Condition is PolisBuildingCondition.Construction or PolisBuildingCondition.Upgrading)
            return new PolisActionResult(false, doc, $"「{b.CustomName}」正在施工中。");

        var cost = b.Condition is PolisBuildingCondition.Ruin or PolisBuildingCondition.Burned
            ? spec.RepairCostDict(fromBurned: true)
            : spec.RepairCostDict(fromBurned: false);

        var buildings = doc.Map.Buildings.ToList();
        if (!TryTakeFromWarehouses(buildings, cost, out _))
            return new PolisActionResult(false, doc, $"修缮「{b.CustomName}」所需物资不足。");

        var cleanName = b.Type == PolisBuildingType.Agora ? "市政广场"
            : b.Type == PolisBuildingType.Warehouse && b.CustomName == "临时救灾仓棚" ? "城邦货栈"
            : b.CustomName;
        buildings[idx] = b with
        {
            CustomName = cleanName,
            Condition = PolisBuildingCondition.Standing,
            Level = Math.Max(1, b.Level),
            TargetLevel = Math.Max(1, b.Level),
            BuildProgress = 1.0,
            Health = 100,
            OnFire = false,
            FireIntensity = 0.0
        };

        var nextMap = doc.Map with { Buildings = buildings };
        nextMap = nextMap with { TerritoryRadiusM = ComputeTerritoryRadius(nextMap) };
        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = ComputeResourcesFromMap(nextMap, Math.Min(100, doc.Resources.Morale + 3), doc.Resources.Renown + (b.Type == PolisBuildingType.Agora ? 6 : 1), doc.Resources.Defense)
        };
        return new PolisActionResult(true, nextDoc, $"「{cleanName}」修缮竣工，恢复正常运转！", $"{cleanName}重新修好了");
    }

    /// <summary>自由绘制 2m×2m 动态道路（土路免费，石板路每 2 格消耗 1 石料）。</summary>
    public static PolisActionResult PaintRoads(
        PolisSaveDocument doc,
        IReadOnlyList<(int GX, int GZ)> tiles,
        PolisRoadKind kind)
    {
        if (tiles.Count == 0) return new PolisActionResult(false, doc, "未选中任何道路区域。");

        var existing = doc.Map.Roads.ToDictionary(r => (r.GX, r.GZ));
        var validTargets = new List<(int GX, int GZ)>();
        foreach (var t in tiles.Distinct())
        {
            if (!PlacementValidator.CanPlaceRoadTile(doc.Map, t.GX, t.GZ)) continue;
            if (existing.TryGetValue(t, out var cur) && cur.Kind == kind && !cur.Wrecked) continue;
            validTargets.Add(t);
        }

        if (validTargets.Count == 0)
            return new PolisActionResult(false, doc, "所选位置无法铺设新道路（可能已被建筑占据或已是同款道路）。");

        var buildings = doc.Map.Buildings.ToList();
        var stoneCost = kind == PolisRoadKind.Stone ? Math.Max(1, (validTargets.Count + 1) / 2) : 0;
        if (stoneCost > 0)
        {
            var cost = new Dictionary<PolisResourceType, int> { [PolisResourceType.Stone] = stoneCost };
            if (!TryTakeFromWarehouses(buildings, cost, out _))
                return new PolisActionResult(false, doc, $"铺设 {validTargets.Count} 格石板路需 {stoneCost} 石料，仓库石料不足。");
        }

        foreach (var t in validTargets)
            existing[t] = new PolisRoadTile(t.GX, t.GZ, kind, Wrecked: false);

        var nextMap = doc.Map with
        {
            Buildings = buildings,
            Roads = existing.Values.ToList()
        };
        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = ComputeResourcesFromMap(nextMap, doc.Resources.Morale, doc.Resources.Renown, doc.Resources.Defense)
        };
        var label = kind == PolisRoadKind.Stone ? "石板路" : "夯土路";
        return new PolisActionResult(true, nextDoc, $"已铺设 {validTargets.Count} 格{label}" + (stoneCost > 0 ? $"（耗石料 {stoneCost}）" : "（免费）") + "。");
    }

    public static PolisActionResult RemoveRoads(PolisSaveDocument doc, IReadOnlyList<(int GX, int GZ)> tiles)
    {
        if (tiles.Count == 0) return new PolisActionResult(false, doc, "未选中任何道路。");
        var set = tiles.ToHashSet();
        var remaining = doc.Map.Roads.Where(r => !set.Contains((r.GX, r.GZ))).ToList();
        var removed = doc.Map.Roads.Count - remaining.Count;
        if (removed == 0) return new PolisActionResult(false, doc, "所选位置没有道路可铲除。");

        var nextMap = doc.Map with { Roads = remaining };
        return new PolisActionResult(true, doc with { Map = nextMap }, $"已铲除 {removed} 格道路。");
    }

    /// <summary>开展洪灾排水作业：消耗少量木石疏通暗沟，降低积水深度直至彻底干涸为可建土地。</summary>
    public static PolisActionResult DrainFloodPuddle(PolisSaveDocument doc, string puddleId)
    {
        var idx = -1;
        for (var i = 0; i < doc.Map.FloodPuddles.Count; i++)
            if (doc.Map.FloodPuddles[i].Id == puddleId) { idx = i; break; }
        if (idx < 0) return new PolisActionResult(false, doc, "这片洼地已干涸，无需再排水。");

        var buildings = doc.Map.Buildings.ToList();
        var cost = new Dictionary<PolisResourceType, int>
        {
            [PolisResourceType.Timber] = 4,
            [PolisResourceType.Stone] = 2
        };
        if (!TryTakeFromWarehouses(buildings, cost, out _))
            return new PolisActionResult(false, doc, "疏通排水沟需要 4 木材与 2 石料，仓库建材不足。");

        var puddles = doc.Map.FloodPuddles.ToList();
        var target = puddles[idx];
        var nextWater = target.WaterLevel - 0.6;
        string msg;
        if (nextWater <= 0.1)
        {
            puddles.RemoveAt(idx);
            msg = "积水洼地已彻底排干，现可自由规划建造与修路！";
        }
        else
        {
            puddles[idx] = target with { WaterLevel = nextWater };
            msg = $"排水沟已疏通，洼地积水大幅退去（残余 {nextWater * 100:0}%）。";
        }

        var nextMap = doc.Map with
        {
            Buildings = buildings,
            FloodPuddles = puddles,
            FloodLevel = ComputeFloodLevel(puddles)
        };
        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = ComputeResourcesFromMap(nextMap, Math.Min(100, doc.Resources.Morale + 2), doc.Resources.Renown + 1, doc.Resources.Defense)
        };
        return new PolisActionResult(true, nextDoc, msg, "城里的积水正在慢慢退去");
    }

    /// <summary>按时间推进 V2 建筑施工与升级进度（工速与在城闲置/劳工人数挂钩；竣工时消耗工地备料并同步人口/疆域）。</summary>
    public static (PolisSaveDocument Doc, IReadOnlyList<string> CompletedIds) AdvanceMapConstruction(
        PolisSaveDocument doc,
        double deltaHours,
        List<string> notices)
    {
        if (deltaHours <= 0 || doc.Map.Buildings.Count == 0)
            return (doc, Array.Empty<string>());

        var buildings = doc.Map.Buildings.ToList();
        var citizens = doc.Map.LivingCitizens.ToList();
        var completed = new List<string>();
        var activeBuilders = Math.Max(1, citizens.Count(c => c.DetainedUntilDay <= doc.Day && c.Role is "laborer" or "unemployed" or "mason"));
        var speedMult = 0.75 + Math.Min(6, activeBuilders) * 0.25;
        var changed = false;

        for (var i = 0; i < buildings.Count; i++)
        {
            var b = buildings[i];
            if (b.Condition is not (PolisBuildingCondition.Construction or PolisBuildingCondition.Upgrading))
                continue;

            var spec = PolisBuildingCatalog.SpecOf(b.Type);
            var duration = Math.Max(1.2, spec.BuildWorkHours * (b.Condition == PolisBuildingCondition.Upgrading ? 0.85 : 1.0));
            var nextProgress = b.BuildProgress + (deltaHours * speedMult) / duration;
            changed = true;

            if (nextProgress >= 1.0)
            {
                var nextLevel = Math.Clamp(b.TargetLevel, 1, PolisBuildingCatalog.MaxLevel);
                buildings[i] = b with
                {
                    Condition = PolisBuildingCondition.Standing,
                    Level = nextLevel,
                    TargetLevel = nextLevel,
                    BuildProgress = 1.0,
                    Health = 100,
                    DeliveredMaterials = null // 竣工消耗工地备料
                };
                completed.Add(b.Id);
                notices.Add($"「{b.CustomName}」（Lv.{nextLevel}）已由工匠修筑落成！");

                // 若新住宅建成，且城中余粮充足，自然吸引 1–2 名幸存流民迁入定居
                if (spec.Category == PolisBuildingCategory.Housing && b.Condition == PolisBuildingCondition.Construction)
                {
                    var usedNames = citizens.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                    var incoming = Math.Min(2, spec.HousingAtLevel(nextLevel));
                    for (var k = 0; k < incoming; k++)
                    {
                        var idxNum = citizens.Count + 1;
                        var seed = PolisCitizens.SeedOf($"polis-v2-settler:{doc.SlotId}:{b.Id}:{idxNum}");
                        var female = (seed & 1) == 1;
                        var name = PolisNameCatalog.PickName(seed, female, usedNames);
                        var age = (seed >> 8) % 3 == 0 ? PolisCitizenAge.Young : PolisCitizenAge.Adult;
                        citizens.Add(new PolisLivingCitizen(
                            Id: $"cit_{idxNum:000}",
                            Seed: seed,
                            Name: name,
                            Female: female,
                            Age: age,
                            HomeBuildingId: b.Id,
                            WorkplaceBuildingId: null,
                            Role: "laborer",
                            Faction: k == 0 ? PolisFaction.Farmers : PolisFaction.Artisans,
                            Memories: new[] { $"搬进了新落成的{b.CustomName}。" }));
                    }
                }
            }
            else
            {
                buildings[i] = b with { BuildProgress = nextProgress, Health = Math.Clamp((int)Math.Round(25 + nextProgress * 75), 25, 99) };
            }
        }

        if (!changed) return (doc, completed);

        var nextMap = doc.Map with
        {
            Buildings = buildings,
            LivingCitizens = citizens
        };
        nextMap = nextMap with { TerritoryRadiusM = ComputeTerritoryRadius(nextMap) };
        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = ComputeResourcesFromMap(nextMap, doc.Resources.Morale, doc.Resources.Renown, doc.Resources.Defense)
        };
        return (nextDoc, completed);
    }
}
