using System;
using System.Collections.Generic;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 洪灾废墟开局世界生成器：
/// - 零初始铺装道路；
/// - 破败积水的中央市政广场（无辩论台与讲台）；
/// - 长满藤蔓且带 3 处洪水缺口的旧城墙、3 座旧城门、6 座箭塔、2 座登城马道；
/// - 7 处散落的灾后可拆除废弃残屋 + 1 处存放救命物资的临时救灾仓棚；
/// - 仅存 2 间完好有人的初始民宅，居住着 6 位活体幸存居民（全部姓名 ≤ 4 字），未来整座城邦的一切劳动力与兵源都依赖他们起步。
/// </summary>
public static class PolisStarterWorld
{
    public const double StarterTerritoryRadiusM = 74.0;
    public const int StarterSurvivorCount = 6;

    public static PolisWorldMapV2 CreateFloodedStarter(string slotId, int seed)
    {
        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        // 1. 开局 6 处洪灾积水洼地（分布于破败广场周边与南低地）
        var puddles = new List<PolisFloodPuddle>
        {
            new("flood_agora_sw", -8.0, 7.0, 7.5, 5.5, 1.0),
            new("flood_agora_se", 9.0, 5.0, 6.5, 5.0, 0.95),
            new("flood_south_west", -24.0, 22.0, 9.0, 6.5, 1.0),
            new("flood_south_east", 22.0, 20.0, 8.5, 6.0, 1.0),
            new("flood_north_dip", 6.0, -24.0, 7.0, 5.0, 0.85),
            new("flood_harbor_mud", -3.0, 31.0, 8.0, 5.0, 0.90),
        };

        // 2. 开局实体建筑：破败广场 + 1 临时救灾仓棚（真实物理物资起点） + 2 间完好民宅 + 7 处可拆除废墟
        var starterSupplies = new Dictionary<PolisResourceType, int>
        {
            [PolisResourceType.Food] = 95,
            [PolisResourceType.Timber] = 65,
            [PolisResourceType.Stone] = 45,
            [PolisResourceType.Metal] = 14,
            [PolisResourceType.Crafts] = 10,
            [PolisResourceType.Silver] = 160
        };

        var buildings = new List<PolisBuildingEntity>
        {
            // 破败的中央市政广场（无辩论台、无讲台）
            new("bld_agora", PolisBuildingType.Agora, "破败的市政广场", 0, 0, 0,
                PolisBuildingCondition.Ruin, Level: 1, TargetLevel: 1, BuildProgress: 0, Health: 28),

            // 临时救灾仓棚（受损综合仓库，存放全城开局全部实体救命物资）
            new("bld_depot", PolisBuildingType.Warehouse, "临时救灾仓棚", 12, 14, 0,
                PolisBuildingCondition.Damaged, Level: 1, TargetLevel: 1, BuildProgress: 1.0, Health: 58,
                Storage: starterSupplies),

            // 仅存的 2 间完好有人住宅（位于地势稍高、躲过洪峰的西北干地）
            new("bld_cot_1", PolisBuildingType.Cottage, "高坡老宅", -16, -12, 0,
                PolisBuildingCondition.Standing, Level: 1, TargetLevel: 1, BuildProgress: 1.0, Health: 92,
                Storage: new Dictionary<PolisResourceType, int> { [PolisResourceType.Food] = 6 }),
            new("bld_cot_2", PolisBuildingType.Cottage, "石砌幸存民居", -26, -15, 90,
                PolisBuildingCondition.Standing, Level: 1, TargetLevel: 1, BuildProgress: 1.0, Health: 88,
                Storage: new Dictionary<PolisResourceType, int> { [PolisResourceType.Food] = 6 }),

            // 7 处废弃可拆除的灾后残屋（清理可回收真实木石存入仓库，腾出自由建造空地）
            new("bld_ruin_1", PolisBuildingType.Cottage, "淹毁旧民居", -22, 8, 0,
                PolisBuildingCondition.Ruin, Level: 0, TargetLevel: 1, BuildProgress: 0, Health: 15),
            new("bld_ruin_2", PolisBuildingType.Granary, "塌顶旧粮棚", 20, -10, 0,
                PolisBuildingCondition.Ruin, Level: 0, TargetLevel: 1, BuildProgress: 0, Health: 18),
            new("bld_ruin_3", PolisBuildingType.Workshop, "泡水旧作坊", 24, 8, 270,
                PolisBuildingCondition.Ruin, Level: 0, TargetLevel: 1, BuildProgress: 0, Health: 16),
            new("bld_ruin_4", PolisBuildingType.Tavern, "荒废老酒馆", -32, 6, 90,
                PolisBuildingCondition.Ruin, Level: 0, TargetLevel: 1, BuildProgress: 0, Health: 14),
            new("bld_ruin_5", PolisBuildingType.Cottage, "倾颓石屋", 15, -24, 180,
                PolisBuildingCondition.Ruin, Level: 0, TargetLevel: 1, BuildProgress: 0, Health: 12),
            new("bld_ruin_6", PolisBuildingType.Bakery, "坍塌旧烘坊", -12, 24, 0,
                PolisBuildingCondition.Ruin, Level: 0, TargetLevel: 1, BuildProgress: 0, Health: 15),
            new("bld_ruin_7", PolisBuildingType.Warehouse, "破败码头货栈", 28, 28, 0,
                PolisBuildingCondition.Ruin, Level: 0, TargetLevel: 1, BuildProgress: 0, Health: 18),
        };

        // 3. 零初始道路（完全交由玩家自由铺设土路/石板路）
        var roads = Array.Empty<PolisRoadTile>();

        // 4. 长满藤蔓且带 3 处洪水缺口的古城墙环（X∈[-56, +56], Z∈[-52, +36]，全部统一 4.0m 墙厚 / 4.2m 标高）
        var walls = BuildStarterOvergrownWalls();

        // 5. 21 处真实自然资源节点（森林木材、山麓石矿、铜铁矿脉、南部浅滩渔场）
        var nodes = BuildStarterResourceNodes(seed);

        // 6. 仅存 2 间完好住宅里的 6 名活体幸存居民（每人姓名严格 ≤ 4 字）
        var citizens = new List<PolisLivingCitizen>(StarterSurvivorCount);
        var starterHomes = new[] { "bld_cot_1", "bld_cot_1", "bld_cot_1", "bld_cot_2", "bld_cot_2", "bld_cot_2" };
        var starterRoles = new[] { "laborer", "laborer", "hauler", "laborer", "farmer", "guard" };
        var starterFactions = new[] { PolisFaction.Farmers, PolisFaction.Artisans, PolisFaction.Merchants, PolisFaction.Farmers, PolisFaction.Farmers, PolisFaction.Elders };

        for (var i = 0; i < StarterSurvivorCount; i++)
        {
            var female = i % 2 == 1;
            var rawSeed = PolisCitizens.SeedOf($"polis-v2-survivor\n{slotId}:{seed}\n{i}");
            var cSeed = (rawSeed & ~1u) | (female ? 1u : 0u);
            var name = PolisNameCatalog.PickName(cSeed, female, usedNames);
            var age = i switch { 0 or 5 => PolisCitizenAge.Adult, 1 or 3 => PolisCitizenAge.Young, _ => PolisCitizenAge.Old };
            citizens.Add(new PolisLivingCitizen(
                Id: $"cit_{i + 1:000}",
                Seed: cSeed,
                Name: name,
                Female: female,
                Age: age,
                HomeBuildingId: starterHomes[i],
                WorkplaceBuildingId: starterRoles[i] == "hauler" ? "bld_depot" : null,
                Role: starterRoles[i],
                Faction: starterFactions[i],
                Health: 95.0,
                Hunger: 12.0,
                Morale: 56.0,
                Mood: "worried",
                CurrentGoal: "work",
                Memories: new[] { "洪水冲垮了半座城，幸好我们活了下来。" }));
        }

        return new PolisWorldMapV2(
            TerritoryRadiusM: StarterTerritoryRadiusM,
            FloodLevel: 1.0,
            Buildings: buildings,
            Roads: roads,
            Walls: walls,
            FloodPuddles: puddles,
            ResourceNodes: nodes,
            LivingCitizens: citizens);
    }

