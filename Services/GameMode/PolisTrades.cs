using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>一门市民职业：页面认的键、中英文名、工作短语与基础抽签权重。</summary>
public sealed record PolisTrade(string Key, string Zh, string En, string ZhWork, string EnWork, int Weight);

/// <summary>
/// 城邦市民职业表（含农夫、牧人、渔夫、织工、纺纱工、陶工、面包师、磨坊工、鞋匠、石匠、木匠、乐师、商贩与无业游民）。
/// 按建筑类型精准加权：面包房出面包师、陶坊出陶工、织坊出织工、剧场出乐师、酒馆与货栈多商贩等。
/// </summary>
public static class PolisTrades
{
    public const string Idle = "idle";
    public const string Merchant = "merchant";

    public static IReadOnlyList<PolisTrade> All { get; } = new[]
    {
        new PolisTrade("farmer", "农夫", "farmer", "在城北的田里种麦子和菜", "grows wheat and vegetables in the fields north of the city", 10),
        new PolisTrade("herder", "牧人", "herder", "在城北的牧场放羊", "keeps sheep on the pasture north of the city", 6),
        new PolisTrade("fisher", "渔夫", "fisher", "在港口的栈桥上钓鱼", "fishes from the harbour pier", 7),
        new PolisTrade("weaver", "织工", "weaver", "在家门前的立式织机上织布", "weaves cloth on the upright loom by the door", 7),
        new PolisTrade("spinner", "纺纱工", "spinner", "拿着纺锤纺线", "spins thread with a spindle", 6),
        new PolisTrade("potter", "陶工", "potter", "在家门前拉坯做陶罐", "throws pots on the wheel by the door", 7),
        new PolisTrade("baker", "面包师", "baker", "在家门前的面槽里揉面", "kneads dough in the trough by the door", 7),
        new PolisTrade("miller", "磨坊工", "miller", "用石臼研磨谷物和香料", "grinds grain and spices in a stone mortar", 6),
        new PolisTrade("cobbler", "鞋匠", "cobbler", "缝补凉鞋", "stitches and mends sandals", 6),
        new PolisTrade("mason", "石匠", "mason", "在家门前琢石料", "dresses stone blocks by the door", 6),
        new PolisTrade("carpenter", "木匠", "carpenter", "在家门前的锯木架上锯木头", "saws timber on the sawhorse by the door", 6),
        new PolisTrade("musician", "乐师", "musician", "在广场和剧场弹里拉琴", "plays the lyre in the agora and odeon", 5),
        new PolisTrade(Merchant, "商贩", "merchant", "在市集上吆喝买卖", "calls out wares at the market", 6),
        new PolisTrade(Idle, "无业的人", "person without work", "没有正经营生，打打零工、四处闲逛", "has no steady work, takes odd jobs and wanders about", 9),
    };

    public static IReadOnlyDictionary<string, int> Caps { get; } = new Dictionary<string, int>(StringComparer.Ordinal) { ["farmer"] = 3, ["herder"] = 2 };

    private static readonly Dictionary<string, PolisTrade> ByKeyMap = All.ToDictionary(t => t.Key, StringComparer.Ordinal);

    public static IReadOnlyList<string> Keys { get; } = All.Select(t => t.Key).ToList();

    public static bool IsKnown(string? key) => key != null && ByKeyMap.ContainsKey(key);

    public static PolisTrade ByKey(string key) => ByKeyMap.TryGetValue(key, out var t) ? t : ByKeyMap[Idle];

    private static double Bias(PolisBuildingKind kind, string trade) => kind switch
    {
        PolisBuildingKind.Bakery => trade switch { "baker" => 6, "miller" => 2.5, _ => 0.8 },
        PolisBuildingKind.Granary => trade switch { "farmer" or "miller" => 4, "baker" => 2, _ => 0.8 },
        PolisBuildingKind.Pottery => trade switch { "potter" => 6, "mason" => 1.5, _ => 0.8 },
        PolisBuildingKind.Weaver => trade switch { "weaver" => 5, "spinner" => 3.5, _ => 0.8 },
        PolisBuildingKind.Workshop => trade switch { "carpenter" or "mason" => 4.5, "potter" or "cobbler" => 2, _ => 0.8 },
        PolisBuildingKind.Warehouse => trade switch { Merchant => 4.5, "fisher" or "carpenter" => 2, _ => 0.8 },
        PolisBuildingKind.Tavern => trade switch { Merchant or "musician" => 3, "baker" or Idle => 2, _ => 0.9 },
        PolisBuildingKind.Odeon => trade switch { "musician" => 6, "weaver" or Merchant => 1.5, _ => 0.8 },
        PolisBuildingKind.SculptureGarden => trade switch { "mason" => 4, "potter" or "musician" => 2.5, _ => 0.8 },
        PolisBuildingKind.Stoa => trade switch { Merchant or "musician" => 2.5, "cobbler" or "spinner" => 1.8, _ => 1 },
        PolisBuildingKind.Clinic or PolisBuildingKind.Shrine => trade switch { "miller" or "spinner" => 2.5, "musician" => 2, _ => 1 },
        _ => trade switch { "farmer" or "herder" or "fisher" => 2, "spinner" or "cobbler" => 1.5, _ => 1 }
    };

    public static string Pick(uint seed, PolisBuildingKind kind, IReadOnlySet<string>? exclude = null)
    {
        var weights = All.Select(t => exclude?.Contains(t.Key) == true ? 0 : t.Weight * Bias(kind, t.Key)).ToList();
        var total = weights.Sum();
        if (total <= 0) return Idle;
        var x = ((seed >> 20) ^ (seed * 2654435761u >> 9)) % 100_000 / 100_000.0 * total;
        for (var i = 0; i < All.Count; i++)
        {
            if (x < weights[i]) return All[i].Key;
            x -= weights[i];
        }
        return All[^1].Key;
    }
}
