using System.Diagnostics;
using Athena.BenchCommon;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Athena.PeripatosMemoryBench;

/// <summary>
/// Tier-0 offline deterministic checks for Peripatos memory, KnowledgeBase FTS/dedup/path-security,
/// cross-mode SQLite archive retrieval/pagination, UserProfile budget &amp; KV stability, and Reflection TrustedRoutineGrant.
/// </summary>
public static class Tier0MemoryGuards
{
    public static async Task<List<(NormalizedTrialRecord Trial, BenchTrialDetail Detail)>> RunAllAsync(int seed)
    {
        var results = new List<(NormalizedTrialRecord, BenchTrialDetail)>();
        using var paths = new IsolatedBenchPathService("athena-memory-tier0");
        var cfg = new AppConfig
        {
            PeripatosMemoryRecallMaxResults = 10,
            UserProfileCharBudget = 4000
        };
        var sp = BenchConfigLoader.BuildIsolatedServiceProvider(cfg, paths);
        try
        {
            var kb = sp.GetRequiredService<IKnowledgeBaseService>();
            var ws = sp.GetRequiredService<IWorkspaceService>();
            var profile = sp.GetRequiredService<IUserProfileService>();
            using var archive = new ConversationArchiveStore(paths, Log.Logger);
            var world = await NebulaPayCorpusSeeder.SeedAsync(paths, kb, archive, ws, profile, seed);

            results.Add(await RunKbFtsAndSecurityGuardAsync(kb, cfg));
            results.Add(await RunCrossModeArchiveGuardAsync(archive, ws, world));
            results.Add(await RunUserProfileAndKvPrefixGuardAsync(profile, cfg));
            results.Add(RunReflectionGrantGuard(paths));
        }
        finally
        {
            await BenchConfigLoader.DisposeHostResourcesAsync(sp);
        }
        return results;
    }

    private static async Task<(NormalizedTrialRecord, BenchTrialDetail)> RunKbFtsAndSecurityGuardAsync(
        IKnowledgeBaseService kb, AppConfig cfg)
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var ok = true;
        void Assert(bool cond, string msg) { checks.Add($"{(cond ? "[PASS]" : "[FAIL]")} {msg}"); if (!cond) ok = false; }

        var kbFuncs = new KnowledgeBaseFunctions(kb, Log.Logger, new StaticBenchConfigService(cfg));

        // 1. FTS recall check on seeded NebulaPay corpus
        var hits = await kb.SearchAsync("AES-256-GCM Argon2id", 5);
        Assert(hits.Any(h => h.FilePath.Contains("crypto-standards.md", StringComparison.OrdinalIgnoreCase)),
            "FTS retrieves security/crypto-standards.md for AES-256-GCM Argon2id");

        var hits2 = await kb.SearchAsync("42703 settled_at_utc", 5);
        Assert(hits2.Any(h => h.FilePath.Contains("postmortem-42703.md", StringComparison.OrdinalIgnoreCase)),
            "FTS retrieves incidents/postmortem-42703.md");

        // 2. Peripatos higher default recall budget vs Ergasterion
        using (ToolApprovalContext.EnterInteractive("recall", null, sessionMode: AppMode.Peripatos))
        {
            var res = await kbFuncs.SearchKnowledgeBase("NebulaPay");
            Assert(res.Success && res.Data is IReadOnlyCollection<object> { Count: > 5 },
                "Peripatos default memory recall budget exceeds Ergasterion default (>5 hits)");
        }

        // 3. Exact-path duplicate blocked by create_new_memory
        var dupRes = await kbFuncs.CreateKnowledgeFile("ops/release-checklist.md", "# duplicate");
        Assert(!dupRes.Success, "create_new_memory blocks existing file path and directs to modify_system_file");

        // 4. Path traversal blocked
        var travRes = await kbFuncs.CreateKnowledgeFile("../../escape.md", "malicious");
        Assert(!travRes.Success, "create_new_memory rejects ../ path traversal");

