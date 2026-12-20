using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Athena.UI.Services.GameMode;

/// <summary>玩家在城邦中的位置与镜头缩放。</summary>
public sealed record PolisPlayerProgress(double X, double Z, double? Zoom);

/// <summary>一场公民大会 / 辩论的战绩记录（按存档槽位独立存储）。</summary>
public sealed record PolisContestRecord(
    string Id,
    DateTimeOffset At,
    int Day,
    string Motion,
    string? DecreeId,
    int VotesForYou,
    int VotesForAthena,
    string Winner,
    string Reason);

/// <summary>
/// 独立城邦游戏的完整存档文档（Schema v4，每个存档槽独立一份 <c>world.json</c>）：
/// 包含城邦名称、种子、历法天气、资源、地块建造、法令、派系、主线/编年史、动态事件、流言、市民记忆、关系账本与辩论战绩。
/// 与工作区及聊天会话彻底零耦合。
/// </summary>
public sealed record PolisSaveDocument
{
    public const int CurrentSchemaVersion = 4;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string SlotId { get; init; }
    public required string CityName { get; init; }
    public int Seed { get; init; } = 104729;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastPlayedAt { get; init; } = DateTimeOffset.UtcNow;

    // 独立城邦时钟、四季与气候（彻底解绑系统深浅主题）
    public int Day { get; init; } = 1;
    public double HourOfDay { get; init; } = 8.5;
    public PolisSeason Season { get; init; } = PolisSeason.Spring;
    public PolisWeather Weather { get; init; } = PolisWeather.Clear;
    public int LastAssemblyDay { get; init; } = 0;

