#pragma warning disable CA2000 // Standalone eval CLI explicitly disposes its ServiceProvider and async services.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Athena.EvalCli;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using OpenAI.Chat;
using Serilog;
using Serilog.Events;

var opts = EvalCliOptions.Parse(args);
var cliVersion = typeof(EvalCliOptions).Assembly.GetName().Version?.ToString() ?? "1.0.0";
var athenaVersion = typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown";

if (opts.ShowVersion)
{
    Console.WriteLine($"AthenaEvalCli {cliVersion} (Athena.UI {athenaVersion})");
    return 0;
}

AppBuilder.Configure<Application>()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions())
    .SetupWithoutStarting();
SynchronizationContext.SetSynchronizationContext(null);

if (opts.SelfCheck)
{
    return await RunSelfCheckAsync(cliVersion, athenaVersion);
}

var ownsDataDir = string.IsNullOrWhiteSpace(opts.DataDir);
var dataDir = ownsDataDir
    ? Path.Combine(Path.GetTempPath(), $"athena-eval-data-{Guid.NewGuid():N}")
    : Path.GetFullPath(opts.DataDir!);
Directory.CreateDirectory(dataDir);

var logPath = Path.Combine(dataDir, "eval-run.log");
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Warning()
    .WriteTo.File(logPath, restrictedToMinimumLevel: LogEventLevel.Warning)
    .CreateLogger();

var swTotal = Stopwatch.StartNew();
long? ttftMs = null;
long? firstReasoningMs = null;
void MarkFirstToken() => ttftMs ??= swTotal.ElapsedMilliseconds;

var roundUsages = new List<object>();
long sumInput = 0, sumCached = 0, sumOutput = 0, sumTotal = 0;
long peakInputTokens = 0;
var clearingCount = 0;
var clearedToolResultsTotal = 0;
var compactionCount = 0;
var compactedMessagesTotal = 0;
long reasoningChars = 0;
var reasoningDeltas = 0;
var providerRetries = 0;
var ptcChildren = 0;
ChatTurnFailure? failure = null;
string? exceptionText = null;
var timedOut = false;
var signalTerminated = false;
var replyBuilder = new StringBuilder();
var replyLock = new object();
var traceWriteLock = new object();
var toolCallCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
var toolFailedCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
var toolSequence = new List<object>();
var declaredToolsCount = 0;
var declaredToolsBytes = 0;
var declaredToolsOfficeHintCount = 0;
var declaredToolsOfficeHintBytes = 0;

var paths = new IsolatedPathService(dataDir);
AppConfig config;
EffectiveOpenAiModel resolvedMain;
EffectiveOpenAiModel resolvedApproval;
EffectiveOpenAiModel resolvedSubAgent;
string prompt;

try
{
    prompt = opts.ResolvePrompt();
    config = EvalConfigBuilder.Build(opts, paths);
    resolvedMain = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.MainConversation);
    resolvedApproval = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.Approval);
    resolvedSubAgent = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.SubAgent);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AthenaEvalCli configuration error: {ex.GetType().Name}: {ex.Message}");
    Log.CloseAndFlush();
    if (ownsDataDir) TryDeleteDirectory(dataDir);
    return 1;
}

var staticConfig = new BenchmarkConfigService(config, Path.Combine(dataDir, "config.json"));
var sessions = new ConversationSessionAccessor();
var prompter = new AutoAllowPrompter();
var clarifier = new AutoSkipClarifier();
CountingApprovalEvaluator? countingJudge = null;

typeof(App).GetField("_platformPathService", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, paths);
var services = new ServiceCollection();
var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new InvalidOperationException("App.ConfigureServices not found.");
configure.Invoke(null, [services]);

services.AddSingleton<IConfigService>(staticConfig);
services.AddSingleton<IPlatformPathService>(paths);
services.AddSingleton<IConversationSessionAccessor>(sessions);
services.AddSingleton<ISystemNotificationService>(new NullNotificationService());
services.AddSingleton<IToolApprovalPrompter>(prompter);
services.AddSingleton<IUserClarificationPrompter>(clarifier);
services.AddSingleton<IKnowledgeBaseService>(_ => new KnowledgeBaseService(Log.Logger, platformPathService: paths));
services.AddSingleton<IAiToolApprovalEvaluator>(sp =>
{
    var runtimeFactory = sp.GetRequiredService<OpenAiModelRuntimeFactory>();
    var real = new AiToolApprovalEvaluator(runtimeFactory, Log.ForContext<AiToolApprovalEvaluator>());
    countingJudge = new CountingApprovalEvaluator(real);
    return countingJudge;
});

