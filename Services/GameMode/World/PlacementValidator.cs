using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 自由建造、道路绘制与洪灾排水六重规则校验引擎（与前端 placement.mjs 共享一致约束）：
/// 1) 疆域边界与世界范围；
/// 2) 地势平整度、水域与未干涸洪灾深洼；
/// 3) 贴海建筑必须吸附海岸带；
/// 4) 伐木/采石/采矿必须邻近真实剩余自然资源节点；
/// 5) 零重叠 + 非城防建筑至少 1.5m 消防/通行净空 + 正门前 2.5m 出入口净空 + 唯一地标互斥；
/// 6) 物理仓库实际库存与政治点数校验。
/// </summary>
public static class PlacementValidator
{
    public const double MinBuildingClearanceM = 1.5;
    public const double DoorClearanceM = 2.5;
    public const double MaxAllowedHeightSpreadM = 0.55;

    public static PlacementValidationResult ValidatePlacement(
        PolisWorldMapV2 map,
        PolisBuildingType type,
        double rawX,
        double rawZ,
        int rotationDeg,
        int availablePoliticalPower = 0,
        bool checkResources = true)
    {
        var spec = PolisBuildingCatalog.SpecOf(type);
        var x = PolisTerrain.SnapToBuildGrid(rawX);
        var z = PolisTerrain.SnapToBuildGrid(rawZ);
        var rot = ((rotationDeg % 360) + 360) % 360;
        if (rot % 90 != 0) rot = (int)(Math.Round(rot / 90.0) * 90) % 360;

        var rotated = rot is 90 or 270;
        var w = rotated ? spec.DepthM : spec.WidthM;
        var d = rotated ? spec.WidthM : spec.DepthM;
        var hw = w * 0.5;
        var hd = d * 0.5;
        var bonuses = new List<string>();

        // 0. 唯一地标检查
        if (spec.IsUnique && map.Buildings.Any(b => b.Type == type && !b.MarkedForDemolition))
            return Deny("unique_exists", $"城邦已建有「{spec.ZhName}」，该地标全城仅限一座。");

        // 1. 世界边界与城邦控制圈
        if (x - hw < PolisTerrain.WorldMinX + 4 || x + hw > PolisTerrain.WorldMaxX - 4 ||
            z - hd < PolisTerrain.WorldLandMinZ + 4 || z + hd > PolisTerrain.WorldSeaMaxZ - 12)
            return Deny("out_of_world", "选址超出城邦地图范围。");

        var distFromCenter = Math.Sqrt(x * x + z * z);
        if (distFromCenter > map.TerritoryRadiusM)
            return Deny("outside_territory", $"超出城邦管辖疆域（当前半径 {map.TerritoryRadiusM:0}m，可升级市政广场或建岗哨扩张）。");

        // 2. 海岸与水域规则
        if (spec.RequiresCoast)
        {
            if (!PolisTerrain.IsCoastBand(x, z))
                return Deny("requires_coast", $"「{spec.ZhName}」必须贴近南部海岸线建造。");
        }
        else
        {
            if (PolisTerrain.IsWater(x, z) || PolisTerrain.IsWater(x - hw, z + hd) || PolisTerrain.IsWater(x + hw, z + hd))
                return Deny("in_water", "陆地建筑不能建在海水中。");

            // 坡度检查
            var spread = PolisTerrain.FootprintHeightSpread(x, z, w, d);
            if (spread > MaxAllowedHeightSpreadM)
                return Deny("too_steep", $"此地坡度过陡（高差 {spread:0.0}m），请寻找更平坦的地段。");

            // 未干涸洪灾洼地检查
            foreach (var puddle in map.FloodPuddles)
            {
                if (puddle.WaterLevel <= 0.25) continue;
                var dx = (x - puddle.X) / (puddle.RadiusX + hw * 0.65);
                var dz = (z - puddle.Z) / (puddle.RadiusZ + hd * 0.65);
                if (dx * dx + dz * dz < 1.0)
                    return Deny("flooded_ground", "此处仍有洪灾积水洼地，请先排水或避开积水区。");
            }
        }

        // 3. 资源节点邻近规则（伐木/采石/采矿必须贴近对应自然储量）
        if (spec.RequiresNearNode is { } reqKind)
        {
            var maxRange = Math.Max(20.0, spec.ServiceRadiusM);
            var nearNode = map.ResourceNodes
                .Where(n => n.Kind == reqKind && n.Remaining > 0)
                .OrderBy(n => Math.Sqrt((n.X - x) * (n.X - x) + (n.Z - z) * (n.Z - z)))
                .FirstOrDefault();
            if (nearNode == null || Math.Sqrt((nearNode.X - x) * (nearNode.X - x) + (nearNode.Z - z) * (nearNode.Z - z)) > maxRange + nearNode.RadiusM * 0.6)
            {
                var nodeLabel = reqKind switch
                {
                    PolisResourceNodeKind.Forest => "森林林地",
                    PolisResourceNodeKind.StoneDeposit => "山麓石矿脉",
                    PolisResourceNodeKind.MetalVein => "铜铁矿脉",
                    _ => "自然资源点"
                };
                return Deny("missing_resource_node", $"「{spec.ZhName}」须建在{nodeLabel}旁（距离 ≤ {maxRange:0}m）。");
            }
            bonuses.Add($"邻近资源点（余量 {nearNode.Remaining}）");
        }

        // 4. 建筑防重叠与最小净空间距（>= 1.5m）+ 城墙碰撞检查
        var clearance = spec.IsFortification ? 0.0 : MinBuildingClearanceM;
        foreach (var other in map.Buildings)
        {
            var (ohw, ohd) = other.FootprintHalfExtents();
            var overlapX = Math.Abs(x - other.X) < (hw + ohw + clearance);
            var overlapZ = Math.Abs(z - other.Z) < (hd + ohd + clearance);
            if (overlapX && overlapZ)
                return Deny("overlap_building", $"与「{other.CustomName}」距离过近，请留出至少 {MinBuildingClearanceM:0.0}m 通行通道。");
        }

        if (!spec.IsFortification)
        {
            foreach (var wall in map.Walls)
            {
                var wRot = ((wall.RotationDeg % 180) + 180) % 180 == 90;
                var whw = (wRot ? PolisTerrain.WallThicknessM : wall.LengthM) * 0.5;
                var whd = (wRot ? wall.LengthM : PolisTerrain.WallThicknessM) * 0.5;
                if (Math.Abs(x - wall.X) < (hw + whw + 1.2) && Math.Abs(z - wall.Z) < (hd + whd + 1.2))
                    return Deny("overlap_wall", "太靠近城墙或城防设施，请留出内侧巡防通道。");
            }

            // 正门前 2.5m 出入口净空不得被其他建筑挡死
            var rad = rot * Math.PI / 180.0;
            var doorCheckX = x + Math.Sin(rad) * (spec.DepthM * 0.5 + DoorClearanceM * 0.5);
            var doorCheckZ = z + Math.Cos(rad) * (spec.DepthM * 0.5 + DoorClearanceM * 0.5);
            foreach (var other in map.Buildings)
            {
                var (ohw, ohd) = other.FootprintHalfExtents();
                if (Math.Abs(doorCheckX - other.X) < ohw + 1.0 && Math.Abs(doorCheckZ - other.Z) < ohd + 1.0)
                    return Deny("door_blocked", $"建筑大门前被「{other.CustomName}」遮挡，请按 R 旋转朝向或挪动位置。");
            }
        }

        // 5. 物理仓库资源与政治点数校验
        if (checkResources)
        {
            if (spec.PoliticalCost > availablePoliticalPower)
                return Deny("lack_political_power", $"政治点数不足（需 {spec.PoliticalCost}，当前 {availablePoliticalPower}）。");

            foreach (var (res, cost) in spec.BuildCostDict())
            {
                var have = map.TotalAvailableInWarehouses(res);
                if (have < cost)
                    return Deny("lack_resource", $"仓库{ResourceLabel(res)}不足（需 {cost}，实存 {have}）。");
            }
        }

        // 6. 策略规划提示（肥沃带、宜居邻接、仓库覆罩）
        if (spec.FertileBonus && PolisTerrain.IsFertileSoil(x, z))
            bonuses.Add("肥沃冲积土：农作产出 +35%");
        if (spec.Category == PolisBuildingCategory.Housing)
        {
            var appeal = ComputeLocalAppeal(map, x, z);
            if (appeal >= 6) bonuses.Add($"周边宜居度优良（+{appeal}）");
            else if (appeal <= -6) bonuses.Add($"注意：周边吵闹/粉尘较多（宜居 {appeal}）");
        }
        if (spec.Category == PolisBuildingCategory.Resource && spec.PrimaryOutput != null)
        {
            var hasDepot = map.Buildings.Any(b => b.IsOperational && b.Type is PolisBuildingType.Warehouse or PolisBuildingType.Granary
                && Math.Sqrt((b.X - x) * (b.X - x) + (b.Z - z) * (b.Z - z)) <= PolisBuildingCatalog.SpecOf(b.Type).RadiusAtLevel(Math.Max(1, b.Level)));
            bonuses.Add(hasDepot ? "位于仓库高效收运半径内" : "提示：距最近仓库较远，搬运耗时较长");
        }

        return new PlacementValidationResult(true, null, "可在此建造", bonuses);
    }

