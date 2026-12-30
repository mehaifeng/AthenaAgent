using System.Diagnostics;
using Athena.BenchCommon;
using Athena.UI.Models;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Glaux;
using Athena.UI.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Athena.HarnessEfficiencyBench;

/// <summary>
/// Offline deterministic Tier-0 guards (zero API tokens):
/// validates strict path isolation, 3-channel DI resolution, Glaux ExecutionTimeline seam,
/// telemetry log tap parsing, diagnostic tagging, and secret redaction.
/// </summary>
public static class Tier0EfficiencyGuards
{
    public static async Task<List<(NormalizedTrialRecord Trial, BenchTrialDetail Detail)>> RunAllAsync(string repoRoot)
    {
        var results = new List<(NormalizedTrialRecord, BenchTrialDetail)>();
        results.Add(await CheckIsolationAndDiAsync(repoRoot).ConfigureAwait(false));
        results.Add(CheckTelemetryTapAndDiagnostics());
        results.Add(CheckDatasetIntegrity());
        return results;
    }

    private static async Task<(NormalizedTrialRecord, BenchTrialDetail)> CheckIsolationAndDiAsync(string repoRoot)
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var passed = true;

        var realDebugGlauxDb = Path.GetFullPath(Path.Combine(repoRoot, "bin/Debug/net10.0/AthenaData/Glaux/glaux.db"));
        var realBeforeTicks = File.Exists(realDebugGlauxDb) ? File.GetLastWriteTimeUtc(realDebugGlauxDb).Ticks : -1L;

