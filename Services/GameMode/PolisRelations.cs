using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

public enum PolisRelationBand
{
    Hostile,
    Cool,
    Neutral,
    Friendly,
    Close
}

public enum PolisRelationEvent
{
    Chat,
    Overheard,
    CalledOut,
    Refused,
    SentAway,
    Knock,
    Pestered,
    BuildingBuilt,
    DecreeLiked,
    DecreeDisliked,
    MediatedFight,
    Arrested,
    DefendedCity,
    HelpedQuest,
    ShovedOrBrawl
}

public sealed record PolisRelationPerson(
    string Id,
    uint Seed,
    int Temperament,
    string? Building,
    int? PlotX,
    int? PlotZ,
    string? Trade,
    PolisCitizenAge Age,
    PolisPlotCondition? BuildingCondition,
    int CityMorale,
    int? FixedBase = null)
{
    public bool IsResident => Id.StartsWith(PolisIntents.ResidentSpeakerPrefix, StringComparison.Ordinal);
    public bool IsAthena => string.Equals(Id, PolisRelations.AthenaId, StringComparison.Ordinal);
}

public sealed record PolisRelationView(int Score, PolisRelationBand Band, int Patience, bool Opens, bool ComesOut, IReadOnlyList<string> Why);

public sealed record PolisRelationMark(PolisRelationEvent Event, DateTimeOffset At, double Delta);

public sealed record PolisPlayerTie(string Id, double Delta, DateTimeOffset At, IReadOnlyList<PolisRelationMark> Recent);

public sealed record PolisPairTie(string A, string B, double Ab, double Ba, DateTimeOffset At);

/// <summary>存档内独立的人物关系账本（随存档保存，不再全局串城）。</summary>
public sealed record PolisRelationLedger(IReadOnlyList<PolisPlayerTie> You, IReadOnlyList<PolisPairTie> Pairs)
{
    public static PolisRelationLedger Empty { get; } = new(Array.Empty<PolisPlayerTie>(), Array.Empty<PolisPairTie>());
}

/// <summary>纯游戏人物关系推演引擎（NPC→执政官、NPC→NPC、NPC→雅典娜），与工作区彻底解耦。</summary>
public static class PolisRelations
{
    public const int Min = -100;
    public const int Max = 100;
    public const int CloseAt = 60;
    public const int FriendlyAt = 25;
    public const int CoolBelow = -25;
    public const int HostileAt = -60;
    public const double MaxPlayerDelta = 65;
    public const double MaxPairDelta = 35;
    public static readonly TimeSpan HalfLife = TimeSpan.FromDays(30);
    public static readonly TimeSpan PesterWindow = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RefusalWindow = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan IgnoreAfterSentAway = TimeSpan.FromMinutes(3);
    public const int MaxTies = 3;

    public const string AthenaId = "athena";

    public static IReadOnlyList<int> Warmth { get; } = new[] { 12, 0, -6, 8, 4, 20, -12, 14, 4, -6, -15, 8 };
    private static readonly int[] PatienceAdjust = { 0, 0, 0, 0, 1, 1, -1, 0, 1, -1, -1, 0 };
    public static IReadOnlyList<double> Talkativeness { get; } = new[] { 0.8, 0.2, 0.5, 0.9, 0.5, 0.7, 0.4, 0.7, 0.35, 0.6, 0.7, 0.8 };

    public static int ResidentBase(PolisResidentKind kind) => kind switch
    {
        PolisResidentKind.Priestess => 28,
        PolisResidentKind.Librarian => 22,
        PolisResidentKind.Herald => 18,
        PolisResidentKind.Scribe => 16,
        PolisResidentKind.Sailor => 12,
        PolisResidentKind.Painter => 12,
        PolisResidentKind.Surveyor => 10,
        PolisResidentKind.Smith => 8,
        PolisResidentKind.Artisan => 8,
        PolisResidentKind.Accountant => -4,
        _ => 0,
    };

    public static int ResidentAthenaBase(PolisResidentKind kind) => kind switch
    {
        PolisResidentKind.Priestess => 75,
        PolisResidentKind.Herald => 48,
        PolisResidentKind.Librarian => 42,
        PolisResidentKind.Scribe => 36,
        PolisResidentKind.Painter => 32,
        PolisResidentKind.Sailor => 26,
        PolisResidentKind.Surveyor => 25,
        PolisResidentKind.Artisan => 22,
        PolisResidentKind.Smith => 18,
        PolisResidentKind.Accountant => 6,
        _ => 20,
    };