    /// <summary>生成环绕中城的藤蔓残墙：北墙 Z=-52、西墙 X=-56、东墙 X=+56，南端收束于 Z=+36 海岸护堤；含 3 处洪水冲垮缺口。</summary>
    public static IReadOnlyList<PolisWallPiece> BuildStarterOvergrownWalls()
    {
        var list = new List<PolisWallPiece>
        {
            // 四角与北面主箭塔（统一 6×6m, 4.2m 标高贯通台）
            new("wall_tower_nw", PolisBuildingType.WatchTower, -56, -52, 0, 6, 1, PolisWallCondition.Overgrown, 70),
            new("wall_tower_n1", PolisBuildingType.WatchTower, -20, -52, 0, 6, 1, PolisWallCondition.Overgrown, 72),
            new("wall_tower_n2", PolisBuildingType.WatchTower, 20, -52, 0, 6, 1, PolisWallCondition.Overgrown, 68),
            new("wall_tower_ne", PolisBuildingType.WatchTower, 56, -52, 0, 6, 1, PolisWallCondition.Overgrown, 65),
            new("wall_tower_sw", PolisBuildingType.WatchTower, -56, 36, 90, 6, 1, PolisWallCondition.Overgrown, 64),
            new("wall_tower_se", PolisBuildingType.WatchTower, 56, 36, 270, 6, 1, PolisWallCondition.Overgrown, 64),

            // 三座城门楼（北门 0,-52；西门 -56,-8；东门 +56,-8）
            new("wall_gate_n", PolisBuildingType.WallGate, 0, -52, 0, 10, 1, PolisWallCondition.Overgrown, 75),
            new("wall_gate_w", PolisBuildingType.WallGate, -56, -8, 90, 10, 1, PolisWallCondition.Overgrown, 70),
            new("wall_gate_e", PolisBuildingType.WallGate, 56, -8, 270, 10, 1, PolisWallCondition.Overgrown, 70),

            // 三座贴墙实体登城马道（北墙、西墙、东墙内侧，真实衔接地面 0m → 4.2m 城头栈道）
            new("wall_stair_n", PolisBuildingType.WallStair, -12, -48, 0, 8, 1, PolisWallCondition.Intact, 85),
            new("wall_stair_w", PolisBuildingType.WallStair, -52, -28, 90, 8, 1, PolisWallCondition.Intact, 85),
            new("wall_stair_e", PolisBuildingType.WallStair, 52, 6, 270, 8, 1, PolisWallCondition.Intact, 85),

            // 北墙段（含 1 处西北洪水缺口 wall_seg_n1）
            new("wall_seg_n1", PolisBuildingType.WallSegment, -38, -52, 0, 30, 1, PolisWallCondition.Breached, 0),
            new("wall_seg_n2", PolisBuildingType.WallSegment, -11, -52, 0, 12, 1, PolisWallCondition.Overgrown, 65),
            new("wall_seg_n3", PolisBuildingType.WallSegment, 11, -52, 0, 12, 1, PolisWallCondition.Overgrown, 65),
            new("wall_seg_n4", PolisBuildingType.WallSegment, 38, -52, 0, 30, 1, PolisWallCondition.Overgrown, 62),

            // 西墙段（含 1 处西南洪水缺口 wall_seg_w2）
            new("wall_seg_w1", PolisBuildingType.WallSegment, -56, -31, 90, 36, 1, PolisWallCondition.Overgrown, 66),
            new("wall_seg_w2", PolisBuildingType.WallSegment, -56, 15, 90, 36, 1, PolisWallCondition.Breached, 0),

            // 东墙段（含 1 处东北洪水缺口 wall_seg_e1）
            new("wall_seg_e1", PolisBuildingType.WallSegment, 56, -31, 270, 36, 1, PolisWallCondition.Breached, 0),
            new("wall_seg_e2", PolisBuildingType.WallSegment, 56, 15, 270, 36, 1, PolisWallCondition.Overgrown, 64),
        };
        return list;
    }

