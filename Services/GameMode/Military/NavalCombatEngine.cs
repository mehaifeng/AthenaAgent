using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 全自主爱琴海三列桨海战与两栖抢滩登陆引擎（纯函数）：
/// - 海军船坞消耗实体木材/铜铁/银币建造己方三列桨战舰（船名 ≤ 4 字）；
/// - 敌海盗黑帆舰队与登陆船自南部深海逼近，己方舰队全自主出港迎击，依次展开：火箭对射（可引燃船帆）→ 青铜撞角冲撞 → 接舷白刃战；
/// - 若己方失去制海权导致登陆船突入近岸，敌军自动抢滩登陆并无缝触发陆地城防战！
/// </summary>
public static class NavalCombatEngine
{
    private static readonly string[] TriremeNames = { "雅典娜", "波塞冬", "胜利翼", "阿耳忒", "特里同", "赫拉克", "奥德修", "爱琴风" };
    private static readonly string[] PirateNames = { "黑礁号", "血鲨号", "幽冥帆", "掠夺者", "狂涛号", "铁钩号" };

    public static int MaxTriremeCapacity(PolisWorldMapV2 map)
        => map.Buildings
            .Where(b => b.IsOperational && b.Type == PolisBuildingType.Shipyard)
            .Sum(b => PolisBuildingCatalog.SpecOf(b.Type).ShipSlotsAtLevel(Math.Max(1, b.Level)));

    /// <summary>在运转中的海军船坞消耗物理木/铜铁/银币打造 1 艘三列桨战舰。</summary>
    public static PolisActionResult BuildWarTrireme(PolisSaveDocument doc, string? shipyardId = null)
    {
        var shipyards = doc.Map.Buildings.Where(b => b.IsOperational && b.Type == PolisBuildingType.Shipyard).ToList();
        if (shipyards.Count == 0)
            return new PolisActionResult(false, doc, "请先在南部海岸建成「海军船坞」后再打造三列桨战舰。");

        var yard = (!string.IsNullOrEmpty(shipyardId) ? shipyards.FirstOrDefault(y => y.Id == shipyardId) : null) ?? shipyards[0];
        var maxShips = MaxTriremeCapacity(doc.Map);
        var currentPolisShips = doc.Fleet.Count(s => s.Side == "polis" && s.State != "sinking");
        if (currentPolisShips >= maxShips)
            return new PolisActionResult(false, doc, $"海军船坞泊位已满（{currentPolisShips}/{maxShips}），请升级或增建船坞。");

        var hasFund = doc.ActiveDecrees.Contains("naval_trireme_fund", StringComparer.OrdinalIgnoreCase);
        var cost = new Dictionary<PolisResourceType, int>
        {
            [PolisResourceType.Timber] = hasFund ? 26 : 36,
            [PolisResourceType.Metal] = hasFund ? 8 : 10,
            [PolisResourceType.Silver] = 45
        };
        var buildings = doc.Map.Buildings.ToList();
        if (!PolisMapMutations.TryTakeFromWarehouses(buildings, cost, out _))
            return new PolisActionResult(false, doc, $"打造三列桨战舰需木材 {cost[PolisResourceType.Timber]}、铜铁 {cost[PolisResourceType.Metal]}、银币 45，仓库物资不足。");

        var shipName = TriremeNames[currentPolisShips % TriremeNames.Length];
        var spawnX = Math.Clamp(yard.X + (currentPolisShips - 1) * 14.0, -90, 90);
        var spawnZ = PolisTerrain.ShoreZAt(spawnX) + 16.0;
        var ship = new PolisWarship(
            Id: $"ship_tri_{Guid.NewGuid().ToString("N")[..6]}",
            Name: shipName,
            Side: "polis",
            Kind: "trireme",
            X: spawnX,
            Z: spawnZ,
            Yaw: 0,
            Hp: 140,
            MaxHp: 140,
            OnFire: false,
            State: "patrol",
            CrewCount: 16);

        var nextMap = doc.Map with { Buildings = buildings };
        var nextDoc = doc with
        {
            Map = nextMap,
            Fleet = doc.Fleet.Append(ship).ToList(),
            Resources = PolisMapMutations.ComputeResourcesFromMap(nextMap, doc.Resources.Morale + 2, doc.Resources.Renown + 3, doc.Resources.Defense + 12)
        };
        return new PolisActionResult(true, nextDoc, $"三列桨战舰「{shipName}」下水出港，开始自主巡弋爱琴海湾！", $"海军船坞新造了一艘战舰{shipName}");
    }

