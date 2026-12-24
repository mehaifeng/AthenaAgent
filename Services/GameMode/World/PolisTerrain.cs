using System;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 确定性多层次地势与水系模型（C# 与前端 terrain-v2.mjs 共享完全一致的数学公式）：
/// - 陆地 X∈[-120, +120], Z∈[-110, ShoreZ(x)]；深浅海域 Z∈[ShoreZ(x), +130]；
/// - 北部卫城高台 y=+3.2m（南侧带宽 5m 可通行坡道），东西山麓缓丘承载石矿与铜铁矿，中城盆地开局含 6 处洪灾积水洼地。
/// </summary>
public static class PolisTerrain
{
    public const double WorldMinX = -120.0;
    public const double WorldMaxX = 120.0;
    public const double WorldLandMinZ = -110.0;
    public const double WorldSeaMaxZ = 130.0;
    public const double SeaSurfaceY = -0.7;
    public const double AcropolisElevationY = 3.2;
    public const double RoadTileSizeM = 2.0;
    public const double WallThicknessM = 4.0;
    public const double WallWalkwayWidthM = 2.8;
    public const double RampartElevationY = 4.2;

    /// <summary>不规则爱琴海港湾岸线 Z(x)：西部灯塔礁石岬角向南伸出，中部古商港微凹，东部为天然浅滩渔湾。</summary>
    public static double ShoreZAt(double x)
    {
        var baseBay = 50.0 + 4.2 * Math.Cos(x * 0.036) - 2.4 * Math.Sin(x * 0.062);
        // 西部灯塔岬角（x ≈ -42）向南伸出约 6m
        var capeDx = (x + 42.0) / 14.0;
        var cape = 6.2 * Math.Exp(-capeDx * capeDx);
        return Math.Clamp(baseBay + cape, 43.5, 60.5);
    }

    public static bool IsWater(double x, double z) => z > ShoreZAt(x) + 0.2;

    /// <summary>贴海建筑（渔港、海军船坞、远洋商港、灯塔）允许吸附的海岸带。</summary>
    public static bool IsCoastBand(double x, double z)
    {
        var shore = ShoreZAt(x);
        return Math.Abs(z - (shore - 4.0)) <= 6.5 && x >= WorldMinX + 10 && x <= WorldMaxX - 10;
    }

    /// <summary>肥沃冲积农耕带（中城东西低地与城北缓坡，农田/果园享 +35% 丰产加成）。</summary>
    public static bool IsFertileSoil(double x, double z)
    {
        if (IsWater(x, z)) return false;
        if (HeightAt(x, z) > 0.7) return false;
        // 东郊冲积平原 + 西郊冲积沃土 + 城北农耕带
        var eastPlain = x >= 26 && x <= 96 && z >= -36 && z <= 36;
        var westPlain = x >= -96 && x <= -28 && z >= -32 && z <= 34;
        var northBelt = x >= -58 && x <= 58 && z >= -62 && z <= -40;
        return eastPlain || westPlain || northBelt;
    }

    /// <summary>连续可微地形高度场（米）：C# 与 JS 逐公式对齐。</summary>
    public static double HeightAt(double x, double z)
    {
        var shore = ShoreZAt(x);
        if (z > shore)
        {
            var depth = Math.Min(4.2, (z - shore) * 0.22);
            return -0.25 - depth;
        }

        double y = 0.0;

        // 1. 北部卫城高地台地（X∈[-28,28], Z∈[-96,-64]），南侧 X∈[-3.5,3.5] 留宽 5m 平缓石阶坡道
        var acDx = Math.Max(0.0, Math.Abs(x) - 24.0);
        var acDzNorth = Math.Max(0.0, -92.0 - z);
        var acDzSouth = Math.Max(0.0, z - (-66.0));
        var acDist = Math.Sqrt(acDx * acDx + acDzNorth * acDzNorth + acDzSouth * acDzSouth);
        var acPlateau = SmoothStep(9.0, 0.0, acDist) * AcropolisElevationY;

        // 南侧可通行坡道（x∈[-3.5, 3.5], z∈[-66, -54]）：平滑衔接 0m -> 3.2m
        if (Math.Abs(x) <= 4.5 && z >= -68.0 && z <= -53.0)
        {
            var rampT = Math.Clamp((-54.0 - z) / 12.0, 0.0, 1.0);
            var sideBlend = SmoothStep(4.5, 2.5, Math.Abs(x));
            var rampH = rampT * AcropolisElevationY * sideBlend;
            acPlateau = Math.Max(acPlateau, rampH);
        }
        y = Math.Max(y, acPlateau);

        // 2. 西北与东北山麓矿脉丘陵（|x| > 58, z < -54）
        var nwHill = HillBump(x, z, -82, -78, 28, 22, 2.9);
        var neHill = HillBump(x, z, 84, -76, 28, 22, 3.1);
        var farNorth = SmoothStep(-92.0, -110.0, z) * 2.2;
        y = Math.Max(y, Math.Max(Math.Max(nwHill, neHill), farNorth));

        // 3. 海岸临水缓坡收边（shore-3m 到 shore 柔和降到 -0.25m）
        if (z > shore - 3.0)
        {
            var t = Math.Clamp((z - (shore - 3.0)) / 3.0, 0.0, 1.0);
            y = y * (1.0 - t) + (-0.25) * t;
        }

        return y;
    }

    /// <summary>检测矩形占地内最大高差（用于阻止在陡峭悬崖上建房）。</summary>
    public static double FootprintHeightSpread(double cx, double cz, double width, double depth)
    {
        var hw = width * 0.5;
        var hd = depth * 0.5;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (var ix = -1; ix <= 1; ix++)
        {
            for (var iz = -1; iz <= 1; iz++)
            {
                var h = HeightAt(cx + ix * hw, cz + iz * hd);
                if (h < minY) minY = h;
                if (h > maxY) maxY = h;
            }
        }
        return maxY - minY;
    }

    /// <summary>世界坐标对齐到 1.0m 建造格。</summary>
    public static double SnapToBuildGrid(double v) => Math.Round(v);

    /// <summary>世界坐标换算为 2.0m 道路栅格键。</summary>
    public static (int GX, int GZ) ToRoadTile(double x, double z)
        => ((int)Math.Floor(x / RoadTileSizeM), (int)Math.Floor(z / RoadTileSizeM));

    public static (double X, double Z) RoadTileCenter(int gx, int gz)
        => ((gx + 0.5) * RoadTileSizeM, (gz + 0.5) * RoadTileSizeM);

    private static double HillBump(double x, double z, double hx, double hz, double rx, double rz, double h)
    {
        var dx = (x - hx) / rx;
        var dz = (z - hz) / rz;
        var d2 = dx * dx + dz * dz;
        return d2 >= 1.0 ? 0.0 : h * (1.0 - d2) * (1.0 - d2);
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }
}
