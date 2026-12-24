using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>城邦建筑种类（纯游戏世界建造体系，彻底脱离工作区文件夹）。</summary>
public enum PolisBuildingKind
{
    House,
    Tavern,
    Odeon,
    Clinic,
    Workshop,
    Bakery,
    Pottery,
    Weaver,
    Granary,
    Barracks,
    Shrine,
    SculptureGarden,
    Warehouse,
    Stoa
}

/// <summary>地块当前状态。</summary>
public enum PolisPlotCondition
{
    Empty,
    Ruin,
    UnderConstruction,
    Healthy,
    Damaged
}

/// <summary>城邦四大利益派系。</summary>
public enum PolisFaction
{
    Farmers,
    Artisans,
    Merchants,
    Elders
}

/// <summary>一类可建造建筑的规格、造价、产出与城邦功能。</summary>
public sealed record PolisBuildingSpec(
    PolisBuildingKind Kind,
    string Slug,
    string ZhName,
    string EnName,
    string ZhDesc,
    string EnDesc,
    int SilverCost,
    int TimberCost,
    int StoneCost,
    double BuildHours,
    int HousingCapacity,
    int DailySilver,
    int DailyFood,
    int DailyTimber,
    int DailyStone,
    int DailyCrafts,
    int MoraleBonus,
    int RenownBonus,
    int DefenseBonus,
    int PatrolGuardsGranted,
    int WallArchersGranted,
    PolisFaction AffinityFaction);

/// <summary>棋盘地块上的一处真实建筑/废墟/空地状态（持久化于游戏存档）。</summary>
public sealed record PolisPlotState
{
    public required string PlotId { get; init; }
    public int X { get; init; }
    public int Z { get; init; }
    public int Order { get; init; }
    public PolisPlotCondition Condition { get; init; } = PolisPlotCondition.Empty;
    public PolisBuildingKind? Kind { get; init; }
    public PolisBuildingKind? TargetKind { get; init; }
    public int Level { get; init; } = 1;
    public double ConstructionProgress { get; init; }
    public int Health { get; init; } = 100;
    public string? CustomName { get; init; }

    public bool IsStanding => Condition is PolisPlotCondition.Healthy or PolisPlotCondition.Damaged && Kind.HasValue;
}

/// <summary>公共保留地标类型。</summary>
public enum PolisPublicSite
{
    Agora,
    Temple,
    Library,
    Forge,
    Harbor,
    Market,
    WallWest,
    WallEast
}

public sealed record PolisPlotCoord(int X, int Z);

/// <summary>14 类城邦建筑目录与初始城邦布局生成器（纯函数）。</summary>
public static class PolisBuildings
{
    public const int MaxLevel = 3;

    public static IReadOnlyDictionary<PolisPublicSite, PolisPlotCoord> PublicSites { get; } = new Dictionary<PolisPublicSite, PolisPlotCoord>
    {
        [PolisPublicSite.Agora] = new(0, 0),
        [PolisPublicSite.Temple] = new(0, -2),
        [PolisPublicSite.Library] = new(-1, 0),
        [PolisPublicSite.Forge] = new(1, 0),
        [PolisPublicSite.Harbor] = new(0, 1),
        [PolisPublicSite.Market] = new(-1, 1),
        [PolisPublicSite.WallWest] = new(-2, -2),
        [PolisPublicSite.WallEast] = new(2, -2),
    };