Directory.CreateDirectory(opts.WorkspaceDir);
Environment.CurrentDirectory = opts.WorkspaceDir;

var timeline = new ExecutionTimelineCollector($"eval-{Guid.NewGuid():N}", Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);

await using (var sp = services.BuildServiceProvider())
{
    try
    {
        var wsService = sp.GetRequiredService<IWorkspaceService>();
        var wsProfile = new WorkspaceProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "eval-workspace",
            DirectoryPath = opts.WorkspaceDir
        };
        await wsService.SaveAsync(wsProfile);

        var registry = sp.GetRequiredService<IFunctionRegistry>();
        var declaredTools = ResolveDeclaredTools(registry, false);
        declaredToolsCount = declaredTools.Length;
        declaredToolsBytes = MeasureToolsUtf8Bytes(declaredTools);
        var declaredToolsHint = ResolveDeclaredTools(registry, opts.OfficeHint);
        declaredToolsOfficeHintCount = declaredToolsHint.Length;
        declaredToolsOfficeHintBytes = MeasureToolsUtf8Bytes(declaredToolsHint);

        var chatService = sp.GetRequiredService<IChatService>();
        var convId = $"eval-{Guid.NewGuid():N}"[..24];
        var context = new ConversationContext
        {
            ConversationId = convId,
            WorkspaceId = wsProfile.Id,
            WorkspaceDirectoryPath = opts.WorkspaceDir
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(opts.TimeoutSeconds));
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            signalTerminated = true;
            try { cts.Cancel(); } catch { }
        });
        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            signalTerminated = true;
            try { cts.Cancel(); } catch { }
        });

        object BuildTraceReport(bool inProgress)
        {
            var snapNow = timeline.Snapshot();
            var (ovlMs, pkTools, tlToolSpans, tlPtcSpans, wkSpans, wkMs) = AnalyzeTimeline(snapNow);
            var warnsNow = File.Exists(logPath)
                ? File.ReadAllLines(logPath, Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Take(40)
                    .Select(l => l.Length <= 240 ? l : l[..240] + "…")
                    .ToArray()
                : [];
            string replyNow;
            lock (replyLock) replyNow = replyBuilder.ToString();
            object[] roundUsagesSnap;
            lock (roundUsages) roundUsagesSnap = roundUsages.ToArray();
            object[] toolSeqSnap;
            lock (toolSequence) toolSeqSnap = toolSequence.ToArray();
            var inNow = Interlocked.Read(ref sumInput);
            var cachedNow = Interlocked.Read(ref sumCached);
            var outNow = Interlocked.Read(ref sumOutput);
            var totalNow = Interlocked.Read(ref sumTotal);
            var okNow = !inProgress && !timedOut && !signalTerminated && failure == null && exceptionText == null;
            return new
            {
                schemaVersion = "athena-eval-trace/v1",
                inProgress,
                cliVersion,
                athenaVersion,
                label = opts.Label,
                workspaceDir = opts.WorkspaceDir,
                provider = resolvedMain.ProviderDisplayName,
                providerUrl = resolvedMain.BaseUrl,
                protocol = resolvedMain.Protocol.ToString(),
                model = resolvedMain.Model,
                resolvedMainEffort = resolvedMain.Effort.ToString(),
                approvalModel = resolvedApproval.Model,
                resolvedApprovalEffort = resolvedApproval.Effort.ToString(),
                approvalRoleOverride = EvalConfigBuilder.TryGetRoleReasoningEffort(config.AiModels.Approval),
                subAgentModel = resolvedSubAgent.Model,
                resolvedSubAgentEffort = EvalConfigBuilder.TryGetRoleReasoningEffort(config.AiModels.SubAgent) ?? "Auto",
                approvalMode = config.ToolApprovalMode.ToString(),
                ptcEnabled = config.PtcEnabled,
                subAgentsEnabled = config.EnableSubAgents,
                skillsEnabled = config.EnableSkills,
                officeToolsMode = config.OfficeToolsMode.ToString(),
                sandboxUnrestrictedFs = opts.SandboxUnrestrictedFs,
                maxParallelToolCalls = config.MaxParallelToolCalls,
                succeeded = okNow,
                timedOut = timedOut || signalTerminated,
                signalTerminated,
                failure = failure?.Message,
                exception = exceptionText,
                wallMs = swTotal.ElapsedMilliseconds,
                ttftMs,
                firstReasoningMs,
                reasoningChars = Interlocked.Read(ref reasoningChars),
                reasoningDeltas = Volatile.Read(ref reasoningDeltas),
                declaredToolsCount,
                declaredToolsBytes,
                declaredToolsOfficeHintCount,
                declaredToolsOfficeHintBytes,
                modelRounds = roundUsagesSnap.Length,
                modelAttemptsTimeline = snapNow.ModelAttempts,
                providerRetries = Volatile.Read(ref providerRetries),
                toolCallsTotal = toolCallCounts.Values.Sum(),
                toolCallsFailed = toolFailedCounts.Values.Sum(),
                toolCallCounts = toolCallCounts.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                toolFailedCounts = toolFailedCounts.ToDictionary(kv => kv.Key, kv => kv.Value),
                ptcChildSpans = Math.Max(Volatile.Read(ref ptcChildren), tlPtcSpans),
                timelineToolSpans = tlToolSpans,
                modelToolOverlapMs = Math.Round(ovlMs, 1),
                peakConcurrentTools = pkTools,
                reactiveWakeupWaitSpans = wkSpans,
                reactiveWakeupWaitMs = Math.Round(wkMs, 1),
                approvalEvalCount = countingJudge?.CallCount ?? 0,
                approvalJudgeFailureCount = countingJudge?.JudgeFailureCount ?? 0,
                peakConcurrentApprovalEvals = countingJudge?.PeakConcurrent ?? 0,
                approvalEvalSumMs = countingJudge?.SumElapsedMs ?? 0,
                approvalPromptCount = prompter.Count,
                clarificationSkipCount = clarifier.Count,
                inputTokens = inNow,
                peakInputTokens = Interlocked.Read(ref peakInputTokens),
                cachedInputTokens = cachedNow,
                uncachedInputTokens = inNow - cachedNow,
                outputTokens = outNow,
                totalTokens = totalNow,
                cacheHitRate = inNow > 0 ? Math.Round((double)cachedNow / inNow, 4) : 0.0,
                clearingCount = Volatile.Read(ref clearingCount),
                clearedToolResultsTotal = Volatile.Read(ref clearedToolResultsTotal),
                compactionCount = Volatile.Read(ref compactionCount),
                compactedMessagesTotal = Volatile.Read(ref compactedMessagesTotal),
                warnLogLines = warnsNow,
                roundUsages = roundUsagesSnap,
                toolSequence = toolSeqSnap,
                replyPreview = replyNow.Length <= 2000 ? replyNow : replyNow[..2000] + "…",
                finalReply = replyNow
            };
        }

        void FlushTraceAtomic(bool inProgress)
        {
            if (string.IsNullOrWhiteSpace(opts.OutTracePath)) return;
            try
            {
                var fullOut = Path.GetFullPath(opts.OutTracePath);
                var dir = Path.GetDirectoryName(fullOut)!;
                Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(BuildTraceReport(inProgress), new JsonSerializerOptions { WriteIndented = true });
                lock (traceWriteLock)
                {
                    var tmp = Path.Combine(dir, $".{Path.GetFileName(fullOut)}.{Guid.NewGuid():N}.tmp");
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));
                    File.Move(tmp, fullOut, overwrite: true);
                }
            }
            catch
            {
                // 增量落盘尽力而为，不打断主执行流。
            }
        }

        swTotal.Restart();
        FlushTraceAtomic(inProgress: true);

        var streamTask = Task.Run(async () =>
        {
            using var convScope = sessions.Enter(convId);
            using var wsScope = sessions.EnterWorkspace(wsProfile.Id);
            await foreach (var delta in chatService.StreamMessageAsync(
                prompt,
                context,
                attachments: null,
                cancellationToken: cts.Token,
                onMessageAdded: msg =>
                {
                    if (msg.Role == "tool")
                    {
                        var name = msg.ToolName ?? "unknown";
                        toolCallCounts.AddOrUpdate(name, 1, (_, c) => c + 1);
                        var failed = false;
                        try
                        {
                            using var doc = JsonDocument.Parse(msg.Content ?? "{}");
                            if (doc.RootElement.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.False)
                                failed = true;
                        }
                        catch { }
                        if (failed) toolFailedCounts.AddOrUpdate(name, 1, (_, c) => c + 1);
                        lock (toolSequence)
                        {
                            toolSequence.Add(new { name, failed, atMs = swTotal.ElapsedMilliseconds, resultChars = (msg.Content ?? "").Length });
                        }
                        FlushTraceAtomic(inProgress: true);
                    }
                },
                onUsageReported: u =>
                {
                    Interlocked.Add(ref sumInput, u.InputTokens);
                    Interlocked.Add(ref sumCached, u.CachedInputTokens);
                    Interlocked.Add(ref sumOutput, u.OutputTokens);
                    Interlocked.Add(ref sumTotal, u.TotalTokens);
                    long currentPeak;
                    while (u.InputTokens > (currentPeak = Interlocked.Read(ref peakInputTokens)))
                    {
                        if (Interlocked.CompareExchange(ref peakInputTokens, u.InputTokens, currentPeak) == currentPeak)
                            break;
                    }
                    lock (roundUsages)
                    {
                        roundUsages.Add(new
                        {
                            round = roundUsages.Count + 1,
                            input = u.InputTokens,
                            cached = u.CachedInputTokens,
                            output = u.OutputTokens,
                            total = u.TotalTokens,
                            model = u.ModelId,
                            atMs = swTotal.ElapsedMilliseconds
                        });
                    }
                    FlushTraceAtomic(inProgress: true);
                },
                onToolResultsCleared: ids =>
                {
                    if (ids is { Count: > 0 })
                    {
                        Interlocked.Increment(ref clearingCount);
                        Interlocked.Add(ref clearedToolResultsTotal, ids.Count);
                        FlushTraceAtomic(inProgress: true);
                    }
                },
                onCompressionProgress: p =>
                {
                    if (p.Phase == CompressionProgressPhase.Committed)
                    {
                        Interlocked.Increment(ref compactionCount);
                        Interlocked.Add(ref compactedMessagesTotal, p.MessageCount);
                        FlushTraceAtomic(inProgress: true);
                    }
                },
                onToolCallArgumentsStreaming: _ => MarkFirstToken(),
                onReasoningDelta: r =>
                {
                    if (!string.IsNullOrEmpty(r))
                    {
                        firstReasoningMs ??= swTotal.ElapsedMilliseconds;
                        MarkFirstToken();
                        Interlocked.Add(ref reasoningChars, r.Length);
                        Interlocked.Increment(ref reasoningDeltas);
                    }
                },
                onProviderError: f => failure = f,
                onProviderRetry: _ => Interlocked.Increment(ref providerRetries),
                onPtcProgress: p =>
                {
                    if (p.Kind is "ToolFinished" or "ChildFinished" or "CallFinished")
                        Interlocked.Increment(ref ptcChildren);
                },
                executionTimeline: timeline))
            {
                if (!string.IsNullOrEmpty(delta))
                {
                    MarkFirstToken();
                    lock (replyLock) replyBuilder.Append(delta);
                }
            }
        });

        while (!streamTask.IsCompleted)
        {
            if (Dispatcher.UIThread.CheckAccess())
                Dispatcher.UIThread.RunJobs();
            if (streamTask.IsCompleted) break;
            Thread.Sleep(20);
        }

        try
        {
            await streamTask;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            timedOut = true;
            exceptionText = signalTerminated
                ? "Terminated by POSIX signal (SIGTERM/SIGINT)"
                : $"Timed out after {opts.TimeoutSeconds}s";
        }
        catch (Exception ex)
        {
            exceptionText = $"{ex.GetType().Name}: {ex.Message}";
        }
        if (cts.IsCancellationRequested) timedOut = true;
    }
    finally
    {
        swTotal.Stop();
        foreach (var svcTypeName in new[]
        {
            "Athena.UI.Services.Interfaces.IAgentShellSessionService",
            "Athena.UI.Services.Interfaces.IBackgroundJobService"
        })
        {
            var tSvc = typeof(App).Assembly.GetType(svcTypeName);
            if (tSvc != null && sp.GetService(tSvc) is IAsyncDisposable asyncDisp)
            {
                try { await asyncDisp.DisposeAsync(); } catch { }
            }
        }
        Log.CloseAndFlush();
    }
}

