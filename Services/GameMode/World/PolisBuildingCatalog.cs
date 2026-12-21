using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>V2 建筑五大核心分类（住宅、资源、军事、娱乐、地标）。</summary>
public enum PolisBuildingCategory
{
    Housing = 0,
    Resource = 1,
    Military = 2,
    Entertainment = 3,
    Landmark = 4
}

/// <summary>V2 六大物理守恒实体资源。</summary>
public enum PolisResourceType
{
    Food = 0,
    Timber = 1,
    Stone = 2,
    Metal = 3,
    Crafts = 4,
    Silver = 5
}

/// <summary>V2 建筑统一视觉与仿真状态（每类建筑均完整支持 6 态渲染）。</summary>
public enum PolisBuildingCondition
{
    Ruin = 0,
    Construction = 1,
    Standing = 2,
    Upgrading = 3,
    Damaged = 4,
    Burned = 5
}

/// <summary>V2 城墙构件 4 状态。</summary>
public enum PolisWallCondition
{
    Overgrown = 0,
    Intact = 1,
    Damaged = 2,
    Breached = 3
}

/// <summary>V2 道路类型。</summary>
public enum PolisRoadKind
{
    Dirt = 0,
    Stone = 1
}

/// <summary>V2 自然资源节点类型。</summary>
public enum PolisResourceNodeKind
{
    Forest = 0,
    StoneDeposit = 1,
    MetalVein = 2,
    FisheryShoal = 3
}

/// <summary>V2 完整建筑类型（5 大类 22 种主体建筑 + 4 种城防构件 = 26 种）。</summary>
public enum PolisBuildingType
{
    // 住宅 (2)
    Cottage = 0,
    Villa = 1,

    // 资源与仓储 (10)
    Farm = 10,
    Orchard = 11,
    Fishery = 12,
    LumberCamp = 13,
    Quarry = 14,
    IronMine = 15,
    Workshop = 16,
    Bakery = 17,
    Granary = 18,
    Warehouse = 19,

    // 军事与治安 (6 + 4 城防构件)
    Barracks = 20,
    ArcheryRange = 21,
    Armory = 22,
    Shipyard = 23,
    GuardPost = 24,
    Prison = 25,
    WallSegment = 26,
    WallGate = 27,
    WatchTower = 28,
    WallStair = 29,

    // 娱乐民生 (4)
    Tavern = 30,
    Theater = 31,
    Bathhouse = 32,
    Gymnasium = 33,

    // 地标政务 (6)
    Agora = 40,
    AcropolisTemple = 41,
    CouncilHall = 42,
    TradePort = 43,
    Lighthouse = 44,
    Library = 45
}

