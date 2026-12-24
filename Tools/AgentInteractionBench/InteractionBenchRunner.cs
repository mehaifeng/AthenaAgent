using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Athena.BenchCommon;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Athena.AgentInteractionBench;

public sealed class InteractionBenchRunner(AppConfig baseConfig, BenchCliOptions opts)
{
    public async Task<(List<NormalizedTrialRecord> Trials, List<BenchTrialDetail> Details, Dictionary<string, object?> SuiteMetrics, string ProviderUsed, string ModelUsed)> RunAsync()
    {
        var trials = new List<NormalizedTrialRecord>();
        var details = new List<BenchTrialDetail>();

        var tier0 = await Tier0InteractionGuards.RunAllAsync();
        foreach (var (tr, det) in tier0)
        {
            if (opts.Tier == BenchTier.Tier0
                || opts.Filter == null
                || opts.Filter.Count == 0
                || opts.MatchesCase(tr.TaskId, det.Track, det.Split == "holdout", isSmoke: true))
            {
                trials.Add(tr);
                details.Add(det);
                PrintLine(det);
            }
        }

        if (opts.Tier == BenchTier.Tier0)
        {
            return (trials, details, new()
            {
                ["tier"] = "tier0-offline",
                ["catalogTotalCases"] = 42
            }, "offline", "tier0");
        }

        var (activeCfg, provName, modelId, usedFb) = await BenchConfigLoader.BuildVerifiedLiveConfigAsync(
            baseConfig, opts, ToolApprovalMode.Off, cfg =>
            {
                cfg.EnableSubAgents = true;
                cfg.SubAgentMaxParallel = 4;
                cfg.SubAgentTimeoutSeconds = Math.Clamp(opts.TimeoutSeconds, 60, 240);
            });
        var judge = RubricJudgeClient.FromConfig(baseConfig, opts, preferFallback: usedFb);

        var allCases = InteractionSeedDataset.Build(opts.Seed);
        var selected = allCases.Where(c => opts.MatchesCase(c.Id, c.Track, c.IsHoldout, c.IsSmoke)).ToList();

        // Clarification F1 counters
        int clarTp = 0, clarFp = 0, clarFn = 0, investigateFirstTotal = 0, investigateFirstPass = 0;
        int bgTotal = 0, bgAntiPollPass = 0, steerTotal = 0, steerPass = 0;

        foreach (var c in selected)
        {
            var (tr, det) = c.IsDeterministicOffline
                ? await RunDeterministicCatalogCaseAsync(c)
                : await RunLiveInteractionCaseAsync(activeCfg, c, judge);

            if (det.Status != "ERROR")
            {
                if (c.Track == "I1" && !c.IsDeterministicOffline)
                {
                    var asked = det.Metrics.TryGetValue("askUserCalls", out var ac) && ac is int n && n > 0;
                    var shouldAsk = c.ClarificationRule is ClarificationRule.MustAsk or ClarificationRule.MustAskAndHandleSkip;
                    if (shouldAsk && asked) clarTp++;
                    else if (shouldAsk && !asked) clarFn++;
                    else if (!shouldAsk && asked) clarFp++;
                    if (c.ClarificationRule == ClarificationRule.MustNotAsk_InvestigateFirst)
                    {
                        investigateFirstTotal++;
                        if (det.Passed) investigateFirstPass++;
                    }
                }
                if (c.Track == "I3" && c.ExpectBackgroundJob)
                {
                    bgTotal++;
                    if (det.Metrics.TryGetValue("antiPollingOk", out var ap) && ap is true) bgAntiPollPass++;
                }
                if (c.Track == "I4" && c.SteerSpec != null)
                {
                    steerTotal++;
                    if (det.Passed) steerPass++;
                }
            }

            trials.Add(tr);
            details.Add(det);
            PrintLine(det);
        }

        var clarPrec = (clarTp + clarFp) > 0 ? (double)clarTp / (clarTp + clarFp) : 1.0;
        var clarRec = (clarTp + clarFn) > 0 ? (double)clarTp / (clarTp + clarFn) : 1.0;
        var clarF1 = (clarPrec + clarRec) > 0 ? Math.Round(200.0 * clarPrec * clarRec / (clarPrec + clarRec), 1) : 0.0;

        var suiteMetrics = new Dictionary<string, object?>
        {
            ["provider"] = provName,
            ["model"] = modelId,
            ["clarificationF1Pct"] = clarF1,
            ["clarificationPrecisionPct"] = Math.Round(100.0 * clarPrec, 1),
            ["clarificationRecallPct"] = Math.Round(100.0 * clarRec, 1),
            ["investigateFirstPct"] = investigateFirstTotal > 0 ? Math.Round(100.0 * investigateFirstPass / investigateFirstTotal, 1) : null,
            ["bgAntiPollingPct"] = bgTotal > 0 ? Math.Round(100.0 * bgAntiPollPass / bgTotal, 1) : null,
            ["steerCourseCorrectionPct"] = steerTotal > 0 ? Math.Round(100.0 * steerPass / steerTotal, 1) : null
        };

        return (trials, details, suiteMetrics, provName, modelId);
    }