    public static PolisRelationPerson ResidentPerson(PolisResidentKind kind, int cityMorale)
    {
        var slug = PolisResidents.Slug(kind);
        return new PolisRelationPerson(PolisIntents.ResidentSpeakerPrefix + slug, PolisCitizens.SeedOf("resident:" + slug), -1, null, null, null, null,
            PolisResidents.AgeOf(kind), null, cityMorale, ResidentBase(kind));
    }

    public static PolisRelationPerson CitizenPerson(PolisCitizen citizen, PolisPlotCondition condition, int cityMorale)
        => new(citizen.Id, citizen.Seed, PolisTalk.TemperamentIndex(citizen.Seed), citizen.Home,
            citizen.PlotX, citizen.PlotZ, citizen.Trade, citizen.Age, condition, cityMorale);

    public static PolisRelationBand BandOf(int score) => score >= CloseAt ? PolisRelationBand.Close
        : score >= FriendlyAt ? PolisRelationBand.Friendly
        : score > CoolBelow ? PolisRelationBand.Neutral
        : score > HostileAt ? PolisRelationBand.Cool
        : PolisRelationBand.Hostile;

    public static string BandKey(PolisRelationBand band) => band switch
    {
        PolisRelationBand.Close => "close",
        PolisRelationBand.Friendly => "friendly",
        PolisRelationBand.Neutral => "neutral",
        PolisRelationBand.Cool => "cool",
        _ => "hostile",
    };

    public static double Decayed(double value, DateTimeOffset at, DateTimeOffset now)
    {
        if (Math.Abs(value) < 0.001) return 0;
        var elapsed = (now - at).TotalDays;
        if (elapsed <= 0) return value;
        return value * Math.Pow(0.5, elapsed / HalfLife.TotalDays);
    }

    public static (int Score, IReadOnlyList<string> Why) BaseToYou(PolisRelationPerson p)
    {
        if (p.FixedBase is { } fb)
        {
            var moraleShift = (p.CityMorale - 55) / 5;
            return (Math.Clamp(fb + moraleShift, Min, Max), new[] { moraleShift >= 0 ? "civic_harmony" : "civic_unrest" });
        }

        var parts = new List<(string Key, int Value)>();
        var warmth = p.Temperament >= 0 && p.Temperament < Warmth.Count ? Warmth[p.Temperament] : 0;
        if (warmth != 0) parts.Add((warmth > 0 ? "warm_temper" : "prickly_temper", warmth));

        var moraleAdj = Math.Clamp((p.CityMorale - 50) / 3, -16, 18);
        if (Math.Abs(moraleAdj) >= 4) parts.Add((moraleAdj > 0 ? "prosperous_city" : "hard_times", moraleAdj));

        if (p.BuildingCondition == PolisPlotCondition.Healthy) parts.Add(("well_kept_home", 6));
        else if (p.BuildingCondition == PolisPlotCondition.Damaged) parts.Add(("damaged_home", -12));

        if (p.Trade == PolisTrades.Idle) parts.Add(("idle_grumble", -6));

        var personal = (int)((p.Seed >> 6) % 13) - 6;
        var total = Math.Clamp(warmth + moraleAdj + (p.BuildingCondition == PolisPlotCondition.Healthy ? 6 : p.BuildingCondition == PolisPlotCondition.Damaged ? -12 : 0) + (p.Trade == PolisTrades.Idle ? -6 : 0) + personal, Min, Max);
        var why = parts.OrderByDescending(x => Math.Abs(x.Value)).Take(2).Select(x => x.Key).ToList();
        return (total, why);
    }