/// <summary>数据驱动的 V2 建筑规格定义（C# 单一真相，init 时自动同步至前端）。</summary>
public sealed record PolisBuildingSpecV2(
    PolisBuildingType Type,
    string Slug,
    PolisBuildingCategory Category,
    string ZhName,
    string EnName,
    string ZhDesc,
    string EnDesc,
    int WidthM,
    int DepthM,
    // 建造成本（实体资源）
    int SilverCost,
    int TimberCost,
    int StoneCost,
    int MetalCost,
    int PoliticalCost,
    double BuildWorkHours,
    // 住房、岗位、库容与覆盖半径（按 Lv.1 基准，升级按等级放大）
    int HousingLv1,
    int WorkerSlotsLv1,
    int StorageCapacityLv1,
    PolisResourceType? PrimaryOutput,
    int OutputPerWorkerPerDay,
    PolisResourceType? InputResource,
    int InputPerOutput,
    double ServiceRadiusM,
    int EntertainmentPower,
    int SecurityPower,
    int DefensePower,
    int PoliticalPowerPerDay,
    int GarrisonSlotsLv1,
    int ShipSlotsLv1,
    // 选址约束
    bool RequiresCoast = false,
    PolisResourceNodeKind? RequiresNearNode = null,
    bool FertileBonus = false,
    bool IsFortification = false,
    bool IsUnique = false,
    int AppealImpact = 0, // 正=提升周边住宅宜居度，负=喧闹/粉尘降低宜居度
    PolisFaction PrimaryFaction = PolisFaction.Farmers)
{
    public int HousingAtLevel(int level) => HousingLv1 <= 0 ? 0 : HousingLv1 + Math.Max(0, level - 1) * 3;
    public int WorkerSlotsAtLevel(int level) => WorkerSlotsLv1 <= 0 ? 0 : WorkerSlotsLv1 + Math.Max(0, level - 1) * 2;
    public double ProductionMultiplierAtLevel(int level) => level switch { <= 1 => 1.0, 2 => 1.8, _ => 2.8 };
    public int StorageCapacityAtLevel(int level) => StorageCapacityLv1 <= 0 ? 0 : level switch { <= 1 => StorageCapacityLv1, 2 => (int)Math.Round(StorageCapacityLv1 * 2.15), _ => StorageCapacityLv1 * 4 };
    public int GarrisonAtLevel(int level) => GarrisonSlotsLv1 <= 0 ? 0 : GarrisonSlotsLv1 * Math.Clamp(level, 1, 3);
    public int ShipSlotsAtLevel(int level) => ShipSlotsLv1 <= 0 ? 0 : level switch { <= 1 => ShipSlotsLv1, 2 => ShipSlotsLv1 * 2, _ => ShipSlotsLv1 * 4 };
    public double RadiusAtLevel(int level) => ServiceRadiusM <= 0 ? 0 : ServiceRadiusM * (1.0 + Math.Max(0, level - 1) * 0.25);

    public IReadOnlyDictionary<PolisResourceType, int> BuildCostDict()
    {
        var d = new Dictionary<PolisResourceType, int>();
        if (SilverCost > 0) d[PolisResourceType.Silver] = SilverCost;
        if (TimberCost > 0) d[PolisResourceType.Timber] = TimberCost;
        if (StoneCost > 0) d[PolisResourceType.Stone] = StoneCost;
        if (MetalCost > 0) d[PolisResourceType.Metal] = MetalCost;
        return d;
    }

    public IReadOnlyDictionary<PolisResourceType, int> UpgradeCostDict(int currentLevel)
    {
        var mult = Math.Clamp(currentLevel, 1, 2) * 0.9;
        var d = new Dictionary<PolisResourceType, int>();
        if (SilverCost > 0) d[PolisResourceType.Silver] = Math.Max(10, (int)Math.Round(SilverCost * mult));
        if (TimberCost > 0) d[PolisResourceType.Timber] = Math.Max(4, (int)Math.Round(TimberCost * mult));
        if (StoneCost > 0) d[PolisResourceType.Stone] = Math.Max(4, (int)Math.Round(StoneCost * mult));
        if (MetalCost > 0 || currentLevel >= 2)
            d[PolisResourceType.Metal] = Math.Max(MetalCost > 0 ? 4 : 0, (int)Math.Round((MetalCost + (currentLevel >= 2 ? 6 : 0)) * mult));
        if (d.TryGetValue(PolisResourceType.Metal, out var m) && m <= 0) d.Remove(PolisResourceType.Metal);
        return d;
    }

    public IReadOnlyDictionary<PolisResourceType, int> RepairCostDict(bool fromBurned)
    {
        var mult = fromBurned ? 0.6 : 0.3;
        var d = new Dictionary<PolisResourceType, int>();
        if (TimberCost > 0) d[PolisResourceType.Timber] = Math.Max(3, (int)Math.Round(TimberCost * mult));
        if (StoneCost > 0) d[PolisResourceType.Stone] = Math.Max(3, (int)Math.Round(StoneCost * mult));
        if (MetalCost > 0) d[PolisResourceType.Metal] = Math.Max(1, (int)Math.Round(MetalCost * mult));
        if (d.Count == 0) d[PolisResourceType.Timber] = 5;
        return d;
    }

    public IReadOnlyDictionary<PolisResourceType, int> RuinSalvageDict()
    {
        var d = new Dictionary<PolisResourceType, int>();
        if (TimberCost > 0) d[PolisResourceType.Timber] = Math.Max(6, (int)Math.Round(TimberCost * 0.45));
        if (StoneCost > 0) d[PolisResourceType.Stone] = Math.Max(6, (int)Math.Round(StoneCost * 0.45));
        if (MetalCost > 0) d[PolisResourceType.Metal] = Math.Max(2, (int)Math.Round(MetalCost * 0.35));
        if (d.Count == 0) { d[PolisResourceType.Timber] = 8; d[PolisResourceType.Stone] = 8; }
        return d;
    }
}

