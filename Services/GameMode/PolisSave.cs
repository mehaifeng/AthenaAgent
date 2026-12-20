using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Athena.UI.Services.GameMode;

/// <summary>玩家在城邦中的位置与镜头缩放。</summary>
public sealed record PolisPlayerProgress(double X, double Z, double? Zoom);

/// <summary>
/// 独立城邦游戏的完整存档文档（Schema v5，每个存档槽独立一份 <c>world.json</c>）：
/// 彻底移除辩论与开场播片，旧版（v1–v4）或损坏存档在大厅标记为文件损坏且仅允许删除。
/// 与工作区及聊天会话彻底零耦合。
/// </summary>
public sealed record PolisSaveDocument
{
    public const int CurrentSchemaVersion = 5;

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
    public int LastPolicyDay { get; init; } = 0;

    // 城邦治理与经济状态（V2 空间世界 + 严格物理仓储 + 政治点数）
    public PolisResources Resources { get; init; } = PolisResources.Starter;
    public int PoliticalPower { get; init; } = 24;
    public string CameraMode { get; init; } = "strategy";
    public string MilitaryStance { get; init; } = "patrol"; // patrol | alert | sortie
    public PolisWorldMapV2 Map { get; init; } = PolisStarterWorld.CreateFloodedStarter("default", 104729);
    public IReadOnlyList<PolisWarship> Fleet { get; init; } = Array.Empty<PolisWarship>();
    public PolisSiegeBattle? ActiveSiege { get; init; }
    public IReadOnlyList<PolisPlotState> Plots { get; init; } = Array.Empty<PolisPlotState>();
    public IReadOnlyList<string> ActiveDecrees { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<PolisFaction, int> Factions { get; init; } = DefaultFactions();
    public PolisMerchantShip MerchantShip { get; init; } = new(false, "米利都商船", 0, 0, 18, 6, 8, 10);

    // 剧情、引导、动态事件、流言与冲突
    public PolisOnboardingState Onboarding { get; init; } = new();
    public PolisStoryState Story { get; init; } = new();
    public IReadOnlyList<PolisWorldEvent> Events { get; init; } = Array.Empty<PolisWorldEvent>();
    public IReadOnlyList<PolisRumor> Rumors { get; init; } = Array.Empty<PolisRumor>();
    public IReadOnlyList<PolisConflictIncident> Conflicts { get; init; } = Array.Empty<PolisConflictIncident>();

    // NPC 持久记忆与关系账本（全部按存档独立隔离）
    public IReadOnlyList<PolisCitizenMemory> CitizenMemories { get; init; } = Array.Empty<PolisCitizenMemory>();
    public PolisRelationLedger Relations { get; init; } = PolisRelationLedger.Empty;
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
        var actualSeed = seed == 0 ? 104729 : seed;
        var map = PolisStarterWorld.CreateFloodedStarter(slotId, actualSeed);
        var starterResources = PolisMapMutations.ComputeResourcesFromMap(map, morale: 58, renown: 10, defense: 18);
        return new PolisSaveDocument
        {
            SlotId = slotId,
            CityName = cleanName,
            Seed = actualSeed,
            CreatedAt = now,
            LastPlayedAt = now,
            Day = 1,
            HourOfDay = 8.2,
            Season = PolisSeason.Spring,
            Weather = PolisWeather.Clear,
            Resources = starterResources,
            PoliticalPower = 24,
            CameraMode = "strategy",
            Map = map,
            Plots = PolisBuildings.CreateStarterPlots(),
            ActiveDecrees = Array.Empty<string>(),
            Factions = DefaultFactions(),
            Onboarding = new PolisOnboardingState(Step: 0, Completed: false),
            Story = new PolisStoryState(
                Act: 1,
                CompletedMilestones: Array.Empty<string>(),
                EndingUnlocked: false,
                EndlessMode: false,
                Ethos: "Balanced",
                Chronicle: new[]
                {
                    new PolisChronicleEntry(1, PolisSeason.Spring, "洪灾余生", $"洪水退去后的「{cleanName}」一片狼藉，唯有残存的幸存者守望着这座滨海古城，等待执政官率众重建。")
                }),
            Player = new PolisPlayerProgress(0, 14.0, 0.65)
        };
    }
}

/// <summary>多存档槽大厅展示用的轻量摘要（损坏或旧版存档标为 <see cref="IsCorrupted"/> = true，仅允许删除）。</summary>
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
    DateTimeOffset LastPlayedAt,
    int SchemaVersion = PolisSaveDocument.CurrentSchemaVersion,
    bool IsCorrupted = false,
    string? CorruptReason = null)
{
    [JsonIgnore]
    public bool CanLoad => !IsCorrupted;
}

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
        => JsonSerializer.Serialize(meta with { SchemaVersion = PolisSaveDocument.CurrentSchemaVersion, IsCorrupted = false, CorruptReason = null }, JsonOptions)
               .Replace("\r\n", "\n") + "\n";

    /// <summary>严格校验 Schema v5；凡旧版（&lt;5）、未来版本（&gt;5）或结构损坏均返回 null。</summary>
    public static PolisSaveDocument? Parse(string json)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<PolisSaveDocument>(json, JsonOptions);
            if (doc == null || string.IsNullOrWhiteSpace(doc.SlotId) || doc.SchemaVersion != PolisSaveDocument.CurrentSchemaVersion || doc.Map == null)
                return null;
            return doc with
            {
                PoliticalPower = Math.Clamp(doc.PoliticalPower, 0, 500),
                CameraMode = string.Equals(doc.CameraMode, "avatar", StringComparison.OrdinalIgnoreCase) ? "avatar" : "strategy",
                MilitaryStance = doc.MilitaryStance is "alert" or "sortie" ? doc.MilitaryStance : "patrol",
                Fleet = doc.Fleet ?? Array.Empty<PolisWarship>(),
                Plots = doc.Plots is { Count: > 0 } ? doc.Plots : PolisBuildings.CreateStarterPlots(),
                Resources = (doc.Resources ?? PolisResources.Starter).Clamp(),
                Factions = doc.Factions is { Count: > 0 } ? doc.Factions : PolisSaveDocument.DefaultFactions(),
                ActiveDecrees = doc.ActiveDecrees ?? Array.Empty<string>(),
                Events = doc.Events ?? Array.Empty<PolisWorldEvent>(),
                Rumors = doc.Rumors ?? Array.Empty<PolisRumor>(),
                Conflicts = doc.Conflicts ?? Array.Empty<PolisConflictIncident>(),
                CitizenMemories = doc.CitizenMemories ?? Array.Empty<PolisCitizenMemory>(),
                Relations = doc.Relations ?? PolisRelationLedger.Empty,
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
        doc.LastPlayedAt,
        SchemaVersion: PolisSaveDocument.CurrentSchemaVersion,
        IsCorrupted: false,
        CorruptReason: null);

    public static PolisSaveSlotMeta BuildCorruptedMeta(string slotId, string? cityName, DateTimeOffset createdAt, DateTimeOffset lastPlayedAt, int detectedVersion = 0) => new(
        SlotId: slotId,
        CityName: string.IsNullOrWhiteSpace(cityName) ? slotId : cityName.Trim(),
        Day: 0,
        Season: PolisSeason.Spring,
        Act: 0,
        Population: 0,
        Silver: 0,
        Morale: 0,
        CreatedAt: createdAt,
        LastPlayedAt: lastPlayedAt,
        SchemaVersion: detectedVersion,
        IsCorrupted: true,
        CorruptReason: "存档文件已损坏，无法载入，只能删除。");
}