    // 城邦治理与经济状态
    public PolisResources Resources { get; init; } = PolisResources.Starter;
    public IReadOnlyList<PolisPlotState> Plots { get; init; } = Array.Empty<PolisPlotState>();
    public IReadOnlyList<string> ActiveDecrees { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<PolisFaction, int> Factions { get; init; } = DefaultFactions();
    public PolisMerchantShip MerchantShip { get; init; } = new(false, "米利都商船", 0, 0, 18, 6, 8, 10);

    // 剧情、新手引导、动态事件、流言与街头冲突
    public PolisOnboardingState Onboarding { get; init; } = new();
    public PolisStoryState Story { get; init; } = new();
    public IReadOnlyList<PolisWorldEvent> Events { get; init; } = Array.Empty<PolisWorldEvent>();
    public IReadOnlyList<PolisRumor> Rumors { get; init; } = Array.Empty<PolisRumor>();
    public IReadOnlyList<PolisConflictIncident> Conflicts { get; init; } = Array.Empty<PolisConflictIncident>();

    // NPC 持久记忆、关系账本与辩论战绩（全部按存档独立隔离）
    public IReadOnlyList<PolisCitizenMemory> CitizenMemories { get; init; } = Array.Empty<PolisCitizenMemory>();
    public PolisRelationLedger Relations { get; init; } = PolisRelationLedger.Empty;
    public IReadOnlyList<PolisContestRecord> Debates { get; init; } = Array.Empty<PolisContestRecord>();
    public IReadOnlyList<string> MetResidents { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, int> DetainedUntilDay { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, int> PropCooldownDay { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    public PolisPlayerProgress? Player { get; init; }

    public static IReadOnlyDictionary<PolisFaction, int> DefaultFactions() => new Dictionary<PolisFaction, int>
    {
        [PolisFaction.Farmers] = 10,
        [PolisFaction.Artisans] = 10,
        [PolisFaction.Merchants] = 5,
        [PolisFaction.Elders] = 15,
    };

    public static PolisSaveDocument CreateNew(string slotId, string cityName, int seed, DateTimeOffset now)
    {
        var cleanName = string.IsNullOrWhiteSpace(cityName) ? "艾吉翁" : cityName.Trim();
        if (cleanName.Length > 24) cleanName = cleanName[..24];
        return new PolisSaveDocument
        {
            SlotId = slotId,
            CityName = cleanName,
            Seed = seed == 0 ? 104729 : seed,
            CreatedAt = now,
            LastPlayedAt = now,
            Day = 1,
            HourOfDay = 8.2,
            Season = PolisSeason.Spring,
            Weather = PolisWeather.Clear,
            Resources = PolisResources.Starter,
            Plots = PolisBuildings.CreateStarterPlots(),
            ActiveDecrees = Array.Empty<string>(),
            Factions = DefaultFactions(),
            Onboarding = new PolisOnboardingState(IntroCompleted: false, Step: 0, Completed: false),
            Story = new PolisStoryState(
                Act: 1,
                CompletedMilestones: Array.Empty<string>(),
                EndingUnlocked: false,
                EndlessMode: false,
                Ethos: "Balanced",
                Chronicle: new[]
                {
                    new PolisChronicleEntry(1, PolisSeason.Spring, "登岸立城", $"新任执政官乘船抵达灾后残破的「{cleanName}」，雅典娜在港口灯塔下相迎。")
                }),
            Player = new PolisPlayerProgress(0, 17.5, 1.35)
        };
    }
}

/// <summary>多存档槽大厅展示用的轻量摘要。</summary>
public sealed record PolisSaveSlotMeta(
    string SlotId,
    string CityName,
    int Day,
    PolisSeason Season,
    int Act,
    int Population,
    int Silver,
    int Morale,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastPlayedAt);

public static class PolisSaveFormat
{
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string Serialize(PolisSaveDocument doc)
        => JsonSerializer.Serialize(doc with { SchemaVersion = PolisSaveDocument.CurrentSchemaVersion }, JsonOptions)
               .Replace("\r\n", "\n") + "\n";

    public static string SerializeMeta(PolisSaveSlotMeta meta)
        => JsonSerializer.Serialize(meta, JsonOptions).Replace("\r\n", "\n") + "\n";

    public static PolisSaveDocument? Parse(string json)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<PolisSaveDocument>(json, JsonOptions);
            if (doc == null || string.IsNullOrWhiteSpace(doc.SlotId) || doc.SchemaVersion > PolisSaveDocument.CurrentSchemaVersion)
                return null;
            return doc with
            {
                Plots = doc.Plots is { Count: > 0 } ? doc.Plots : PolisBuildings.CreateStarterPlots(),
                Resources = (doc.Resources ?? PolisResources.Starter).Clamp(),
                Factions = doc.Factions is { Count: > 0 } ? doc.Factions : PolisSaveDocument.DefaultFactions(),
                ActiveDecrees = doc.ActiveDecrees ?? Array.Empty<string>(),
                Events = doc.Events ?? Array.Empty<PolisWorldEvent>(),
                Rumors = doc.Rumors ?? Array.Empty<PolisRumor>(),
                Conflicts = doc.Conflicts ?? Array.Empty<PolisConflictIncident>(),
                CitizenMemories = doc.CitizenMemories ?? Array.Empty<PolisCitizenMemory>(),
                Relations = doc.Relations ?? PolisRelationLedger.Empty,
                Debates = doc.Debates ?? Array.Empty<PolisContestRecord>(),
                MetResidents = doc.MetResidents ?? Array.Empty<string>(),
                DetainedUntilDay = doc.DetainedUntilDay ?? new Dictionary<string, int>(StringComparer.Ordinal),
                PropCooldownDay = doc.PropCooldownDay ?? new Dictionary<string, int>(StringComparer.Ordinal),
                Onboarding = doc.Onboarding ?? new PolisOnboardingState(),
                Story = doc.Story ?? new PolisStoryState()
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PolisSaveSlotMeta BuildMeta(PolisSaveDocument doc, int population) => new(
        doc.SlotId,
        doc.CityName,
        doc.Day,
        doc.Season,
        doc.Story.Act,
        population,
        doc.Resources.Silver,
        doc.Resources.Morale,
        doc.CreatedAt,
        doc.LastPlayedAt);
}
