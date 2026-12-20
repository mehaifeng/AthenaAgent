using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// 网页 → C# 的纯游戏意图封闭集合（彻底不含任何文件、工作区、会话或工具审批意图）。
/// </summary>
public enum PolisIntentType
{
    Ready,
    Failed,
    SavePlayer,
    OpenSettings,
    SaveSettings,
    OpenAppProviders,
    OpenSaves,
    OpenPortal,
    SetTimeScale,
    OnboardingAdvance,
    Chat,
    AthenaChat,
    AmbientChat,
    Chorus,
    Knock,
    CallOut,
    MeetResident,
    ClearRuin,
    BuildPlot,
    UpgradePlot,
    RepairPlot,
    EnactDecree,
    TradeShip,
    InteractProp,
    ResolveEvent,
    ResolveConflict,
    RallyDefense,
    EnterEndless,
    RequestChronicle,
    PlaceBuilding,
    DemolishBuilding,
    UpgradeBuilding,
    RepairBuilding,
    PaintRoads,
    RemoveRoads,
    DrainFlood,
    SetCameraMode,
    RepairWall,
    UpgradeWall,
    ToggleWallGate,
    EnactPolicy,
    RepealPolicy,
    BuildWarship,
    SetMilitaryStance
}

public sealed record PolisSettingsUpdatePayload(
    string FastProviderId,
    string FastModel,
    int FastMaxConcurrency,
    string NarrativeProviderId,
    string NarrativeModel,
    double DefaultTimeScale,
    string? AiAutonomyLevel = null,
    string? Difficulty = null,
    string? GraphicsQuality = null,
    string? DefaultCameraMode = null);

public sealed record PolisIntent(PolisIntentType Type)
{
    public string? Text { get; init; }
    public string? Reason { get; init; }
    public string? Detail { get; init; }
    public double? X { get; init; }
    public double? Z { get; init; }
    public double? Zoom { get; init; }
    public double? TimeScale { get; init; }
    public string? TargetId { get; init; }
    public string? SecondaryId { get; init; }
    public PolisResidentKind? Resident { get; init; }
    public PolisBuildingKind? BuildingKind { get; init; }
    public PolisBuildingType? BuildingTypeV2 { get; init; }
    public int? RotationDeg { get; init; }
    public PolisRoadKind? RoadKind { get; init; }
    public IReadOnlyList<(int GX, int GZ)>? RoadTiles { get; init; }
    public string? CameraMode { get; init; }
    public bool Overheard { get; init; }
    public bool ThroughDoor { get; init; }
    public IReadOnlyList<string>? Speakers { get; init; }
    public IReadOnlyDictionary<string, (string? Where, string? Doing)>? States { get; init; }
    public PolisSettingsUpdatePayload? Settings { get; init; }
}

public sealed record PolisIntentContext(
    IReadOnlySet<string> KnownCitizenIds,
    IReadOnlySet<string> KnownResidentIds,
    IReadOnlySet<string> KnownPlotIds,
    IReadOnlySet<string> KnownEventIds,
    IReadOnlySet<string> KnownConflictIds,
    IReadOnlySet<string>? KnownBuildingIds = null,
    IReadOnlySet<string>? KnownPuddleIds = null,
    IReadOnlySet<string>? KnownWallIds = null);

public sealed record PolisIntentResult(PolisIntent? Intent, string? Rejection)
{
    public bool Accepted => Intent != null;
    public static PolisIntentResult Reject(string reason) => new(null, reason);
}

public static class PolisIntents
{
    public const string ResidentSpeakerPrefix = "resident:";
    public const int MaxKnockHeard = 12;
    public const int MaxChatChars = 300;

    public static IReadOnlyList<string> TypeNames { get; } = new[]
    {
        "ready", "failed", "save-player", "open-settings", "save-settings", "open-app-providers", "open-saves", "open-portal",
        "set-time-scale", "onboarding-advance",
        "chat", "athena-chat", "ambient-chat", "chorus", "knock", "call-out", "meet-resident",
        "clear-ruin", "build-plot", "upgrade-plot", "repair-plot",
        "enact-decree", "trade-ship", "interact-prop", "resolve-event",
        "resolve-conflict", "rally-defense", "enter-endless", "request-chronicle",
        "place-building", "demolish-building", "upgrade-building", "repair-building",
        "paint-roads", "remove-roads", "drain-flood", "set-camera-mode",
        "repair-wall", "upgrade-wall", "toggle-wall-gate",
        "enact-policy", "repeal-policy",
        "build-warship", "set-military-stance"
    };