var snap = timeline.Snapshot();
var (modelToolOverlapMs, peakConcurrentTools, timelineToolSpans, timelinePtcChildSpans, reactiveWakeupWaitSpans, reactiveWakeupWaitMs) = AnalyzeTimeline(snap);
var warnLogLines = File.Exists(logPath)
    ? File.ReadAllLines(logPath, Encoding.UTF8)
        .Where(l => !string.IsNullOrWhiteSpace(l))
        .Take(40)
        .Select(l => l.Length <= 240 ? l : l[..240] + "…")
        .ToArray()
    : [];

var finalReply = replyBuilder.ToString();
var succeeded = !timedOut && !signalTerminated && failure == null && exceptionText == null;
var report = new
{
    schemaVersion = "athena-eval-trace/v1",
    inProgress = false,
    cliVersion,
    athenaVersion,
    label = opts.Label,
    workspaceDir = opts.WorkspaceDir,
    provider = resolvedMain.ProviderDisplayName,
    providerUrl = resolvedMain.BaseUrl,
    protocol = resolvedMain.Protocol.ToString(),
    model = resolvedMain.Model,
    resolvedMainEffort = resolvedMain.Effort.ToString(),
    approvalModel = resolvedApproval.Model,
    resolvedApprovalEffort = resolvedApproval.Effort.ToString(),
    approvalRoleOverride = EvalConfigBuilder.TryGetRoleReasoningEffort(config.AiModels.Approval),
    subAgentModel = resolvedSubAgent.Model,
    resolvedSubAgentEffort = EvalConfigBuilder.TryGetRoleReasoningEffort(config.AiModels.SubAgent) ?? "Auto",
    approvalMode = config.ToolApprovalMode.ToString(),
    ptcEnabled = config.PtcEnabled,
    subAgentsEnabled = config.EnableSubAgents,
    skillsEnabled = config.EnableSkills,
    officeToolsMode = config.OfficeToolsMode.ToString(),
    sandboxUnrestrictedFs = opts.SandboxUnrestrictedFs,
    maxParallelToolCalls = config.MaxParallelToolCalls,
    succeeded,
    timedOut = timedOut || signalTerminated,
    signalTerminated,
    failure = failure?.Message,
    exception = exceptionText,
    wallMs = swTotal.ElapsedMilliseconds,
    ttftMs,
    firstReasoningMs,
    reasoningChars,
    reasoningDeltas,
    declaredToolsCount,
    declaredToolsBytes,
    declaredToolsOfficeHintCount,
    declaredToolsOfficeHintBytes,
    modelRounds = roundUsages.Count,
    modelAttemptsTimeline = snap.ModelAttempts,
    providerRetries,
    toolCallsTotal = toolCallCounts.Values.Sum(),
    toolCallsFailed = toolFailedCounts.Values.Sum(),
    toolCallCounts = toolCallCounts.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
    toolFailedCounts = toolFailedCounts.ToDictionary(kv => kv.Key, kv => kv.Value),
    ptcChildSpans = Math.Max(ptcChildren, timelinePtcChildSpans),
    timelineToolSpans,
    modelToolOverlapMs = Math.Round(modelToolOverlapMs, 1),
    peakConcurrentTools,
    reactiveWakeupWaitSpans,
    reactiveWakeupWaitMs = Math.Round(reactiveWakeupWaitMs, 1),
    approvalEvalCount = countingJudge?.CallCount ?? 0,
    approvalJudgeFailureCount = countingJudge?.JudgeFailureCount ?? 0,
    peakConcurrentApprovalEvals = countingJudge?.PeakConcurrent ?? 0,
    approvalEvalSumMs = countingJudge?.SumElapsedMs ?? 0,
    approvalPromptCount = prompter.Count,
    clarificationSkipCount = clarifier.Count,
    inputTokens = sumInput,
    peakInputTokens = Interlocked.Read(ref peakInputTokens),
    cachedInputTokens = sumCached,
    uncachedInputTokens = sumInput - sumCached,
    outputTokens = sumOutput,
    totalTokens = sumTotal,
    cacheHitRate = sumInput > 0 ? Math.Round((double)sumCached / sumInput, 4) : 0.0,
    clearingCount = Volatile.Read(ref clearingCount),
    clearedToolResultsTotal = Volatile.Read(ref clearedToolResultsTotal),
    compactionCount = Volatile.Read(ref compactionCount),
    compactedMessagesTotal = Volatile.Read(ref compactedMessagesTotal),
    warnLogLines,
    roundUsages,
    toolSequence,
    replyPreview = finalReply.Length <= 2000 ? finalReply : finalReply[..2000] + "…",
    finalReply
};