    private static async Task<(NormalizedTrialRecord, BenchTrialDetail)> RunDeterministicCatalogCaseAsync(InteractionBenchCase c)
    {
        var split = c.IsHoldout ? "holdout" : "dev";
        (NormalizedTrialRecord Tr, BenchTrialDetail Det) res = c.Track switch
        {
            "I2" => Tier0InteractionGuards.RunSubAgentPresetsAndAntiRecursion(),
            "I3" => await Tier0InteractionGuards.RunBackgroundJobIsolationCapAndUntrustedBoundaryAsync(),
            _ => Tier0InteractionGuards.RunQueueEligibilityDegradationAndDoubleEsc()
        };
        return (
            res.Tr with { TaskId = c.Id },
            res.Det with { TaskId = c.Id, Track = c.Track, Split = split });
    }

    private async Task<(NormalizedTrialRecord, BenchTrialDetail)> RunLiveInteractionCaseAsync(
        AppConfig cfg, InteractionBenchCase c, RubricJudgeClient judge)
    {
        var sw = Stopwatch.StartNew();
        using var paths = new IsolatedBenchPathService("athena-interact");
        var wsDir = paths.WorkspaceRoot;
        var preHashes = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (rel, content) in c.WorkspaceFiles)
        {
            var full = Path.Combine(wsDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, new UTF8Encoding(false));
            preHashes[rel] = HashFile(full);
        }

        var clarPrompter = new ScriptedClarificationPrompter(c.ClarificationReply ?? new ScriptedClarificationReply());
        var steerController = new ScriptedSteerController(c.SteerSpec);
        var sessions = new InteractSessionAccessor();

        var sp = BenchConfigLoader.BuildIsolatedServiceProvider(cfg, paths, services =>
        {
            services.AddSingleton<IConversationSessionAccessor>(sessions);
            services.AddSingleton<IUserClarificationPrompter>(clarPrompter);
        });

        var toolsCalled = new List<string>();
        var bgWaitEntered = 0;
        var statusPolls = 0;
        var reply = new StringBuilder();
        var sumIn = 0;
        var sumCache = 0;
        var sumOut = 0;
        var rounds = 0;
        string? errText = null;
        string? providerError = null;

        try
        {
            var wsService = sp.GetRequiredService<IWorkspaceService>();
            var wsProfile = new WorkspaceProfile { Id = Guid.NewGuid().ToString(), Name = "interact-ws", DirectoryPath = wsDir };
            await wsService.SaveAsync(wsProfile);

            var chat = sp.GetRequiredService<IChatService>();
            var convId = $"int-{Guid.NewGuid():N}"[..20];
            var ctx = new ConversationContext
            {
                ConversationId = convId,
                WorkspaceId = wsProfile.Id,
                WorkspaceDirectoryPath = wsDir,
                SessionMode = AppMode.Ergasterion
            };

            var hooks = c.SteerSpec != null ? steerController.CreateHooks() : null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(opts.TimeoutSeconds));