    public static int ComputeLocalAppeal(PolisWorldMapV2 map, double x, double z)
    {
        var score = 0;
        foreach (var b in map.Buildings)
        {
            if (!b.IsOperational) continue;
            var spec = PolisBuildingCatalog.SpecOf(b.Type);
            if (spec.AppealImpact == 0) continue;
            var dist = Math.Sqrt((b.X - x) * (b.X - x) + (b.Z - z) * (b.Z - z));
            if (dist <= 26.0) score += spec.AppealImpact;
        }
        return score;
    }

    public static bool CanPlaceRoadTile(PolisWorldMapV2 map, int gx, int gz)
    {
        var (cx, cz) = PolisTerrain.RoadTileCenter(gx, gz);
        if (cx < PolisTerrain.WorldMinX + 4 || cx > PolisTerrain.WorldMaxX - 4 || cz < PolisTerrain.WorldLandMinZ + 4)
            return false;
        if (PolisTerrain.IsWater(cx, cz)) return false;
        if (Math.Sqrt(cx * cx + cz * cz) > map.TerritoryRadiusM + 4.0) return false;
        if (PolisTerrain.FootprintHeightSpread(cx, cz, 2.0, 2.0) > 0.75) return false;

        foreach (var b in map.Buildings)
        {
            if (b.Type == PolisBuildingType.Agora) continue; // 允许道路衔接到广场外沿
            var (hw, hd) = b.FootprintHalfExtents();
            if (Math.Abs(cx - b.X) < hw + 0.4 && Math.Abs(cz - b.Z) < hd + 0.4) return false;
        }
        return true;
    }

    public static string ResourceLabel(PolisResourceType res) => res switch
    {
        PolisResourceType.Food => "粮食",
        PolisResourceType.Timber => "木材",
        PolisResourceType.Stone => "石料",
        PolisResourceType.Metal => "铜铁",
        PolisResourceType.Crafts => "工艺品",
        _ => "银币"
    };

    private static PlacementValidationResult Deny(string code, string reasonZh)
        => new(false, code, reasonZh, Array.Empty<string>());
}