if (!string.IsNullOrWhiteSpace(opts.OutTracePath))
{
    var fullOut = Path.GetFullPath(opts.OutTracePath);
    var outDir = Path.GetDirectoryName(fullOut)!;
    Directory.CreateDirectory(outDir);
    var tmpOut = Path.Combine(outDir, $".{Path.GetFileName(fullOut)}.{Guid.NewGuid():N}.tmp");
    File.WriteAllText(tmpOut, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    File.Move(tmpOut, fullOut, overwrite: true);
}

Console.WriteLine(
    $"[{opts.Label}] ok={succeeded} model={resolvedMain.Model} effort={resolvedMain.Effort} proto={resolvedMain.Protocol} " +
    $"wall={report.wallMs}ms rounds={report.modelRounds} tools={report.toolCallsTotal}(fail={report.toolCallsFailed}) " +
    $"decl={declaredToolsCount}({declaredToolsBytes}B) in={sumInput} cached={sumCached} unc={sumInput - sumCached} out={sumOutput} " +
    $"ovl={report.modelToolOverlapMs}ms wakeup={reactiveWakeupWaitSpans}({report.reactiveWakeupWaitMs}ms) jdg={report.approvalEvalCount}(pk={report.peakConcurrentApprovalEvals})");

if (ownsDataDir) TryDeleteDirectory(dataDir);
return succeeded ? 0 : (timedOut ? 2 : 1);

static async Task<int> RunSelfCheckAsync(string cliVer, string athenaVer)
{
    var tmpDir = Path.Combine(Path.GetTempPath(), $"athena-selfcheck-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try
    {
        // 1. SQLite native library check
        await using (var conn = new SqliteConnection("Data Source=:memory:"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT sqlite_version();";
            var ver = (string?)await cmd.ExecuteScalarAsync();
            if (string.IsNullOrWhiteSpace(ver)) throw new InvalidOperationException("SQLite returned empty version.");
        }

        // 2. DI + FunctionRegistry check
        var paths = new IsolatedPathService(tmpDir);
        var cfg = new AppConfig { OnboardingCompleted = true, ToolApprovalMode = ToolApprovalMode.Off };
        typeof(App).GetField("_platformPathService", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, paths);
        var services = new ServiceCollection();
        typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IConfigService>(new BenchmarkConfigService(cfg, Path.Combine(tmpDir, "config.json")));
        services.AddSingleton<IPlatformPathService>(paths);
        services.AddSingleton<ISystemNotificationService>(new NullNotificationService());
        services.AddSingleton<IToolApprovalPrompter>(new AutoAllowPrompter());
        services.AddSingleton<IUserClarificationPrompter>(new AutoSkipClarifier());
        services.AddSingleton<IKnowledgeBaseService>(_ => new KnowledgeBaseService(Log.Logger, platformPathService: paths));

        await using var sp = services.BuildServiceProvider();
        var reg = sp.GetRequiredService<IFunctionRegistry>();
        var tools = ResolveDeclaredTools(reg, false);

        // 3. Persistent PTY shell check
        var ptyOk = "skipped";
        if (sp.GetService<IAgentShellSessionService>() is { } shellSvc)
        {
            var req = new AgentShellCommandRequest(
                ScopeKey: "selfcheck",
                Command: "export ATHENA_SC=ok; printf '%s:%s' \"$ATHENA_SC\" \"$(pwd)\"",
                WorkingDirectory: tmpDir,
                DefaultWorkingDirectory: tmpDir,
                WaitForExit: true,
                TimeoutSeconds: 15,
                ResetSession: false,
                BackgroundOnTimeout: false,
                IsDaemon: false);
            var resultObj = await shellSvc.ExecuteAsync(req, CancellationToken.None).ConfigureAwait(false);
            if (!resultObj.IsSuccess || !resultObj.Output.Contains("ok:", StringComparison.Ordinal))
                throw new InvalidOperationException($"PTY self-check failed: ok={resultObj.IsSuccess} output={resultObj.Output}");
            ptyOk = "pass";
            await shellSvc.DisposeAsync();
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            selfCheck = "pass",
            cliVersion = cliVer,
            athenaVersion = athenaVer,
            declaredToolsCount = tools.Length,
            sqlite = "pass",
            pty = ptyOk,
            globalizationInvariant = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT") ?? "0"
        }));
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"SELF_CHECK_FAILED: {ex}");
        return 1;
    }
    finally
    {
        TryDeleteDirectory(tmpDir);
    }
}