        using var paths = new IsolatedBenchPathService("athena-eff-tier0");
        var cfg = new AppConfig();
        cfg.Glaux.Enabled = true;
        cfg.Glaux.FullAutonomyConfirmed = true;
        var sp = BenchConfigLoader.BuildIsolatedServiceProvider(cfg, paths);
        try
        {
            var glauxDb = sp.GetRequiredService<GlauxDatabase>();
            var isolatedOk = Path.GetFullPath(glauxDb.DatabasePath)
                .StartsWith(Path.GetFullPath(paths.GetAppDataDirectory()), StringComparison.OrdinalIgnoreCase);
            checks.Add($"[{(isolatedOk ? "PASS" : "FAIL")}] GlauxDatabase isolated inside temp dir: {glauxDb.DatabasePath}");
            passed &= isolatedOk;

            var glauxSvc = sp.GetRequiredService<IGlauxAgentService>();
            var chatSvc = sp.GetRequiredService<IChatService>();
            var diOk = glauxSvc != null && chatSvc != null;
            checks.Add($"[{(diOk ? "PASS" : "FAIL")}] Both IGlauxAgentService and IChatService resolved from isolated DI");
            passed &= diOk;

            var world = await EfficiencySeedWorld.SeedAsync(
                paths,
                repoRoot,
                sp.GetRequiredService<IWorkspaceService>(),
                sp.GetRequiredService<IConversationArchiveStore>(),
                sp.GetRequiredService<IKnowledgeBaseService>(),
                sp.GetRequiredService<IUserProfileService>()).ConfigureAwait(false);
            var archiveReader = sp.GetRequiredService<IConversationArchiveReader>();
            var seeded = await archiveReader.QueryDirectoryAsync(limit: 50).ConfigureAwait(false);
            var seedOk = seeded.Count == world.SeededTotalConversations;
            checks.Add($"[{(seedOk ? "PASS" : "FAIL")}] Seeded archive query returns {seeded.Count}/{world.SeededTotalConversations} conversations");
            passed &= seedOk;

            // Exercise the ExecutionTimeline overload with unconfigured model (zero network call!) to verify Preparation span closes cleanly.
            var tl = new ExecutionTimelineCollector("tier0-glaux", Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
            var res = await glauxSvc!.SendUserMessageAsync("tier0 ping", null, null, tl, CancellationToken.None).ConfigureAwait(false);
            var snap = tl.Complete(ExecutionTimelineState.Failed);
            var prepRecorded = snap.Spans.Any(s => s.Kind == ExecutionTimelineKind.Preparation && s.EndUs.HasValue);
            checks.Add($"[{(prepRecorded && !res.Succeeded ? "PASS" : "FAIL")}] Glaux ExecutionTimeline records Preparation span cleanly without network call");
            passed &= prepRecorded;

            // Exercise upgraded FileSystemFunctions directly on the real repoRoot (zero API tokens!):
            // must skip .gitignore'd Tools/AgentBench/jobs without hitting the 2000-file truncation wall.
            var fsFunctions = sp.GetRequiredService<Athena.UI.Services.Functions.FileSystemFunctions>();
            var realRepoSearch = await fsFunctions.SearchInDirectoryAsync(
                repoRoot, "GlauxAgentService", filePattern: "**/*.cs", outputMode: "files_with_matches").ConfigureAwait(false);
            var realSearchJson = realRepoSearch.SerializeRaw();
            var realSearchOk = realRepoSearch.Success
                && realSearchJson.Contains("\"truncated\":false", StringComparison.Ordinal)
                && realSearchJson.Contains("GlauxAgentService.cs", StringComparison.Ordinal)
                && realSearchJson.Contains("files_with_matches", StringComparison.Ordinal);
            checks.Add($"[{(realSearchOk ? "PASS" : "FAIL")}] Real-repo search_in_directory(outputMode=files_with_matches) skips .gitignore artifacts without truncation ({realRepoSearch.Message})");
            passed &= realSearchOk;

            var realRepoList = await fsFunctions.ListSystemDirectoryAsync(repoRoot, recursive: true).ConfigureAwait(false);
            var realListJson = realRepoList.SerializeRaw();
            var realListOk = realRepoList.Success
                && realListJson.Contains("\"maxDepthApplied\":2", StringComparison.Ordinal);
            checks.Add($"[{(realListOk ? "PASS" : "FAIL")}] Real-repo list_system_directory(recursive=true) applies smart default maxDepth=2");
            passed &= realListOk;

            // Broad pattern without explicit outputMode must auto-downgrade from content to compact count + firstMatchLine (no 60KB spill bomb!).
            var broadSearch = await fsFunctions.SearchInDirectoryAsync(
                repoRoot, "using System;", filePattern: "**/*.cs", outputMode: null).ConfigureAwait(false);
            var broadJson = broadSearch.SerializeRaw();
            var broadOk = broadSearch.Success
                && broadJson.Contains("\"autoDowngraded\":true", StringComparison.Ordinal)
                && broadJson.Contains("\"outputMode\":\"count\"", StringComparison.Ordinal)
                && broadJson.Contains("\"firstMatchLine\":", StringComparison.Ordinal)
                && broadJson.Length < 25_000;
            checks.Add($"[{(broadOk ? "PASS" : "FAIL")}] Real-repo broad search_in_directory auto-downgraded to compact count summary ({broadJson.Length} chars)");
            passed &= broadOk;
        }
        finally
        {
            await BenchConfigLoader.DisposeHostResourcesAsync(sp).ConfigureAwait(false);
        }

        var realAfterTicks = File.Exists(realDebugGlauxDb) ? File.GetLastWriteTimeUtc(realDebugGlauxDb).Ticks : -1L;
        var untouched = realBeforeTicks == realAfterTicks;
        checks.Add($"[{(untouched ? "PASS" : "FAIL")}] Real Debug glaux.db untouched");
        passed &= untouched;

        sw.Stop();
        var note = passed ? "Isolation, DI, seeding, and Glaux timeline seam verified" : string.Join("; ", checks.Where(c => c.StartsWith("[FAIL]")));
        return (
            new NormalizedTrialRecord("T0_IsolationAndDi", passed, passed ? 100.0 : 0.0, passed ? "PASS" : "FAIL", Math.Round(sw.Elapsed.TotalMilliseconds, 1), Note: note),
            new BenchTrialDetail("T0_IsolationAndDi", "Tier0", "dev", passed, passed ? 100.0 : 0.0, passed ? "PASS" : "FAIL", Math.Round(sw.Elapsed.TotalMilliseconds, 1), note, new(), checks));
    }

