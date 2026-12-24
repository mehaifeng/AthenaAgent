using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>V2 城邦真实经济、仓储与劳动力摘要（用于 HUD、仓库面板与经济视角地图，全部源于实体统计）。</summary>
public sealed record PolisEconomySummary(
    int Population,
    int HousingCapacity,
    int EmployedWorkers,
    int TotalWorkerSlots,
    int IdleLaborers,
    int ActiveHaulers,
    int StorageUsed,
    int StorageCapacity,
    int PausedFullBuildings,
    IReadOnlyDictionary<string, int> WorkersByBuilding);

/// <summary>
/// V2 实体仓储物流、人口雇佣与工地建造引擎（纯函数）：
/// 1) 人口严格绑定完好住宅容量；所有工人/搬运工/建筑工严格从活体居民中雇佣；
/// 2) 无人到岗的资源建筑产出 = 0；仓库/本地仓满则自动停产；
/// 3) 搬运工真实将产出的粮/木/石/矿/工艺品搬入综合仓库或粮仓（总量严格守恒）；
/// 4) 建造与升级必须由真实建筑工在场推进，竣工时消耗工地备料并同步提升产能/库容/覆罩半径；
/// 5) 每日每名活体居民真实消耗粮食，饱食且有空房时自然吸引新居民定居。
/// </summary>
public static class LogisticsAndLaborEngine
{
    public const int CarryCapacityPerHauler = 12;
    public const int DailyFoodPerCitizen = 2;
    /// <summary>每日划分为 96 个等分生产槽（每 15 游戏分钟 = 1× 流速下约 5 现实秒结算一次，整数无漂移守恒）。</summary>
    public const int ProductionSlotsPerDay = 96;

    public static PolisEconomySummary Summarize(PolisWorldMapV2 map)
    {
        var housingCap = map.Buildings
            .Where(b => b.IsOperational && PolisBuildingCatalog.SpecOf(b.Type).Category == PolisBuildingCategory.Housing)
            .Sum(b => PolisBuildingCatalog.SpecOf(b.Type).HousingAtLevel(Math.Max(1, b.Level)));

        var workerSlots = map.Buildings
            .Where(b => b.IsOperational)
            .Sum(b => PolisBuildingCatalog.SpecOf(b.Type).WorkerSlotsAtLevel(Math.Max(1, b.Level)));

        var byBld = new Dictionary<string, int>(StringComparer.Ordinal);
        var employed = 0;
        var haulers = 0;
        foreach (var c in map.LivingCitizens)
        {
            if (c.Role == "hauler" || c.CarryingAmount > 0) haulers++;
            if (!string.IsNullOrEmpty(c.WorkplaceBuildingId))
            {
                employed++;
                byBld[c.WorkplaceBuildingId] = byBld.GetValueOrDefault(c.WorkplaceBuildingId, 0) + 1;
            }
        }

        var storageUsed = 0;
        var storageCap = 0;
        var pausedFull = 0;
        foreach (var b in map.Buildings.Where(x => x.IsOperational))
        {
            var spec = PolisBuildingCatalog.SpecOf(b.Type);
            var cap = spec.StorageCapacityAtLevel(Math.Max(1, b.Level));
            var used = ResourceLedger.UsedPhysicalCargo(b);
            if (b.Type is PolisBuildingType.Warehouse or PolisBuildingType.Granary)
            {
                storageCap += cap;
                storageUsed += used;
            }
            if (spec.PrimaryOutput.HasValue && cap > 0 && used >= cap)
                pausedFull++;
        }

        return new PolisEconomySummary(
            Population: map.LivingCitizens.Count,
            HousingCapacity: housingCap,
            EmployedWorkers: employed,
            TotalWorkerSlots: workerSlots,
            IdleLaborers: Math.Max(0, map.LivingCitizens.Count - employed),
            ActiveHaulers: haulers,
            StorageUsed: storageUsed,
            StorageCapacity: storageCap,
            PausedFullBuildings: pausedFull,
            WorkersByBuilding: byBld);
    }