    public static IReadOnlyList<PolisBuildingSpec> Catalog { get; } = new[]
    {
        new PolisBuildingSpec(PolisBuildingKind.House, "house", "民居", "Dwelling House",
            "安置 2–4 位市民并贡献日常银币税赋。", "Houses 2-4 citizens and contributes modest silver taxes.",
            SilverCost: 40, TimberCost: 12, StoneCost: 8, BuildHours: 4,
            HousingCapacity: 3, DailySilver: 14, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 2, RenownBonus: 1, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Farmers),

        new PolisBuildingSpec(PolisBuildingKind.Bakery, "bakery", "面包房", "Bakery",
            "烘烤麦饼供应市集，稳定城邦口粮并小幅提升民心。", "Bakes bread for the market, steadily raising food and morale.",
            SilverCost: 55, TimberCost: 14, StoneCost: 10, BuildHours: 5,
            HousingCapacity: 2, DailySilver: 8, DailyFood: 26, DailyTimber: 0, DailyStone: 0, DailyCrafts: 2,
            MoraleBonus: 4, RenownBonus: 1, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Farmers),

        new PolisBuildingSpec(PolisBuildingKind.Granary, "granary", "粮仓", "Granary",
            "储备麦谷与橄榄油，大幅提升粮食产出与抗灾能力。", "Stores grain and oil, boosting food security against lean seasons.",
            SilverCost: 70, TimberCost: 18, StoneCost: 18, BuildHours: 6,
            HousingCapacity: 2, DailySilver: 4, DailyFood: 34, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 3, RenownBonus: 2, DefenseBonus: 2, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Farmers),

        new PolisBuildingSpec(PolisBuildingKind.Pottery, "pottery", "陶坊", "Pottery Kiln",
            "烧制黑绘/红绘双耳瓶，产出高价值工艺品供海贸出售。", "Fires painted amphorae and fine crafts for harbor trade.",
            SilverCost: 65, TimberCost: 16, StoneCost: 12, BuildHours: 5,
            HousingCapacity: 2, DailySilver: 12, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 14,
            MoraleBonus: 1, RenownBonus: 3, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Artisans),

        new PolisBuildingSpec(PolisBuildingKind.Weaver, "weaver", "织坊", "Weaving House",
            "织造精纺麻布与染布，为市集与商船提供稳定工艺品。", "Weaves dyed linen and fine cloth for market and sea trade.",
            SilverCost: 60, TimberCost: 14, StoneCost: 8, BuildHours: 5,
            HousingCapacity: 2, DailySilver: 15, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 12,
            MoraleBonus: 2, RenownBonus: 2, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Artisans),

        new PolisBuildingSpec(PolisBuildingKind.Workshop, "workshop", "工匠作坊", "Artisan Workshop",
            "木石精工与建材生产，每日稳定产出木材、石材与器物。", "Produces timber, dressed stone, and sturdy craft goods daily.",
            SilverCost: 75, TimberCost: 14, StoneCost: 14, BuildHours: 6,
            HousingCapacity: 3, DailySilver: 10, DailyFood: 0, DailyTimber: 14, DailyStone: 12, DailyCrafts: 8,
            MoraleBonus: 1, RenownBonus: 2, DefenseBonus: 2, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Artisans),

        new PolisBuildingSpec(PolisBuildingKind.Tavern, "tavern", "酒馆", "Symposium Tavern",
            "傍晚市民聚饮闲聊之所，显著恢复民心并加速流言交际（偶发醉酒斗殴）。", "Lively evening gathering spot boosting morale and rumors (occasional brawls).",
            SilverCost: 80, TimberCost: 20, StoneCost: 12, BuildHours: 6,
            HousingCapacity: 2, DailySilver: 26, DailyFood: -4, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 9, RenownBonus: 3, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Merchants),

        new PolisBuildingSpec(PolisBuildingKind.Warehouse, "warehouse", "海贸货栈", "Harbor Warehouse",
            "囤积商货、提升外邦商船交易收益并带来可观关税。", "Stores sea cargo, raising merchant ship yields and silver tariffs.",
            SilverCost: 90, TimberCost: 22, StoneCost: 18, BuildHours: 6,
            HousingCapacity: 2, DailySilver: 30, DailyFood: 0, DailyTimber: 6, DailyStone: 4, DailyCrafts: 6,
            MoraleBonus: 1, RenownBonus: 4, DefenseBonus: 1, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Merchants),

        new PolisBuildingSpec(PolisBuildingKind.Clinic, "clinic", "医馆", "Asclepieion Clinic",
            "照料伤病市民、降低瘟疫与斗殴伤亡损失，稳固民心。", "Treats sick and wounded citizens, guarding morale during crises.",
            SilverCost: 95, TimberCost: 16, StoneCost: 22, BuildHours: 7,
            HousingCapacity: 2, DailySilver: -6, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 10, RenownBonus: 6, DefenseBonus: 2, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Elders),

        new PolisBuildingSpec(PolisBuildingKind.Barracks, "barracks", "卫戍兵营", "Garrison Barracks",
            "训练街道巡逻卫兵与城墙弓箭手，震慑斗殴并抵御海盗劫掠。", "Trains street patrol guards and wall archers to keep order and repel raids.",
            SilverCost: 110, TimberCost: 20, StoneCost: 26, BuildHours: 7,
            HousingCapacity: 2, DailySilver: -10, DailyFood: -6, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 3, RenownBonus: 5, DefenseBonus: 18, PatrolGuardsGranted: 2, WallArchersGranted: 2, PolisFaction.Elders),

        new PolisBuildingSpec(PolisBuildingKind.Odeon, "odeon", "露天剧场", "Civic Odeon",
            "上演悲剧与竖琴吟唱，极大提振城邦声望与市民幸福感。", "Stages plays and lyre recitals, dramatically raising renown and morale.",
            SilverCost: 130, TimberCost: 18, StoneCost: 34, BuildHours: 8,
            HousingCapacity: 2, DailySilver: 14, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 12, RenownBonus: 14, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Elders),

        new PolisBuildingSpec(PolisBuildingKind.Shrine, "shrine", "雅典娜神龛", "Athena Shrine",
            "街角供奉雅典娜的小神龛，增进长老派系好感与神意共鸣。", "A marble wayside shrine honoring Athena and pleasing the elders.",
            SilverCost: 70, TimberCost: 8, StoneCost: 22, BuildHours: 5,
            HousingCapacity: 1, DailySilver: 0, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 6, RenownBonus: 8, DefenseBonus: 2, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Elders),

        new PolisBuildingSpec(PolisBuildingKind.SculptureGarden, "sculptureGarden", "雕塑园", "Sculpture Garden",
            "陈列大理石立像与月桂步道的雅致园林，广受游人与市民赞誉。", "Marble statues among laurels, elevating city prestige and joy.",
            SilverCost: 100, TimberCost: 10, StoneCost: 28, BuildHours: 6,
            HousingCapacity: 1, DailySilver: 6, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 4,
            MoraleBonus: 7, RenownBonus: 11, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Artisans),

        new PolisBuildingSpec(PolisBuildingKind.Stoa, "stoa", "市民柱廊", "Civic Stoa",
            "遮阳避雨的柱廊长廊，市民在此谈经论道、躲雨与交易。", "A shaded colonnade where townsfolk shelter from rain, talk, and trade.",
            SilverCost: 85, TimberCost: 14, StoneCost: 24, BuildHours: 6,
            HousingCapacity: 2, DailySilver: 12, DailyFood: 0, DailyTimber: 0, DailyStone: 0, DailyCrafts: 0,
            MoraleBonus: 6, RenownBonus: 7, DefenseBonus: 0, PatrolGuardsGranted: 0, WallArchersGranted: 0, PolisFaction.Merchants),
    };