    public static PolisRelationView ToYou(PolisRelationPerson p, PolisRelationLedger ledger, DateTimeOffset now)
    {
        var (baseScore, baseWhy) = BaseToYou(p);
        var tie = ledger.You.FirstOrDefault(t => string.Equals(t.Id, p.Id, StringComparison.Ordinal));
        var delta = tie == null ? 0 : Decayed(tie.Delta, tie.At, now);
        var score = Math.Clamp((int)Math.Round(baseScore + delta), Min, Max);
        var band = BandOf(score);

        var basePatience = band switch
        {
            PolisRelationBand.Close => 5,
            PolisRelationBand.Friendly => 4,
            PolisRelationBand.Neutral => 3,
            PolisRelationBand.Cool => 2,
            _ => 1
        };
        var temperAdj = p.Temperament >= 0 && p.Temperament < PatienceAdjust.Length ? PatienceAdjust[p.Temperament] : 0;
        var patience = Math.Clamp(basePatience + temperAdj, 1, 5);

        var why = new List<string>(baseWhy);
        if (Math.Abs(delta) >= 6)
        {
            why.Insert(0, delta > 0 ? "fond_memories" : "past_friction");
            if (why.Count > 2) why = why.Take(2).ToList();
        }
        return new PolisRelationView(score, band, patience, Opens: score > CoolBelow, ComesOut: score >= FriendlyAt, why);
    }

    public static (int Score, IReadOnlyList<string> Why) ToAthena(PolisRelationPerson p, PolisRelationLedger ledger, DateTimeOffset now)
    {
        int baseScore;
        if (p.IsResident && PolisResidents.TryParse(p.Id[PolisIntents.ResidentSpeakerPrefix.Length..], out var rk))
        {
            baseScore = ResidentAthenaBase(rk);
        }
        else
        {
            var piety = (int)((p.Seed >> 14) % 71) - 35;
            var warmth = p.Temperament >= 0 && p.Temperament < Warmth.Count ? Warmth[p.Temperament] / 2 : 0;
            var tradeBias = p.Trade switch
            {
                "musician" or "potter" or "weaver" => 10,
                PolisTrades.Idle or PolisTrades.Merchant => -10,
                _ => 0
            };
            var ageBias = p.Age switch { PolisCitizenAge.Old => 10, PolisCitizenAge.Young => -6, _ => 0 };
            baseScore = Math.Clamp(piety + warmth + tradeBias + ageBias, Min, Max);
        }
        var pair = FindPair(ledger, p.Id, AthenaId);
        var extra = pair == null ? 0 : Decayed(string.Equals(pair.A, p.Id, StringComparison.Ordinal) ? pair.Ab : pair.Ba, pair.At, now);
        var score = Math.Clamp((int)Math.Round(baseScore + extra), Min, Max);
        var why = new[] { score >= FriendlyAt ? "reveres_athena" : score <= CoolBelow ? "defiant_to_athena" : "neutral_to_athena" };
        return (score, why);
    }

    public static int Between(PolisRelationPerson a, PolisRelationPerson b, PolisRelationLedger ledger, DateTimeOffset now)
    {
        if (string.Equals(a.Id, b.Id, StringComparison.Ordinal)) return 0;
        var baseScore = 0;
        if (!string.IsNullOrEmpty(a.Building) && a.Building == b.Building) baseScore += 28;
        else if (a.PlotX.HasValue && b.PlotX.HasValue && Math.Abs(a.PlotX.Value - b.PlotX.Value) + Math.Abs(a.PlotZ!.Value - b.PlotZ!.Value) == 1) baseScore += 8;
        if (!string.IsNullOrEmpty(a.Trade) && a.Trade == b.Trade) baseScore += 6;

        // Symmetric chemistry -35..+35 (gives natural friends & rivals who may shove/brawl!)
        var lo = string.CompareOrdinal(a.Id, b.Id) < 0 ? a.Seed : b.Seed;
        var hi = string.CompareOrdinal(a.Id, b.Id) < 0 ? b.Seed : a.Seed;
        var chemHash = PolisCitizens.SeedOf($"{lo}:{hi}:chem");
        baseScore += (int)(chemHash % 71) - 35;

        baseScore -= Math.Abs((int)a.Age - (int)b.Age) * 5;
        if (a.Temperament >= 0 && a.Temperament < Warmth.Count) baseScore += Warmth[a.Temperament] / 2;

        var pair = FindPair(ledger, a.Id, b.Id);
        var delta = pair == null ? 0 : Decayed(string.Equals(pair.A, a.Id, StringComparison.Ordinal) ? pair.Ab : pair.Ba, pair.At, now);
        return Math.Clamp((int)Math.Round(baseScore + delta), Min, Max);
    }