    /// <summary>在南部外海刷出一支海盗袭扰舰队（战船 + 登陆艇）。</summary>
    public static PolisSaveDocument LaunchPirateFleet(PolisSaveDocument doc, int galleyCount = 2, int transportCount = 1)
    {
        var fleet = doc.Fleet.ToList();
        var total = galleyCount + transportCount;
        for (var i = 0; i < total; i++)
        {
            var isTransport = i >= galleyCount;
            var sx = -32.0 + i * 32.0;
            var sz = 114.0 + (i % 2) * 8.0;
            var name = PirateNames[(doc.Day + i) % PirateNames.Length];
            fleet.Add(new PolisWarship(
                Id: $"ship_pir_{doc.Day}_{i}_{Guid.NewGuid().ToString("N")[..4]}",
                Name: name,
                Side: "pirate",
                Kind: isTransport ? "transport" : "galley",
                X: sx,
                Z: sz,
                Yaw: Math.PI, // 船头朝北扑向海岸
                Hp: isTransport ? 80 : 105,
                MaxHp: isTransport ? 80 : 105,
                OnFire: false,
                State: isTransport ? "landing" : "engaging",
                CrewCount: isTransport ? 10 : 14));
        }
        return doc with { Fleet = fleet };
    }

    /// <summary>推进三阶段全自主海战与两栖抢滩登陆（火箭对射 → 青铜撞角冲撞 → 接舷白刃 / 抢滩触发陆战）。</summary>
    public static PolisSaveDocument StepNavalWarfare(PolisSaveDocument doc, double deltaHours, List<string> notices)
    {
        if (doc.Fleet.Count == 0 || deltaHours <= 0) return doc;
        var fleet = doc.Fleet.ToList();
        var polisShips = fleet.Where(s => s.Side == "polis" && s.Hp > 0).ToList();
        var pirateShips = fleet.Where(s => s.Side == "pirate" && s.Hp > 0).ToList();
        if (pirateShips.Count == 0)
        {
            // 和平巡航：己方战舰在港湾缓速往返并自然休整修复
            for (var i = 0; i < fleet.Count; i++)
            {
                var s = fleet[i];
                if (s.Side != "polis") continue;
                var patrolX = Math.Clamp(s.X + Math.Sin(doc.HourOfDay + i) * 6.0 * deltaHours, -80, 80);
                var patrolZ = PolisTerrain.ShoreZAt(patrolX) + 22.0;
                var heal = Math.Min(s.MaxHp, s.Hp + (int)Math.Ceiling(12 * deltaHours));
                fleet[i] = s with { X = patrolX, Z = patrolZ, Hp = heal, OnFire = false, State = "patrol" };
            }
            return doc with { Fleet = fleet.Where(s => s.Hp > 0).ToList() };
        }

        var hasLighthouse = doc.Map.Buildings.Any(b => b.IsOperational && b.Type == PolisBuildingType.Lighthouse);
        var polisAccuracy = hasLighthouse ? 1.25 : 1.0;
        var nextDoc = doc;
        var amphibiousLandingTriggered = false;

        // 1) 己方战舰主动迎击最近敌舰；敌舰向海岸突进或迎战
        for (var i = 0; i < fleet.Count; i++)
        {
            var s = fleet[i];
            if (s.Hp <= 0) continue;

            if (s.Side == "polis")
            {
                var target = fleet.Where(o => o.Side == "pirate" && o.Hp > 0)
                    .OrderBy(o => Math.Sqrt((o.X - s.X) * (o.X - s.X) + (o.Z - s.Z) * (o.Z - s.Z)))
                    .FirstOrDefault();
                if (target == null) continue;
                var dx = target.X - s.X;
                var dz = target.Z - s.Z;
                var dist = Math.Sqrt(dx * dx + dz * dz);
                var yaw = Math.Atan2(dx, dz);
                var move = Math.Min(Math.Max(0, dist - 7.5), 34.0 * deltaHours);
                var nx = s.X + (dist > 0.1 ? (dx / dist) * move : 0);
                var nz = s.Z + (dist > 0.1 ? (dz / dist) * move : 0);
                var st = dist > 26 ? "engaging" : dist > 11 ? "ramming" : "boarding";
                fleet[i] = s with { X = nx, Z = nz, Yaw = yaw, State = st };
            }
            else
            {
                // 海盗战船拦截己方战舰；登陆运输船直冲南部海岸线抢滩！
                var shoreTargetZ = PolisTerrain.ShoreZAt(s.X) + 5.5;
                var nearestPolis = fleet.Where(o => o.Side == "polis" && o.Hp > 0)
                    .OrderBy(o => Math.Sqrt((o.X - s.X) * (o.X - s.X) + (o.Z - s.Z) * (o.Z - s.Z)))
                    .FirstOrDefault();

                if (s.Kind == "galley" && nearestPolis != null && Math.Sqrt((nearestPolis.X - s.X) * (nearestPolis.X - s.X) + (nearestPolis.Z - s.Z) * (nearestPolis.Z - s.Z)) < 48)
                {
                    var dx = nearestPolis.X - s.X;
                    var dz = nearestPolis.Z - s.Z;
                    var dist = Math.Sqrt(dx * dx + dz * dz);
                    var move = Math.Min(Math.Max(0, dist - 8.0), 26.0 * deltaHours);
                    var st = dist > 24 ? "engaging" : dist > 11 ? "ramming" : "boarding";
                    fleet[i] = s with { X = s.X + (dist > 0.1 ? dx / dist * move : 0), Z = s.Z + (dist > 0.1 ? dz / dist * move : 0), Yaw = Math.Atan2(dx, dz), State = st };
                }
                else
                {
                    var nz = Math.Max(shoreTargetZ, s.Z - 26.0 * deltaHours);
                    fleet[i] = s with { Z = nz, Yaw = Math.PI, State = "landing" };
                    if (nz <= shoreTargetZ + 1.0 && !amphibiousLandingTriggered)
                    {
                        amphibiousLandingTriggered = true;
                        fleet[i] = fleet[i] with { Hp = 0, State = "sinking" }; // 登陆后弃舟登岸转为陆战
                        notices.Add($"海防失守！海盗船「{s.Name}」成功强行抢滩，登陆劫掠队正扑向城邦海岸！");
                    }
                }
            }
        }

        // 2) 交火结算（火箭齐射点燃船帆 → 青铜撞角重创 → 接舷白刃击沉）
        for (var i = 0; i < fleet.Count; i++)
        {
            var a = fleet[i];
            if (a.Hp <= 0) continue;
            var enemyIdx = -1;
            var bestD = 36.0;
            for (var j = 0; j < fleet.Count; j++)
            {
                if (fleet[j].Side == a.Side || fleet[j].Hp <= 0) continue;
                var d = Math.Sqrt((fleet[j].X - a.X) * (fleet[j].X - a.X) + (fleet[j].Z - a.Z) * (fleet[j].Z - a.Z));
                if (d < bestD) { bestD = d; enemyIdx = j; }
            }
            if (enemyIdx < 0) continue;

            var b = fleet[enemyIdx];
            var baseDmg = a.Side == "polis" ? 42.0 * polisAccuracy : 24.0;
            var stageMult = bestD <= 12.0 ? 1.55 : bestD <= 22.0 ? 1.25 : 0.85; // 撞角与接舷爆发伤害最高
            var dmg = (int)Math.Ceiling(baseDmg * stageMult * deltaHours);
            var ignite = !b.OnFire && bestD > 16.0 && dmg >= 14;
            var nextHp = Math.Max(0, b.Hp - dmg - (b.OnFire ? (int)Math.Ceiling(8 * deltaHours) : 0));
            fleet[enemyIdx] = b with { Hp = nextHp, OnFire = b.OnFire || ignite, State = nextHp <= 0 ? "sinking" : b.State };
            if (nextHp <= 0)
            {
                notices.Add(b.Side == "pirate"
                    ? $"海战捷报！己方战舰「{a.Name}」以青铜撞角击沉海盗船「{b.Name}」！"
                    : $"海战噩耗！己方三列桨战舰「{b.Name}」在激战中沉没。");
            }
        }

        var survivors = fleet.Where(s => s.Hp > 0).ToList();
        var piratesLeft = survivors.Count(s => s.Side == "pirate");
        nextDoc = nextDoc with { Fleet = survivors };

        if (amphibiousLandingTriggered && nextDoc.ActiveSiege is not { Resolved: false })
        {
            // 抢滩登陆无缝触发陆地战（指向海港或临海仓棚）
            var coastWall = nextDoc.Map.Walls.FirstOrDefault(w => w.Condition == PolisWallCondition.Breached)
                            ?? nextDoc.Map.Walls.FirstOrDefault(w => w.Id is "wall_seg_w2" or "wall_seg_e2");
            nextDoc = LandCombatEngine.LaunchLandSiege(nextDoc, coastWall?.Id, null, raiders: 5, archers: 2, arsonists: 2, rams: 0,
                tacticalNote: "海盗两栖抢滩登陆成功，正从南部海岸包抄港湾与城内仓库！");
        }
        else if (piratesLeft == 0 && pirateShips.Count > 0 && !amphibiousLandingTriggered)
        {
            notices.Add("爱琴海海战大捷！来犯海盗舰队全军覆没，城邦海岸航路重归安宁！");
            nextDoc = nextDoc with { Resources = (nextDoc.Resources with { Morale = nextDoc.Resources.Morale + 5, Renown = nextDoc.Resources.Renown + 10 }).Clamp() };
        }

        return nextDoc;
    }
}
