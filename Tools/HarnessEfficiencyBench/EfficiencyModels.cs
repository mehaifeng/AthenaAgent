using System.Text.Json.Serialization;
using Athena.UI.Models;

namespace Athena.HarnessEfficiencyBench;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BenchChannel
{
    Glaux,
    Ergasterion,
    Peripatos
}

public sealed record ModelTargetSpec(string Provider, string Model, ProviderProtocol Protocol = ProviderProtocol.Responses)
{
    public string DisplayKey => $"{Provider}/{Model}";
}

public sealed record EfficiencyTurnSpec(
    string Prompt,
    int SoftRoundBudget,
    int MaxWallSeconds,
    Func<string, EfficiencyTurnContext, (bool Passed, List<string> Checks)> EvaluateFact);

public sealed record EfficiencyTurnContext(
    string RepoRoot,
    string ScratchWorkspaceRoot,
    string IsolatedAppDataRoot,
    int SeededTotalConversations,
    int SeededErgasterionCount,
    int SeededPeripatosCount,
    IReadOnlyList<string> ToolsCalled,
    IReadOnlyList<string> AllTurnsReplies);

public sealed record EfficiencyCaseSpec(
    string Id,
    string Track, // "Single" | "Multi"
    string Title,
    bool IsSmoke,
    bool NeedsRepoScope,
    bool NeedsScratchWriteScope,
    IReadOnlyList<BenchChannel> Channels,
    IReadOnlyList<EfficiencyTurnSpec> Turns,
    string? ExpectedPreferredTool = null,
    bool DiscourageShellFallback = false);

public sealed record RecordedToolCall(
    int Round,
    string ToolName,
    string RawArgs,
    string NormalizedKey,
    double DurationMs,
    bool Succeeded,
    bool EarlyLaunched);

public sealed record EfficiencyTurnTelemetry(
    int TurnIndex,
    string UserPrompt,
    bool Succeeded,
    bool TimedOut,
    string? Error,
    double WallMs,
    double PrepMs,
    double LlmTotalMs,
    double ToolTotalMs,
    double? TtfrtMs,
    double? TtfvtMs,
    double SilentWaitRatio,
    double MaxRoundLlmMs,
    int LlmRounds,
    int ToolCallsTotal,
    int EarlyLaunchedCount,
    int ShellToolCount,
    int RedundantToolCalls,
    int DeferredDiscoveryCalls,
    int ToolFailures,
    int ClearingEvents,
    int CompactionEvents,
    int TruncatedToolOutputs,
    int SearchTruncatedEvents,
    int BroadScanCount,
    long InputTokens,
    long CachedTokens,
    long OutputTokens,
    long ReasoningTokens,
    int VisibleReplyChars,
    double OutputTps,
    double CacheHitPct,
    double ReasoningRatioPct,
    bool FactPassed,
    List<string> FactChecks,
    List<string> DiagnosticTags,
    List<string> ToolSequence,
    string ReplyPreview);

public sealed record EfficiencySessionResult(
    string CaseId,
    string Track,
    string Title,
    BenchChannel Channel,
    string Provider,
    string Model,
    ReasoningEffort Effort,
    ProviderProtocol Protocol,
    bool FactPassed,
    bool EfficiencyPassed,
    string Status, // PASS | SLOW_WARN | FAIL | ERROR | TIMEOUT
    double Score,
    double TotalWallMs,
    double TotalLlmMs,
    double TotalToolMs,
    int TotalRounds,
    int TotalToolCalls,
    int TotalEarlyLaunched,
    int TotalShellCalls,
    int TotalRedundantCalls,
    long TotalInputTokens,
    long TotalCachedTokens,
    long TotalOutputTokens,
    long TotalReasoningTokens,
    double CacheHitPct,
    double ReasoningRatioPct,
    double MaxSilentWaitRatio,
    double? WorstTtfvtMs,
    List<string> DiagnosticTags,
    List<EfficiencyTurnTelemetry> Turns,
    string Note);

public sealed class HarnessBenchOptions
{
    public string ConfigPath { get; set; } = Path.GetFullPath("bin/Debug/net10.0/AthenaData/config.json");
    public string RepoRoot { get; set; } = Path.GetFullPath(".");
    public string Tier { get; set; } = "smoke"; // tier0 | smoke | full
    public string Suite { get; set; } = "all";  // single | multi | all
    public List<BenchChannel> Channels { get; set; } = [BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos];
    public List<ModelTargetSpec> Targets { get; set; } = [new("Minimax", "DeepSeek-Flash", ProviderProtocol.Responses)];
    public List<ReasoningEffort> Efforts { get; set; } = [ReasoningEffort.High];
    public HashSet<string>? Filter { get; set; }
    public string? OutputDir { get; set; }
    public string? Label { get; set; }
    public int DefaultTurnTimeoutSeconds { get; set; } = 150;
    public int HeavyTurnTimeoutSeconds { get; set; } = 240;
    public bool ListCasesOnly { get; set; }