    private static readonly Dictionary<PolisBuildingKind, PolisBuildingSpec> ByKindMap =
        Catalog.ToDictionary(s => s.Kind);

    private static readonly Dictionary<string, PolisBuildingSpec> BySlugMap =
        Catalog.ToDictionary(s => s.Slug, StringComparer.OrdinalIgnoreCase);

    public static PolisBuildingSpec SpecOf(PolisBuildingKind kind) => ByKindMap[kind];

    public static bool TryParseKind(string? slug, out PolisBuildingKind kind)
    {
        if (!string.IsNullOrWhiteSpace(slug) && BySlugMap.TryGetValue(slug.Trim(), out var spec))
        {
            kind = spec.Kind;
            return true;
        }
        kind = default;
        return false;
    }

    public static (int Silver, int Timber, int Stone) UpgradeCost(PolisBuildingKind kind, int currentLevel)
    {
        var spec = SpecOf(kind);
        var mult = Math.Clamp(currentLevel, 1, MaxLevel) * 0.85;
        return ((int)Math.Round(spec.SilverCost * mult),
            (int)Math.Round(spec.TimberCost * mult),
            (int)Math.Round(spec.StoneCost * mult));
    }

    public static (int Silver, int Timber, int Stone) RepairCost(PolisBuildingKind kind)
    {
        var spec = SpecOf(kind);
        return (Math.Max(15, spec.SilverCost / 3), Math.Max(4, spec.TimberCost / 3), Math.Max(4, spec.StoneCost / 3));
    }