static void TryDeleteDirectory(string path)
{
    try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
}

static ChatTool[] ResolveDeclaredTools(IFunctionRegistry registry, bool includeOfficeTools)
{
    var regType = registry.GetType();
    var mBool = regType.GetMethod("GetToolDefinitions", [typeof(bool)]);
    if (mBool != null)
        return ((System.Collections.IEnumerable)mBool.Invoke(registry, [includeOfficeTools])!).OfType<ChatTool>().ToArray();
    return registry.GetToolDefinitions().OfType<ChatTool>().ToArray();
}

static int MeasureToolsUtf8Bytes(ChatTool[] tools)
{
    var payload = tools.Select(t => new
    {
        type = "function",
        function = new
        {
            name = t.FunctionName,
            description = t.FunctionDescription,
            parameters = JsonSerializer.Deserialize<JsonElement>(t.FunctionParameters.ToString())
        }
    }).ToArray();
    return Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(payload));
}

static (double overlapMs, int peakTools, int toolSpans, int ptcChildSpans, int wakeupSpans, double wakeupMs) AnalyzeTimeline(ExecutionTimelineSnapshot snap)
{
    var spans = snap.Spans ?? [];
    var modelSpans = spans.Where(s => s.Lane == ExecutionTimelineLane.Model && s.EndUs is not null).ToArray();
    var toolSpans = spans.Where(s => s.Lane == ExecutionTimelineLane.Tools && s.EndUs is not null).ToArray();
    var ptcChildSpans = spans.Count(s => s.Lane == ExecutionTimelineLane.PtcTools);
    var wakeupSpans = spans.Where(s => s.Lane == ExecutionTimelineLane.System && s.Name == "background_job_wait" && s.EndUs is not null).ToArray();
    var wakeupMs = wakeupSpans.Sum(s => Math.Max(0, s.EndUs!.Value - s.StartUs)) / 1000.0;

    var overlaps = new List<(long s, long e)>();
    foreach (var m in modelSpans)
    {
        foreach (var tl in toolSpans)
        {
            var s = Math.Max(m.StartUs, tl.StartUs);
            var e = Math.Min(m.EndUs!.Value, tl.EndUs!.Value);
            if (e > s) overlaps.Add((s, e));
        }
    }
    overlaps.Sort((a, b) => a.s.CompareTo(b.s));
    long mergedUs = 0, curS = -1, curE = -1;
    foreach (var (s, e) in overlaps)
    {
        if (s > curE) { if (curE > curS) mergedUs += curE - curS; curS = s; curE = e; }
        else if (e > curE) curE = e;
    }
    if (curE > curS) mergedUs += curE - curS;

    var events = new List<(long t, int d)>();
    foreach (var tl in toolSpans)
    {
        if (tl.EndUs!.Value <= tl.StartUs) continue;
        events.Add((tl.StartUs, +1));
        events.Add((tl.EndUs.Value, -1));
    }
    events.Sort((a, b) => a.t != b.t ? a.t.CompareTo(b.t) : a.d.CompareTo(b.d));
    int cur = 0, peak = 0;
    foreach (var (_, d) in events) { cur += d; if (cur > peak) peak = cur; }
    return (mergedUs / 1000.0, peak, toolSpans.Length, ptcChildSpans, wakeupSpans.Length, wakeupMs);
}

