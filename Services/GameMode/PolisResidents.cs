using System;
using System.Collections.Generic;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// 城邦的十位具名常驻人物（纯游戏角色，与 Agent 工具彻底解绑）：
/// 每位都有独特的城邦职能、性格、剧情线索与派系视角。
/// </summary>
public enum PolisResidentKind
{
    /// <summary>测绘员阿那克西曼德：规划城邦地块与城墙修缮。</summary>
    Surveyor,
    /// <summary>抄写员卡德摩斯：记录城邦法令、契约与编年史。</summary>
    Scribe,
    /// <summary>账房帕西昂：掌管城邦银币国库、粮仓与税赋。</summary>
    Accountant,
    /// <summary>铁匠赫菲斯提昂：在锻炉打造农具、城防长矛与箭矢。</summary>
    Smith,
    /// <summary>水手涅阿尔科斯：守望港口灯塔，预报海风与外邦商船。</summary>
    Sailor,
    /// <summary>图书管理员泽诺多托斯：守护圆形典籍馆与古希腊历史哲学。</summary>
    Librarian,
    /// <summary>传令官塔尔提比俄斯：主持广场公民大会、宣读法令与城邦大事。</summary>
    Herald,
    /// <summary>画师卡吕普索：在广场描绘城邦盛景与雕像彩绘。</summary>
    Painter,
    /// <summary>工匠代达罗斯：主持建筑施工、木石器械与城门机关。</summary>
    Artisan,
    /// <summary>女祭司忒弥斯托克勒亚：守护卫城神庙，传达神谕、观测天象与祈福。</summary>
    Priestess
}

public static class PolisResidents
{
    public static IReadOnlyList<PolisResidentKind> All { get; } = Enum.GetValues<PolisResidentKind>();

    public static bool IsFemale(PolisResidentKind kind) => kind is PolisResidentKind.Painter or PolisResidentKind.Priestess;

    public static PolisCitizenAge AgeOf(PolisResidentKind kind) => kind switch
    {
        PolisResidentKind.Scribe => PolisCitizenAge.Young,
        PolisResidentKind.Accountant or PolisResidentKind.Librarian => PolisCitizenAge.Old,
        _ => PolisCitizenAge.Adult
    };

    public static PolisFaction FactionOf(PolisResidentKind kind) => kind switch
    {
        PolisResidentKind.Smith or PolisResidentKind.Artisan or PolisResidentKind.Painter or PolisResidentKind.Surveyor => PolisFaction.Artisans,
        PolisResidentKind.Sailor or PolisResidentKind.Accountant => PolisFaction.Merchants,
        PolisResidentKind.Priestess or PolisResidentKind.Librarian or PolisResidentKind.Herald or PolisResidentKind.Scribe => PolisFaction.Elders,
        _ => PolisFaction.Farmers
    };

    public static string Slug(PolisResidentKind kind)
        => char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];

    public static bool TryParse(string? slug, out PolisResidentKind kind)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(Slug(candidate), slug, StringComparison.OrdinalIgnoreCase))
            {
                kind = candidate;
                return true;
            }
        }
        kind = default;
        return false;
    }
}