    public string ResolveOutputDir()
    {
        if (!string.IsNullOrWhiteSpace(OutputDir))
            return Path.GetFullPath(OutputDir);
        var tmp = Athena.BenchCommon.BenchCliOptions.GetSafeTempRoot();
        return Path.Combine(tmp, "athena-bench-results", "harness-efficiency");
    }

    public bool MatchesCase(EfficiencyCaseSpec c)
    {
        if (Suite.Equals("single", StringComparison.OrdinalIgnoreCase) && !c.Track.Equals("Single", StringComparison.OrdinalIgnoreCase))
            return false;
        if (Suite.Equals("multi", StringComparison.OrdinalIgnoreCase) && !c.Track.Equals("Multi", StringComparison.OrdinalIgnoreCase))
            return false;
        if (Filter is { Count: > 0 })
        {
            return Filter.Any(f =>
                c.Id.Equals(f, StringComparison.OrdinalIgnoreCase)
                || c.Id.StartsWith(f + "_", StringComparison.OrdinalIgnoreCase)
                || c.Id.Contains(f, StringComparison.OrdinalIgnoreCase));
        }
        if (Tier.Equals("smoke", StringComparison.OrdinalIgnoreCase))
            return c.IsSmoke;
        return true;
    }

    public static HarnessBenchOptions Parse(string[] args)
    {
        var opts = new HarnessBenchOptions();
        var explicitTargets = false;
        var explicitEfforts = false;
        var explicitChannels = false;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--config":
                    opts.ConfigPath = Path.GetFullPath(Next());
                    break;
                case "--repo-root":
                    opts.RepoRoot = Path.GetFullPath(Next());
                    break;
                case "--tier":
                    opts.Tier = Next().Trim().ToLowerInvariant();
                    break;
                case "--suite":
                    opts.Suite = Next().Trim().ToLowerInvariant();
                    break;
                case "--channels":
                    explicitChannels = true;
                    opts.Channels = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => Enum.Parse<BenchChannel>(s, ignoreCase: true))
                        .Distinct()
                        .ToList();
                    break;
                case "--targets":
                    explicitTargets = true;
                    opts.Targets = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(ParseTarget)
                        .ToList();
                    break;
                case "--provider":
                {
                    var prov = Next();
                    if (!explicitTargets)
                        opts.Targets = [new(prov, opts.Targets[0].Model, opts.Targets[0].Protocol)];
                    break;
                }
                case "--model":
                {
                    var model = Next();
                    if (!explicitTargets)
                        opts.Targets = [new(opts.Targets[0].Provider, model, opts.Targets[0].Protocol)];
                    break;
                }
                case "--efforts":
                case "--effort":
                    explicitEfforts = true;
                    opts.Efforts = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => Enum.Parse<ReasoningEffort>(s, ignoreCase: true))
                        .Distinct()
                        .ToList();
                    break;
                case "--filter":
                    opts.Filter = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    break;
                case "--out":
                case "--output":
                    opts.OutputDir = Path.GetFullPath(Next());
                    break;
                case "--label":
                    opts.Label = Next();
                    break;
                case "--max-turn-seconds":
                    opts.DefaultTurnTimeoutSeconds = Math.Clamp(int.Parse(Next()), 20, 600);
                    break;
                case "--heavy-turn-seconds":
                    opts.HeavyTurnTimeoutSeconds = Math.Clamp(int.Parse(Next()), 30, 900);
                    break;
                case "--list":
                    opts.ListCasesOnly = true;
                    break;
            }
        }

        _ = explicitChannels;
        _ = explicitEfforts;
        return opts;
    }

    private static ModelTargetSpec ParseTarget(string token)
    {
        // Format: Provider:Model[:Protocol]
        var parts = token.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            throw new ArgumentException($"Invalid target '{token}'. Expected 'Provider:Model' or 'Provider:Model:Protocol'.");
        var proto = parts.Length >= 3
            ? Enum.Parse<ProviderProtocol>(parts[2], ignoreCase: true)
            : ProviderProtocol.Responses;
        return new ModelTargetSpec(parts[0], parts[1], proto);
    }
}