sealed class CountingApprovalEvaluator(IAiToolApprovalEvaluator inner) : IAiToolApprovalEvaluator
{
    private int _calls, _inFlight, _peak, _judgeFailures;
    private long _sumMs;
    public int CallCount => Volatile.Read(ref _calls);
    public int PeakConcurrent => Volatile.Read(ref _peak);
    public int JudgeFailureCount => Volatile.Read(ref _judgeFailures);
    public long SumElapsedMs => Volatile.Read(ref _sumMs);

    public async Task<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        var cur = Interlocked.Increment(ref _inFlight);
        int prev;
        while ((prev = Volatile.Read(ref _peak)) < cur)
            if (Interlocked.CompareExchange(ref _peak, cur, prev) == prev) break;
        var sw = Stopwatch.StartNew();
        try
        {
            var decision = await inner.EvaluateAsync(request, cancellationToken).ConfigureAwait(false);
            if (decision.Source == ToolApprovalSource.JudgeFailure)
                Interlocked.Increment(ref _judgeFailures);
            return decision;
        }
        finally { sw.Stop(); Interlocked.Add(ref _sumMs, sw.ElapsedMilliseconds); Interlocked.Decrement(ref _inFlight); }
    }
}

sealed class AutoAllowPrompter : IToolApprovalPrompter
{
    private int _count;
    public int Count => Volatile.Read(ref _count);
    public Task<ToolApprovalScope> PromptAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
    { Interlocked.Increment(ref _count); return Task.FromResult(ToolApprovalScope.AllowOnce); }
}