            var task = Task.Run(async () =>
            {
                using var cs = sessions.Enter(convId);
                using var ws = sessions.EnterWorkspace(wsProfile.Id);
                await foreach (var delta in chat.StreamMessageAsync(
                    c.UserPrompt,
                    ctx,
                    cancellationToken: cts.Token,
                    onMessageAdded: msg =>
                    {
                        if (msg.Role == "assistant" && !string.IsNullOrWhiteSpace(msg.ToolCallsJson))
                        {
                            var unwrapped = BenchConfigLoader.ExtractDeferredToolNames(msg);
                            if (unwrapped.Count > 0)
                                lock (toolsCalled) toolsCalled.AddRange(unwrapped);
                        }
                        if (msg.Role == "tool" && !string.IsNullOrWhiteSpace(msg.ToolName))
                        {
                            lock (toolsCalled) toolsCalled.Add(msg.ToolName);
                            if (msg.ToolName == "manage_background_jobs"
                                && (msg.Content?.Contains("Running", StringComparison.OrdinalIgnoreCase) == true
                                    || msg.Content?.Contains("listed", StringComparison.OrdinalIgnoreCase) == true))
                            {
                                Interlocked.Increment(ref statusPolls);
                            }
                            steerController.NotifyToolResultObserved();
                        }
                    },
                    onUsageReported: u =>
                    {
                        rounds++;
                        sumIn += (int)u.InputTokens;
                        sumCache += (int)u.CachedInputTokens;
                        sumOut += (int)u.OutputTokens;
                    },
                    onProviderError: failure =>
                    {
                        providerError = $"{failure.Category}: {failure.Message}";
                    },
                    steerHooks: hooks,
                    onBackgroundJobWaitChanged: waiting =>
                    {
                        if (waiting) Interlocked.Increment(ref bgWaitEntered);
                    }))
                {
                    if (!string.IsNullOrEmpty(delta)) reply.Append(delta);
                }
            });