    public static IReadOnlyList<PolisResourceNode> BuildStarterResourceNodes(int seed)
    {
        int Jitter(string key, int baseVal, int span)
            => baseVal + (int)(PolisCitizens.SeedOf($"{seed}:{key}") % (uint)(span * 2 + 1)) - span;

        return new List<PolisResourceNode>
        {
            // 森林木材带（东西北郊 10 处林地，真实可消耗）
            new("node_forest_1", PolisResourceNodeKind.Forest, -78, -20, 14, Jitter("f1", 520, 80), 600),
            new("node_forest_2", PolisResourceNodeKind.Forest, -86, 12, 14, Jitter("f2", 480, 80), 600),
            new("node_forest_3", PolisResourceNodeKind.Forest, -66, -42, 12, Jitter("f3", 420, 60), 550),
            new("node_forest_4", PolisResourceNodeKind.Forest, -42, -74, 13, Jitter("f4", 460, 60), 550),
            new("node_forest_5", PolisResourceNodeKind.Forest, 44, -74, 13, Jitter("f5", 460, 60), 550),
            new("node_forest_6", PolisResourceNodeKind.Forest, 74, -24, 14, Jitter("f6", 540, 80), 600),
            new("node_forest_7", PolisResourceNodeKind.Forest, 86, 10, 14, Jitter("f7", 500, 80), 600),
            new("node_forest_8", PolisResourceNodeKind.Forest, 68, 30, 12, Jitter("f8", 410, 50), 500),
            new("node_forest_9", PolisResourceNodeKind.Forest, -72, 32, 12, Jitter("f9", 390, 50), 500),
            new("node_forest_10", PolisResourceNodeKind.Forest, -44, -28, 10, Jitter("f10", 300, 40), 380),

            // 山麓石矿脉（4 处）
            new("node_stone_1", PolisResourceNodeKind.StoneDeposit, -76, -68, 13, Jitter("s1", 720, 100), 900),
            new("node_stone_2", PolisResourceNodeKind.StoneDeposit, -96, -54, 13, Jitter("s2", 680, 100), 900),
            new("node_stone_3", PolisResourceNodeKind.StoneDeposit, 78, -68, 13, Jitter("s3", 740, 100), 900),
            new("node_stone_4", PolisResourceNodeKind.StoneDeposit, 96, -50, 13, Jitter("s4", 660, 100), 900),

            // 铜铁矿脉（3 处）
            new("node_metal_1", PolisResourceNodeKind.MetalVein, -88, -82, 12, Jitter("m1", 440, 70), 550),
            new("node_metal_2", PolisResourceNodeKind.MetalVein, 88, -80, 12, Jitter("m2", 460, 70), 550),
            new("node_metal_3", PolisResourceNodeKind.MetalVein, 34, -92, 11, Jitter("m3", 380, 50), 480),

            // 南部近海渔场（4 处，可再生）
            new("node_fish_1", PolisResourceNodeKind.FisheryShoal, -54, 62, 14, 900, 1000),
            new("node_fish_2", PolisResourceNodeKind.FisheryShoal, -18, 60, 14, 900, 1000),
            new("node_fish_3", PolisResourceNodeKind.FisheryShoal, 24, 58, 14, 900, 1000),
            new("node_fish_4", PolisResourceNodeKind.FisheryShoal, 62, 56, 14, 900, 1000),
        };
    }
}