    public static PolisRelationLedger RecordPlayerEvent(PolisRelationLedger ledger, string id, PolisRelationEvent ev, DateTimeOffset now, double? customDelta = null)
    {
        var existing = ledger.You.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        var current = existing == null ? 0 : Decayed(existing.Delta, existing.At, now);
        var recent = (existing?.Recent ?? Array.Empty<PolisRelationMark>()).Where(m => now - m.At <= TimeSpan.FromHours(1)).ToList();

        var delta = customDelta ?? ev switch
        {
            PolisRelationEvent.Chat => recent.Where(m => m.Event == PolisRelationEvent.Chat).Sum(m => m.Delta) >= 8 ? 0 : 2,
            PolisRelationEvent.Overheard => recent.Where(m => m.Event == PolisRelationEvent.Overheard).Sum(m => m.Delta) >= 3 ? 0 : 1,
            PolisRelationEvent.CalledOut => 1,
            PolisRelationEvent.SentAway => -4,
            PolisRelationEvent.Pestered => -3,
            PolisRelationEvent.BuildingBuilt => 4,
            PolisRelationEvent.DecreeLiked => 6,
            PolisRelationEvent.DecreeDisliked => -6,
            PolisRelationEvent.MediatedFight => 5,
            PolisRelationEvent.Arrested => -14,
            PolisRelationEvent.DefendedCity => 8,
            PolisRelationEvent.HelpedQuest => 10,
            _ => 0
        };

        var next = Math.Clamp(current + delta, -MaxPlayerDelta, MaxPlayerDelta);
        recent.Add(new PolisRelationMark(ev, now, delta));
        var updated = new PolisPlayerTie(id, next, now, recent);
        var list = ledger.You.Where(t => !string.Equals(t.Id, id, StringComparison.Ordinal)).Append(updated).ToList();
        return ledger with { You = list };
    }

    public static PolisRelationLedger RecordPairDelta(PolisRelationLedger ledger, string idA, string idB, double deltaAb, double deltaBa, DateTimeOffset now)
    {
        if (string.Equals(idA, idB, StringComparison.Ordinal)) return ledger;
        var swap = string.CompareOrdinal(idA, idB) > 0;
        var a = swap ? idB : idA;
        var b = swap ? idA : idB;
        var dAb = swap ? deltaBa : deltaAb;
        var dBa = swap ? deltaAb : deltaBa;

        var existing = FindPair(ledger, a, b);
        var curAb = existing == null ? 0 : Decayed(existing.Ab, existing.At, now);
        var curBa = existing == null ? 0 : Decayed(existing.Ba, existing.At, now);
        var updated = new PolisPairTie(a, b, Math.Clamp(curAb + dAb, -MaxPairDelta, MaxPairDelta), Math.Clamp(curBa + dBa, -MaxPairDelta, MaxPairDelta), now);
        var pairs = ledger.Pairs.Where(p => !(string.Equals(p.A, a, StringComparison.Ordinal) && string.Equals(p.B, b, StringComparison.Ordinal))).Append(updated).ToList();
        return ledger with { Pairs = pairs };
    }

    public static bool IsPestering(PolisRelationLedger ledger, string id, DateTimeOffset now)
    {
        var tie = ledger.You.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (tie == null) return false;
        var recentRefusal = tie.Recent.Any(m => m.Event is PolisRelationEvent.Refused or PolisRelationEvent.SentAway && now - m.At <= RefusalWindow);
        if (recentRefusal) return true;
        return tie.Recent.Count(m => m.Event == PolisRelationEvent.Knock && now - m.At <= PesterWindow) >= 2;
    }

    public static bool IsIgnoring(PolisRelationLedger ledger, string id, DateTimeOffset now)
    {
        var tie = ledger.You.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        return tie != null && tie.Recent.Any(m => m.Event == PolisRelationEvent.SentAway && now - m.At <= IgnoreAfterSentAway);
    }

    private static PolisPairTie? FindPair(PolisRelationLedger ledger, string id1, string id2)
    {
        var a = string.CompareOrdinal(id1, id2) < 0 ? id1 : id2;
        var b = string.CompareOrdinal(id1, id2) < 0 ? id2 : id1;
        return ledger.Pairs.FirstOrDefault(p => string.Equals(p.A, a, StringComparison.Ordinal) && string.Equals(p.B, b, StringComparison.Ordinal));
    }
}