    /// <summary>生成一座全新的灾后新生初始城邦地块清单（完全独立，不依赖任何文件系统）。</summary>
    public static IReadOnlyList<PolisPlotState> CreateStarterPlots()
    {
        // 16 块城邦可规划地块围绕中心广场 (0,0)、图书馆 (-1,0)、锻炉 (1,0)、港口 (0,1)、市集 (-1,1) 与北侧神庙 (0,-2) 分布
        var layout = new (int X, int Z, PolisPlotCondition Cond, PolisBuildingKind? Kind, string? Name)[]
        {
            // 内圈活跃街区（已有基础民生与一座卫戍哨所）
            ( 0, -1, PolisPlotCondition.Healthy, PolisBuildingKind.House, "神庙街民居"),
            (-1, -1, PolisPlotCondition.Healthy, PolisBuildingKind.Bakery, "麦香面包房"),
            ( 1, -1, PolisPlotCondition.Healthy, PolisBuildingKind.Pottery, "红绘陶坊"),
            ( 1,  1, PolisPlotCondition.Healthy, PolisBuildingKind.Barracks, "港口卫戍营"),
            (-2,  0, PolisPlotCondition.Healthy, PolisBuildingKind.House, "西巷民居"),
            ( 2,  0, PolisPlotCondition.Healthy, PolisBuildingKind.Workshop, "东城木石作坊"),
            // 3 处震后废墟（引导玩家清理获取建材并重建）
            ( 2,  1, PolisPlotCondition.Ruin, PolisBuildingKind.Warehouse, "倾颓的旧货栈"),
            (-2,  1, PolisPlotCondition.Ruin, PolisBuildingKind.Tavern, "坍塌的老酒馆"),
            (-2, -1, PolisPlotCondition.Ruin, PolisBuildingKind.House, "荒废的石宅"),
            // 7 块待开发的城邦空地（供自由规划酒馆/剧场/医馆/织坊/粮仓/雕塑园等）
            ( 2, -1, PolisPlotCondition.Empty, null, null),
            (-1, -2, PolisPlotCondition.Empty, null, null),
            ( 1, -2, PolisPlotCondition.Empty, null, null),
            (-3,  0, PolisPlotCondition.Empty, null, null),
            (-3,  1, PolisPlotCondition.Empty, null, null),
            ( 3,  0, PolisPlotCondition.Empty, null, null),
            ( 3,  1, PolisPlotCondition.Empty, null, null),
        };

        var result = new List<PolisPlotState>(layout.Length);
        for (var i = 0; i < layout.Length; i++)
        {
            var (x, z, cond, kind, name) = layout[i];
            result.Add(new PolisPlotState
            {
                PlotId = $"p_{x}_{z}",
                X = x,
                Z = z,
                Order = i,
                Condition = cond,
                Kind = kind,
                Level = 1,
                Health = cond == PolisPlotCondition.Ruin ? 20 : 100,
                CustomName = name
            });
        }
        return result;
    }
}