    public static PolisIntentResult Validate(string rawJson, PolisIntentContext ctx)
    {
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson.Length > 32_768)
            return PolisIntentResult.Reject("empty or oversized payload");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(rawJson); }
        catch (JsonException) { return PolisIntentResult.Reject("invalid json"); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return PolisIntentResult.Reject("not an object");
            var type = Str(root, "type");
            if (string.IsNullOrWhiteSpace(type)) return PolisIntentResult.Reject("missing type");

            // 永远明确拒绝一切残留的工作区/审批/文件意图及已废除的辩论/播片意图
            if (type is "approve" or "say" or "draft" or "open-file" or "attach-file" or "select-island" or "select-conversation"
                or "debate-start" or "debate-say" or "debate-end" or "intro-complete")
                return PolisIntentResult.Reject($"forbidden legacy intent '{type}'");

            return type switch
            {
                "ready" => Ok(new PolisIntent(PolisIntentType.Ready)),
                "failed" => Ok(new PolisIntent(PolisIntentType.Failed) { Reason = Clean(Str(root, "reason"), 200), Detail = Clean(Str(root, "detail"), 1000) }),
                "open-settings" => Ok(new PolisIntent(PolisIntentType.OpenSettings)),
                "save-settings" => ValidateSaveSettings(root),
                "open-app-providers" => Ok(new PolisIntent(PolisIntentType.OpenAppProviders)),
                "open-saves" => Ok(new PolisIntent(PolisIntentType.OpenSaves)),
                "open-portal" => Ok(new PolisIntent(PolisIntentType.OpenPortal)),
                "onboarding-advance" => Ok(new PolisIntent(PolisIntentType.OnboardingAdvance)),
                "enter-endless" => Ok(new PolisIntent(PolisIntentType.EnterEndless)),
                "request-chronicle" => Ok(new PolisIntent(PolisIntentType.RequestChronicle)),
                "rally-defense" => Ok(new PolisIntent(PolisIntentType.RallyDefense)),

                "set-time-scale" => Num(root, "scale") is { } sc && sc >= 0 && sc <= 4
                    ? Ok(new PolisIntent(PolisIntentType.SetTimeScale) { TimeScale = sc })
                    : PolisIntentResult.Reject("invalid time scale"),

                "save-player" => Num(root, "x") is { } px && Num(root, "z") is { } pz && Math.Abs(px) < 500 && Math.Abs(pz) < 500
                    ? Ok(new PolisIntent(PolisIntentType.SavePlayer) { X = px, Z = pz, Zoom = Num(root, "zoom") })
                    : PolisIntentResult.Reject("invalid player coordinates"),

                "athena-chat" => ValidateText(Str(root, "text"), MaxChatChars) is { } atext
                    ? Ok(new PolisIntent(PolisIntentType.AthenaChat) { Text = atext })
                    : PolisIntentResult.Reject("invalid athena chat line"),

                "chat" => ValidateChat(root, ctx),
                "ambient-chat" => ValidateAmbient(root, ctx),
                "chorus" => ValidateChorus(root, ctx),
                "knock" => ValidateKnock(root, ctx),
                "call-out" => ValidateCallOut(root, ctx),
                "meet-resident" => PolisResidents.TryParse(Str(root, "kind"), out var rk)
                    ? Ok(new PolisIntent(PolisIntentType.MeetResident) { Resident = rk })
                    : PolisIntentResult.Reject("unknown resident"),

                "clear-ruin" => ValidatePlot(root, ctx, PolisIntentType.ClearRuin),
                "upgrade-plot" => ValidatePlot(root, ctx, PolisIntentType.UpgradePlot),
                "repair-plot" => ValidatePlot(root, ctx, PolisIntentType.RepairPlot),
                "build-plot" => ValidateBuildPlot(root, ctx),

                "enact-decree" => Str(root, "decreeId") is { Length: > 0 } did && PolisDecrees.Find(did) != null
                    ? Ok(new PolisIntent(PolisIntentType.EnactDecree) { TargetId = did })
                    : PolisIntentResult.Reject("unknown decree"),

                "trade-ship" => Str(root, "action") is { } act && act is "sell_crafts" or "buy_timber" or "buy_stone" or "buy_food"
                    ? Ok(new PolisIntent(PolisIntentType.TradeShip) { TargetId = act })
                    : PolisIntentResult.Reject("unknown ship trade action"),

                "interact-prop" => Str(root, "propId") is { Length: > 0 and <= 80 } pid
                    ? Ok(new PolisIntent(PolisIntentType.InteractProp) { TargetId = pid })
                    : PolisIntentResult.Reject("invalid prop id"),

                "resolve-event" => Str(root, "eventId") is { Length: > 0 } eid && ctx.KnownEventIds.Contains(eid)
                    && Str(root, "optionId") is { Length: > 0 and <= 64 } oid
                    ? Ok(new PolisIntent(PolisIntentType.ResolveEvent) { TargetId = eid, SecondaryId = oid })
                    : PolisIntentResult.Reject("unknown event or option"),

                "resolve-conflict" => Str(root, "incidentId") is { Length: > 0 } cid && ctx.KnownConflictIds.Contains(cid)
                    && Str(root, "action") is "mediate" or "arrest" or "defend"
                    ? Ok(new PolisIntent(PolisIntentType.ResolveConflict) { TargetId = cid, SecondaryId = Str(root, "action") })
                    : PolisIntentResult.Reject("unknown conflict or action"),

                "place-building" => ValidatePlaceBuilding(root),
                "demolish-building" => ValidateBuildingTarget(root, ctx, PolisIntentType.DemolishBuilding),
                "upgrade-building" => ValidateBuildingTarget(root, ctx, PolisIntentType.UpgradeBuilding),
                "repair-building" => ValidateBuildingTarget(root, ctx, PolisIntentType.RepairBuilding),
                "paint-roads" => ValidatePaintRoads(root),
                "remove-roads" => ValidateRemoveRoads(root),
                "drain-flood" => ValidateDrainFlood(root, ctx),
                "set-camera-mode" => Str(root, "mode") is "strategy" or "avatar"
                    ? Ok(new PolisIntent(PolisIntentType.SetCameraMode) { CameraMode = Str(root, "mode") })
                    : PolisIntentResult.Reject("invalid camera mode"),

                "repair-wall" => ValidateWallTarget(root, ctx, PolisIntentType.RepairWall),
                "upgrade-wall" => ValidateWallTarget(root, ctx, PolisIntentType.UpgradeWall),
                "toggle-wall-gate" => ValidateWallTarget(root, ctx, PolisIntentType.ToggleWallGate),

                "enact-policy" => Str(root, "policyId") is { Length: > 0 } epId && PolisPolicyCatalog.Find(epId) != null
                    ? Ok(new PolisIntent(PolisIntentType.EnactPolicy) { TargetId = epId })
                    : PolisIntentResult.Reject("unknown policyId"),
                "repeal-policy" => Str(root, "policyId") is { Length: > 0 } rpId && PolisPolicyCatalog.Find(rpId) != null
                    ? Ok(new PolisIntent(PolisIntentType.RepealPolicy) { TargetId = rpId })
                    : PolisIntentResult.Reject("unknown policyId"),

                "build-warship" => Ok(new PolisIntent(PolisIntentType.BuildWarship) { TargetId = Clean(Str(root, "shipyardId"), 80) }),
                "set-military-stance" => Str(root, "stance") is "patrol" or "alert" or "sortie"
                    ? Ok(new PolisIntent(PolisIntentType.SetMilitaryStance) { TargetId = Str(root, "stance") })
                    : PolisIntentResult.Reject("invalid military stance"),

                _ => PolisIntentResult.Reject($"unknown intent '{type}'")
            };
        }
    }

    private static PolisIntentResult ValidateSaveSettings(JsonElement root)
    {
        var fastProviderId = Clean(Str(root, "fastProviderId"), 120) ?? string.Empty;
        var fastModel = Clean(Str(root, "fastModel"), 160) ?? string.Empty;
        var narrativeProviderId = Clean(Str(root, "narrativeProviderId"), 120) ?? string.Empty;
        var narrativeModel = Clean(Str(root, "narrativeModel"), 160) ?? string.Empty;
        var concurrencyRaw = Num(root, "fastMaxConcurrency");
        var concurrency = concurrencyRaw.HasValue
            ? Math.Clamp((int)Math.Round(concurrencyRaw.Value), PolisGameSettings.MinFastConcurrency, PolisGameSettings.MaxFastConcurrency)
            : PolisGameSettings.DefaultFastConcurrency;
        var scaleRaw = Num(root, "defaultTimeScale") ?? 1.0;
        var defaultTimeScale = scaleRaw >= 1.5 ? 2.0 : 1.0;
        var aiAutonomy = Str(root, "aiAutonomyLevel") is "low" or "normal" or "high" ? Str(root, "aiAutonomyLevel") : null;
        var difficulty = Str(root, "difficulty") is "gentle" or "standard" or "siege" ? Str(root, "difficulty") : null;
        var graphics = Str(root, "graphicsQuality") is "medium" or "high" ? Str(root, "graphicsQuality") : null;
        var cameraMode = Str(root, "defaultCameraMode") is "strategy" or "avatar" ? Str(root, "defaultCameraMode") : null;

        return Ok(new PolisIntent(PolisIntentType.SaveSettings)
        {
            Settings = new PolisSettingsUpdatePayload(
                fastProviderId,
                fastModel,
                concurrency,
                narrativeProviderId,
                narrativeModel,
                defaultTimeScale,
                aiAutonomy,
                difficulty,
                graphics,
                cameraMode)
        });
    }

    private static PolisIntentResult ValidateChat(JsonElement root, PolisIntentContext ctx)
    {
        var who = Str(root, "who");
        if (!IsValidSpeaker(who, ctx, allowAthena: false)) return PolisIntentResult.Reject("unknown chat speaker");
        var text = ValidateText(Str(root, "text"), MaxChatChars);
        if (text == null) return PolisIntentResult.Reject("invalid chat text");
        var door = Bool(root, "door");
        if (door && who!.StartsWith(ResidentSpeakerPrefix, StringComparison.Ordinal))
            return PolisIntentResult.Reject("residents do not talk through doors");
        var states = new Dictionary<string, (string? Where, string? Doing)>(StringComparer.Ordinal);
        var w = FilterKey(Str(root, "where"), PolisTalk.WhereKeys);
        var d = FilterKey(Str(root, "doing"), PolisTalk.DoingKeys);
        if (w != null || d != null) states[who!] = (w, d);
        return Ok(new PolisIntent(PolisIntentType.Chat)
        {
            TargetId = who,
            Text = text,
            Overheard = Bool(root, "overheard"),
            ThroughDoor = door,
            States = states.Count > 0 ? states : null
        });
    }

    private static PolisIntentResult ValidateAmbient(JsonElement root, PolisIntentContext ctx)
    {
        var a = Str(root, "a");
        var b = Str(root, "b");
        if (!IsValidSpeaker(a, ctx, allowAthena: true) || !IsValidSpeaker(b, ctx, allowAthena: false) || string.Equals(a, b, StringComparison.Ordinal))
            return PolisIntentResult.Reject("invalid ambient chat pair");
        return Ok(new PolisIntent(PolisIntentType.AmbientChat)
        {
            TargetId = a,
            SecondaryId = b,
            States = ReadStates(root)
        });
    }

    private static PolisIntentResult ValidateChorus(JsonElement root, PolisIntentContext ctx)
    {
        var text = ValidateText(Str(root, "text"), MaxChatChars);
        if (text == null) return PolisIntentResult.Reject("invalid chorus text");
        var who = ReadStringArray(root, "who", PolisTalk.MaxChorusSpeakers);
        if (who == null || who.Count == 0 || who.Any(id => !IsValidSpeaker(id, ctx, allowAthena: false)))
            return PolisIntentResult.Reject("invalid chorus speakers");
        return Ok(new PolisIntent(PolisIntentType.Chorus) { Text = text, Speakers = who, States = ReadStates(root) });
    }

    private static PolisIntentResult ValidateKnock(JsonElement root, PolisIntentContext ctx)
    {
        var who = ReadStringArray(root, "who", MaxKnockHeard);
        if (who == null || who.Any(id => !ctx.KnownCitizenIds.Contains(id)))
            return PolisIntentResult.Reject("invalid knock speakers");
        return Ok(new PolisIntent(PolisIntentType.Knock) { Speakers = who });
    }

    private static PolisIntentResult ValidateCallOut(JsonElement root, PolisIntentContext ctx)
    {
        var who = Str(root, "who");
        if (string.IsNullOrEmpty(who) || !ctx.KnownCitizenIds.Contains(who))
            return PolisIntentResult.Reject("unknown call-out citizen");
        return Ok(new PolisIntent(PolisIntentType.CallOut) { TargetId = who });
    }

    private static PolisIntentResult ValidatePlot(JsonElement root, PolisIntentContext ctx, PolisIntentType type)
    {
        var pid = Str(root, "plotId");
        if (string.IsNullOrEmpty(pid) || !ctx.KnownPlotIds.Contains(pid))
            return PolisIntentResult.Reject("unknown plotId");
        return Ok(new PolisIntent(type) { TargetId = pid });
    }

    private static PolisIntentResult ValidateBuildPlot(JsonElement root, PolisIntentContext ctx)
    {
        var pid = Str(root, "plotId");
        if (string.IsNullOrEmpty(pid) || !ctx.KnownPlotIds.Contains(pid))
            return PolisIntentResult.Reject("unknown plotId");
        if (!PolisBuildings.TryParseKind(Str(root, "kind"), out var kind))
            return PolisIntentResult.Reject("unknown building kind");
        return Ok(new PolisIntent(PolisIntentType.BuildPlot) { TargetId = pid, BuildingKind = kind });
    }

    private static PolisIntentResult ValidatePlaceBuilding(JsonElement root)
    {
        if (!PolisBuildingCatalog.TryParseSlug(Str(root, "buildingType"), out var bType))
            return PolisIntentResult.Reject("unknown buildingType");
        var x = Num(root, "x");
        var z = Num(root, "z");
        if (!x.HasValue || !z.HasValue || Math.Abs(x.Value) > 200 || Math.Abs(z.Value) > 200)
            return PolisIntentResult.Reject("invalid building coordinates");
        var rotRaw = Num(root, "rotationDeg") ?? 0;
        var rot = ((((int)Math.Round(rotRaw / 90.0) * 90) % 360) + 360) % 360;
        return Ok(new PolisIntent(PolisIntentType.PlaceBuilding)
        {
            BuildingTypeV2 = bType,
            X = x.Value,
            Z = z.Value,
            RotationDeg = rot
        });
    }

    private static PolisIntentResult ValidateBuildingTarget(JsonElement root, PolisIntentContext ctx, PolisIntentType type)
    {
        var bid = Str(root, "buildingId");
        if (string.IsNullOrEmpty(bid) || bid.Length > 80)
            return PolisIntentResult.Reject("invalid buildingId");
        if (ctx.KnownBuildingIds != null && !ctx.KnownBuildingIds.Contains(bid))
            return PolisIntentResult.Reject("unknown buildingId");
        return Ok(new PolisIntent(type) { TargetId = bid });
    }

    private static PolisIntentResult ValidatePaintRoads(JsonElement root)
    {
        var kindStr = Str(root, "kind");
        PolisRoadKind kind = kindStr switch
        {
            "dirt" => PolisRoadKind.Dirt,
            "stone" => PolisRoadKind.Stone,
            _ => (PolisRoadKind)(-1)
        };
        if ((int)kind < 0) return PolisIntentResult.Reject("invalid road kind");
        var tiles = ReadTileList(root);
        if (tiles == null || tiles.Count == 0) return PolisIntentResult.Reject("invalid road tiles");
        return Ok(new PolisIntent(PolisIntentType.PaintRoads) { RoadKind = kind, RoadTiles = tiles });
    }

    private static PolisIntentResult ValidateRemoveRoads(JsonElement root)
    {
        var tiles = ReadTileList(root);
        if (tiles == null || tiles.Count == 0) return PolisIntentResult.Reject("invalid road tiles");
        return Ok(new PolisIntent(PolisIntentType.RemoveRoads) { RoadTiles = tiles });
    }

    private static PolisIntentResult ValidateDrainFlood(JsonElement root, PolisIntentContext ctx)
    {
        var pid = Str(root, "puddleId");
        if (string.IsNullOrEmpty(pid) || pid.Length > 80)
            return PolisIntentResult.Reject("invalid puddleId");
        if (ctx.KnownPuddleIds != null && !ctx.KnownPuddleIds.Contains(pid))
            return PolisIntentResult.Reject("unknown puddleId");
        return Ok(new PolisIntent(PolisIntentType.DrainFlood) { TargetId = pid });
    }

    private static PolisIntentResult ValidateWallTarget(JsonElement root, PolisIntentContext ctx, PolisIntentType type)
    {
        var wid = Str(root, "wallId");
        if (string.IsNullOrEmpty(wid) || wid.Length > 80)
            return PolisIntentResult.Reject("invalid wallId");
        if (ctx.KnownWallIds != null && !ctx.KnownWallIds.Contains(wid))
            return PolisIntentResult.Reject("unknown wallId");
        return Ok(new PolisIntent(type) { TargetId = wid });
    }

    private static List<(int GX, int GZ)>? ReadTileList(JsonElement root)
    {
        if (!root.TryGetProperty("tiles", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var list = new List<(int, int)>();
        foreach (var el in arr.EnumerateArray())
        {
            if (list.Count >= 120) return null;
            if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() != 2) return null;
            if (!el[0].TryGetInt32(out var gx) || !el[1].TryGetInt32(out var gz)) return null;
            if (Math.Abs(gx) > 80 || Math.Abs(gz) > 80) return null;
            list.Add((gx, gz));
        }
        return list;
    }

    private static bool IsValidSpeaker(string? id, PolisIntentContext ctx, bool allowAthena)
    {
        if (string.IsNullOrEmpty(id)) return false;
        if (allowAthena && string.Equals(id, PolisRelations.AthenaId, StringComparison.Ordinal)) return true;
        if (id.StartsWith(ResidentSpeakerPrefix, StringComparison.Ordinal))
            return ctx.KnownResidentIds.Contains(id[ResidentSpeakerPrefix.Length..]);
        return ctx.KnownCitizenIds.Contains(id);
    }

    private static IReadOnlyDictionary<string, (string? Where, string? Doing)>? ReadStates(JsonElement root)
    {
        if (!root.TryGetProperty("states", out var obj) || obj.ValueKind != JsonValueKind.Object) return null;
        var map = new Dictionary<string, (string? Where, string? Doing)>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            var w = FilterKey(Str(prop.Value, "where"), PolisTalk.WhereKeys);
            var d = FilterKey(Str(prop.Value, "doing"), PolisTalk.DoingKeys);
            if (w != null || d != null) map[prop.Name] = (w, d);
        }
        return map.Count > 0 ? map : null;
    }

    private static string? FilterKey(string? raw, IReadOnlyList<string> allowed)
        => raw != null && allowed.Contains(raw, StringComparer.Ordinal) ? raw : null;

    private static List<string>? ReadStringArray(JsonElement root, string name, int max)
    {
        if (!root.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 } s || !seen.Add(s)) return null;
            list.Add(s);
            if (list.Count > max) return null;
        }
        return list;
    }

    private static PolisIntentResult Ok(PolisIntent intent) => new(intent, null);
    private static string? Str(JsonElement obj, string name) => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool Bool(JsonElement obj, string name) => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
    private static double? Num(JsonElement obj, string name) => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;
    private static string? Clean(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = new string(raw.Trim().Where(ch => !char.IsControl(ch) || ch == ' ').ToArray());
        return t.Length == 0 ? null : t.Length > max ? t[..max] : t;
    }
    private static string? ValidateText(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        return t.Length == 0 || t.Length > max ? null : new string(t.Where(ch => !char.IsControl(ch) || ch is '\n' or '\t').ToArray());
    }
}
