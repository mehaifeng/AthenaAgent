using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 城墙、城门、箭塔与登城马道拓扑管理（纯函数）：
/// 统一 4.0m 墙厚 / 2.8m 双人并排栈道 / 4.2m 标高；支持清藤修缮、堵复洪水豁口、升级城防（Lv.1→3）、城门开关与战损轰塌。
/// </summary>
public static class PolisWallTopology
{
    public const int MaxWallLevel = 3;

    public static int MaxHealthFor(PolisBuildingType type, int level)
    {
        var lv = Math.Clamp(level, 1, MaxWallLevel);
        var baseHp = type switch
        {
            PolisBuildingType.WatchTower => 180,
            PolisBuildingType.WallGate => 160,
            PolisBuildingType.WallStair => 120,
            _ => 150
        };
        return (int)Math.Round(baseHp * (1.0 + (lv - 1) * 0.55));
    }

    public static IReadOnlyDictionary<PolisResourceType, int> RepairCostFor(PolisWallPiece w)
    {
        var isBreach = w.Condition == PolisWallCondition.Breached;
        var isOvergrown = w.Condition == PolisWallCondition.Overgrown;
        var lengthFactor = Math.Max(1.0, w.LengthM / 12.0);
        if (isBreach)
        {
            return new Dictionary<PolisResourceType, int>
            {
                [PolisResourceType.Stone] = Math.Max(12, (int)Math.Round(10 * lengthFactor)),
                [PolisResourceType.Timber] = Math.Max(6, (int)Math.Round(5 * lengthFactor)),
            };
        }
        if (isOvergrown)
        {
            return new Dictionary<PolisResourceType, int>
            {
                [PolisResourceType.Stone] = Math.Max(4, (int)Math.Round(4 * lengthFactor)),
                [PolisResourceType.Timber] = Math.Max(2, (int)Math.Round(2 * lengthFactor)),
            };
        }
        return new Dictionary<PolisResourceType, int>
        {
            [PolisResourceType.Stone] = Math.Max(6, (int)Math.Round(6 * lengthFactor)),
            [PolisResourceType.Timber] = Math.Max(3, (int)Math.Round(3 * lengthFactor)),
        };
    }

    public static IReadOnlyDictionary<PolisResourceType, int> UpgradeCostFor(PolisWallPiece w)
    {
        var nextLv = Math.Clamp(w.Level + 1, 2, MaxWallLevel);
        var lengthFactor = Math.Max(1.0, w.LengthM / 12.0);
        var mult = nextLv == 2 ? 1.0 : 1.75;
        var cost = new Dictionary<PolisResourceType, int>
        {
            [PolisResourceType.Stone] = Math.Max(10, (int)Math.Round(12 * lengthFactor * mult)),
            [PolisResourceType.Timber] = Math.Max(6, (int)Math.Round(6 * lengthFactor * mult)),
        };
        if (w.Type is PolisBuildingType.WatchTower or PolisBuildingType.WallGate || nextLv >= 3)
            cost[PolisResourceType.Metal] = nextLv >= 3 ? 6 : 3;
        return cost;
    }

