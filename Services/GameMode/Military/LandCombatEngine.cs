using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 全自主智能陆地城防与攻城战引擎（纯函数，100% 无需主角介入即可完整演进并结算）：
/// - 敌军优先利用未堵复的城墙豁口长驱直入，或推攻城锤猛撞薄弱城门/墙段（真实扣城墙耐久触发 Breached）；
/// - 完好城墙上的弓箭手与 Lv.2+ 箭塔扭力弩炮自动高台压制远射，杀伤逼近敌军；
/// - 闯入城内的纵火贼点燃仓库/民宅并破坏道路（Wrecked），城邦重装步兵与守卫自动反击直到击溃敌军士气或敌军撤离（绝不死锁）。
/// </summary>
public static class LandCombatEngine
{
    public static PolisSaveDocument LaunchLandSiege(
        PolisSaveDocument doc,
        string? preferredWallId = null,
        string? preferredBuildingId = null,
        int raiders = 6,
        int archers = 3,
        int arsonists = 2,
        int rams = 1,
        string? tacticalNote = null)
    {
        if (doc.ActiveSiege is { Resolved: false }) return doc;

        // 智能选点：优先指定墙段 -> 现有洪水/战损豁口 -> 北门/东门
        var walls = doc.Map.Walls;
        var targetWall = (!string.IsNullOrEmpty(preferredWallId) ? walls.FirstOrDefault(w => w.Id == preferredWallId) : null)
            ?? walls.FirstOrDefault(w => w.Condition == PolisWallCondition.Breached)
            ?? walls.FirstOrDefault(w => w.Type == PolisBuildingType.WallGate)
            ?? walls.FirstOrDefault();

        var targetBld = (!string.IsNullOrEmpty(preferredBuildingId) ? doc.Map.Buildings.FirstOrDefault(b => b.Id == preferredBuildingId && b.IsOperational) : null)
            ?? doc.Map.Buildings.FirstOrDefault(b => b.IsOperational && b.Type is PolisBuildingType.Warehouse or PolisBuildingType.Granary)
            ?? doc.Map.Buildings.FirstOrDefault(b => b.IsOperational && b.Type != PolisBuildingType.Agora);

        var entryX = targetWall?.X ?? 0;
        var entryZ = targetWall?.Z ?? -52;
        var startPhase = targetWall?.Condition == PolisWallCondition.Breached ? "street_clash" : "approaching";

        var siege = new PolisSiegeBattle(
            Id: $"siege_{doc.Day}_{Guid.NewGuid().ToString("N")[..5]}",
            Title: targetWall?.Condition == PolisWallCondition.Breached ? "敌军突袭城墙缺口" : "外敌兵临城下攻城",
            Phase: startPhase,
            TargetWallId: targetWall?.Id,
            TargetBuildingId: targetBld?.Id,
            EntryX: entryX,
            EntryZ: entryZ,
            EnemyRaiders: Math.Max(1, raiders),
            EnemyArchers: Math.Max(0, archers),
            EnemyArsonists: Math.Max(0, arsonists),
            EnemyRams: Math.Max(0, rams),
            EnemyMorale: 100,
            StartedDay: doc.Day,
            ElapsedHours: 0,
            TacticalNote: tacticalNote ?? (targetWall?.Condition == PolisWallCondition.Breached ? "敌军发现城墙豁口，正组织突击队直插城内仓库。" : "敌军推进攻城锤猛攻城防，弓手掩护纵火贼伺机潜入。"),
            Resolved: false);

        return doc with { ActiveSiege = siege };
    }