sealed class AutoSkipClarifier : IUserClarificationPrompter
{
    private int _count;
    public int Count => Volatile.Read(ref _count);
    public Task<UserClarificationResponse> PromptAsync(UserClarificationRequest request, CancellationToken cancellationToken)
    { Interlocked.Increment(ref _count); return Task.FromResult(new UserClarificationResponse(UserClarificationOutcome.Skipped, [], "Non-interactive benchmark run: proceed autonomously.")); }
}

sealed class NullNotificationService : ISystemNotificationService
{
    public bool IsSupported => false;
    public Task ShowAsync(SystemNotificationRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task WithdrawAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

sealed class BenchmarkConfigService(AppConfig config, string path) : IConfigService
{
    public event EventHandler<AppConfig>? ConfigChanged { add { } remove { } }
    public string ConfigFilePath => path;
    public AppConfig Load() => config;
    public Task<AppConfig> LoadAsync() => Task.FromResult(config);
    public void Save(AppConfig updated) { }
    public Task SaveAsync(AppConfig updated) => Task.CompletedTask;
}

sealed class IsolatedPathService(string root) : IPlatformPathService
{
    public string GetAppDataDirectory() => root;
    public string GetConfigFilePath() => Path.Combine(root, "config.json");
    public string GetLogDirectory() => Path.Combine(root, "logs");
    public string GetKnowledgeBaseDirectory() => Path.Combine(root, "knowledge");
    public string GetHistoryDirectory() => Path.Combine(root, "history");
    public string GetPendingArchiveDirectory() => Path.Combine(root, "pending-archive");
    public string GetAttachmentDirectory() => Path.Combine(root, "attachments");
    public string GetImageGenerationSessionDirectory() => Path.Combine(root, "images");
    public string GetCronTasksFilePath() => Path.Combine(root, "cron.json");
    public string GetLegacyScheduledTasksFilePath() => Path.Combine(root, "scheduled.json");
    public string GetVectorStoreFilePath() => Path.Combine(root, "vectors.db");
    public string GetWorkspacesDirectory() => Path.Combine(root, "workspaces");
    public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(root, "workspaces", workspaceId, "knowledge");
}