    /// <summary>修缮城墙构件：清除藤蔓、修复战损或重新封堵洪水/攻城豁口，恢复 4.2m 城头贯通栈道。</summary>
    public static PolisActionResult RepairWallPiece(PolisSaveDocument doc, string wallId)
    {
        var idx = FindIndex(doc.Map.Walls, wallId);
        if (idx < 0) return new PolisActionResult(false, doc, "未找到目标城防构件。");

        var w = doc.Map.Walls[idx];
        var maxHp = MaxHealthFor(w.Type, w.Level);
        if (w.Condition == PolisWallCondition.Intact && w.Health >= maxHp)
            return new PolisActionResult(false, doc, $"{WallLabel(w.Type)}已完好坚固，无需修缮。");

        var cost = RepairCostFor(w);
        var buildings = doc.Map.Buildings.ToList();
        if (!PolisMapMutations.TryTakeFromWarehouses(buildings, cost, out _))
            return new PolisActionResult(false, doc, $"修缮{WallLabel(w.Type)}所需木石不足。");

        var walls = doc.Map.Walls.ToList();
        var wasBreach = w.Condition == PolisWallCondition.Breached;
        walls[idx] = w with
        {
            Condition = PolisWallCondition.Intact,
            Health = maxHp
        };

        var nextMap = doc.Map with { Buildings = buildings, Walls = walls };
        var defGain = wasBreach ? 8 : 3;
        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = PolisMapMutations.ComputeResourcesFromMap(
                nextMap,
                Math.Min(100, doc.Resources.Morale + (wasBreach ? 3 : 1)),
                doc.Resources.Renown + (wasBreach ? 2 : 0),
                Math.Min(200, doc.Resources.Defense + defGain))
        };
        var msg = wasBreach
            ? $"{WallLabel(w.Type)}缺口已用巨石重新筑牢，城头 4.2m 巡防栈道恢复贯通！"
            : $"{WallLabel(w.Type)}已清理藤蔓并加固翻新。";
        return new PolisActionResult(true, nextDoc, msg, wasBreach ? "城墙缺口重新堵上了" : null);
    }

    /// <summary>升级城墙/箭塔/城门至 Lv.2 / Lv.3（强化城垛、铁皮包门与箭塔弩炮位）。</summary>
    public static PolisActionResult UpgradeWallPiece(PolisSaveDocument doc, string wallId)
    {
        var idx = FindIndex(doc.Map.Walls, wallId);
        if (idx < 0) return new PolisActionResult(false, doc, "未找到目标城防构件。");

        var w = doc.Map.Walls[idx];
        if (w.Condition != PolisWallCondition.Intact)
            return new PolisActionResult(false, doc, $"请先修缮{WallLabel(w.Type)}后再升级加固。");
        if (w.Level >= MaxWallLevel)
            return new PolisActionResult(false, doc, $"{WallLabel(w.Type)}已升至最高防御等级（Lv.{MaxWallLevel}）。");

        var cost = UpgradeCostFor(w);
        var buildings = doc.Map.Buildings.ToList();
        if (!PolisMapMutations.TryTakeFromWarehouses(buildings, cost, out _))
            return new PolisActionResult(false, doc, $"升级{WallLabel(w.Type)}至 Lv.{w.Level + 1} 所需建材不足。");

        var nextLv = w.Level + 1;
        var walls = doc.Map.Walls.ToList();
        walls[idx] = w with
        {
            Level = nextLv,
            Health = MaxHealthFor(w.Type, nextLv)
        };

        var nextMap = doc.Map with { Buildings = buildings, Walls = walls };
        var nextDoc = doc with
        {
            Map = nextMap,
            Resources = PolisMapMutations.ComputeResourcesFromMap(
                nextMap,
                doc.Resources.Morale,
                doc.Resources.Renown + 2,
                Math.Min(250, doc.Resources.Defense + 6 * nextLv))
        };
        var extra = w.Type == PolisBuildingType.WatchTower && nextLv >= 2 ? "（已架设城头扭力弩炮台）" : "";
        return new PolisActionResult(true, nextDoc, $"{WallLabel(w.Type)}已加固升级至 Lv.{nextLv}{extra}！");
    }

    /// <summary>手动开启或关闭城门（仅影响底层地面门洞通行，4.2m 城头栈道始终贯通）。</summary>
    public static PolisActionResult ToggleWallGate(PolisSaveDocument doc, string wallId)
    {
        var idx = FindIndex(doc.Map.Walls, wallId);
        if (idx < 0) return new PolisActionResult(false, doc, "未找到该城门。");

        var w = doc.Map.Walls[idx];
        if (w.Type != PolisBuildingType.WallGate)
            return new PolisActionResult(false, doc, "只有城门支持开关门操作。");
        if (w.Condition == PolisWallCondition.Breached)
            return new PolisActionResult(false, doc, "该城门已被轰塌，请先修缮后再关闭。");

        var nextClosed = !w.GateClosed;
        var walls = doc.Map.Walls.ToList();
        walls[idx] = w with { GateClosed = nextClosed };
        var nextMap = doc.Map with { Walls = walls };
        return new PolisActionResult(true, doc with { Map = nextMap }, nextClosed ? "城门已落闸封锁，外敌无法从门洞闯入。" : "城门已重新敞开，恢复城内外商旅通行。");
    }

    /// <summary>攻城或灾变对城墙造成真实耐久伤害：半血以下变为受损，归零坍塌为 Breached（打通地面豁口并截断城头栈道）。</summary>
    public static PolisSaveDocument ApplyWallDamage(PolisSaveDocument doc, string wallId, int damage, out bool newlyBreached)
    {
        newlyBreached = false;
        if (damage <= 0) return doc;
        var idx = FindIndex(doc.Map.Walls, wallId);
        if (idx < 0) return doc;

        var w = doc.Map.Walls[idx];
        if (w.Condition == PolisWallCondition.Breached) return doc;

        var maxHp = MaxHealthFor(w.Type, w.Level);
        var nextHp = Math.Max(0, w.Health - damage);
        var nextCond = nextHp <= 0
            ? PolisWallCondition.Breached
            : nextHp <= maxHp / 2
                ? PolisWallCondition.Damaged
                : w.Condition;
        newlyBreached = nextCond == PolisWallCondition.Breached;

        var walls = doc.Map.Walls.ToList();
        walls[idx] = w with { Health = nextHp, Condition = nextCond, GateClosed = newlyBreached ? false : w.GateClosed };
        return doc with { Map = doc.Map with { Walls = walls } };
    }

    public static int ComputeWallDefenseScore(IReadOnlyList<PolisWallPiece> walls)
    {
        var score = 0;
        foreach (var w in walls)
        {
            if (w.Condition == PolisWallCondition.Breached) continue;
            var mult = w.Condition == PolisWallCondition.Intact ? 1.0 : 0.65;
            var basePts = w.Type switch
            {
                PolisBuildingType.WatchTower => 8 * w.Level,
                PolisBuildingType.WallGate => 6 * w.Level,
                PolisBuildingType.WallSegment => 3 * w.Level,
                _ => 1
            };
            score += (int)Math.Round(basePts * mult);
        }
        return score;
    }

    private static int FindIndex(IReadOnlyList<PolisWallPiece> walls, string id)
    {
        for (var i = 0; i < walls.Count; i++)
            if (walls[i].Id == id) return i;
        return -1;
    }

    public static string WallLabel(PolisBuildingType type) => type switch
    {
        PolisBuildingType.WatchTower => "城墙箭塔",
        PolisBuildingType.WallGate => "古城门楼",
        PolisBuildingType.WallStair => "登城石马道",
        _ => "城墙段"
    };
}