    /// <summary>
    /// 严格按完好住宅人口自动平衡在岗雇佣（优先级：仓库/粮仓搬运 → 粮食生产 → 建材开采 → 军事/治安 → 娱乐/地标，
    /// 同时保留至少 1 名机动建筑工用于工地施工，确保城邦在零主角干预下高效自转）。
    /// </summary>
    public static List<PolisLivingCitizen> RebalanceEmployment(PolisSaveDocument doc, List<PolisBuildingEntity> buildings)
    {
        var citizens = doc.Map.LivingCitizens.ToList();
        var opById = buildings.Where(b => b.IsOperational).ToDictionary(b => b.Id, StringComparer.Ordinal);
        var hasConstruction = buildings.Any(b => b.Condition is PolisBuildingCondition.Construction or PolisBuildingCondition.Upgrading);

        // 先清除失效岗位（建筑被毁、失火或市民被捕）
        var assignedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < citizens.Count; i++)
        {
            var c = citizens[i];
            if (c.DetainedUntilDay > doc.Day || string.IsNullOrEmpty(c.WorkplaceBuildingId) || !opById.TryGetValue(c.WorkplaceBuildingId, out var wb))
            {
                if (!string.IsNullOrEmpty(c.WorkplaceBuildingId))
                    citizens[i] = c with { WorkplaceBuildingId = null, Role = c.Role == "guard" ? "guard" : "laborer" };
                continue;
            }
            var maxSlots = PolisBuildingCatalog.SpecOf(wb.Type).WorkerSlotsAtLevel(Math.Max(1, wb.Level));
            var curCnt = assignedCounts.GetValueOrDefault(wb.Id, 0);
            if (curCnt >= maxSlots)
            {
                citizens[i] = c with { WorkplaceBuildingId = null, Role = "laborer" };
            }
            else
            {
                assignedCounts[wb.Id] = curCnt + 1;
            }
        }

        // 若有在建工地，保留至少 1 名自由建筑工
        var freeIndices = new List<int>();
        for (var i = 0; i < citizens.Count; i++)
        {
            var c = citizens[i];
            if (c.DetainedUntilDay <= doc.Day && string.IsNullOrEmpty(c.WorkplaceBuildingId))
                freeIndices.Add(i);
        }
        var reserveBuilders = hasConstruction ? Math.Min(Math.Max(1, freeIndices.Count / 3), 3) : 0;
        var availableToHire = Math.Max(0, freeIndices.Count - reserveBuilders);
        if (availableToHire == 0) return citizens;

        // 按民生关键度排序岗位缺口
        var hiringOrder = buildings
            .Where(b => b.IsOperational && PolisBuildingCatalog.SpecOf(b.Type).WorkerSlotsAtLevel(Math.Max(1, b.Level)) > 0)
            .OrderBy(b => HiringPriority(b.Type))
            .ToList();

        var freeCursor = 0;
        foreach (var b in hiringOrder)
        {
            if (freeCursor >= availableToHire) break;
            var spec = PolisBuildingCatalog.SpecOf(b.Type);
            var need = spec.WorkerSlotsAtLevel(Math.Max(1, b.Level)) - assignedCounts.GetValueOrDefault(b.Id, 0);
            while (need > 0 && freeCursor < availableToHire)
            {
                var ci = freeIndices[freeCursor++];
                citizens[ci] = citizens[ci] with
                {
                    WorkplaceBuildingId = b.Id,
                    Role = RoleForBuilding(b.Type)
                };
                assignedCounts[b.Id] = assignedCounts.GetValueOrDefault(b.Id, 0) + 1;
                need--;
            }
        }