/// <summary>V2 全部 26 项建筑与城防构件目录。</summary>
public static class PolisBuildingCatalog
{
    public const int MaxLevel = 3;

    public static IReadOnlyList<PolisBuildingSpecV2> All { get; } = new[]
    {
        // —— 1. 住宅（Housing）——
        new PolisBuildingSpecV2(PolisBuildingType.Cottage, "cottage", PolisBuildingCategory.Housing,
            "民宅", "Cottage", "安顿灾后居民的石木民居，升级后扩建双层庭院容纳更多人口与劳动力。",
            "Stone-and-timber home for citizens; upgrades expand housing capacity.",
            6, 6, SilverCost: 20, TimberCost: 14, StoneCost: 10, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 4,
            HousingLv1: 3, WorkerSlotsLv1: 0, StorageCapacityLv1: 12, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: 2, PrimaryFaction: PolisFaction.Farmers),

        new PolisBuildingSpecV2(PolisBuildingType.Villa, "villa", PolisBuildingCategory.Housing,
            "雅致府邸", "Villa", "柱廊庭院大宅，需要周边娱乐与神庙滋养，提供更高税收与政治威望。",
            "Colonnaded courtyard manor yielding higher tax silver and political influence.",
            8, 8, SilverCost: 65, TimberCost: 22, StoneCost: 28, MetalCost: 4, PoliticalCost: 5, BuildWorkHours: 7,
            HousingLv1: 4, WorkerSlotsLv1: 0, StorageCapacityLv1: 20, PrimaryOutput: PolisResourceType.Silver, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 2, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: 6, PrimaryFaction: PolisFaction.Elders),

        // —— 2. 资源与仓储（Resource）——
        new PolisBuildingSpecV2(PolisBuildingType.Farm, "farm", PolisBuildingCategory.Resource,
            "麦田农庄", "Wheat Farm", "雇佣农夫耕作收麦，持续供应粮食；建于肥沃冲积带可享丰产加成，升级大幅提高产出速度。",
            "Employs farmers to harvest grain continuously; upgrades boost output speed.",
            10, 10, SilverCost: 25, TimberCost: 14, StoneCost: 8, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 5,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 40, PrimaryOutput: PolisResourceType.Food, OutputPerWorkerPerDay: 18, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            FertileBonus: true, AppealImpact: 1, PrimaryFaction: PolisFaction.Farmers),

        new PolisBuildingSpecV2(PolisBuildingType.Orchard, "orchard", PolisBuildingCategory.Resource,
            "橄榄果园", "Olive Orchard", "种植橄榄并压榨果油，持续稳定产出粮食，升级显著加快采收与榨油速度。",
            "Cultivates olives and presses oil for steady food output; upgrades boost speed.",
            9, 9, SilverCost: 35, TimberCost: 14, StoneCost: 10, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 5,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 40, PrimaryOutput: PolisResourceType.Food, OutputPerWorkerPerDay: 16, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            FertileBonus: true, AppealImpact: 4, PrimaryFaction: PolisFaction.Farmers),

        new PolisBuildingSpecV2(PolisBuildingType.Fishery, "fishery", PolisBuildingCategory.Resource,
            "渔港", "Fishery", "须贴近海岸建造，雇佣渔民出海捕捞鲜鱼供应粮食，冬季同样稳定高产。",
            "Coastal pier employing fishers for steady year-round food supply.",
            8, 8, SilverCost: 35, TimberCost: 18, StoneCost: 12, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 5,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 40, PrimaryOutput: PolisResourceType.Food, OutputPerWorkerPerDay: 16, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            RequiresCoast: true, AppealImpact: -2, PrimaryFaction: PolisFaction.Farmers),

        new PolisBuildingSpecV2(PolisBuildingType.LumberCamp, "lumberCamp", PolisBuildingCategory.Resource,
            "伐木营", "Lumber Camp", "木材加工与锯木工坊，雇员现场锯解原木，持续为城邦供应木材，每次升级显著提高产能。",
            "Timber mill where workers saw and plane logs continuously; upgrades boost output speed.",
            7, 7, SilverCost: 20, TimberCost: 10, StoneCost: 6, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 4,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 40, PrimaryOutput: PolisResourceType.Timber, OutputPerWorkerPerDay: 18, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            RequiresNearNode: null, AppealImpact: -4, PrimaryFaction: PolisFaction.Artisans),

        new PolisBuildingSpecV2(PolisBuildingType.Quarry, "quarry", PolisBuildingCategory.Resource,
            "采石场", "Stone Quarry", "石料切割与圆石打磨工坊，石匠持续加工城建石块供应石料，每次升级显著提高产出效率。",
            "Stone workshop where masons cut and dress ashlar blocks continuously; upgrades boost speed.",
            9, 9, SilverCost: 30, TimberCost: 16, StoneCost: 8, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 3, StorageCapacityLv1: 50, PrimaryOutput: PolisResourceType.Stone, OutputPerWorkerPerDay: 16, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            RequiresNearNode: null, AppealImpact: -8, PrimaryFaction: PolisFaction.Artisans),

        new PolisBuildingSpecV2(PolisBuildingType.IronMine, "ironMine", PolisBuildingCategory.Resource,
            "铜铁矿冶", "Bronze & Iron Mine", "矿产分选与铜铁冶炼工坊，破碎矿石并开炉炼制金属，供应兵器锻造与高阶城建，升级显著提速。",
            "Ore-crushing and bronze smelting foundry operating continuously; upgrades boost speed.",
            8, 8, SilverCost: 45, TimberCost: 18, StoneCost: 14, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 40, PrimaryOutput: PolisResourceType.Metal, OutputPerWorkerPerDay: 12, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            RequiresNearNode: null, AppealImpact: -10, PrimaryFaction: PolisFaction.Artisans),

        new PolisBuildingSpecV2(PolisBuildingType.Workshop, "workshop", PolisBuildingCategory.Resource,
            "工匠作坊", "Artisan Workshop", "将木材加工为高价值陶器、织物与工艺品，供外贸换银与高阶建设，升级提高产能。",
            "Refines timber into high-value crafts for export and prestige; upgrades boost speed.",
            7, 7, SilverCost: 45, TimberCost: 16, StoneCost: 14, MetalCost: 4, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 40, PrimaryOutput: PolisResourceType.Crafts, OutputPerWorkerPerDay: 10, InputResource: PolisResourceType.Timber, InputPerOutput: 1,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: -3, PrimaryFaction: PolisFaction.Artisans),

        new PolisBuildingSpecV2(PolisBuildingType.Bakery, "bakery", PolisBuildingCategory.Resource,
            "烘坊磨坊", "Bakery & Mill", "精磨面粉与烘烤面包的工坊，持续补充全城粮食并提振市民士气，升级加快产出。",
            "Bakery and mill stretching food supply and raising morale; upgrades boost output speed.",
            6, 6, SilverCost: 35, TimberCost: 14, StoneCost: 12, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 5,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 45, PrimaryOutput: PolisResourceType.Food, OutputPerWorkerPerDay: 14, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 4, SecurityPower: 0, DefensePower: 0, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: 3, PrimaryFaction: PolisFaction.Farmers),

        new PolisBuildingSpecV2(PolisBuildingType.Granary, "granary", PolisBuildingCategory.Resource,
            "粮仓", "Granary", "防潮储粮仓，收储全城粮食并大幅提升粮食存储上限。",
            "City-wide grain warehouse expanding food storage capacity.",
            7, 7, SilverCost: 40, TimberCost: 18, StoneCost: 18, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 1, StorageCapacityLv1: 260, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 2, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: 0, PrimaryFaction: PolisFaction.Farmers),

        new PolisBuildingSpecV2(PolisBuildingType.Warehouse, "warehouse", PolisBuildingCategory.Resource,
            "综合仓库", "Warehouse", "实体综合仓库，存放木材、石料、铜铁与工艺品，大幅提升全城仓储上限。",
            "Physical warehouse storing timber, stone, metal, and crafts across the polis.",
            8, 6, SilverCost: 45, TimberCost: 20, StoneCost: 16, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 300, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 2, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: -2, PrimaryFaction: PolisFaction.Merchants),

        // —— 3. 军事与城防（Military，全部全城范围全局生效）——
        new PolisBuildingSpecV2(PolisBuildingType.Barracks, "barracks", PolisBuildingCategory.Military,
            "步兵营", "Hoplite Barracks", "招募并训练重甲步兵，负责城邦防卫、堵口作战与反击登陆敌军。",
            "Trains heavy hoplites for breach defense, patrols, and counter-attacks.",
            9, 7, SilverCost: 70, TimberCost: 20, StoneCost: 24, MetalCost: 8, PoliticalCost: 0, BuildWorkHours: 7,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 30, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 8, DefensePower: 18, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 4, ShipSlotsLv1: 0,
            AppealImpact: -5, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.ArcheryRange, "archeryRange", PolisBuildingCategory.Military,
            "弓箭靶场", "Archery Range", "训练登城弓箭手与箭塔弩炮手，在城墙与箭塔提供高地远程火力压制。",
            "Trains rampart archers and tower crews for elevated ranged volleys.",
            8, 8, SilverCost: 65, TimberCost: 24, StoneCost: 16, MetalCost: 6, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 24, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 4, DefensePower: 16, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 4, ShipSlotsLv1: 0,
            AppealImpact: -3, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.Armory, "armory", PolisBuildingCategory.Military,
            "军械库", "Armory", "锻造铜盾、长矛与护甲装备，全面提升全城守军战备实力。",
            "Forges bronze shields, spears, and bolts to boost garrison combat power.",
            7, 6, SilverCost: 75, TimberCost: 16, StoneCost: 20, MetalCost: 14, PoliticalCost: 0, BuildWorkHours: 7,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 60, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: PolisResourceType.Metal, InputPerOutput: 1,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 4, DefensePower: 14, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: -6, PrimaryFaction: PolisFaction.Artisans),

        new PolisBuildingSpecV2(PolisBuildingType.Shipyard, "shipyard", PolisBuildingCategory.Military,
            "海军船坞", "Naval Shipyard", "须贴近海岸建造，打造并维护古希腊三列桨战舰，自动迎击来犯海盗舰队。",
            "Coastal shipyard constructing and maintaining war triremes for sea defense.",
            12, 10, SilverCost: 95, TimberCost: 36, StoneCost: 24, MetalCost: 14, PoliticalCost: 5, BuildWorkHours: 9,
            HousingLv1: 0, WorkerSlotsLv1: 3, StorageCapacityLv1: 50, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 4, DefensePower: 22, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 1,
            RequiresCoast: true, AppealImpact: -5, PrimaryFaction: PolisFaction.Merchants),

        new PolisBuildingSpecV2(PolisBuildingType.GuardPost, "guardPost", PolisBuildingCategory.Military,
            "治安岗哨", "Guard Post", "驻扎城防巡逻卫兵，提升全城治安与救火能力，自动制止斗殴并抓捕闹事者。",
            "City watch patrols suppressing crime, riots, and arson across the polis.",
            5, 5, SilverCost: 35, TimberCost: 12, StoneCost: 14, MetalCost: 2, PoliticalCost: 0, BuildWorkHours: 4,
            HousingLv1: 0, WorkerSlotsLv1: 1, StorageCapacityLv1: 10, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 18, DefensePower: 6, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 2, ShipSlotsLv1: 0,
            AppealImpact: 2, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.Prison, "prison", PolisBuildingCategory.Military,
            "城邦监牢", "Polis Prison", "收押被巡逻卫兵制服的闹事者与暴徒，扩大城邦在押收容上限。",
            "Holds arrested brawlers and rioters from across the polis.",
            8, 7, SilverCost: 55, TimberCost: 14, StoneCost: 26, MetalCost: 6, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 10, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 14, DefensePower: 4, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 1, ShipSlotsLv1: 0,
            AppealImpact: -8, PrimaryFaction: PolisFaction.Elders),

        // —— 城防模块化构件（可自由拼接/修复/升级）——
        new PolisBuildingSpecV2(PolisBuildingType.WallSegment, "wallSegment", PolisBuildingCategory.Military,
            "宽阔城墙", "Battlement Wall", "厚 4m、栈道净宽 2.8m 的石砌城墙，可供双排士兵并排巡逻与作战。",
            "4m thick fortification wall with 2.8m clear walkway for two soldiers abreast.",
            10, 4, SilverCost: 15, TimberCost: 4, StoneCost: 20, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 4,
            HousingLv1: 0, WorkerSlotsLv1: 0, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 8, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            IsFortification: true, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.WallGate, "wallGate", PolisBuildingCategory.Military,
            "重型城门楼", "Fortified Gatehouse", "带包铜双门与可升降铁闸，顶部 4.2m 廊桥与城墙栈道无缝贯通。",
            "Double-door gatehouse with portcullis and continuous 4.2m rampart bridge.",
            10, 5, SilverCost: 40, TimberCost: 16, StoneCost: 28, MetalCost: 6, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 0, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 4, DefensePower: 14, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            IsFortification: true, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.WatchTower, "watchTower", PolisBuildingCategory.Military,
            "城防箭塔", "Watchtower", "中层与城墙 4.2m 平齐贯通，顶层可架弩炮压制攻城敌军。",
            "Fortified tower flush with 4.2m battlements and upper ballista deck.",
            6, 6, SilverCost: 45, TimberCost: 12, StoneCost: 26, MetalCost: 4, PoliticalCost: 0, BuildWorkHours: 6,
            HousingLv1: 0, WorkerSlotsLv1: 0, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 28, EntertainmentPower: 0, SecurityPower: 6, DefensePower: 16, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 2, ShipSlotsLv1: 0,
            IsFortification: true, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.WallStair, "wallStair", PolisBuildingCategory.Military,
            "登城马道", "Rampart Stairway", "宽 2.4m 的实体贴墙石阶坡道，让地面士兵与工匠真实步行上下城墙。",
            "2.4m wide stone ramp connecting ground roads seamlessly to 4.2m battlements.",
            8, 4, SilverCost: 18, TimberCost: 6, StoneCost: 18, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 4,
            HousingLv1: 0, WorkerSlotsLv1: 0, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 0, EntertainmentPower: 0, SecurityPower: 0, DefensePower: 2, PoliticalPowerPerDay: 0, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            IsFortification: true, PrimaryFaction: PolisFaction.Elders),

        // —— 4. 娱乐建筑（Entertainment）——
        new PolisBuildingSpecV2(PolisBuildingType.Tavern, "tavern", PolisBuildingCategory.Entertainment,
            "酒馆", "Tavern", "市民聚会畅饮听曲的去处，显著提振工人与水手民意，并产出小额银币。",
            "Lively gathering hall boosting morale and civic silver.",
            7, 6, SilverCost: 50, TimberCost: 18, StoneCost: 12, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 5,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 24, PrimaryOutput: PolisResourceType.Silver, OutputPerWorkerPerDay: 5, InputResource: PolisResourceType.Food, InputPerOutput: 1,
            ServiceRadiusM: 26, EntertainmentPower: 14, SecurityPower: -2, DefensePower: 0, PoliticalPowerPerDay: 1, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: 4, PrimaryFaction: PolisFaction.Merchants),

        new PolisBuildingSpecV2(PolisBuildingType.Theater, "theater", PolisBuildingCategory.Entertainment,
            "露天剧场", "Amphitheater", "古希腊半圆形剧场，大范围大幅提升民意、文化威望与政治点数。",
            "Classical semicircular theater delivering wide morale and political prestige.",
            12, 12, SilverCost: 110, TimberCost: 18, StoneCost: 42, MetalCost: 4, PoliticalCost: 6, BuildWorkHours: 9,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 44, EntertainmentPower: 28, SecurityPower: 4, DefensePower: 0, PoliticalPowerPerDay: 4, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: 10, PrimaryFaction: PolisFaction.Artisans),

        new PolisBuildingSpecV2(PolisBuildingType.Bathhouse, "bathhouse", PolisBuildingCategory.Entertainment,
            "公共浴场", "Public Baths", "洁净身心、消解疲劳与疫病隐患，同时提高居民健康与城区治安稳定。",
            "Restores citizen health, elevates housing appeal, and calms unrest.",
            9, 8, SilverCost: 80, TimberCost: 14, StoneCost: 30, MetalCost: 4, PoliticalCost: 4, BuildWorkHours: 7,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 34, EntertainmentPower: 20, SecurityPower: 6, DefensePower: 0, PoliticalPowerPerDay: 2, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            AppealImpact: 8, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.Gymnasium, "gymnasium", PolisBuildingCategory.Entertainment,
            "竞技场", "Gymnasium", "青年角力赛跑的演武乐土，兼顾高额娱乐民意与城邦兵员体魄战备。",
            "Athletic complex raising both citizen morale and militia combat readiness.",
            11, 9, SilverCost: 90, TimberCost: 16, StoneCost: 34, MetalCost: 4, PoliticalCost: 4, BuildWorkHours: 8,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 38, EntertainmentPower: 22, SecurityPower: 4, DefensePower: 8, PoliticalPowerPerDay: 2, GarrisonSlotsLv1: 1, ShipSlotsLv1: 0,
            AppealImpact: 7, PrimaryFaction: PolisFaction.Elders),

        // —— 5. 地标建筑（Landmark）——
        new PolisBuildingSpecV2(PolisBuildingType.Agora, "agora", PolisBuildingCategory.Landmark,
            "市政广场", "Civic Agora", "城邦政治与市井中心，修复升级后扩大城邦疆域并持续产出政治点数。",
            "Heart of the polis; repairing and upgrading expands territory and political power.",
            16, 16, SilverCost: 80, TimberCost: 20, StoneCost: 36, MetalCost: 0, PoliticalCost: 0, BuildWorkHours: 8,
            HousingLv1: 0, WorkerSlotsLv1: 1, StorageCapacityLv1: 120, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 42, EntertainmentPower: 10, SecurityPower: 6, DefensePower: 4, PoliticalPowerPerDay: 5, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            IsUnique: true, AppealImpact: 12, PrimaryFaction: PolisFaction.Merchants),

        new PolisBuildingSpecV2(PolisBuildingType.AcropolisTemple, "acropolisTemple", PolisBuildingCategory.Landmark,
            "卫城神庙", "Acropolis Temple", "献给守护女神雅典娜的大理石神庙，极大稳固全民意、政治点数与危机士气。",
            "Marble temple of Athena stabilizing approval, political power, and battle morale.",
            14, 16, SilverCost: 140, TimberCost: 20, StoneCost: 56, MetalCost: 8, PoliticalCost: 10, BuildWorkHours: 11,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 60, EntertainmentPower: 18, SecurityPower: 10, DefensePower: 8, PoliticalPowerPerDay: 7, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            IsUnique: true, AppealImpact: 14, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.CouncilHall, "councilHall", PolisBuildingCategory.Landmark,
            "元老议事厅", "Council Hall", "城邦法典中枢，大幅提升政治点数产出并解锁更多同时生效的政策槽位。",
            "Seat of statecraft generating political power and unlocking additional policy slots.",
            10, 10, SilverCost: 110, TimberCost: 18, StoneCost: 40, MetalCost: 6, PoliticalCost: 8, BuildWorkHours: 9,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 40, EntertainmentPower: 4, SecurityPower: 8, DefensePower: 4, PoliticalPowerPerDay: 9, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            IsUnique: true, AppealImpact: 10, PrimaryFaction: PolisFaction.Elders),

        new PolisBuildingSpecV2(PolisBuildingType.TradePort, "tradePort", PolisBuildingCategory.Landmark,
            "远洋商港", "Grand Trade Port", "须贴海岸建造，停靠外邦商船与使节团，支持大宗实体贸易与海上外交。",
            "Coastal trade hub hosting foreign merchant ships and diplomatic envoys.",
            12, 10, SilverCost: 90, TimberCost: 28, StoneCost: 28, MetalCost: 6, PoliticalCost: 4, BuildWorkHours: 8,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 220, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 42, EntertainmentPower: 4, SecurityPower: 2, DefensePower: 6, PoliticalPowerPerDay: 3, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            RequiresCoast: true, IsUnique: true, AppealImpact: 4, PrimaryFaction: PolisFaction.Merchants),

        new PolisBuildingSpecV2(PolisBuildingType.Lighthouse, "lighthouse", PolisBuildingCategory.Landmark,
            "海港灯塔", "Harbor Lighthouse", "须贴海岸建造，提前预警来袭敌舰并强化己方战舰命中与商船收益。",
            "Coastal lighthouse providing early naval warning, combat accuracy, and trade bonuses.",
            7, 7, SilverCost: 85, TimberCost: 14, StoneCost: 34, MetalCost: 6, PoliticalCost: 5, BuildWorkHours: 8,
            HousingLv1: 0, WorkerSlotsLv1: 1, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 70, EntertainmentPower: 0, SecurityPower: 4, DefensePower: 12, PoliticalPowerPerDay: 3, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            RequiresCoast: true, IsUnique: true, AppealImpact: 6, PrimaryFaction: PolisFaction.Merchants),

        new PolisBuildingSpecV2(PolisBuildingType.Library, "library", PolisBuildingCategory.Landmark,
            "大图书馆", "Great Library", "汇聚学者与卷轴，降低新政推行政治成本，提升城邦治理与编年史深度。",
            "Center of scholarship reducing policy costs and enriching civic wisdom.",
            10, 10, SilverCost: 120, TimberCost: 20, StoneCost: 40, MetalCost: 4, PoliticalCost: 8, BuildWorkHours: 9,
            HousingLv1: 0, WorkerSlotsLv1: 2, StorageCapacityLv1: 0, PrimaryOutput: null, OutputPerWorkerPerDay: 0, InputResource: null, InputPerOutput: 0,
            ServiceRadiusM: 42, EntertainmentPower: 12, SecurityPower: 4, DefensePower: 0, PoliticalPowerPerDay: 6, GarrisonSlotsLv1: 0, ShipSlotsLv1: 0,
            IsUnique: true, AppealImpact: 10, PrimaryFaction: PolisFaction.Elders),
    };

    private static readonly Dictionary<PolisBuildingType, PolisBuildingSpecV2> ByType = All.ToDictionary(s => s.Type);
    private static readonly Dictionary<string, PolisBuildingSpecV2> BySlug = All.ToDictionary(s => s.Slug, StringComparer.OrdinalIgnoreCase);

    public static PolisBuildingSpecV2 SpecOf(PolisBuildingType type) => ByType[type];

    public static bool TryParseSlug(string? slug, out PolisBuildingType type)
    {
        if (!string.IsNullOrWhiteSpace(slug) && BySlug.TryGetValue(slug.Trim(), out var spec))
        {
            type = spec.Type;
            return true;
        }
        type = default;
        return false;
    }

    public static IReadOnlyList<PolisBuildingSpecV2> ByCategory(PolisBuildingCategory category)
        => All.Where(s => s.Category == category).ToList();
}
