using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Athena.UI.Services.GameMode;

public enum PolisCitizenAge
{
    Young,
    Adult,
    Old
}

/// <summary>城邦的一位普通市民（由当前游戏存档的种子与已建成地块确定性推导，零工作区耦合）。</summary>
public sealed record PolisCitizen(
    string Id,
    uint Seed,
    bool Female,
    PolisCitizenAge Age,
    string Trade,
    string Home,
    string PlotId,
    string HomeName,
    PolisBuildingKind BuildingKind,
    int PlotX,
    int PlotZ,
    int Index,
    int DwellingOrder,
    bool OnStreet,
    bool NightOwl,
    PolisFaction Faction,
    int NameIndex = 0,
    int NameRound = 0,
    int? WorkSlot = null,
    string? ExplicitName = null);

/// <summary>城邦卫戍单位：街道巡逻卫兵（警告/逮捕/近战）或城墙弓箭手（远程射击）。</summary>
public sealed record PolisGuardUnit(
    string Id,
    string Name,
    string Role, // "patrol" | "wall_archer"
    uint Seed,
    string StationId, // "wall_west" | "wall_east" | "harbor_gate" | "agora_patrol"
    double HomeX,
    double HomeZ);

public sealed record PolisCensus(int Total, int OnStreet, int Indoors, int Guards, int WallArchers);

public static class PolisCitizens
{
    public static IReadOnlyList<string> GuaranteedTrades { get; } = new[] { "farmer", "herder" };
    public const int StreetCap = 32;
    public const int MaxPerDwelling = 4;
    public const int NightOwlOneIn = 7;
    public const int MaxNightOwls = 5;
    public const int NamesPerSex = 120;
    public const string IdPrefix = "n:";