        return citizens;
    }

    /// <summary>
    /// 推进一次完整的物理守恒经济、物流搬运、现场施工与每日食粮/迁入周期；
    /// 并通过返回的 <c>NetDelta</c> 精确回报每一单位物质的物理来源与去向。
    /// </summary>
    public static (PolisSaveDocument Doc, Dictionary<PolisResourceType, int> NetDelta, IReadOnlyList<string> CompletedIds) StepSimulation(
        PolisSaveDocument doc,
        double deltaHours,
        bool dayRolled,
        List<string> notices,
        double? prevHourOfDay = null)
    {
        var netDelta = new Dictionary<PolisResourceType, int>();
        var buildings = doc.Map.Buildings.ToList();
        var nodes = doc.Map.ResourceNodes.ToList();
        var citizens = RebalanceEmployment(doc, buildings);
        var completedIds = new List<string>();

        var workerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in citizens)
        {
            if (c.DetainedUntilDay <= doc.Day && !string.IsNullOrEmpty(c.WorkplaceBuildingId))
                workerCounts[c.WorkplaceBuildingId] = workerCounts.GetValueOrDefault(c.WorkplaceBuildingId, 0) + 1;
        }

        // 1) 物流搬运：先把活体居民手持物资卸货到最近有空位的运转仓库（总存量守恒，netDelta = 0）
        var depotIndices = buildings
            .Select((b, i) => (Building: b, Index: i))
            .Where(x => x.Building.IsOperational && x.Building.Type is PolisBuildingType.Warehouse or PolisBuildingType.Granary)
            .ToList();

        for (var ci = 0; ci < citizens.Count; ci++)
        {
            var c = citizens[ci];
            if (c.CarryingResource is not { } carryRes || c.CarryingAmount <= 0) continue;
            var bestDepot = depotIndices
                .Where(d => ResourceLedger.FreeCargoRoom(buildings[d.Index], carryRes) > 0)
                .OrderByDescending(d => carryRes == PolisResourceType.Food && buildings[d.Index].Type == PolisBuildingType.Granary ? 2 : 1)
                .FirstOrDefault();
            if (bestDepot.Building != null)
                ResourceLedger.UnloadFromCitizen(citizens, buildings, ci, bestDepot.Index);
        }

        // 2) 资源采集与加工（按每 15 游戏分钟整数槽实时连续产出 + 每次升级显著提速；无人到岗 = 0 产出；仓满即停产！）
        var runFullDayBatch = prevHourOfDay is null && dayRolled;
        var slotStart = 0;
        var slotEnd = 0;
        if (prevHourOfDay is { } prevH && deltaHours > 0)
        {
            slotStart = (int)Math.Floor(prevH * (ProductionSlotsPerDay / 24.0) + 1e-9);
            slotEnd = (int)Math.Floor((prevH + deltaHours) * (ProductionSlotsPerDay / 24.0) + 1e-9);
        }
        else if (!dayRolled && deltaHours > 0)
        {
            slotStart = 0;
            slotEnd = Math.Max(0, (int)Math.Floor(deltaHours * (ProductionSlotsPerDay / 24.0) + 1e-9));
        }

        if (runFullDayBatch || slotEnd > slotStart)
        {
            var seasonFoodMult = doc.Season switch
            {
                PolisSeason.Spring => 1.0,
                PolisSeason.Summer => 1.15,
                PolisSeason.Autumn => 1.1,
                _ => 0.45 // 冬季农田减产，渔港稳产
            };

            for (var bi = 0; bi < buildings.Count; bi++)
            {
                var b = buildings[bi];
                if (!b.IsOperational) continue;
                var spec = PolisBuildingCatalog.SpecOf(b.Type);
                if (spec.PrimaryOutput is not { } outRes || spec.OutputPerWorkerPerDay <= 0) continue;

                var workers = workerCounts.GetValueOrDefault(b.Id, 0);
                if (workers <= 0) continue; // 无人雇佣 = 绝对零产出！

                var lvMult = spec.ProductionMultiplierAtLevel(Math.Max(1, b.Level));
                var dmgMult = b.Condition == PolisBuildingCondition.Damaged ? 0.55 : 1.0;
                var fertileMult = spec.FertileBonus && PolisTerrain.IsFertileSoil(b.X, b.Z) ? 1.35 : 1.0;
                var seasonMult = b.Type is PolisBuildingType.Farm or PolisBuildingType.Orchard ? seasonFoodMult : 1.0;
                var dailyQty = Math.Max(1, (int)Math.Round(workers * spec.OutputPerWorkerPerDay * lvMult * dmgMult * fertileMult * seasonMult));

                var qty = runFullDayBatch
                    ? dailyQty
                    : ((dailyQty * slotEnd) / ProductionSlotsPerDay) - ((dailyQty * slotStart) / ProductionSlotsPerDay);
                if (qty <= 0) continue;

                if (spec.InputResource is { } inRes && spec.InputPerOutput > 0)
                {
                    // 加工型建筑（作坊/面包坊）：严格先消耗原料再产出成品
                    ResourceLedger.TransformInBuilding(buildings, bi, inRes, spec.InputPerOutput, outRes, 1, qty, netDelta);
                }
                else
                {
                    // 采集型建筑（按实际在岗人数与建筑等级持续产出，受本地与仓储物理容量严格限制）
                    var harvested = ResourceLedger.HarvestToBuilding(buildings, nodes, bi, outRes, qty, spec.RequiresNearNode, netDelta);
                    if (harvested == 0 && dayRolled && ResourceLedger.FreeCargoRoom(buildings[bi], outRes) == 0)
                        notices.Add($"「{b.CustomName}」货位已满暂停生产，请增建仓库或安排搬运。");
                }
            }
        }

        if (dayRolled)
        {
            // 雅致府邸与在岗商港产生少量实体银币税收（记入物理仓库/建筑）
            var taxSilver = 0;
            foreach (var b in buildings.Where(x => x.IsOperational))
            {
                if (b.Type == PolisBuildingType.Villa) taxSilver += 8 * b.Level;
                else if (b.Type == PolisBuildingType.Cottage) taxSilver += 3 * b.Level;
                else if (b.Type == PolisBuildingType.TradePort && workerCounts.GetValueOrDefault(b.Id, 0) > 0) taxSilver += 14 * b.Level;
            }
            if (taxSilver > 0 && depotIndices.Count > 0)
            {
                var dIdx = depotIndices[0].Index;
                var dict = new Dictionary<PolisResourceType, int>(buildings[dIdx].LocalStorage);
                dict[PolisResourceType.Silver] = dict.GetValueOrDefault(PolisResourceType.Silver, 0) + taxSilver;
                buildings[dIdx] = buildings[dIdx] with { Storage = dict };
                netDelta[PolisResourceType.Silver] = netDelta.GetValueOrDefault(PolisResourceType.Silver, 0) + taxSilver;
            }
        }

        // 3) 搬运工将生产建筑本地堆积的产出实体装车运回综合仓库/粮仓（严格守恒：Total 零误差）
        for (var ci = 0; ci < citizens.Count; ci++)
        {
            var c = citizens[ci];
            if (c.DetainedUntilDay > doc.Day || c.CarryingAmount > 0) continue;
            if (c.Role is not ("hauler" or "laborer")) continue;

            for (var bi = 0; bi < buildings.Count; bi++)
            {
                var b = buildings[bi];
                if (!b.IsOperational || b.Type is PolisBuildingType.Warehouse or PolisBuildingType.Granary or PolisBuildingType.Cottage or PolisBuildingType.Villa)
                    continue;
                var spec = PolisBuildingCatalog.SpecOf(b.Type);
                if (spec.PrimaryOutput is not { } res) continue;
                var qty = b.LocalStorage.GetValueOrDefault(res, 0);
                if (qty <= 0) continue;

                // 只有目标仓库有空余货位时才装车
                var hasRoom = depotIndices.Any(d => ResourceLedger.FreeCargoRoom(buildings[d.Index], res) > 0);
                if (!hasRoom) continue;

                var loaded = ResourceLedger.LoadOntoCitizen(buildings, citizens, bi, ci, res, CarryCapacityPerHauler);
                if (loaded > 0) break;
            }
        }

        // 若生产工坊在岗工人已将本地暂存区堆至 50% 以上且全城仓库尚有空位，由工坊在岗人员直接送仓（严格零增减守恒）
        for (var bi = 0; bi < buildings.Count; bi++)
        {
            var b = buildings[bi];
            if (!b.IsOperational || b.Type is PolisBuildingType.Warehouse or PolisBuildingType.Granary or PolisBuildingType.Cottage or PolisBuildingType.Villa)
                continue;
            if (workerCounts.GetValueOrDefault(b.Id, 0) <= 0) continue;
            var spec = PolisBuildingCatalog.SpecOf(b.Type);
            if (spec.PrimaryOutput is not { } res) continue;
            var localQty = b.LocalStorage.GetValueOrDefault(res, 0);
            var localCap = spec.StorageCapacityAtLevel(Math.Max(1, b.Level));
            if (localQty <= 0 || localCap <= 0 || localQty * 2 < localCap) continue;

            var bestDepot = depotIndices
                .Where(d => ResourceLedger.FreeCargoRoom(buildings[d.Index], res) > 0)
                .OrderByDescending(d => res == PolisResourceType.Food && buildings[d.Index].Type == PolisBuildingType.Granary ? 2 : 1)
                .FirstOrDefault();
            if (bestDepot.Building == null) continue;

            var room = ResourceLedger.FreeCargoRoom(buildings[bestDepot.Index], res);
            var move = Math.Min(localQty, Math.Min(room, CarryCapacityPerHauler));
            if (move <= 0) continue;

            var srcDict = new Dictionary<PolisResourceType, int>(b.LocalStorage);
            srcDict[res] = localQty - move;
            if (srcDict[res] <= 0) srcDict.Remove(res);
            buildings[bi] = b with { Storage = srcDict };

            var dst = buildings[bestDepot.Index];
            var dstDict = new Dictionary<PolisResourceType, int>(dst.LocalStorage);
            dstDict[res] = dstDict.GetValueOrDefault(res, 0) + move;
            buildings[bestDepot.Index] = dst with { Storage = dstDict };
        }

        // 4) 现场建筑工推进工地施工与升级（无建筑工则停工；竣工时物理消耗工地备料并计入 netDelta！）
        var builders = citizens.Count(c => c.DetainedUntilDay <= doc.Day && (string.IsNullOrEmpty(c.WorkplaceBuildingId) || c.Role is "laborer" or "mason"));
        if (builders > 0 && deltaHours > 0)
        {
            var speedMult = 0.65 + Math.Min(6, builders) * 0.3;
            for (var bi = 0; bi < buildings.Count; bi++)
            {
                var b = buildings[bi];
                if (b.Condition is not (PolisBuildingCondition.Construction or PolisBuildingCondition.Upgrading)) continue;
                var spec = PolisBuildingCatalog.SpecOf(b.Type);
                var dur = Math.Max(1.2, spec.BuildWorkHours * (b.Condition == PolisBuildingCondition.Upgrading ? 0.85 : 1.0));
                var nextProg = b.BuildProgress + (deltaHours * speedMult) / dur;
                if (nextProg >= 1.0)
                {
                    // 竣工物理消耗工地备料
                    foreach (var (res, amt) in b.SiteMaterials)
                        netDelta[res] = netDelta.GetValueOrDefault(res, 0) - amt;

                    var nextLv = Math.Clamp(b.TargetLevel, 1, PolisBuildingCatalog.MaxLevel);
                    buildings[bi] = b with
                    {
                        Condition = PolisBuildingCondition.Standing,
                        Level = nextLv,
                        TargetLevel = nextLv,
                        BuildProgress = 1.0,
                        Health = 100,
                        DeliveredMaterials = null
                    };
                    completedIds.Add(b.Id);
                    notices.Add($"「{b.CustomName}」（Lv.{nextLv}）已由工匠修筑落成！");

                    // 新住宅刚落成且城中余粮充足时，即时迁入 1 名幸存流民定居（严格不超过完好住宅总容量）
                    if (spec.Category == PolisBuildingCategory.Housing && b.Condition == PolisBuildingCondition.Construction)
                    {
                        var foodAvail = buildings.Where(x => x.IsOperational).Sum(x => x.LocalStorage.GetValueOrDefault(PolisResourceType.Food, 0));
                        var houseCapNow = buildings
                            .Where(x => x.IsOperational && PolisBuildingCatalog.SpecOf(x.Type).Category == PolisBuildingCategory.Housing)
                            .Sum(x => PolisBuildingCatalog.SpecOf(x.Type).HousingAtLevel(Math.Max(1, x.Level)));
                        if (foodAvail >= 24 && citizens.Count < houseCapNow)
                        {
                            var usedNames = citizens.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                            var nextIdx = citizens.Count + 1;
                            var seed = PolisCitizens.SeedOf($"polis-v2-settler:{doc.SlotId}:{b.Id}:{nextIdx}");
                            var female = (seed & 1) == 1;
                            var name = PolisNameCatalog.PickName(seed, female, usedNames);
                            citizens.Add(new PolisLivingCitizen(
                                Id: $"cit_{nextIdx:000}",
                                Seed: seed,
                                Name: name,
                                Female: female,
                                Age: (seed >> 8) % 3 == 0 ? PolisCitizenAge.Young : PolisCitizenAge.Adult,
                                HomeBuildingId: b.Id,
                                WorkplaceBuildingId: null,
                                Role: "laborer",
                                Faction: PolisFaction.Farmers,
                                Memories: new[] { $"搬进了新落成的{b.CustomName}。" }));
                        }
                    }
                }
                else
                {
                    buildings[bi] = b with
                    {
                        BuildProgress = nextProg,
                        Health = Math.Clamp((int)Math.Round(25 + nextProg * 75), 25, 99)
                    };
                }
            }
        }

        // 5) 每日活体居民食粮物理消耗 + 完好住宅空位自然吸引新居民
        var moraleDelta = 0;
        if (dayRolled)
        {
            var foodNeed = citizens.Count * DailyFoodPerCitizen;
            var eaten = ResourceLedger.ConsumeFromAllOperational(buildings, PolisResourceType.Food, foodNeed, netDelta);
            if (eaten < foodNeed)
            {
                moraleDelta -= 7;
                for (var ci = 0; ci < citizens.Count; ci++)
                    citizens[ci] = citizens[ci] with { Hunger = Math.Min(100, citizens[ci].Hunger + 24), Morale = Math.Max(5, citizens[ci].Morale - 8), Mood = "worried" };
                notices.Add($"第 {doc.Day + 1} 日物理粮仓见底（需粮 {foodNeed}，仅供 {eaten}），居民挨饿且民意下跌！");
            }
            else
            {
                for (var ci = 0; ci < citizens.Count; ci++)
                    citizens[ci] = citizens[ci] with { Hunger = Math.Max(0, citizens[ci].Hunger - 18), Morale = Math.Min(100, citizens[ci].Morale + 2) };
            }

            // 住宅空位吸纳流民（严格不超过完好住宅上限！）
            var totalHousingCap = buildings
                .Where(b => b.IsOperational && PolisBuildingCatalog.SpecOf(b.Type).Category == PolisBuildingCategory.Housing)
                .Sum(b => PolisBuildingCatalog.SpecOf(b.Type).HousingAtLevel(Math.Max(1, b.Level)));
            var foodStored = buildings.Where(b => b.IsOperational).Sum(b => b.LocalStorage.GetValueOrDefault(PolisResourceType.Food, 0));
            if (citizens.Count < totalHousingCap && foodStored >= Math.Max(20, citizens.Count * 5) && doc.Resources.Morale + moraleDelta >= 45)
            {
                // 找到有空余床位的完好住宅
                var occupants = citizens.GroupBy(c => c.HomeBuildingId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                var openHouse = buildings.FirstOrDefault(b =>
                    b.IsOperational
                    && PolisBuildingCatalog.SpecOf(b.Type).Category == PolisBuildingCategory.Housing
                    && occupants.GetValueOrDefault(b.Id, 0) < PolisBuildingCatalog.SpecOf(b.Type).HousingAtLevel(Math.Max(1, b.Level)));
                if (openHouse != null)
                {
                    var usedNames = citizens.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                    var nextIdx = citizens.Count + 1;
                    var seed = PolisCitizens.SeedOf($"polis-v2-immigrant:{doc.SlotId}:{doc.Day}:{nextIdx}");
                    var female = (seed & 1) == 1;
                    var name = PolisNameCatalog.PickName(seed, female, usedNames);
                    citizens.Add(new PolisLivingCitizen(
                        Id: $"cit_{nextIdx:000}",
                        Seed: seed,
                        Name: name,
                        Female: female,
                        Age: (seed >> 7) % 3 == 0 ? PolisCitizenAge.Young : PolisCitizenAge.Adult,
                        HomeBuildingId: openHouse.Id,
                        WorkplaceBuildingId: null,
                        Role: "laborer",
                        Faction: nextIdx % 2 == 0 ? PolisFaction.Farmers : PolisFaction.Artisans,
                        Memories: new[] { $"听闻「{doc.CityName}」有房有粮，特来投奔定居。" }));
                    notices.Add($"新居民「{name}」迁入「{openHouse.CustomName}」，城邦劳动力壮大至 {citizens.Count} 人！");
                }
            }
        }

        var nextMap = doc.Map with
        {
            Buildings = buildings,
            ResourceNodes = nodes,
            LivingCitizens = citizens
        };
        nextMap = nextMap with { TerritoryRadiusM = PolisMapMutations.ComputeTerritoryRadius(nextMap) };

        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = (netDelta.Count > 0 || completedIds.Count > 0 || dayRolled)
                ? PolisMapMutations.ComputeResourcesFromMap(
                    nextMap,
                    Math.Clamp(doc.Resources.Morale + moraleDelta, 0, 100),
                    doc.Resources.Renown,
                    doc.Resources.Defense)
                : doc.Resources
        };
        return (nextDoc, netDelta, completedIds);
    }

    private static int HiringPriority(PolisBuildingType type) => type switch
    {
        PolisBuildingType.Warehouse or PolisBuildingType.Granary => 1,
        PolisBuildingType.Farm or PolisBuildingType.Fishery or PolisBuildingType.Orchard => 2,
        PolisBuildingType.LumberCamp or PolisBuildingType.Quarry or PolisBuildingType.IronMine => 3,
        PolisBuildingType.Bakery or PolisBuildingType.Workshop => 4,
        PolisBuildingType.Barracks or PolisBuildingType.GuardPost or PolisBuildingType.ArcheryRange or PolisBuildingType.Shipyard => 5,
        _ => 6
    };

    public static string RoleForBuilding(PolisBuildingType type) => type switch
    {
        PolisBuildingType.Farm or PolisBuildingType.Orchard => "farmer",
        PolisBuildingType.Fishery => "fisher",
        PolisBuildingType.LumberCamp => "woodcutter",
        PolisBuildingType.Quarry => "mason",
        PolisBuildingType.IronMine => "miner",
        PolisBuildingType.Workshop or PolisBuildingType.Bakery or PolisBuildingType.Armory => "artisan",
        PolisBuildingType.Warehouse or PolisBuildingType.Granary or PolisBuildingType.TradePort => "hauler",
        PolisBuildingType.Barracks or PolisBuildingType.GuardPost or PolisBuildingType.Prison => "guard",
        PolisBuildingType.ArcheryRange => "archer",
        PolisBuildingType.Shipyard => "sailor",
        PolisBuildingType.Tavern or PolisBuildingType.Theater or PolisBuildingType.Bathhouse or PolisBuildingType.Gymnasium => "entertainer",
        PolisBuildingType.AcropolisTemple => "priest",
        _ => "scholar"
    };
}