    /// <summary>推进陆地攻城战一个时间步，100% 自主交战直至敌军溃逃胜利或劫掠退兵（绝不死锁）。</summary>
    public static PolisSaveDocument StepLandSiege(PolisSaveDocument doc, double deltaHours, List<string> notices)
    {
        var siege = doc.ActiveSiege;
        if (siege == null || siege.Resolved || deltaHours <= 0) return doc;

        var elapsed = siege.ElapsedHours + deltaHours;
        var walls = doc.Map.Walls;
        var targetWall = siege.TargetWallId != null ? walls.FirstOrDefault(w => w.Id == siege.TargetWallId) : null;
        var isBreachedOrOpen = targetWall == null
            || targetWall.Condition == PolisWallCondition.Breached
            || (targetWall.Type == PolisBuildingType.WallGate && !targetWall.GateClosed);

        // 计算己方城防实力量（完好箭塔 Lv.2+ 弩炮 + 城头弓手 + 兵营/岗哨守军 + 征召法令）
        var intactTowers = walls.Count(w => w.Type == PolisBuildingType.WatchTower && w.Condition != PolisWallCondition.Breached);
        var ballistaTowers = walls.Count(w => w.Type == PolisBuildingType.WatchTower && w.Condition == PolisWallCondition.Intact && w.Level >= 2);
        var guards = PolisCitizens.DeriveGuards(doc);
        var archerCount = guards.Count(g => g.Role == "wall_archer");
        var hopliteCount = guards.Count(g => g.Role == "patrol");
        var stanceMult = doc.MilitaryStance == "alert" ? 1.25 : 1.0;

        var rangedDps = (archerCount * 1.1 + intactTowers * 0.8 + ballistaTowers * 2.2) * stanceMult;
        var meleeDps = (hopliteCount * 1.6 + doc.Map.Buildings.Count(b => b.IsOperational && b.Type == PolisBuildingType.Barracks) * 2.0) * stanceMult;

        var raiders = siege.EnemyRaiders;
        var archers = siege.EnemyArchers;
        var arsonists = siege.EnemyArsonists;
        var rams = siege.EnemyRams;
        var morale = siege.EnemyMorale;
        var phase = siege.Phase;
        var nextDoc = doc;

        // 1) 阶段推进：逼近 -> 撞墙/穿豁口 -> 城内巷战
        if (phase == "approaching")
        {
            // 城头弓箭与弩炮远距离压制
            var kills = Math.Max(0, (int)Math.Floor(rangedDps * deltaHours * 0.75));
            ApplyEnemyCasualties(ref raiders, ref archers, ref arsonists, ref rams, kills);
            morale -= kills * 6;
            if (elapsed >= 0.45)
                phase = isBreachedOrOpen ? "street_clash" : "breaching";
        }
        else if (phase == "breaching")
        {
            // 攻城锤猛击目标墙段/城门，同时承受箭塔与城头弓箭密集覆盖（高台 1.5× 加成！）
            var wallDmg = (int)Math.Round((rams * 48 + raiders * 6) * deltaHours);
            if (targetWall != null && wallDmg > 0)
            {
                nextDoc = PolisWallTopology.ApplyWallDamage(nextDoc, targetWall.Id, wallDmg, out var newlyBreached);
                if (newlyBreached)
                {
                    phase = "street_clash";
                    notices.Add($"危急！敌军攻城锤轰塌了「{PolisWallTopology.WallLabel(targetWall.Type)}」，敌兵正从豁口涌入城内！");
                }
            }
            var towerKills = Math.Max(1, (int)Math.Floor(rangedDps * deltaHours * 1.1));
            ApplyEnemyCasualties(ref raiders, ref archers, ref arsonists, ref rams, towerKills);
            morale -= towerKills * 7;

            // 若所有攻城锤被摧毁且城墙未破，敌军士气崩盘
            if (rams <= 0 && !isBreachedOrOpen)
                morale -= (int)Math.Ceiling(22 * deltaHours);
        }
        else if (phase == "street_clash")
        {
            // 敌纵火贼点燃目标建筑并破坏邻近道路；己方重步兵与城头交叉火力反击
            if (arsonists > 0 && !string.IsNullOrEmpty(siege.TargetBuildingId))
            {
                var tb = nextDoc.Map.Buildings.FirstOrDefault(b => b.Id == siege.TargetBuildingId);
                if (tb != null && tb.IsOperational && !tb.OnFire)
                {
                    nextDoc = DomesticOrderEngine.IgniteBuilding(nextDoc, tb.Id, 0.65);
                    notices.Add($"敌军纵火贼向「{tb.CustomName}」投掷火把！城内居民与守卫正赶往救火迎敌！");
                }
            }
            // 交锋破坏附近一格道路
            var roads = nextDoc.Map.Roads.ToList();
            for (var i = 0; i < roads.Count; i++)
            {
                if (roads[i].Wrecked) continue;
                var (rx, rz) = PolisTerrain.RoadTileCenter(roads[i].GX, roads[i].GZ);
                if (Math.Sqrt((rx - siege.EntryX) * (rx - siege.EntryX) + (rz - siege.EntryZ) * (rz - siege.EntryZ)) <= 24.0)
                {
                    roads[i] = roads[i] with { Wrecked = true };
                    nextDoc = nextDoc with { Map = nextDoc.Map with { Roads = roads } };
                    break;
                }
            }

            var clashKills = Math.Max(1, (int)Math.Floor((meleeDps + rangedDps * 0.5) * deltaHours * 0.95));
            ApplyEnemyCasualties(ref raiders, ref archers, ref arsonists, ref rams, clashKills);
            morale -= clashKills * 8 + (int)Math.Ceiling(6 * deltaHours);
        }

        // 2) 自动胜负结算（防死锁：最长 6 游戏小时内必分胜负！）
        var remainingEnemies = raiders + archers + arsonists;
        var resolved = false;
        if (remainingEnemies <= 0 || morale <= 18)
        {
            phase = "victory";
            resolved = true;
            notices.Add($"城防大捷！守军与箭塔自主击溃「{siege.Title}」，残敌丢盔弃甲败退，城邦声望大振！");
            nextDoc = nextDoc with
            {
                Resources = (nextDoc.Resources with { Morale = nextDoc.Resources.Morale + 6, Renown = nextDoc.Resources.Renown + 8 }).Clamp()
            };
        }
        else if (elapsed >= 6.0)
        {
            // 攻城持续过久敌军劫掠少量实体银粮后撤离（物理扣仓库，守恒）
            phase = "defeat";
            resolved = true;
            var blds = nextDoc.Map.Buildings.ToList();
            var loot = new Dictionary<PolisResourceType, int> { [PolisResourceType.Silver] = Math.Min(25, nextDoc.Map.TotalAvailableInWarehouses(PolisResourceType.Silver)) };
            PolisMapMutations.TryTakeFromWarehouses(blds, loot, out _);
            var nextMap = nextDoc.Map with { Buildings = blds };
            nextDoc = nextDoc with
            {
                Map = nextMap,
                Resources = PolisMapMutations.ComputeResourcesFromMap(nextMap, Math.Max(10, nextDoc.Resources.Morale - 8), nextDoc.Resources.Renown, nextDoc.Resources.Defense)
            };
            notices.Add($"敌军在「{siege.Title}」中劫走部分银币后扬长而去，请尽快加固城墙缺口并扩编卫戍兵营！");
        }

        var nextSiege = siege with
        {
            Phase = phase,
            EnemyRaiders = raiders,
            EnemyArchers = archers,
            EnemyArsonists = arsonists,
            EnemyRams = rams,
            EnemyMorale = Math.Clamp(morale, 0, 100),
            ElapsedHours = elapsed,
            Resolved = resolved
        };
        return nextDoc with { ActiveSiege = nextSiege };
    }

    private static void ApplyEnemyCasualties(ref int raiders, ref int archers, ref int arsonists, ref int rams, int kills)
    {
        var left = kills;
        var k1 = Math.Min(raiders, left); raiders -= k1; left -= k1;
        var k2 = Math.Min(arsonists, left); arsonists -= k2; left -= k2;
        var k3 = Math.Min(archers, left); archers -= k3; left -= k3;
        if (left > 0 && rams > 0 && raiders == 0) rams = Math.Max(0, rams - 1);
    }
}