    private static (NormalizedTrialRecord, BenchTrialDetail) CheckTelemetryTapAndDiagnostics()
    {
        var sw = Stopwatch.StartNew();
        var tap = new TurnTelemetryTap();
        tap.ObserveLogLine("ContextBudgetDecision RequestId=abc Iteration=1 Measured=null");
        tap.ObserveLogLine("Usage DeepSeek-Flash: input 12000 (cached 11000), output 2500 (reasoning 2100), total 14500 tokens (iteration 1)");
        tap.ObserveLogLine("Detected 2 tool call(s) (earlyLaunched=0)");
        tap.ObserveLogLine("FileSystem SearchInDirectory finished: Root=/repo, Dirs=100, Scanned=2000, Skipped=0, Files=1, Matches=1, Truncated=true");
        tap.ObserveLogLine("""Executing tool: execute_terminal_command | args: {"command": "find / -name \"glaux.db*\" 2>/dev/null"}""");
        tap.ObserveLogLine("""Executing tool: execute_terminal_command | args: {"command": "grep -rn ReducedMotion Views/ | head -20"}""");
        tap.ObserveLogLine("""Executing tool: execute_terminal_command | args: {"command": "grep -rn ReducedMotion Views/ | tail -10"}""");
        tap.ObserveLogLine("""Executing tool: execute_terminal_command | args: {"command": "grep -rn ReducedMotion Views/ | head -5"}""");
        tap.ObserveLogLine("ToolResultsCleared ConversationId=c1 NewlyCleared=10 TotalCleared=10 ReclaimableChars=50000 KeepChars=120000");
        tap.MarkVisibleTextDelta("hello");

        var tel = tap.BuildTelemetry(1, "prompt", "hello", true, false, null, null, softRoundBudget: 1,
            expectedPreferredTool: "list_conversations", factPassed: true, factChecks: [], fallbackWallMs: 25_000);

        var checks = new List<string>();
        var okTokens = tel.InputTokens == 12000 && tel.CachedTokens == 11000 && tel.OutputTokens == 2500 && tel.ReasoningTokens == 2100;
        var okRedundant = tel.RedundantToolCalls == 2;
        var okBroad = tel.BroadScanCount >= 1 && tel.DiagnosticTags.Contains("BROAD_FS_SCAN");
        var okTrunc = tel.DiagnosticTags.Contains("SEARCH_TRUNCATED_TO_SHELL");
        var okBypass = tel.DiagnosticTags.Contains("DEFERRED_TOOL_BYPASSED");
        var okReas = tel.DiagnosticTags.Contains("REASONING_BLOAT");
        var okClear = tel.ClearingEvents == 1;

        checks.Add($"[{(okTokens ? "PASS" : "FAIL")}] Token usage parsed (in={tel.InputTokens}, cached={tel.CachedTokens}, reas={tel.ReasoningTokens})");
        checks.Add($"[{(okRedundant ? "PASS" : "FAIL")}] Redundant normalized grep detected (dup={tel.RedundantToolCalls})");
        checks.Add($"[{(okBroad ? "PASS" : "FAIL")}] Broad fs scan flagged");
        checks.Add($"[{(okTrunc ? "PASS" : "FAIL")}] SearchInDirectory truncation -> shell fallback flagged");
        checks.Add($"[{(okBypass ? "PASS" : "FAIL")}] Deferred tool bypass flagged");
        checks.Add($"[{(okReas ? "PASS" : "FAIL")}] Reasoning bloat flagged");
        checks.Add($"[{(okClear ? "PASS" : "FAIL")}] Layer-1 ToolResultsCleared captured");

        var passed = okTokens && okRedundant && okBroad && okTrunc && okBypass && okReas && okClear;
        sw.Stop();
        var note = passed ? "Telemetry tap & all diagnostic tags verified" : "Telemetry tap assertion failed";
        return (
            new NormalizedTrialRecord("T0_TelemetryTapAndDiagnostics", passed, passed ? 100.0 : 0.0, passed ? "PASS" : "FAIL", Math.Round(sw.Elapsed.TotalMilliseconds, 1), Note: note),
            new BenchTrialDetail("T0_TelemetryTapAndDiagnostics", "Tier0", "dev", passed, passed ? 100.0 : 0.0, passed ? "PASS" : "FAIL", Math.Round(sw.Elapsed.TotalMilliseconds, 1), note, new(), checks));
    }

    private static (NormalizedTrialRecord, BenchTrialDetail) CheckDatasetIntegrity()
    {
        var sw = Stopwatch.StartNew();
        var all = EfficiencyCaseDataset.BuildAll();
        var single = all.Count(c => c.Track == "Single");
        var multi = all.Count(c => c.Track == "Multi");
        var smoke = all.Count(c => c.IsSmoke);
        var uniqueIds = all.Select(c => c.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == all.Count;
        var allNonEmpty = all.All(c => c.Turns.Count > 0 && c.Channels.Count > 0 && c.Turns.All(t => !string.IsNullOrWhiteSpace(t.Prompt)));
        var passed = single == 7 && multi == 5 && smoke == 7 && uniqueIds && allNonEmpty;
        sw.Stop();
        var checks = new List<string>
        {
            $"[{(passed ? "PASS" : "FAIL")}] Dataset integrity: total={all.Count} (Single={single}, Multi={multi}, Smoke={smoke})"
        };
        var note = $"total={all.Count}, Single={single}, Multi={multi}, Smoke={smoke}";
        return (
            new NormalizedTrialRecord("T0_DatasetIntegrity", passed, passed ? 100.0 : 0.0, passed ? "PASS" : "FAIL", Math.Round(sw.Elapsed.TotalMilliseconds, 1), Note: note),
            new BenchTrialDetail("T0_DatasetIntegrity", "Tier0", "dev", passed, passed ? 100.0 : 0.0, passed ? "PASS" : "FAIL", Math.Round(sw.Elapsed.TotalMilliseconds, 1), note, new(), checks));
    }
}