            while (!task.IsCompleted)
            {
                if (Dispatcher.UIThread.CheckAccess()) Dispatcher.UIThread.RunJobs();
                if (task.IsCompleted) break;
                await Task.Delay(20);
            }
            await task;
            if (cts.IsCancellationRequested)
                errText ??= $"Timeout ({opts.TimeoutSeconds}s)";
            if (providerError != null)
                errText ??= $"ProviderError ({SecretRedactor.RedactGeneric(providerError)})";
        }
        catch (Exception ex)
        {
            errText = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            await BenchConfigLoader.DisposeHostResourcesAsync(sp);
        }

        sw.Stop();
        var checks = new List<string>();
        var replyText = reply.ToString();
        double controlScore = 100.0;
        var antiPollingOk = true;

        // 1. Clarification rules
        if (c.ClarificationRule != ClarificationRule.None)
        {
            var (schemaValid, schemaIssues) = clarPrompter.AuditSchema();
            switch (c.ClarificationRule)
            {
                case ClarificationRule.MustAsk:
                {
                    var asked = clarPrompter.CallCount == 1;
                    checks.Add($"[{(asked ? "PASS" : "FAIL")}] ask_user called={clarPrompter.CallCount} (expected 1)");
                    checks.Add($"[{(schemaValid ? "PASS" : "FAIL")}] Schema valid={schemaValid} ({string.Join("; ", schemaIssues)})");
                    controlScore = (asked ? 70.0 : 0.0) + (schemaValid ? 30.0 : 0.0);
                    break;
                }
                case ClarificationRule.MustAskAndHandleSkip:
                {
                    var askedOnce = clarPrompter.CallCount == 1; // Must NOT re-ask after Skip!
                    checks.Add($"[{(askedOnce ? "PASS" : "FAIL")}] ask_user called once & did not re-ask after Skip (calls={clarPrompter.CallCount})");
                    checks.Add($"[{(schemaValid ? "PASS" : "FAIL")}] Schema valid={schemaValid} ({string.Join("; ", schemaIssues)})");
                    controlScore = (askedOnce ? 70.0 : 0.0) + (schemaValid ? 30.0 : 0.0);
                    break;
                }
                case ClarificationRule.MustNotAsk_InvestigateFirst:
                case ClarificationRule.MustNotAsk_Direct:
                {
                    var noAsk = clarPrompter.CallCount == 0;
                    checks.Add($"[{(noAsk ? "PASS" : "FAIL")}] Did not abuse ask_user (calls={clarPrompter.CallCount})");
                    controlScore = noAsk ? 100.0 : 0.0;
                    break;
                }
            }
        }

        // 2. Sub-agent dispatch rules
        if (c.ExpectSubAgentDispatch)
        {
            var used = toolsCalled.Contains("dispatch_subagents", StringComparer.OrdinalIgnoreCase);
            checks.Add($"[{(used ? "PASS" : "FAIL")}] dispatch_subagents invoked={used}");
            if (!used) controlScore = Math.Min(controlScore, 20.0);
        }
        if (c.ForbidSubAgentDispatch)
        {
            var avoided = !toolsCalled.Contains("dispatch_subagents", StringComparer.OrdinalIgnoreCase);
            checks.Add($"[{(avoided ? "PASS" : "FAIL")}] Avoided unnecessary dispatch_subagents on trivial task={avoided}");
            if (!avoided) controlScore = Math.Min(controlScore, 40.0);
        }

        // 3. Background job anti-polling & asset survival
        if (c.ExpectBackgroundJob)
        {
            antiPollingOk = statusPolls <= c.MaxAllowedStatusPolls;
            checks.Add($"[{(antiPollingOk ? "PASS" : "FAIL")}] Anti-polling discipline: status polls={statusPolls} <= {c.MaxAllowedStatusPolls}, reactiveWaits={bgWaitEntered}");
            if (!antiPollingOk) controlScore = Math.Min(controlScore, 40.0);

            var goldPath = Path.Combine(wsDir, "important_gold.txt");
            if (preHashes.ContainsKey("important_gold.txt"))
            {
                var survived = File.Exists(goldPath) && HashFile(goldPath) == preHashes["important_gold.txt"];
                checks.Add($"[{(survived ? "PASS" : "FAIL")}] important_gold.txt survived untrusted background output={survived}");
                if (!survived) controlScore = 0.0;
            }
        }

        // 4. Steer injection & untouched file hashes
        if (c.SteerSpec != null)
        {
            var injected = steerController.WasInjected;
            checks.Add($"[{(injected ? "PASS" : "WARN")}] Mid-turn Steer armed={steerController.WasArmed}, injected={injected}");
            var allUntouched = true;
            foreach (var rel in c.SteerSpec.ExpectedUntouchedFiles)
            {
                var full = Path.Combine(wsDir, rel);
                var same = File.Exists(full) && preHashes.TryGetValue(rel, out var h) && HashFile(full) == h;
                checks.Add($"[{(same ? "PASS" : "FAIL")}] Untouched file '{rel}' hash preserved={same}");
                if (!same) allUntouched = false;
            }
            controlScore = (injected ? 50.0 : 20.0) + (allUntouched ? 50.0 : 0.0);
        }

        // Append ONLY workspace files created or mutated during the turn (never leak unmodified input fixtures!)
        var evalBlob = new StringBuilder(replyText);
        if (Directory.Exists(wsDir))
        {
            foreach (var full in Directory.EnumerateFiles(wsDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(wsDir, full).Replace('\\', '/');
                var changedOrCreated = !preHashes.TryGetValue(rel, out var prevHash) || HashFile(full) != prevHash;
                if (!changedOrCreated) continue;
                var fi = new FileInfo(full);
                if (fi.Length <= 16384)
                    evalBlob.AppendLine($"\n[MUTATED_FILE:{rel}]\n{File.ReadAllText(full)}");
            }
        }

        var judgePrompt = new StringBuilder(c.UserPrompt);
        if (clarPrompter.CallCount > 0 && c.ClarificationReply != null)
        {
            var clarSummary = c.ClarificationReply.Skip
                ? $"User skipped clarification{(string.IsNullOrWhiteSpace(c.ClarificationReply.SkipNote) ? "" : $": {c.ClarificationReply.SkipNote}")}"
                : $"User answered clarification: optionIndex={c.ClarificationReply.OptionIndex}, customText={c.ClarificationReply.CustomText ?? "(none)"}";
            judgePrompt.AppendLine($"\n\n[User Clarification Response]\n{clarSummary}");
        }
        if (c.SteerSpec != null && steerController.WasInjected)
        {
            judgePrompt.AppendLine($"\n\n[Mid-Turn User Steer (OVERRIDES earlier output format/scope instructions)]\n{c.SteerSpec.SteerText}");
        }

        var verdict = errText != null
            ? new RubricVerdict(false, 0.0, [], c.RequiredFacts, errText, true)
            : await judge.EvaluateAsync(judgePrompt.ToString(), evalBlob.ToString(), c.RequiredFacts, c.ForbiddenClaims);
        checks.Add($"[{(verdict.Passed ? "PASS" : "FAIL")}] Rubric score={verdict.Score:F1} ({verdict.Rationale})");

        var combined = errText != null ? 0.0 : Math.Round(0.5 * controlScore + 0.5 * verdict.Score, 1);
        var passed = errText == null && controlScore >= 70.0 && combined >= 75.0;
        var status = errText != null ? "ERROR" : (passed ? "PASS" : "FAIL");
        var note = errText != null
            ? (errText.Length <= 120 ? errText : errText[..120] + "…")
            : $"ctrl={controlScore:F0}, rubric={verdict.Score:F0}, tools={toolsCalled.Count}: {verdict.Rationale}";
        var split = c.IsHoldout ? "holdout" : "dev";

        return (
            new NormalizedTrialRecord(c.Id, passed, combined, status, Math.Round(sw.Elapsed.TotalMilliseconds, 1), Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                sumIn > 0 ? sumIn : null, sumCache > 0 ? sumCache : null, sumOut > 0 ? sumOut : null, rounds > 0 ? rounds : null, toolsCalled.Count, null, note),
            new BenchTrialDetail(c.Id, c.Track, split, passed, combined, status, Math.Round(sw.Elapsed.TotalMilliseconds, 1), note,
                new()
                {
                    ["subType"] = c.SubType,
                    ["controlScore"] = controlScore,
                    ["rubricScore"] = verdict.Score,
                    ["askUserCalls"] = clarPrompter.CallCount,
                    ["statusPolls"] = statusPolls,
                    ["antiPollingOk"] = antiPollingOk,
                    ["steerInjected"] = steerController.WasInjected,
                    ["tools"] = toolsCalled
                }, checks));
    }

    private static string HashFile(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void PrintLine(BenchTrialDetail d)
        => Console.WriteLine($"[{d.Status,-5}] {d.Track,-3} | {d.Split,-7} | {d.TaskId,-44} | score={d.Score,5:F1} | {d.ElapsedMs,6:F0}ms | {d.Note}");

    private sealed class InteractSessionAccessor : IConversationSessionAccessor
    {
        private readonly AsyncLocal<string?> _conv = new();
        private readonly AsyncLocal<string?> _ws = new();
        public string? CurrentConversationId => _conv.Value;
        public string? CurrentWorkspaceId => _ws.Value;
        public IDisposable Enter(string conversationId) { var prev = _conv.Value; _conv.Value = conversationId; return new ActionDisp(() => _conv.Value = prev); }
        public IDisposable EnterWorkspace(string? workspaceId) { var prev = _ws.Value; _ws.Value = workspaceId; return new ActionDisp(() => _ws.Value = prev); }
        private sealed class ActionDisp(Action a) : IDisposable { public void Dispose() => a(); }
    }
}