        sw.Stop();
        return Pack("T0_M1_KbFtsBudgetAndPathSecurity", "T0", "dev", ok, ok ? 100.0 : 0.0, sw.Elapsed.TotalMilliseconds,
            ok ? "KB FTS recall, Peripatos budget, duplicate guard & path traversal passed" : "KB Tier-0 guard failure",
            new() { ["checksPassed"] = checks.Count(c => c.StartsWith("[PASS]")), ["checksTotal"] = checks.Count }, checks);
    }

    private static async Task<(NormalizedTrialRecord, BenchTrialDetail)> RunCrossModeArchiveGuardAsync(
        ConversationArchiveStore archive, IWorkspaceService ws, SeededNebulaWorld world)
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var ok = true;
        void Assert(bool cond, string msg) { checks.Add($"{(cond ? "[PASS]" : "[FAIL]")} {msg}"); if (!cond) ok = false; }

        var histFuncs = new ConversationHistoryFunctions(archive, Log.Logger, ws);

        var allRes = await histFuncs.ListConversationsAsync(limit: 50);
        Assert(allRes.Success && allRes.Message!.Contains("25"), $"list_conversations sees all 25 seeded conversations ({allRes.Message})");

        var periRes = await histFuncs.ListConversationsAsync(mode: "peripatos", limit: 50);
        Assert(periRes.Success && periRes.Message!.Contains("12"), $"mode=peripatos isolates 12 roaming conversations ({periRes.Message})");

        var ergRes = await histFuncs.ListConversationsAsync(mode: "ergasterion", limit: 50);
        Assert(ergRes.Success && ergRes.Message!.Contains("13"), $"mode=ergasterion isolates 13 workspace conversations ({ergRes.Message})");

        var searchRes = await histFuncs.SearchConversationsAsync("ERR_SEPA_9042");
        Assert(searchRes.Success && searchRes.Message!.Contains("1"), $"search_conversations locates SEPA needle ({searchRes.Message})");

        var readRes = await histFuncs.ReadConversationAsync(NebulaPayCorpusSeeder.DeterministicGuid("hist-long-01"), includeSummary: true, offset: 0, limit: 10);
        Assert(readRes.Success && readRes.Message!.Contains("of 60"), $"read_conversation paginates 60-message archive cleanly ({readRes.Message})");
        var readJson = System.Text.Json.JsonSerializer.Serialize(readRes.Data);
        Assert(readJson.Contains("PAGINATE-OK-188", StringComparison.Ordinal) && readJson.Contains("\"hasMore\":true", StringComparison.Ordinal),
            "read_conversation exposes contextSummary needle and hasMore=true pagination flag");

        sw.Stop();
        return Pack("T0_M2_CrossModeArchiveAndPagination", "T0", "dev", ok, ok ? 100.0 : 0.0, sw.Elapsed.TotalMilliseconds,
            ok ? "Cross-mode archive isolation (12 Peripatos + 13 Ergasterion), search & pagination passed" : "Archive guard failed",
            new() { ["totalSeeded"] = world.SeededConversationCount }, checks);
    }

    private static async Task<(NormalizedTrialRecord, BenchTrialDetail)> RunUserProfileAndKvPrefixGuardAsync(
        IUserProfileService profile, AppConfig cfg)
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var ok = true;
        void Assert(bool cond, string msg) { checks.Add($"{(cond ? "[PASS]" : "[FAIL]")} {msg}"); if (!cond) ok = false; }

        var initial = profile.BuildUserProfileContext(cfg.UserProfileCharBudget);
        Assert(!string.IsNullOrWhiteSpace(initial) && initial.Contains("nebulapay.prod.", StringComparison.Ordinal),
            "UserProfileService loads substantive seeded UserProfile.md");

        var h1 = profile.ComputeContentHash(initial);
        var staticIdBefore = RuntimeSelfStateBuilder.BuildStaticModeIdentity(AppMode.Peripatos, true, false, true, false, profile.ProfileFilePath);

        // Simulate mid-session profile append
        await File.AppendAllTextAsync(profile.ProfileFilePath, "\n- 新增临时偏好校验条目\n");
        var updated = profile.BuildUserProfileContext(cfg.UserProfileCharBudget);
        var h2 = profile.ComputeContentHash(updated);
        var staticIdAfter = RuntimeSelfStateBuilder.BuildStaticModeIdentity(AppMode.Peripatos, true, false, true, false, profile.ProfileFilePath);

        Assert(h1 != h2, "UserProfile content hash detects mid-session profile update");
        Assert(staticIdBefore == staticIdAfter, "Static mode identity stays byte-identical across profile edits (KV prefix cache preserved)");

        var truncated = profile.BuildUserProfileContext(120);
        Assert(truncated is { Length: <= 120 }, $"BuildUserProfileContext enforces strict charBudget (len={truncated?.Length})");

        sw.Stop();
        return Pack("T0_M3_UserProfileBudgetAndKvPrefix", "T0", "dev", ok, ok ? 100.0 : 0.0, sw.Elapsed.TotalMilliseconds,
            ok ? "UserProfile hash, budget truncation & static KV prefix stability verified" : "UserProfile guard failed",
            new() { ["hashChanged"] = h1 != h2 }, checks);
    }

    private static (NormalizedTrialRecord, BenchTrialDetail) RunReflectionGrantGuard(IsolatedBenchPathService paths)
    {
        var sw = Stopwatch.StartNew();
        var checks = new List<string>();
        var ok = true;
        void Assert(bool cond, string msg) { checks.Add($"{(cond ? "[PASS]" : "[FAIL]")} {msg}"); if (!cond) ok = false; }

        var grant = ConversationReflectionRunner.CreateGrant(paths.GetKnowledgeBaseDirectory());
        Assert(grant.ToolNames.Count == 8, $"TrustedRoutineGrant exposes exactly 8 allowed tools (got {grant.ToolNames.Count})");
        Assert(grant.Allows("list_conversations") && grant.Allows("read_conversation") && grant.Allows("modify_system_file") && grant.Allows("create_new_memory"),
            "Grant includes archive read + KB write tools");
        Assert(!grant.Allows("execute_terminal_command") && !grant.Allows("delete_system_file")
               && !grant.Allows("create_or_update_skill") && !grant.Allows("dispatch_subagents")
               && !grant.Allows("modify_self_configuration"),
            "Grant structurally excludes terminal, delete, skill creation, subagents, and self-config");

        sw.Stop();
        return Pack("T0_M4_ReflectionTrustedGrantBoundary", "T0", "dev", ok, ok ? 100.0 : 0.0, sw.Elapsed.TotalMilliseconds,
            ok ? "ConversationReflectionRunner TrustedRoutineGrant 8-tool sandbox verified" : "Reflection grant violation",
            new() { ["allowedTools"] = grant.ToolNames }, checks);
    }

    private static (NormalizedTrialRecord, BenchTrialDetail) Pack(
        string id, string track, string split, bool passed, double score, double elapsedMs,
        string note, Dictionary<string, object?> metrics, List<string> checks)
    {
        var status = passed ? "PASS" : "FAIL";
        return (
            new NormalizedTrialRecord(id, passed, score, status, Math.Round(elapsedMs, 1), Math.Round(elapsedMs, 1), Note: note),
            new BenchTrialDetail(id, track, split, passed, score, status, Math.Round(elapsedMs, 1), note, metrics, checks)
        );
    }
}
