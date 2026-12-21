using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>V2 自由坐标建筑实体（替代旧固定 16 地块，自带真实物理库存与工地备料）。</summary>
public sealed record PolisBuildingEntity(
    string Id,
    PolisBuildingType Type,
    string CustomName,
    double X,
    double Z,
    int RotationDeg,
    PolisBuildingCondition Condition,
    int Level,
    int TargetLevel,
    double BuildProgress,
    int Health,
    bool OnFire = false,
    double FireIntensity = 0.0,
    bool MarkedForDemolition = false,
    IReadOnlyDictionary<PolisResourceType, int>? Storage = null,
    IReadOnlyDictionary<PolisResourceType, int>? DeliveredMaterials = null)
{
    public IReadOnlyDictionary<PolisResourceType, int> LocalStorage => Storage ?? EmptyStock;
    public IReadOnlyDictionary<PolisResourceType, int> SiteMaterials => DeliveredMaterials ?? EmptyStock;
    public bool IsOperational => Condition is PolisBuildingCondition.Standing or PolisBuildingCondition.Damaged && !OnFire && !MarkedForDemolition;

    public (double HalfW, double HalfD) FootprintHalfExtents()
    {
        var spec = PolisBuildingCatalog.SpecOf(Type);
        var rotated = ((RotationDeg % 180) + 180) % 180 == 90;
        return rotated ? (spec.DepthM * 0.5, spec.WidthM * 0.5) : (spec.WidthM * 0.5, spec.DepthM * 0.5);
    }

    public (double X, double Z) DoorPoint()
    {
        var spec = PolisBuildingCatalog.SpecOf(Type);
        var rad = RotationDeg * Math.PI / 180.0;
        // 局部正门朝向 +Z（深度一半外加 1.0m 门阶）
        var dist = spec.DepthM * 0.5 + 1.0;
        return (X + Math.Sin(rad) * dist, Z + Math.Cos(rad) * dist);
    }

    private static readonly IReadOnlyDictionary<PolisResourceType, int> EmptyStock =
        new Dictionary<PolisResourceType, int>();
}

/// <summary>V2 动态道路砖块（2m×2m；开局为 0 块，支持自由铺设土路/石板路，受劫掠/暴乱退化为狼藉道路）。</summary>
public sealed record PolisRoadTile(
    int GX,
    int GZ,
    PolisRoadKind Kind,
    bool Wrecked = false);

/// <summary>V2 城墙拓扑构件（支持过长藤蔓、完好、受损、轰塌豁口 4 态）。</summary>
public sealed record PolisWallPiece(
    string Id,
    PolisBuildingType Type,  // WallSegment | WallGate | WatchTower | WallStair
    double X,
    double Z,
    int RotationDeg,
    double LengthM,
    int Level,
    PolisWallCondition Condition,
    int Health,
    bool GateClosed = false);

/// <summary>V2 开局洪灾积水洼地（可随排水工程与重建进度逐步退潮干涸）。</summary>
public sealed record PolisFloodPuddle(
    string Id,
    double X,
    double Z,
    double RadiusX,
    double RadiusZ,
    double WaterLevel = 1.0);

/// <summary>V2 真实可消耗自然资源节点（森林木材、山麓石矿、铜铁矿脉、海岸渔场）。</summary>
public sealed record PolisResourceNode(
    string Id,
    PolisResourceNodeKind Kind,
    double X,
    double Z,
    double RadiusM,
    int Remaining,
    int MaxCapacity);

/// <summary>V2 持久化活体居民（全城一切劳动力、兵源、官吏均严格源于完好住宅中的活体居民，姓名 ≤ 4 字）。</summary>
public sealed record PolisLivingCitizen(
    string Id,
    uint Seed,
    string Name,
    bool Female,
    PolisCitizenAge Age,
    string HomeBuildingId,
    string? WorkplaceBuildingId,
    string Role,                  // laborer | farmer | fisher | woodcutter | mason | miner | artisan | hauler | guard | archer | sailor | scholar | priest | entertainer | unemployed
    PolisFaction Faction,
    double Health = 100.0,
    double Hunger = 0.0,          // 0=饱足 .. 100=重度饥饿
    double Morale = 68.0,         // 0..100 个体民意
    int DetainedUntilDay = 0,
    PolisResourceType? CarryingResource = null,
    int CarryingAmount = 0,
    string? AssignedTaskId = null,
    string Mood = "calm",
    string CurrentGoal = "work",
    IReadOnlyList<string>? Memories = null);

/// <summary>V2 自由建造实时校验结果。</summary>
public sealed record PlacementValidationResult(
    bool Allowed,
    string? ReasonCode,
    string ReasonZh,
    IReadOnlyList<string> Bonuses);

/// <summary>V2 完整空间与自然环境状态容器（嵌入 Save v5）。</summary>
public sealed record PolisWorldMapV2(
    double TerritoryRadiusM,
    double FloodLevel,
    IReadOnlyList<PolisBuildingEntity> Buildings,
    IReadOnlyList<PolisRoadTile> Roads,
    IReadOnlyList<PolisWallPiece> Walls,
    IReadOnlyList<PolisFloodPuddle> FloodPuddles,
    IReadOnlyList<PolisResourceNode> ResourceNodes,
    IReadOnlyList<PolisLivingCitizen> LivingCitizens)
{
    public int TotalStored(PolisResourceType res)
    {
        var sum = 0;
        foreach (var b in Buildings)
        {
            if (b.LocalStorage.TryGetValue(res, out var v)) sum += v;
            if (b.SiteMaterials.TryGetValue(res, out var mv)) sum += mv;
        }
        foreach (var c in LivingCitizens)
        {
            if (c.CarryingResource == res) sum += c.CarryingAmount;
        }
        return sum;
    }

    public int TotalAvailableInWarehouses(PolisResourceType res)
    {
        var sum = 0;
        foreach (var b in Buildings)
        {
            if (!b.IsOperational) continue;
            if (b.LocalStorage.TryGetValue(res, out var v)) sum += v;
        }
        return sum;
    }

    public int TotalCarriedByCitizens(PolisResourceType res)
    {
        var sum = 0;
        foreach (var c in LivingCitizens)
        {
            if (c.CarryingResource == res) sum += c.CarryingAmount;
        }
        return sum;
    }

    /// <summary>城邦当前可支配实体库存（仓库/工坊实存 + 搬运工途中物资；不含已扣款投入在建/升级工地的备料）。</summary>
    public int TotalUsableStock(PolisResourceType res)
        => TotalAvailableInWarehouses(res) + TotalCarriedByCitizens(res);

    public int TotalStorageCapacity()
        => Buildings.Where(b => b.IsOperational)
            .Sum(b => PolisBuildingCatalog.SpecOf(b.Type).StorageCapacityAtLevel(Math.Max(1, b.Level)));
}