    public static uint SeedOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
        return BinaryPrimitives.ReadUInt32LittleEndian(hash);
    }

    public static bool IsFemale(uint seed) => (seed & 1) == 1;

    public static bool IsCitizenId(string? id) => id != null && id.StartsWith(IdPrefix, StringComparison.Ordinal) && id.Length > IdPrefix.Length;

    public static PolisFaction FactionOfTrade(string trade) => trade switch
    {
        "farmer" or "herder" or "baker" or "miller" => PolisFaction.Farmers,
        "potter" or "weaver" or "spinner" or "mason" or "carpenter" or "cobbler" => PolisFaction.Artisans,
        PolisTrades.Merchant or "fisher" => PolisFaction.Merchants,
        _ => PolisFaction.Elders
    };

    public static int HeadCount(PolisPlotState plot)
    {
        if (!plot.IsStanding || !plot.Kind.HasValue) return 0;
        var spec = PolisBuildings.SpecOf(plot.Kind.Value);
        var baseCap = spec.HousingCapacity + Math.Max(0, plot.Level - 1);
        if (plot.Condition == PolisPlotCondition.Damaged) baseCap = Math.Max(1, baseCap - 1);
        return Math.Clamp(baseCap, 1, MaxPerDwelling);
    }

    public static IReadOnlyList<PolisCitizen> Derive(PolisSaveDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        // V2 真实活体居民驱动：所有市民严格来源于 Map.LivingCitizens（开局 2 间完好住宅的 6 名幸存者），姓名 ≤ 4 字
        if (doc.Map?.LivingCitizens is { Count: > 0 } living)
        {
            var bldById = doc.Map.Buildings.ToDictionary(b => b.Id, StringComparer.Ordinal);
            var list = new List<PolisCitizen>(living.Count);
            for (var i = 0; i < living.Count; i++)
            {
                var lc = living[i];
                bldById.TryGetValue(lc.HomeBuildingId, out var home);
                var trade = MapRoleToTrade(lc.Role);
                list.Add(new PolisCitizen(
                    Id: lc.Id,
                    Seed: lc.Seed,
                    Female: lc.Female,
                    Age: lc.Age,
                    Trade: trade,
                    Home: "b:" + lc.HomeBuildingId,
                    PlotId: lc.HomeBuildingId,
                    HomeName: home?.CustomName ?? "幸存民居",
                    BuildingKind: PolisBuildingKind.House,
                    PlotX: (int)Math.Round((home?.X ?? -16.0) / 18.0),
                    PlotZ: (int)Math.Round((home?.Z ?? -12.0) / 18.0),
                    Index: i,
                    DwellingOrder: i,
                    OnStreet: i < StreetCap,
                    NightOwl: ((lc.Seed >> 17) % NightOwlOneIn) == 0,
                    Faction: lc.Faction,
                    NameIndex: i,
                    NameRound: 0,
                    WorkSlot: null,
                    ExplicitName: PolisNameCatalog.EnforceLimit(lc.Name)));
            }
            return list;
        }

        var raw = new List<PolisCitizen>();
        var worldKey = $"{doc.SlotId}:{doc.Seed}";

        foreach (var plot in doc.Plots.OrderBy(p => p.Order))
        {
            if (!plot.IsStanding || !plot.Kind.HasValue) continue;
            var kind = plot.Kind.Value;
            var spec = PolisBuildings.SpecOf(kind);
            var count = HeadCount(plot);
            var homeName = !string.IsNullOrWhiteSpace(plot.CustomName) ? plot.CustomName! : spec.ZhName;

            for (var i = 0; i < count; i++)
            {
                var key = $"polis-citizen\n{worldKey}\n{plot.PlotId}\n{i}";
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
                var seed = BinaryPrimitives.ReadUInt32LittleEndian(hash);
                var id = $"{IdPrefix}{Convert.ToHexString(hash[..6]).ToLowerInvariant()}";
                var ageRoll = (int)((seed >> 12) % 10);
                var age = ageRoll < 3 ? PolisCitizenAge.Young : ageRoll < 8 ? PolisCitizenAge.Adult : PolisCitizenAge.Old;
                var trade = PolisTrades.Pick(seed, kind);

                raw.Add(new PolisCitizen(
                    Id: id,
                    Seed: seed,
                    Female: IsFemale(seed),
                    Age: age,
                    Trade: trade,
                    Home: "b:" + plot.PlotId,
                    PlotId: plot.PlotId,
                    HomeName: homeName,
                    BuildingKind: kind,
                    PlotX: plot.X,
                    PlotZ: plot.Z,
                    Index: i,
                    DwellingOrder: plot.Order,
                    OnStreet: false,
                    NightOwl: false,
                    Faction: FactionOfTrade(trade)));
            }
        }

        if (raw.Count == 0) return raw;

        // Round-robin over buildings so every building shows citizens on the street
        var byPlot = raw.GroupBy(c => c.PlotId, StringComparer.Ordinal)
            .Select(g => new Queue<PolisCitizen>(g.OrderBy(c => c.Index)))
            .ToList();
        var streetIds = new HashSet<string>(StringComparer.Ordinal);
        while (streetIds.Count < StreetCap && byPlot.Any(q => q.Count > 0))
        {
            foreach (var q in byPlot)
            {
                if (streetIds.Count >= StreetCap) break;
                if (q.Count > 0) streetIds.Add(q.Dequeue().Id);
            }
        }

        var owls = 0;
        var settled = raw.Select(c =>
        {
            var onStreet = streetIds.Contains(c.Id);
            var nightOwl = onStreet && owls < MaxNightOwls && ((c.Seed >> 17) % NightOwlOneIn) == 0;
            if (nightOwl) owls++;
            return c with { OnStreet = onStreet, NightOwl = nightOwl };
        }).ToList();

        settled = GuaranteeTrades(settled);
        settled = CapTrades(settled);
        settled = AssignNames(settled);
        return settled;
    }

    private static string MapRoleToTrade(string role) => role switch
    {
        "farmer" => "farmer",
        "fisher" => "fisher",
        "woodcutter" => "carpenter",
        "mason" => "mason",
        "miner" => "mason",
        "artisan" => "potter",
        "hauler" => PolisTrades.Merchant,
        "guard" or "archer" or "sailor" => "mason",
        _ => "farmer"
    };

    public static IReadOnlyList<PolisGuardUnit> DeriveGuards(PolisSaveDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var v2Patrols = 0;
        var v2Archers = 0;
        if (doc.Map != null)
        {
            v2Patrols += doc.Map.LivingCitizens.Count(c => c.Role == "guard" && c.DetainedUntilDay <= doc.Day);
            v2Archers += doc.Map.LivingCitizens.Count(c => c.Role == "archer" && c.DetainedUntilDay <= doc.Day);
            foreach (var b in doc.Map.Buildings.Where(b => b.IsOperational))
            {
                if (b.Type == PolisBuildingType.Barracks) { v2Patrols += 2 * b.Level; v2Archers += b.Level; }
                else if (b.Type == PolisBuildingType.GuardPost) { v2Patrols += 2 * b.Level; }
                else if (b.Type == PolisBuildingType.ArcheryRange) { v2Archers += 2 * b.Level; }
            }
        }
        var patrols = Math.Max(1, v2Patrols); // 至少 1 名幸存守卫维持秩序
        var archers = Math.Max(1, v2Archers); // 至少 1 名城头瞭望弓手
        if (doc.ActiveDecrees.Contains("militia_watch", StringComparer.OrdinalIgnoreCase))
        {
            patrols += 2;
            archers += 2;
        }
        patrols = Math.Min(patrols, 10);
        archers = Math.Min(archers, 10);

        var units = new List<PolisGuardUnit>(patrols + archers);
        string[] patrolNames = { "列奥尼", "泰勒马", "尼基亚", "狄奥多", "克利俄", "菲利波" };
        string[] archerNames = { "菲洛克", "透克罗", "欧律托", "帕里斯", "梅里翁", "阿尔喀" };

        for (var i = 0; i < patrols; i++)
        {
            var angle = i * (Math.PI * 2 / Math.Max(1, patrols));
            units.Add(new PolisGuardUnit(
                Id: $"guard:patrol_{i}",
                Name: patrolNames[i % patrolNames.Length],
                Role: "patrol",
                Seed: SeedOf($"guard-patrol-{doc.Seed}-{i}"),
                StationId: i % 2 == 0 ? "agora_patrol" : "harbor_gate",
                HomeX: Math.Cos(angle) * 10.5,
                HomeZ: Math.Sin(angle) * 8.5));
        }
        for (var i = 0; i < archers; i++)
        {
            var west = i % 2 == 0;
            var offset = (i / 2) * 3.2 - 1.6;
            units.Add(new PolisGuardUnit(
                Id: $"guard:archer_{i}",
                Name: archerNames[i % archerNames.Length],
                Role: "wall_archer",
                Seed: SeedOf($"guard-archer-{doc.Seed}-{i}"),
                StationId: west ? "wall_west" : "wall_east",
                HomeX: (west ? -24.0 : 24.0) + offset,
                HomeZ: -31.0));
        }
        return units;
    }

    public static PolisCensus Census(IReadOnlyList<PolisCitizen> citizens, IReadOnlyList<PolisGuardUnit> guards)
    {
        var street = citizens.Count(c => c.OnStreet);
        var patrols = guards.Count(g => g.Role == "patrol");
        var archers = guards.Count(g => g.Role == "wall_archer");
        return new PolisCensus(citizens.Count, street, citizens.Count - street, patrols, archers);
    }

    private static List<PolisCitizen> GuaranteeTrades(List<PolisCitizen> list)
    {
        var result = list.ToList();
        foreach (var required in GuaranteedTrades)
        {
            if (result.Any(c => c.OnStreet && c.Trade == required)) continue;
            var candidate = result.Where(c => c.OnStreet && c.Trade == PolisTrades.Idle).OrderBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault()
                ?? result.Where(c => c.OnStreet && !GuaranteedTrades.Contains(c.Trade))
                    .GroupBy(c => c.Trade)
                    .OrderByDescending(g => g.Count())
                    .FirstOrDefault()?.OrderBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();
            if (candidate == null) continue;
            var idx = result.FindIndex(c => c.Id == candidate.Id);
            if (idx >= 0) result[idx] = result[idx] with { Trade = required, Faction = FactionOfTrade(required) };
        }
        return result;
    }

    private static List<PolisCitizen> CapTrades(List<PolisCitizen> list)
    {
        var result = list.ToList();
        var capped = new HashSet<string>(PolisTrades.Caps.Keys, StringComparer.Ordinal);
        foreach (var (trade, cap) in PolisTrades.Caps)
        {
            var holders = result.Where(c => c.Trade == trade)
                .OrderByDescending(c => c.OnStreet)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToList();
            for (var i = 0; i < holders.Count; i++)
            {
                var idx = result.FindIndex(c => c.Id == holders[i].Id);
                if (i < cap)
                {
                    result[idx] = result[idx] with { WorkSlot = i };
                }
                else
                {
                    var nextTrade = PolisTrades.Pick(holders[i].Seed, holders[i].BuildingKind, exclude: capped);
                    result[idx] = result[idx] with { Trade = nextTrade, Faction = FactionOfTrade(nextTrade), WorkSlot = null };
                }
            }
        }
        return result;
    }

    private static List<PolisCitizen> AssignNames(List<PolisCitizen> list)
    {
        var usedMale = new Dictionary<int, int>();
        var usedFemale = new Dictionary<int, int>();
        var result = new List<PolisCitizen>(list.Count);
        foreach (var c in list.OrderBy(x => x.DwellingOrder).ThenBy(x => x.Index))
        {
            var used = c.Female ? usedFemale : usedMale;
            var pref = (int)((c.Seed >> 3) % NamesPerSex);
            var stride = (int)(((c.Seed >> 10) % 11) * 2 + 1);
            if (stride % 3 == 0 || stride % 5 == 0) stride = 7;

            var chosen = pref;
            var bestRound = int.MaxValue;
            for (var step = 0; step < NamesPerSex; step++)
            {
                var candidate = (pref + step * stride) % NamesPerSex;
                var count = used.GetValueOrDefault(candidate, 0);
                if (count < bestRound)
                {
                    bestRound = count;
                    chosen = candidate;
                    if (count == 0) break;
                }
            }
            used[chosen] = used.GetValueOrDefault(chosen, 0) + 1;
            result.Add(c with { NameIndex = chosen, NameRound = used[chosen] - 1 });
        }
        return result;
    }

    public static string NameFor(PolisCitizen c, string maleCsv, string femaleCsv, string nthPattern)
    {
        if (!string.IsNullOrWhiteSpace(c.ExplicitName))
            return PolisNameCatalog.EnforceLimit(c.ExplicitName);
        var raw = c.Female ? femaleCsv : maleCsv;
        var names = raw.Split(new[] { '|', '｜', ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) return c.Id;
        var baseName = names[Math.Abs(c.NameIndex) % names.Length];
        return c.NameRound <= 0
            ? baseName
            : string.Format(CultureInfo.CurrentCulture, nthPattern, baseName, c.NameRound + 1);
    }
}
