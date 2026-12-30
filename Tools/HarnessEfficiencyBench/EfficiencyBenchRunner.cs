using System.Globalization;
using System.Text;
using System.Text.Json;
using Athena.BenchCommon;
using Athena.UI.Models;
using Athena.UI.Services;

namespace Athena.HarnessEfficiencyBench;

public sealed class EfficiencyBenchRunner(AppConfig baseConfig, HarnessBenchOptions opts, SecretRedactor redactor)
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task<(List<EfficiencySessionResult> AllResults, string MatrixReportPath, string MatrixJsonPath)> RunMatrixAsync()
    {
        var outDir = opts.ResolveOutputDir();
        Directory.CreateDirectory(outDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

        var allCases = EfficiencyCaseDataset.BuildAll();
        var selectedCases = allCases.Where(opts.MatchesCase).ToList();
        var allResults = new List<EfficiencySessionResult>();

        var matrixReportPath = Path.Combine(outDir, $"harness_efficiency_matrix_{stamp}.md");
        var matrixJsonPath = Path.Combine(outDir, $"harness_efficiency_matrix_{stamp}.json");

        foreach (var target in opts.Targets)
        {
            foreach (var effort in opts.Efforts)
            {
                Console.WriteLine();
                Console.WriteLine($"==========================================================================");
                Console.WriteLine($"  CELL: {target.Provider} / {target.Model} ({target.Protocol}) | Effort={effort}");
                Console.WriteLine($"==========================================================================");

                var cliShim = new BenchCliOptions
                {
                    ConfigPath = opts.ConfigPath,
                    Provider = target.Provider,
                    Model = target.Model,
                    FallbackProvider = null,
                    FallbackModel = null,
                    Protocol = target.Protocol,
                    Effort = effort,
                    TimeoutSeconds = Math.Max(opts.DefaultTurnTimeoutSeconds, opts.HeavyTurnTimeoutSeconds)
                };

                AppConfig cellCfg;
                string provName;
                string modelId;
                try
                {
                    (cellCfg, provName, modelId) = BenchConfigLoader.BuildIsolatedConfig(
                        baseConfig,
                        cliShim,
                        ToolApprovalMode.Off,
                        useFallback: false,
                        customize: c =>
                        {
                            c.Glaux.Enabled = true;
                            c.Glaux.FullAutonomyConfirmed = true;
                            c.Glaux.FullAutonomyConfirmedAtUtc = DateTimeOffset.UtcNow;
                            c.UserProfileCharBudget = 2000;
                        });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  [CELL SKIP] Failed to build config for {target.DisplayKey}: {ex.Message}");
                    continue;
                }

                // Verify effective effort matches requested effort
                var resolvedMain = OpenAiModelRuntimeFactory.Resolve(cellCfg, AiModelRole.MainConversation);
                Console.WriteLine($"  Resolved MainConversation: provider={resolvedMain.ProviderDisplayName}, model={resolvedMain.Model}, proto={resolvedMain.Protocol}, effort={resolvedMain.Effort}");

                var (probeOk, probeErr) = await BenchConfigLoader.ProbeProviderHealthAsync(cellCfg, timeoutSeconds: 30).ConfigureAwait(false);
                if (!probeOk)
                {
                    Console.WriteLine($"  [PREFLIGHT FAIL] {provName}/{modelId} probe failed: {probeErr}");
                    continue;
                }
                Console.WriteLine($"  [PREFLIGHT OK] {provName}/{modelId} reachable.");

                var cellResults = new List<EfficiencySessionResult>();
                var cellTrials = new List<NormalizedTrialRecord>();
                var cellDetails = new List<BenchTrialDetail>();

                foreach (var c in selectedCases)
                {
                    var activeChannels = c.Channels.Where(ch => opts.Channels.Contains(ch)).ToList();
                    foreach (var channel in activeChannels)
                    {
                        var res = await RunSingleSessionAsync(cellCfg, provName, modelId, target.Protocol, effort, c, channel).ConfigureAwait(false);
                        cellResults.Add(res);
                        allResults.Add(res);

                        var taskId = $"{c.Id}__{channel}";
                        var trial = new NormalizedTrialRecord(
                            TaskId: taskId,
                            Passed: res.FactPassed && res.Status is "PASS" or "SLOW_WARN",
                            Score: res.Score,
                            Status: res.Status == "SLOW_WARN" ? "PASS" : res.Status,
                            ElapsedMs: Math.Round(res.TotalWallMs, 1),
                            AgentElapsedMs: Math.Round(res.TotalLlmMs + res.TotalToolMs, 1),
                            InputTokens: (int)Math.Min(int.MaxValue, res.TotalInputTokens),
                            CacheTokens: (int)Math.Min(int.MaxValue, res.TotalCachedTokens),
                            OutputTokens: (int)Math.Min(int.MaxValue, res.TotalOutputTokens),
                            Turns: res.TotalRounds,
                            ToolCalls: res.TotalToolCalls,
                            ToolFailures: res.Turns.Sum(t => t.ToolFailures),
                            Note: res.Note);

                        var detail = new BenchTrialDetail(
                            TaskId: taskId,
                            Track: $"{c.Track}/{channel}",
                            Split: "dev",
                            Passed: trial.Passed,
                            Score: res.Score,
                            Status: res.Status,
                            ElapsedMs: Math.Round(res.TotalWallMs, 1),
                            Note: res.Note,
                            Metrics: new Dictionary<string, object?>
                            {
                                ["caseId"] = c.Id,
                                ["channel"] = channel.ToString(),
                                ["provider"] = provName,
                                ["model"] = modelId,
                                ["effort"] = effort.ToString(),
                                ["wallMs"] = res.TotalWallMs,
                                ["llmMs"] = res.TotalLlmMs,
                                ["toolMs"] = res.TotalToolMs,
                                ["rounds"] = res.TotalRounds,
                                ["toolCalls"] = res.TotalToolCalls,
                                ["earlyLaunched"] = res.TotalEarlyLaunched,
                                ["shellCalls"] = res.TotalShellCalls,
                                ["redundantCalls"] = res.TotalRedundantCalls,
                                ["inputTokens"] = res.TotalInputTokens,
                                ["cachedTokens"] = res.TotalCachedTokens,
                                ["cacheHitPct"] = res.CacheHitPct,
                                ["outputTokens"] = res.TotalOutputTokens,
                                ["reasoningTokens"] = res.TotalReasoningTokens,
                                ["reasoningRatioPct"] = res.ReasoningRatioPct,
                                ["worstTtfvtMs"] = res.WorstTtfvtMs,
                                ["maxSilentWaitRatio"] = res.MaxSilentWaitRatio,
                                ["diagnosticTags"] = res.DiagnosticTags,
                                ["turns"] = res.Turns
                            },
                            Checks: res.Turns.SelectMany(t => t.FactChecks.Select(fc => $"T{t.TurnIndex}: {fc}")).ToList());

                        cellTrials.Add(trial);
                        cellDetails.Add(detail);
                    }
                }

                // Persist each completed cell immediately so partial progress is crash-safe.
                var slug = SanitizeFileSlug($"{provName}_{modelId}_{effort}");
                var suiteMetrics = BuildCellSummaryMetrics(cellResults);
                var written = NormalizedScorecardWriter.Write(
                    outDir,
                    suite: "harness-efficiency-bench",
                    label: $"{provName}/{modelId} ({effort})",
                    agent: "athena",
                    model: modelId,
                    variant: $"provider={provName},effort={effort},proto={target.Protocol},tier={opts.Tier}",
                    trials: cellTrials,
                    details: cellDetails,
                    suiteMetrics: suiteMetrics,
                    redactor: redactor,
                    filePrefix: $"eff_{slug}");
                Console.WriteLine($"  [SAVED CELL] {written.MarkdownPath}");

                // Incrementally refresh rolling matrix summary after every cell!
                WriteMatrixReports(allResults, matrixReportPath, matrixJsonPath);
            }
        }

        WriteMatrixReports(allResults, matrixReportPath, matrixJsonPath);
        return (allResults, matrixReportPath, matrixJsonPath);
    }

    private async Task<EfficiencySessionResult> RunSingleSessionAsync(
        AppConfig cfg,
        string provider,
        string model,
        ProviderProtocol protocol,
        ReasoningEffort effort,
        EfficiencyCaseSpec c,
        BenchChannel channel)
    {
        Console.WriteLine($"  >> [{channel,-11}] {c.Id} ({c.Turns.Count} turn(s)) ...");
        var turnResults = new List<EfficiencyTurnTelemetry>();
        var priorReplies = new List<string>();

        await using var adapter = await ChannelAdapterFactory.CreateAsync(channel, cfg, opts.RepoRoot, c).ConfigureAwait(false);
        for (var i = 0; i < c.Turns.Count; i++)
        {
            var tSpec = c.Turns[i];
            var timeoutSec = c.Id.StartsWith("S6_", StringComparison.OrdinalIgnoreCase)
                ? Math.Min(tSpec.MaxWallSeconds, opts.HeavyTurnTimeoutSeconds)
                : Math.Min(tSpec.MaxWallSeconds, opts.DefaultTurnTimeoutSeconds);

            var tRes = await adapter.ExecuteTurnAsync(i + 1, tSpec, c, timeoutSec, priorReplies).ConfigureAwait(false);
            turnResults.Add(tRes);
            priorReplies.Add(tRes.ReplyPreview);

            var tagsStr = tRes.DiagnosticTags.Count > 0 ? $" tags=[{string.Join(",", tRes.DiagnosticTags)}]" : "";
            Console.WriteLine(
                $"     T{tRes.TurnIndex}: {(tRes.Succeeded ? (tRes.FactPassed ? "OK  " : "FACT") : (tRes.TimedOut ? "TOUT" : "ERR "))} " +
                $"wall={tRes.WallMs / 1000.0,5:F1}s (llm={tRes.LlmTotalMs / 1000.0,5:F1}s tool={tRes.ToolTotalMs / 1000.0,4:F1}s ttfvt={(tRes.TtfvtMs ?? tRes.WallMs) / 1000.0,5:F1}s) " +
                $"rnd={tRes.LlmRounds,2} tc={tRes.ToolCallsTotal,2}(sh={tRes.ShellToolCount,2},e={tRes.EarlyLaunchedCount,2},dup={tRes.RedundantToolCalls}) " +
                $"out={tRes.OutputTokens,5}(r={tRes.ReasoningTokens,5} {tRes.ReasoningRatioPct,4:F0}%) cache={tRes.CacheHitPct,4:F0}% tps={tRes.OutputTps,5:F1}{tagsStr}");

            // Stop remaining turns of a multi-turn session if an earlier turn timed out or errored fatally.
            if (!tRes.Succeeded) break;
        }

        var totalWall = turnResults.Sum(t => t.WallMs);
        var totalLlm = turnResults.Sum(t => t.LlmTotalMs);
        var totalTool = turnResults.Sum(t => t.ToolTotalMs);
        var totalRounds = turnResults.Sum(t => t.LlmRounds);
        var totalTools = turnResults.Sum(t => t.ToolCallsTotal);
        var totalEarly = turnResults.Sum(t => t.EarlyLaunchedCount);
        var totalShell = turnResults.Sum(t => t.ShellToolCount);
        var totalRedundant = turnResults.Sum(t => t.RedundantToolCalls);
        var totalIn = turnResults.Sum(t => t.InputTokens);
        var totalCached = turnResults.Sum(t => t.CachedTokens);
        var totalOut = turnResults.Sum(t => t.OutputTokens);
        var totalReas = turnResults.Sum(t => t.ReasoningTokens);
        var cachePct = totalIn > 0 ? Math.Round(100.0 * totalCached / totalIn, 1) : 0.0;
        var reasPct = totalOut > 0 ? Math.Round(100.0 * totalReas / totalOut, 1) : 0.0;
        var maxSilent = turnResults.Count > 0 ? turnResults.Max(t => t.SilentWaitRatio) : 0.0;
        double? worstTtfvt = turnResults.Count > 0 ? turnResults.Max(t => t.TtfvtMs ?? t.WallMs) : null;
        var allTags = turnResults.SelectMany(t => t.DiagnosticTags).Distinct(StringComparer.Ordinal).ToList();

        var allTurnsCompleted = turnResults.Count == c.Turns.Count && turnResults.All(t => t.Succeeded);
        var anyTimeout = turnResults.Any(t => t.TimedOut);
        var factPassed = allTurnsCompleted && turnResults.All(t => t.FactPassed);
        var withinBudget = turnResults.Zip(c.Turns).All(pair => pair.First.LlmRounds <= pair.Second.SoftRoundBudget);
        var efficiencyPassed = allTurnsCompleted && withinBudget && totalRedundant <= 1;

        var status = anyTimeout
            ? "TIMEOUT"
            : (!allTurnsCompleted ? "ERROR"
                : (!factPassed ? "FAIL"
                    : (efficiencyPassed ? "PASS" : "SLOW_WARN")));

        // Transparent composite score: 60% factual correctness + 40% efficiency (rounds/redundancy/scan hygiene)
        double score = 0;
        if (allTurnsCompleted)
        {
            var factRate = turnResults.Count(t => t.FactPassed) / (double)c.Turns.Count;
            var budgetSum = c.Turns.Sum(t => Math.Max(1, t.SoftRoundBudget));
            var roundRatio = totalRounds <= budgetSum ? 1.0 : Math.Max(0.15, (double)budgetSum / totalRounds);
            var dupPenalty = Math.Min(0.5, totalRedundant * 0.12);
            score = Math.Round(60.0 * factRate + 40.0 * Math.Max(0.0, roundRatio - dupPenalty), 1);
        }

        var note = $"wall={totalWall / 1000.0:F1}s, rnd={totalRounds}, tc={totalTools}(sh={totalShell},dup={totalRedundant}), reas={reasPct:F0}%, cache={cachePct:F0}%"
                   + (allTags.Count > 0 ? $" | {string.Join(",", allTags)}" : "");

        return new EfficiencySessionResult(
            CaseId: c.Id,
            Track: c.Track,
            Title: c.Title,
            Channel: channel,
            Provider: provider,
            Model: model,
            Effort: effort,
            Protocol: protocol,
            FactPassed: factPassed,
            EfficiencyPassed: efficiencyPassed,
            Status: status,
            Score: score,
            TotalWallMs: Math.Round(totalWall, 1),
            TotalLlmMs: Math.Round(totalLlm, 1),
            TotalToolMs: Math.Round(totalTool, 1),
            TotalRounds: totalRounds,
            TotalToolCalls: totalTools,
            TotalEarlyLaunched: totalEarly,
            TotalShellCalls: totalShell,
            TotalRedundantCalls: totalRedundant,
            TotalInputTokens: totalIn,
            TotalCachedTokens: totalCached,
            TotalOutputTokens: totalOut,
            TotalReasoningTokens: totalReas,
            CacheHitPct: cachePct,
            ReasoningRatioPct: reasPct,
            MaxSilentWaitRatio: maxSilent,
            WorstTtfvtMs: worstTtfvt.HasValue ? Math.Round(worstTtfvt.Value, 1) : null,
            DiagnosticTags: allTags,
            Turns: turnResults,
            Note: note);
    }

    private static Dictionary<string, object?> BuildCellSummaryMetrics(IReadOnlyList<EfficiencySessionResult> list)
    {
        var d = new Dictionary<string, object?>();
        foreach (var ch in new[] { BenchChannel.Glaux, BenchChannel.Ergasterion, BenchChannel.Peripatos })
        {
            var sub = list.Where(r => r.Channel == ch).ToList();
            if (sub.Count == 0) continue;
            d[$"{ch}_avgWallSec"] = Math.Round(sub.Average(x => x.TotalWallMs) / 1000.0, 2);
            d[$"{ch}_avgRounds"] = Math.Round(sub.Average(x => (double)x.TotalRounds), 2);
            d[$"{ch}_avgTools"] = Math.Round(sub.Average(x => (double)x.TotalToolCalls), 2);
            d[$"{ch}_avgReasoningPct"] = Math.Round(sub.Average(x => x.ReasoningRatioPct), 1);
            d[$"{ch}_factPassRatePct"] = Math.Round(100.0 * sub.Count(x => x.FactPassed) / sub.Count, 1);
        }
        return d;
    }

    private void WriteMatrixReports(
        IReadOnlyList<EfficiencySessionResult> all,
        string reportPath,
        string jsonPath)
    {
        var json = redactor.Scrub(JsonSerializer.Serialize(all, JsonOpts)) + "\n";
        if (redactor.ContainsSecret(json))
            throw new InvalidOperationException("FATAL: Secret detected in matrix JSON output.");
        File.WriteAllText(jsonPath, json, new UTF8Encoding(false));

        var md = BuildMatrixMarkdown(all);
        var scrubbedMd = redactor.Scrub(md);
        if (redactor.ContainsSecret(scrubbedMd))
            throw new InvalidOperationException("FATAL: Secret detected in matrix Markdown output.");
        File.WriteAllText(reportPath, scrubbedMd, new UTF8Encoding(false));
    }

    private static string BuildMatrixMarkdown(IReadOnlyList<EfficiencySessionResult> all)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AthenaAgent 全项目 Harness 运行效率对照报告");
        sb.AppendLine();
        sb.AppendLine($"- **生成时间**：{DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- **总会话样本**：{all.Count}（单轮 `{all.Count(x => x.Track == "Single")}` + 多轮 `{all.Count(x => x.Track == "Multi")}`）");
        sb.AppendLine();

        // 1. Provider x Effort x Channel aggregate matrix
        sb.AppendLine("## 1. 端点 × 推理档位 × 通道总览");
        sb.AppendLine();
        sb.AppendLine("| 供应商 / 模型 | 档位 | 通道 | 样本数 | 事实通过 | 平均耗时(s) | 平均轮数 | 平均工具(Shell/抢跑/重复) | 平均推理占比 | 平均输出速率(tok/s) | 平均缓存命中 |");
        sb.AppendLine("|---|---|---|---:|---:|---:|---:|---|---:|---:|---:|");

        var groups = all
            .GroupBy(r => (r.Provider, r.Model, r.Effort, r.Channel))
            .OrderBy(g => g.Key.Provider, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Model, StringComparer.Ordinal)
            .ThenByDescending(g => (int)g.Key.Effort)
            .ThenBy(g => g.Key.Channel);

        foreach (var g in groups)
        {
            var list = g.ToList();
            var factOk = list.Count(x => x.FactPassed);
            var avgWall = list.Average(x => x.TotalWallMs) / 1000.0;
            var avgRnd = list.Average(x => (double)x.TotalRounds);
            var avgTc = list.Average(x => (double)x.TotalToolCalls);
            var avgSh = list.Average(x => (double)x.TotalShellCalls);
            var avgEl = list.Average(x => (double)x.TotalEarlyLaunched);
            var avgDup = list.Average(x => (double)x.TotalRedundantCalls);
            var sumOut = list.Sum(x => x.TotalOutputTokens);
            var sumReas = list.Sum(x => x.TotalReasoningTokens);
            var sumLlmSec = list.Sum(x => x.TotalLlmMs) / 1000.0;
            var sumIn = list.Sum(x => x.TotalInputTokens);
            var sumCache = list.Sum(x => x.TotalCachedTokens);
            var reasPct = sumOut > 0 ? 100.0 * sumReas / sumOut : 0.0;
            var tps = sumLlmSec > 0 ? sumOut / sumLlmSec : 0.0;
            var cachePct = sumIn > 0 ? 100.0 * sumCache / sumIn : 0.0;

            sb.AppendLine($"| `{g.Key.Provider}/{g.Key.Model}` | `{g.Key.Effort}` | **{g.Key.Channel}** | {list.Count} | {factOk}/{list.Count} | **{avgWall:F1}s** | {avgRnd:F1} | {avgTc:F1} ({avgSh:F1}/{avgEl:F1}/{avgDup:F1}) | {reasPct:F1}% | {tps:F1} | {cachePct:F1}% |");
        }

        // 2. Shared Harness vs Channel-Specific Fault Attribution
        sb.AppendLine();
        sb.AppendLine("## 2. 诊断标签归因矩阵（共享 Harness 问题 vs 单通道问题）");
        sb.AppendLine();
        var allTags = all.SelectMany(r => r.DiagnosticTags).Distinct(StringComparer.Ordinal).OrderBy(x => x).ToList();
        if (allTags.Count == 0)
        {
            sb.AppendLine("无异常诊断标签触发。");
        }
        else
        {
            sb.AppendLine("| 诊断标签 | Glaux 触发数 | Ergasterion 触发数 | Peripatos 触发数 | 归因判定 |");
            sb.AppendLine("|---|---:|---:|---:|---|");
            foreach (var tag in allTags)
            {
                var gCnt = all.Count(r => r.Channel == BenchChannel.Glaux && r.DiagnosticTags.Contains(tag));
                var eCnt = all.Count(r => r.Channel == BenchChannel.Ergasterion && r.DiagnosticTags.Contains(tag));
                var pCnt = all.Count(r => r.Channel == BenchChannel.Peripatos && r.DiagnosticTags.Contains(tag));
                var attr = (gCnt > 0 && (eCnt > 0 || pCnt > 0))
                    ? (gCnt >= 2 * Math.Max(1, Math.Max(eCnt, pCnt)) ? "共享 Harness 存在，但 Glaux 明显放大" : "全项目共享 Harness 共性问题")
                    : (gCnt > 0 ? "Glaux 封装层专属问题" : "主对话（Ergasterion/Peripatos）路径问题");
                sb.AppendLine($"| `{tag}` | {gCnt} | {eCnt} | {pCnt} | {attr} |");
            }
        }

        // 3. Per-case side-by-side comparison across channels for each (Provider, Effort)
        sb.AppendLine();
        sb.AppendLine("## 3. 逐用例三通道明细对比");
        foreach (var cell in all.GroupBy(r => (r.Provider, r.Model, r.Effort))
            .OrderBy(g => g.Key.Provider, StringComparer.Ordinal)
            .ThenByDescending(g => (int)g.Key.Effort))
        {
            sb.AppendLine();
            sb.AppendLine($"### {cell.Key.Provider} / {cell.Key.Model} — `{cell.Key.Effort}`");
            sb.AppendLine();
            sb.AppendLine("| 用例 | 通道 | 状态 | 耗时(s) | LLM/工具(s) | 最差首字(s) | 轮数 | 工具(Sh/Early/Dup) | 输出(推理%) | 缓存% | 诊断标签 |");
            sb.AppendLine("|---|---|---|---:|---|---:|---:|---|---:|---:|---|");
            foreach (var r in cell.OrderBy(x => x.CaseId, StringComparer.Ordinal).ThenBy(x => x.Channel))
            {
                var tags = r.DiagnosticTags.Count > 0 ? string.Join(", ", r.DiagnosticTags) : "—";
                var ttfvt = r.WorstTtfvtMs.HasValue ? $"{r.WorstTtfvtMs.Value / 1000.0:F1}" : "—";
                sb.AppendLine($"| `{r.CaseId}` | {r.Channel} | **{r.Status}** | {r.TotalWallMs / 1000.0:F1} | {r.TotalLlmMs / 1000.0:F1}/{r.TotalToolMs / 1000.0:F1} | {ttfvt} | {r.TotalRounds} | {r.TotalToolCalls} ({r.TotalShellCalls}/{r.TotalEarlyLaunched}/{r.TotalRedundantCalls}) | {r.TotalOutputTokens} ({r.ReasoningRatioPct:F0}%) | {r.CacheHitPct:F0}% | {tags} |");
            }
        }

        // 4. Multi-turn per-turn trajectory (M1, M2, ...)
        var multiRuns = all.Where(r => r.Track == "Multi").ToList();
        if (multiRuns.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 4. 多轮对话逐轮曲线明细");
            sb.AppendLine();
            sb.AppendLine("| 供应商 | 档位 | 用例 | 通道 | Turn | 事实 | 耗时(s) | 轮数 | 工具 | 输入(缓存%) | 输出(推理%) | 首字(s) | 标签 |");
            sb.AppendLine("|---|---|---|---|---:|---|---:|---:|---:|---:|---:|---:|---|");
            foreach (var r in multiRuns
                .OrderBy(x => x.CaseId, StringComparer.Ordinal)
                .ThenBy(x => x.Provider, StringComparer.Ordinal)
                .ThenByDescending(x => (int)x.Effort)
                .ThenBy(x => x.Channel))
            {
                foreach (var t in r.Turns)
                {
                    var tags = t.DiagnosticTags.Count > 0 ? string.Join(",", t.DiagnosticTags) : "—";
                    sb.AppendLine($"| {r.Provider} | {r.Effort} | `{r.CaseId}` | {r.Channel} | T{t.TurnIndex} | {(t.FactPassed ? "OK" : "FAIL")} | {t.WallMs / 1000.0:F1} | {t.LlmRounds} | {t.ToolCallsTotal} | {t.InputTokens} ({t.CacheHitPct:F0}%) | {t.OutputTokens} ({t.ReasoningRatioPct:F0}%) | {(t.TtfvtMs ?? t.WallMs) / 1000.0:F1} | {tags} |");
                }
            }
        }

        return sb.ToString();
    }

    private static string SanitizeFileSlug(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '_');
        return sb.ToString().Trim('_');
    }
}
