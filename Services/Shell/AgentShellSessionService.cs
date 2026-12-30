using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Shell;

/// <summary>
/// 用户主动中断终端命令时抛出的取消异常，随异常携带中断前已捕获的局部输出、工作目录与运行状态，
/// 既保持标准 <see cref="OperationCanceledException"/> 取消契约，又避免丢弃终端过程输出。
/// </summary>
public sealed class AgentShellCancelledException(AgentShellCommandResult partialResult, CancellationToken cancellationToken)
    : OperationCanceledException("Terminal command execution was cancelled by the user.", cancellationToken)
{
    public AgentShellCommandResult PartialResult { get; } = partialResult ?? throw new ArgumentNullException(nameof(partialResult));
}

/// <summary>
/// 面向 Agent 的持久 PTY Shell 会话池实现：
/// - 复用仓库既有 <see cref="TerminalSession"/>（Porta.Pty 1.0.7，保留 macOS 2 秒 ReaderShutdownTimeout 保护）；
/// - 主对话按 <c>conv:&lt;id&gt;</c> 复用会话，跨轮保留 cwd 与环境变量；
/// - 子代理按 <c>subagent:&lt;runId&gt;</c> 使用独立临时会话，结束后通过 <see cref="DisposeScopeAsync"/> 立即销毁；
/// - 全局最多 <see cref="MaxActiveSessions"/> 个活动会话（LRU 驱逐空闲会话），30 分钟空闲自动回收；
/// - 停止/超时先发 <c>Ctrl+C</c>（0x03）并给 1.5s 优雅退出窗口，仍卡死则 kill 并标记重建；
/// - <c>waitForExit=false</c> 或超时且 <c>backgroundOnTimeout=true</c> 时将该 PTY 直接转交 <see cref="IBackgroundJobService"/> 托管，
///   支持 <c>manage_background_jobs(status/wait/send_input/stop)</c>，同时为当前对话释放槽位避免阻塞后续命令。
/// </summary>
public sealed class AgentShellSessionService : IAgentShellSessionService
{
    public const int MaxActiveSessions = 8;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan InitReadyTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SoftInterruptGrace = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan IdleSweepInterval = TimeSpan.FromMinutes(5);
    private static readonly byte[] CtrlCBytes = [0x03];

    private readonly IBackgroundJobService? _backgroundJobs;
    private readonly ILiveTaskStreamService? _liveTaskStreams;
    private readonly ILogger _logger;
    private readonly AgentShellDialect _dialect;
    private readonly (string Executable, string[] Arguments, string DisplayName) _shellLaunch;
    private readonly ConcurrentDictionary<string, SessionSlot> _slots = new(StringComparer.Ordinal);
    private readonly object _poolGate = new();
    private readonly Timer _idleTimer;
    private int _disposed;

    public AgentShellSessionService(
        ILogger logger,
        IBackgroundJobService? backgroundJobs = null,
        ILiveTaskStreamService? liveTaskStreams = null)
    {
        _logger = logger.ForContext<AgentShellSessionService>();
        _backgroundJobs = backgroundJobs;
        _liveTaskStreams = liveTaskStreams;
        (_dialect, _shellLaunch) = ResolveAgentShell();
        _idleTimer = new Timer(_ => _ = SweepIdleSessionsSafeAsync(), null, IdleSweepInterval, IdleSweepInterval);
    }

    public static string ConversationScopeKey(string? conversationId)
        => string.IsNullOrWhiteSpace(conversationId) ? "conv:default" : $"conv:{conversationId.Trim()}";

    public static string SubAgentScopeKey(string runId)
        => $"subagent:{runId}";

    public string? GetCurrentWorkingDirectory(string? scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return null;
        return _slots.TryGetValue(scopeKey.Trim(), out var slot) ? slot.CurrentWorkingDirectory : null;
    }

    public async Task<AgentShellCommandResult> ExecuteAsync(
        AgentShellCommandRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(AgentShellSessionService));

        var scopeKey = string.IsNullOrWhiteSpace(request.ScopeKey) ? "conv:default" : request.ScopeKey.Trim();
        var defaultCwd = ResolveSafeDirectory(request.DefaultWorkingDirectory);
        var explicitCwd = string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : request.WorkingDirectory.Trim();
        if (explicitCwd != null && !Directory.Exists(explicitCwd))
        {
            return new AgentShellCommandResult(
                IsSuccess: false,
                ExitCode: 1,
                Output: $"Working directory does not exist: {explicitCwd}",
                RunTime: TimeSpan.Zero,
                ProcessId: 0,
                WorkingDirectory: GetCurrentWorkingDirectory(scopeKey) ?? defaultCwd,
                SessionReset: false,
                Backgrounded: false,
                TimedOut: false,
                Message: $"Working directory does not exist: {explicitCwd}");
        }

        // 先顺手回收已超时的空闲会话，腾出配额。
        await EvictIdleOrLruIfNeededAsync(scopeKey).ConfigureAwait(false);

        SessionSlot? slot;
        lock (_poolGate)
        {
            if (!_slots.TryGetValue(scopeKey, out slot))
            {
                if (_slots.Count >= MaxActiveSessions)
                {
                    return new AgentShellCommandResult(
                        IsSuccess: false,
                        ExitCode: -1,
                        Output: string.Empty,
                        RunTime: TimeSpan.Zero,
                        ProcessId: 0,
                        WorkingDirectory: defaultCwd,
                        SessionReset: false,
                        Backgrounded: false,
                        TimedOut: false,
                        Message: $"Active persistent shell session limit reached ({MaxActiveSessions}). Wait for another session to finish or stop idle sessions.");
                }
                var created = new SessionSlot(scopeKey, defaultCwd);
                try
                {
                    _slots[scopeKey] = created;
                    slot = created;
                    created = null;
                }
                finally
                {
                    created?.Dispose();
                }
            }
        }

        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        var sessionReset = false;
        try
        {
            slot.IsBusy = true;
            slot.LastUsedUtc = DateTimeOffset.UtcNow;

            if (request.ResetSession && slot.Session != null)
            {
                await DisposeSlotSessionAsync(slot, graceful: true).ConfigureAwait(false);
                slot.CurrentWorkingDirectory = explicitCwd ?? defaultCwd;
                sessionReset = true;
            }

            if (slot.Session == null || !slot.Session.IsRunning)
            {
                if (slot.Session != null)
                {
                    await DisposeSlotSessionAsync(slot, graceful: true).ConfigureAwait(false);
                    sessionReset = true;
                }
                var spawnCwd = explicitCwd ?? ResolveSafeDirectory(slot.CurrentWorkingDirectory ?? defaultCwd);
                await SpawnAndInitializeAsync(slot, spawnCwd, cancellationToken).ConfigureAwait(false);
            }

            // 情况 0：显式守护进程启动（waitForExit=false && isDaemon=true）→
            // 在持久 PTY 中继承 cwd 与环境变量以 setsid/脱离方式启动独立后台进程组，
            // 重定向到独立日志文件并交由 BackgroundJobService 跟踪，同时保留当前持久 PTY 槽位不被占用。
            if (!request.WaitForExit && request.IsDaemon)
            {
                return await StartDetachedDaemonAsync(slot, request, explicitCwd, defaultCwd, sw, sessionReset, cancellationToken)
                    .ConfigureAwait(false);
            }

            var session = slot.Session!;
            var nonce = ShellCommandFraming.NewNonce();
            var framed = ShellCommandFraming.BuildFramedCommand(
                _dialect,
                nonce,
                request.Command,
                explicitCwd);

            var runConversationId = ExtractConversationId(slot.ScopeKey);
            var initialRunCwd = explicitCwd ?? slot.CurrentWorkingDirectory ?? defaultCwd;
            var liveRunId = _liveTaskStreams?.StartRun(
                runConversationId,
                request.Command,
                initialRunCwd,
                toolCallId: request.ToolCallId,
                isDaemon: request.IsDaemon).RunId;

            Action<string>? liveChunkSink = liveRunId != null
                ? chunk => _liveTaskStreams!.AppendOutput(liveRunId, chunk)
                : null;
            var parser = new ShellFrameParser(nonce, onBodyChunk: liveChunkSink);
            var decoder = Encoding.UTF8.GetDecoder();
            var completedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var parserLock = new object();

            void OnOutput(object? _, TerminalOutputEventArgs args)
            {
                if (args.Data.Length == 0) return;
                lock (parserLock)
                {
                    var text = DecodeUtf8Chunk(decoder, args.Data);
                    if (parser.Feed(text))
                        completedTcs.TrySetResult(true);
                }
            }

            void OnExited(object? _, EventArgs __) => completedTcs.TrySetResult(false);

            session.OutputReceived += OnOutput;
            session.Exited += OnExited;

            var detachedToBackground = false;
            try
            {
                await session.WriteAsync(Encoding.UTF8.GetBytes(framed), cancellationToken).ConfigureAwait(false);

                // 情况 1：显式非阻塞后台启动（waitForExit=false）→ 立即分离该 PTY 到 BackgroundJobService。
                if (!request.WaitForExit)
                {
                    if (_backgroundJobs == null)
                    {
                        await SoftInterruptOrKillAsync(slot, session, completedTcs).ConfigureAwait(false);
                        if (liveRunId != null)
                            _liveTaskStreams!.CompleteRun(liveRunId, LiveTaskRunState.Failed, -1, slot.CurrentWorkingDirectory ?? defaultCwd);
                        return new AgentShellCommandResult(
                            IsSuccess: false,
                            ExitCode: -1,
                            Output: string.Empty,
                            RunTime: sw.Elapsed,
                            ProcessId: session.ProcessId,
                            WorkingDirectory: slot.CurrentWorkingDirectory ?? defaultCwd,
                            SessionReset: sessionReset,
                            Backgrounded: false,
                            TimedOut: false,
                            Message: "Background job service is not available for waitForExit=false.",
                            LiveRunId: liveRunId);
                    }

                    // 短暂等待 80ms 收集即时启动输出或瞬间结束的命令。
                    await Task.WhenAny(completedTcs.Task, Task.Delay(80, cancellationToken)).ConfigureAwait(false);
                    var bgStart = DetachToBackgroundJob(
                        slot, session, request, parser, parserLock, completedTcs, OnOutput, OnExited, sw.Elapsed, sessionReset, timedOut: false, liveRunId);
                    detachedToBackground = bgStart.Backgrounded;
                    if (!detachedToBackground)
                    {
                        await SoftInterruptOrKillAsync(slot, session, completedTcs).ConfigureAwait(false);
                        if (liveRunId != null)
                            _liveTaskStreams!.CompleteRun(liveRunId, LiveTaskRunState.Failed, -1, slot.CurrentWorkingDirectory ?? defaultCwd);
                    }
                    return bgStart;
                }

                // 情况 2：阻塞等待完成 / 超时 / 用户停止。
                var timeoutSecs = Math.Clamp(request.TimeoutSeconds <= 0 ? 300 : request.TimeoutSeconds, 1, 1800);
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSecs));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

                try
                {
                    var finishedBySentinel = await completedTcs.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                    sw.Stop();

                    string output;
                    int exitCode;
                    string cwd;
                    lock (parserLock)
                    {
                        parser.FlushPartialLineToSink();
                        parser.AttachBodySink(null);
                        output = parser.GetCurrentOutput();
                        exitCode = finishedBySentinel ? parser.ExitCode : -1;
                        cwd = parser.WorkingDirectory ?? slot.CurrentWorkingDirectory ?? defaultCwd;
                    }

                    slot.CurrentWorkingDirectory = cwd;
                    if (!finishedBySentinel)
                    {
                        // Shell 进程自身退出（例如执行了 exit）→ 清理句柄，下次自动重建。
                        await DisposeSlotSessionAsync(slot).ConfigureAwait(false);
                        if (liveRunId != null)
                            _liveTaskStreams!.CompleteRun(liveRunId, LiveTaskRunState.Failed, exitCode, cwd);
                        return new AgentShellCommandResult(
                            IsSuccess: false,
                            ExitCode: exitCode,
                            Output: output,
                            RunTime: sw.Elapsed,
                            ProcessId: session.ProcessId,
                            WorkingDirectory: cwd,
                            SessionReset: true,
                            Backgrounded: false,
                            TimedOut: false,
                            Message: "Persistent shell exited during command execution; a fresh session will start on the next command.",
                            LiveRunId: liveRunId);
                    }

                    if (liveRunId != null)
                        _liveTaskStreams!.CompleteRun(liveRunId, exitCode == 0 ? LiveTaskRunState.Succeeded : LiveTaskRunState.Failed, exitCode, cwd);

                    return new AgentShellCommandResult(
                        IsSuccess: exitCode == 0,
                        ExitCode: exitCode,
                        Output: output,
                        RunTime: sw.Elapsed,
                        ProcessId: session.ProcessId,
                        WorkingDirectory: cwd,
                        SessionReset: sessionReset,
                        Backgrounded: false,
                        TimedOut: false,
                        LiveRunId: liveRunId);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    sw.Stop();
                    // 用户点“停止”：先发 Ctrl+C，给 1.5s 优雅中断窗口，卡死则 kill 并销毁会话；
                    // 在退订输出前捕获全部已打印输出（含 SIGINT 刷新内容），供主模型保留过程信息。
                    var killed = await SoftInterruptOrKillAsync(slot, session, completedTcs).ConfigureAwait(false);
                    string partialOutput;
                    string cwd;
                    int exitCode;
                    lock (parserLock)
                    {
                        parser.FlushPartialLineToSink();
                        parser.AttachBodySink(null);
                        partialOutput = parser.GetCurrentOutput();
                        cwd = parser.WorkingDirectory ?? slot.CurrentWorkingDirectory ?? defaultCwd;
                        exitCode = parser.IsCompleted ? parser.ExitCode : -1;
                    }
                    if (!killed)
                    {
                        slot.CurrentWorkingDirectory = cwd;
                    }

                    if (liveRunId != null)
                        _liveTaskStreams!.CompleteRun(liveRunId, LiveTaskRunState.Cancelled, exitCode, cwd);

                    var partialResult = new AgentShellCommandResult(
                        IsSuccess: false,
                        ExitCode: exitCode,
                        Output: partialOutput,
                        RunTime: sw.Elapsed,
                        ProcessId: session.ProcessId,
                        WorkingDirectory: cwd,
                        SessionReset: sessionReset || killed,
                        Backgrounded: false,
                        TimedOut: false,
                        Message: "Terminal command execution was interrupted by the user.",
                        LiveRunId: liveRunId);
                    throw new AgentShellCancelledException(partialResult, cancellationToken);
                }
                catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
                {
                    sw.Stop();
                    if (request.BackgroundOnTimeout && _backgroundJobs != null)
                    {
                        var bgResult = DetachToBackgroundJob(
                            slot, session, request, parser, parserLock, completedTcs, OnOutput, OnExited, sw.Elapsed, sessionReset, timedOut: true, liveRunId);
                        detachedToBackground = bgResult.Backgrounded;
                        if (detachedToBackground) return bgResult;
                    }

                    string partialOutput;
                    lock (parserLock)
                    {
                        parser.FlushPartialLineToSink();
                        parser.AttachBodySink(null);
                        partialOutput = parser.GetCurrentOutput();
                    }
                    var killed = await SoftInterruptOrKillAsync(slot, session, completedTcs).ConfigureAwait(false);
                    if (liveRunId != null)
                        _liveTaskStreams!.CompleteRun(liveRunId, LiveTaskRunState.TimedOut, -2, slot.CurrentWorkingDirectory ?? defaultCwd);
                    return new AgentShellCommandResult(
                        IsSuccess: false,
                        ExitCode: -2,
                        Output: partialOutput,
                        RunTime: sw.Elapsed,
                        ProcessId: session.ProcessId,
                        WorkingDirectory: slot.CurrentWorkingDirectory ?? defaultCwd,
                        SessionReset: sessionReset || killed,
                        Backgrounded: false,
                        TimedOut: true,
                        Message: $"Command timed out after {timeoutSecs}s and was terminated.",
                        LiveRunId: liveRunId);
                }
            }
            finally
            {
                if (!detachedToBackground)
                {
                    session.OutputReceived -= OnOutput;
                    session.Exited -= OnExited;
                }
            }
        }
        finally
        {
            slot.LastUsedUtc = DateTimeOffset.UtcNow;
            slot.IsBusy = false;
            slot.Gate.Release();
        }
    }

    private AgentShellCommandResult DetachToBackgroundJob(
        SessionSlot slot,
        TerminalSession detachedSession,
        AgentShellCommandRequest request,
        ShellFrameParser parser,
        object parserLock,
        TaskCompletionSource<bool> completedTcs,
        EventHandler<TerminalOutputEventArgs> onOutput,
        EventHandler onExited,
        TimeSpan elapsed,
        bool sessionReset,
        bool timedOut,
        string? liveRunId)
    {
        var conversationId = ExtractConversationId(slot.ScopeKey);
        var title = FormatJobTitle(request.Command);

        var cwd = slot.CurrentWorkingDirectory ?? request.DefaultWorkingDirectory;
        var initialOutput = string.Empty;
        try
        {
            var jobSnap = _backgroundJobs!.StartJob(
                conversationId,
                BackgroundJobKind.ShellCommand,
                title,
                async (sink, jobCt) =>
                {
                    var detachWithoutKilling = false;
                    try
                    {
                        lock (parserLock)
                        {
                            var already = parser.GetCurrentOutput();
                            if (!string.IsNullOrEmpty(already))
                                sink.AppendOutput(already);
                            parser.AttachBodySink(chunk =>
                            {
                                sink.AppendOutput(chunk);
                                if (liveRunId != null)
                                    _liveTaskStreams!.AppendOutput(liveRunId, chunk);
                            });
                        }

                        // 若在分离期间恰好有未换行交互提示（如 y/N），定期刷到输出槽。
                        using var promptFlushTimer = new Timer(_ =>
                        {
                            lock (parserLock) parser.FlushPartialLineToSink();
                        }, null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500));

                        var finishedBySentinel = await completedTcs.Task.WaitAsync(jobCt).ConfigureAwait(false);
                        int exitCode;
                        string tail;
                        string? finalCwd;
                        lock (parserLock)
                        {
                            parser.FlushPartialLineToSink();
                            parser.AttachBodySink(null);
                            exitCode = finishedBySentinel ? parser.ExitCode : -1;
                            tail = parser.GetCurrentOutput();
                            finalCwd = parser.WorkingDirectory;
                        }
                        if (liveRunId != null)
                        {
                            _liveTaskStreams!.CompleteRun(
                                liveRunId,
                                finishedBySentinel && exitCode == 0 ? LiveTaskRunState.Succeeded : LiveTaskRunState.Failed,
                                exitCode,
                                finalCwd);
                        }
                        var summary = tail.Length <= 1500 ? tail : "…\n" + tail[^1500..];
                        return new BackgroundJobCompletion(
                            finishedBySentinel && exitCode == 0 ? BackgroundJobState.Succeeded : BackgroundJobState.Failed,
                            string.IsNullOrWhiteSpace(summary)
                                ? $"Shell command exited with code {exitCode}."
                                : summary,
                            ExitCode: exitCode);
                    }
                    catch (OperationCanceledException) when (jobCt.IsCancellationRequested)
                    {
                        detachWithoutKilling = sink.IsHostShutdownDetach;
                        if (!detachWithoutKilling)
                        {
                            try
                            {
                                await detachedSession.WriteAsync(CtrlCBytes, CancellationToken.None).ConfigureAwait(false);
                                await Task.WhenAny(completedTcs.Task, Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
                            }
                            catch
                            {
                                // 退出清理阶段尽力发送 Ctrl+C，随后 DisposeAsync 强制终止。
                            }
                        }

                        string tail;
                        int? exitCode;
                        lock (parserLock)
                        {
                            parser.FlushPartialLineToSink();
                            parser.AttachBodySink(null);
                            tail = parser.GetCurrentOutput();
                            exitCode = parser.IsCompleted ? parser.ExitCode : null;
                        }
                        if (liveRunId != null)
                            _liveTaskStreams!.CompleteRun(liveRunId, LiveTaskRunState.Cancelled, exitCode);

                        var summary = string.IsNullOrWhiteSpace(tail)
                            ? (detachWithoutKilling ? "Daemon process detached on host shutdown." : "Background shell command was cancelled.")
                            : (detachWithoutKilling ? "Daemon process detached on host shutdown. Recent output:\n" : "Background shell command was cancelled. Partial output before stopping:\n")
                              + (tail.Length <= 1500 ? tail : "…\n" + tail[^1500..]);
                        return new BackgroundJobCompletion(BackgroundJobState.Cancelled, summary, ExitCode: exitCode);
                    }
                    finally
                    {
                        detachedSession.OutputReceived -= onOutput;
                        detachedSession.Exited -= onExited;
                        lock (parserLock) parser.AttachBodySink(null);
                        if (detachWithoutKilling)
                            await detachedSession.CloseGracefullyAsync(ShellCommandFraming.BuildGracefulExitCommand(_dialect)).ConfigureAwait(false);
                        else
                            await detachedSession.DisposeAsync().ConfigureAwait(false);
                    }
                },
                sendInput: async (text, inputCt) =>
                {
                    if (!detachedSession.IsRunning || completedTcs.Task.IsCompleted) return false;
                    await detachedSession.WriteAsync(Encoding.UTF8.GetBytes(text), inputCt).ConfigureAwait(false);
                    return true;
                },
                isDaemon: request.IsDaemon);

            // 分离成功：把 slot.Session 置空，下次命令立即开启新持久 PTY（保留最后已知 cwd）。
            slot.Session = null;
            if (liveRunId != null)
                _liveTaskStreams!.AttachJob(liveRunId, jobSnap.JobId, isDaemon: request.IsDaemon);
            lock (parserLock) initialOutput = parser.GetCurrentOutput();

            var note = request.IsDaemon
                ? $"Daemon command started in background job '{jobSnap.JobId}'. It stays running after this turn finishes; use manage_background_jobs(status/send_input/stop) to manage it."
                : timedOut
                    ? $"Command timed out after {request.TimeoutSeconds}s and moved to background job '{jobSnap.JobId}'. Continue independent work or end your reply with no tool calls to wait reactively for automatic <background_job_completed> resumption (do not poll status in a loop)."
                    : $"Command started in background job '{jobSnap.JobId}'. Continue independent work or end your reply with no tool calls to wait reactively for automatic <background_job_completed> resumption (do not poll status in a loop).";
            return new AgentShellCommandResult(
                IsSuccess: true,
                ExitCode: 0,
                Output: initialOutput,
                RunTime: elapsed,
                ProcessId: detachedSession.ProcessId,
                WorkingDirectory: cwd,
                SessionReset: sessionReset,
                Backgrounded: true,
                TimedOut: timedOut,
                JobId: jobSnap.JobId,
                Message: note,
                LiveRunId: liveRunId);
        }
        catch (InvalidOperationException ex)
        {
            return new AgentShellCommandResult(
                IsSuccess: false,
                ExitCode: -1,
                Output: initialOutput,
                RunTime: elapsed,
                ProcessId: detachedSession.ProcessId,
                WorkingDirectory: cwd,
                SessionReset: sessionReset,
                Backgrounded: false,
                TimedOut: timedOut,
                Message: $"Failed to move command to background: {ex.Message}");
        }
    }

    private async Task SpawnAndInitializeAsync(SessionSlot slot, string initialCwd, CancellationToken cancellationToken)
    {
        var env = new Dictionary<string, string>
        {
            ["TERM"] = "dumb",
            ["PAGER"] = "cat",
            ["GIT_PAGER"] = "cat",
            ["NO_COLOR"] = "1",
            ["CLICOLOR"] = "0"
        };

        var session = await TerminalSession.StartAsync(
            slot.ScopeKey,
            $"agent-shell-{slot.ScopeKey}",
            initialCwd,
            _logger,
            cancellationToken,
            environmentOverrides: env,
            shellOverride: _shellLaunch).ConfigureAwait(false);

        var readyNonce = ShellCommandFraming.NewNonce();
        var initCmd = ShellCommandFraming.BuildInitCommand(_dialect, readyNonce);
        var buffer = new StringBuilder();
        var decoder = Encoding.UTF8.GetDecoder();
        var readyTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bufLock = new object();

        void OnInitOutput(object? _, TerminalOutputEventArgs args)
        {
            if (args.Data.Length == 0) return;
            lock (bufLock)
            {
                buffer.Append(DecodeUtf8Chunk(decoder, args.Data));
                if (buffer.Length > 64 * 1024)
                    buffer.Remove(0, buffer.Length - 64 * 1024);
                if (ShellCommandFraming.TryParseReadySentinel(buffer.ToString(), readyNonce, out var cwd))
                    readyTcs.TrySetResult(cwd);
            }
        }

        void OnInitExited(object? _, EventArgs __) =>
            readyTcs.TrySetException(new InvalidOperationException($"Agent shell exited during initialization ({_shellLaunch.Executable})."));

        session.OutputReceived += OnInitOutput;
        session.Exited += OnInitExited;
        try
        {
            await session.WriteAsync(Encoding.UTF8.GetBytes(initCmd), cancellationToken).ConfigureAwait(false);
            using var readyTimeout = new CancellationTokenSource(InitReadyTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readyTimeout.Token);
            var reportedCwd = await readyTcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            slot.Session = session;
            slot.CurrentWorkingDirectory = !string.IsNullOrWhiteSpace(reportedCwd) ? reportedCwd : initialCwd;
            _logger.Information("Agent persistent PTY started: Scope={Scope}, Shell={Shell}, PID={Pid}, Cwd={Cwd}",
                slot.ScopeKey, _shellLaunch.DisplayName, session.ProcessId, slot.CurrentWorkingDirectory);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            session.OutputReceived -= OnInitOutput;
            session.Exited -= OnInitExited;
        }
    }

    /// <summary>尝试发送 Ctrl+C 并在 1.5s 内等命令回到哨兵；若仍未返回则强制销毁会话。</summary>
    /// <returns>若被迫销毁了底层会话返回 true。</returns>
    private async Task<bool> SoftInterruptOrKillAsync(
        SessionSlot slot,
        TerminalSession session,
        TaskCompletionSource<bool> completedTcs)
    {
        try
        {
            if (session.IsRunning)
            {
                await session.WriteAsync(CtrlCBytes, CancellationToken.None).ConfigureAwait(false);
                var winner = await Task.WhenAny(completedTcs.Task, Task.Delay(SoftInterruptGrace)).ConfigureAwait(false);
                if (winner == completedTcs.Task && session.IsRunning)
                {
                    _logger.Debug("Agent PTY soft-interrupted via Ctrl+C: Scope={Scope}", slot.ScopeKey);
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Agent PTY soft interrupt failed; recreating session: Scope={Scope}", slot.ScopeKey);
        }

        await DisposeSlotSessionAsync(slot, graceful: false).ConfigureAwait(false);
        return true;
    }

    private async Task<AgentShellCommandResult> StartDetachedDaemonAsync(
        SessionSlot slot,
        AgentShellCommandRequest request,
        string? explicitCwd,
        string defaultCwd,
        Stopwatch sw,
        bool sessionReset,
        CancellationToken cancellationToken)
    {
        if (_backgroundJobs == null)
        {
            return new AgentShellCommandResult(
                IsSuccess: false,
                ExitCode: -1,
                Output: string.Empty,
                RunTime: sw.Elapsed,
                ProcessId: 0,
                WorkingDirectory: slot.CurrentWorkingDirectory ?? defaultCwd,
                SessionReset: sessionReset,
                Backgrounded: false,
                TimedOut: false,
                Message: "Background job service is not available for waitForExit=false.");
        }

        var logDir = Path.Combine(Path.GetTempPath(), "athena-daemons");
        Directory.CreateDirectory(logDir);
        var logFilePath = Path.Combine(logDir, $"daemon-{Guid.NewGuid():N}.log");
        var launchCmd = ShellCommandFraming.BuildDetachedDaemonCommand(
            _dialect,
            request.Command,
            _shellLaunch.Executable,
            logFilePath,
            explicitCwd);

        var session = slot.Session!;
        var nonce = ShellCommandFraming.NewNonce();
        var framed = ShellCommandFraming.BuildFramedCommand(_dialect, nonce, launchCmd, workingDirectory: null);
        var parser = new ShellFrameParser(nonce);
        var decoder = Encoding.UTF8.GetDecoder();
        var completedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parserLock = new object();

        void OnOutput(object? _, TerminalOutputEventArgs args)
        {
            if (args.Data.Length == 0) return;
            lock (parserLock)
            {
                if (parser.Feed(DecodeUtf8Chunk(decoder, args.Data)))
                    completedTcs.TrySetResult(true);
            }
        }

        void OnExited(object? _, EventArgs __) => completedTcs.TrySetResult(false);

        session.OutputReceived += OnOutput;
        session.Exited += OnExited;
        string launchOutput;
        int launchExitCode;
        string cwd;
        try
        {
            await session.WriteAsync(Encoding.UTF8.GetBytes(framed), cancellationToken).ConfigureAwait(false);
            using var launchTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, launchTimeout.Token);
            var finishedBySentinel = await completedTcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            lock (parserLock)
            {
                launchOutput = parser.GetCurrentOutput();
                launchExitCode = finishedBySentinel ? parser.ExitCode : -1;
                cwd = parser.WorkingDirectory ?? slot.CurrentWorkingDirectory ?? defaultCwd;
            }
            slot.CurrentWorkingDirectory = cwd;
            if (!finishedBySentinel)
            {
                await DisposeSlotSessionAsync(slot, graceful: false).ConfigureAwait(false);
                sessionReset = true;
            }
        }
        finally
        {
            session.OutputReceived -= OnOutput;
            session.Exited -= OnExited;
        }

        if (launchExitCode != 0 || !TryParseDaemonPid(launchOutput, out var daemonPid))
        {
            TryDeleteFile(logFilePath);
            sw.Stop();
            return new AgentShellCommandResult(
                IsSuccess: false,
                ExitCode: launchExitCode == 0 ? -1 : launchExitCode,
                Output: launchOutput,
                RunTime: sw.Elapsed,
                ProcessId: 0,
                WorkingDirectory: cwd,
                SessionReset: sessionReset,
                Backgrounded: false,
                TimedOut: false,
                Message: $"Failed to start detached daemon process (ExitCode: {launchExitCode}).");
        }

        // 短暂等待 120ms 捕获守护进程即时启动日志或立即报错输出。
        await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        var initialOutput = ReadLogSnapshot(logFilePath, 0, out var initialOffset);
        var conversationId = ExtractConversationId(slot.ScopeKey);
        var title = FormatJobTitle(request.Command);
        var daemonLiveRunId = _liveTaskStreams?.StartRun(
            conversationId,
            request.Command,
            cwd,
            toolCallId: request.ToolCallId,
            isDaemon: true).RunId;
        if (daemonLiveRunId != null && !string.IsNullOrEmpty(initialOutput))
            _liveTaskStreams!.AppendOutput(daemonLiveRunId, initialOutput);

        try
        {
            var jobSnap = _backgroundJobs.StartJob(
                conversationId,
                BackgroundJobKind.ShellCommand,
                title,
                async (sink, jobCt) =>
                {
                    var offset = initialOffset;
                    if (!string.IsNullOrEmpty(initialOutput))
                        sink.AppendOutput(initialOutput);
                    var tailBuf = new StringBuilder(initialOutput);

                    void DrainLog()
                    {
                        var chunk = ReadLogSnapshot(logFilePath, offset, out var nextOffset);
                        offset = nextOffset;
                        if (string.IsNullOrEmpty(chunk)) return;
                        sink.AppendOutput(chunk);
                        if (daemonLiveRunId != null)
                            _liveTaskStreams!.AppendOutput(daemonLiveRunId, chunk);
                        tailBuf.Append(chunk);
                        if (tailBuf.Length > 4096)
                            tailBuf.Remove(0, tailBuf.Length - 4096);
                    }

                    try
                    {
                        while (true)
                        {
                            jobCt.ThrowIfCancellationRequested();
                            DrainLog();
                            if (!IsProcessAlive(daemonPid))
                            {
                                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                                DrainLog();
                                TryDeleteFile(logFilePath);
                                if (daemonLiveRunId != null)
                                    _liveTaskStreams!.CompleteRun(daemonLiveRunId, LiveTaskRunState.Succeeded, 0, cwd);
                                var summary = tailBuf.Length <= 1500 ? tailBuf.ToString() : "…\n" + tailBuf.ToString(tailBuf.Length - 1500, 1500);
                                return new BackgroundJobCompletion(
                                    BackgroundJobState.Succeeded,
                                    string.IsNullOrWhiteSpace(summary)
                                        ? $"Daemon process (PID {daemonPid}) exited."
                                        : summary,
                                    ExitCode: 0);
                            }

                            await Task.Delay(400, jobCt).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (jobCt.IsCancellationRequested)
                    {
                        DrainLog();
                        if (daemonLiveRunId != null)
                            _liveTaskStreams!.CompleteRun(daemonLiveRunId, LiveTaskRunState.Cancelled, null, cwd);
                        if (sink.IsHostShutdownDetach)
                        {
                            // 宿主正常退出：保留已脱离的守护进程及其日志文件继续运行。
                            return new BackgroundJobCompletion(
                                BackgroundJobState.Cancelled,
                                $"Daemon process (PID {daemonPid}) remains running after host shutdown (log: {logFilePath}).");
                        }

                        await TerminateDaemonProcessGroupAsync(daemonPid).ConfigureAwait(false);
                        DrainLog();
                        TryDeleteFile(logFilePath);
                        var tail = tailBuf.ToString();
                        var summary = string.IsNullOrWhiteSpace(tail)
                            ? $"Daemon process (PID {daemonPid}) was stopped."
                            : $"Daemon process (PID {daemonPid}) was stopped. Recent output:\n"
                              + (tail.Length <= 1500 ? tail : "…\n" + tail[^1500..]);
                        return new BackgroundJobCompletion(BackgroundJobState.Cancelled, summary);
                    }
                },
                sendInput: null,
                isDaemon: true);

            if (daemonLiveRunId != null)
                _liveTaskStreams!.AttachJob(daemonLiveRunId, jobSnap.JobId, isDaemon: true);

            sw.Stop();
            var note = $"Daemon process started (PID {daemonPid}, job '{jobSnap.JobId}', log: {logFilePath}). " +
                       "It is detached in its own process group and stays running after this turn and after host exit; " +
                       "use manage_background_jobs(status/stop) to inspect logs or stop it.";
            return new AgentShellCommandResult(
                IsSuccess: true,
                ExitCode: 0,
                Output: initialOutput,
                RunTime: sw.Elapsed,
                ProcessId: daemonPid,
                WorkingDirectory: cwd,
                SessionReset: sessionReset,
                Backgrounded: true,
                TimedOut: false,
                JobId: jobSnap.JobId,
                Message: note,
                LiveRunId: daemonLiveRunId);
        }
        catch (InvalidOperationException ex)
        {
            await TerminateDaemonProcessGroupAsync(daemonPid).ConfigureAwait(false);
            TryDeleteFile(logFilePath);
            if (daemonLiveRunId != null)
                _liveTaskStreams!.CompleteRun(daemonLiveRunId, LiveTaskRunState.Failed, -1, cwd);
            sw.Stop();
            return new AgentShellCommandResult(
                IsSuccess: false,
                ExitCode: -1,
                Output: initialOutput,
                RunTime: sw.Elapsed,
                ProcessId: daemonPid,
                WorkingDirectory: cwd,
                SessionReset: sessionReset,
                Backgrounded: false,
                TimedOut: false,
                Message: $"Failed to register detached daemon job: {ex.Message}",
                LiveRunId: daemonLiveRunId);
        }
    }

    private static string FormatJobTitle(string command)
    {
        var singleLine = command.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();
        return singleLine.Length <= 100 ? singleLine : singleLine[..100] + "…";
    }

    private static bool TryParseDaemonPid(string output, out int pid)
    {
        pid = 0;
        if (string.IsNullOrWhiteSpace(output)) return false;
        const string marker = "__ATHENA_DAEMON_PID:";
        var idx = output.LastIndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return false;
        var rest = output[(idx + marker.Length)..].Trim();
        var end = 0;
        while (end < rest.Length && char.IsAsciiDigit(rest[end])) end++;
        return end > 0 && int.TryParse(rest[..end], out pid) && pid > 0;
    }

    private static string ReadLogSnapshot(string logFilePath, long offset, out long nextOffset)
    {
        nextOffset = offset;
        try
        {
            if (!File.Exists(logFilePath)) return string.Empty;
            using var fs = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= offset) return string.Empty;
            fs.Seek(offset, SeekOrigin.Begin);
            var toRead = (int)Math.Min(64 * 1024, fs.Length - offset);
            var buf = new byte[toRead];
            var read = fs.Read(buf, 0, toRead);
            nextOffset = offset + read;
            return read <= 0 ? string.Empty : Encoding.UTF8.GetString(buf, 0, read);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static async Task TerminateDaemonProcessGroupAsync(int pid)
    {
        if (pid <= 0) return;
        if (!OperatingSystem.IsWindows())
        {
            TryRunPosixKill($"-TERM -{pid}");
            TryRunPosixKill($"-TERM {pid}");
            for (var i = 0; i < 10 && IsProcessAlive(pid); i++)
                await Task.Delay(100).ConfigureAwait(false);
            if (IsProcessAlive(pid))
            {
                TryRunPosixKill($"-KILL -{pid}");
                TryRunPosixKill($"-KILL {pid}");
            }
            return;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // 已退出或无权访问
        }
    }

    private static void TryRunPosixKill(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = $"-c \"kill {args} 2>/dev/null || true\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(1000);
        }
        catch
        {
            // best-effort
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private async Task DisposeSlotSessionAsync(SessionSlot slot, bool graceful = true)
    {
        var session = slot.Session;
        slot.Session = null;
        if (session == null) return;
        try
        {
            if (graceful)
                await session.CloseGracefullyAsync(ShellCommandFraming.BuildGracefulExitCommand(_dialect)).ConfigureAwait(false);
            else
                await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to dispose agent PTY session: Scope={Scope}", slot.ScopeKey);
        }
    }

    public async Task DisposeScopeAsync(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return;
        var normalized = scopeKey.Trim();
        if (!_slots.TryRemove(normalized, out var slot)) return;
        await slot.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var graceful = !normalized.StartsWith("subagent:", StringComparison.Ordinal) && !slot.IsBusy;
            await DisposeSlotSessionAsync(slot, graceful: graceful).ConfigureAwait(false);
        }
        finally
        {
            slot.Gate.Release();
            slot.Dispose();
        }
    }

    private async Task EvictIdleOrLruIfNeededAsync(string targetScopeKey)
    {
        var now = DateTimeOffset.UtcNow;
        var toEvict = new List<string>();
        foreach (var kv in _slots)
        {
            if (string.Equals(kv.Key, targetScopeKey, StringComparison.Ordinal)) continue;
            if (!kv.Value.IsBusy && now - kv.Value.LastUsedUtc >= IdleTimeout)
                toEvict.Add(kv.Key);
        }

        foreach (var key in toEvict)
            await DisposeScopeAsync(key).ConfigureAwait(false);

        if (!_slots.ContainsKey(targetScopeKey) && _slots.Count >= MaxActiveSessions)
        {
            var lru = _slots
                .Where(kv => !kv.Value.IsBusy && !string.Equals(kv.Key, targetScopeKey, StringComparison.Ordinal))
                .OrderBy(kv => kv.Value.LastUsedUtc)
                .Select(kv => kv.Key)
                .FirstOrDefault();
            if (lru != null)
            {
                _logger.Information("Evicting LRU idle agent PTY session to honor cap {Cap}: Scope={Scope}", MaxActiveSessions, lru);
                await DisposeScopeAsync(lru).ConfigureAwait(false);
            }
        }
    }

    private async Task SweepIdleSessionsSafeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var expired = _slots
                .Where(kv => !kv.Value.IsBusy && now - kv.Value.LastUsedUtc >= IdleTimeout)
                .Select(kv => kv.Key)
                .ToArray();
            foreach (var key in expired)
                await DisposeScopeAsync(key).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Idle agent PTY sweep encountered an error");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _idleTimer.DisposeAsync().ConfigureAwait(false);
        var keys = _slots.Keys.ToArray();
        foreach (var key in keys)
        {
            // 若 2 秒停机等待超时仍有在途命令持有 Gate，不得提前销毁 SemaphoreSlim 以免抛出 ObjectDisposedException。
#pragma warning disable CA2000
            if (!_slots.TryRemove(key, out var slot)) continue;
#pragma warning restore CA2000
            var acquired = await slot.Gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            try
            {
                var session = slot.Session;
                slot.Session = null;
                if (session != null)
                {
                    if (!slot.IsBusy && !key.StartsWith("subagent:", StringComparison.Ordinal))
                    {
                        await session.CloseGracefullyAsync(ShellCommandFraming.BuildGracefulExitCommand(_dialect)).ConfigureAwait(false);
                    }
                    else
                    {
                        try
                        {
                            await session.WriteAsync(CtrlCBytes, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            // 忽略关闭期写入异常
                        }
                        await session.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (acquired)
                {
                    slot.Gate.Release();
                    slot.Dispose();
                }
            }
        }
    }

    private static string DecodeUtf8Chunk(Decoder decoder, byte[] data)
    {
        var maxChars = Encoding.UTF8.GetMaxCharCount(data.Length);
        var chars = new char[maxChars];
        var produced = decoder.GetChars(data, 0, data.Length, chars, 0, flush: false);
        return produced == 0 ? string.Empty : new string(chars, 0, produced);
    }

    private static string ExtractConversationId(string scopeKey)
        => scopeKey.StartsWith("conv:", StringComparison.Ordinal) ? scopeKey[5..] : scopeKey;

    private static string ResolveSafeDirectory(string? candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
            return candidate;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
            return home;
        return Environment.CurrentDirectory;
    }

    private static (AgentShellDialect Dialect, (string Executable, string[] Arguments, string DisplayName) Launch) ResolveAgentShell()
    {
        if (OperatingSystem.IsWindows())
        {
            var pwsh = FindExecutableOnPath("pwsh.exe");
            if (pwsh != null)
                return (AgentShellDialect.PowerShell, (pwsh, ["-NoLogo", "-NoProfile"], "pwsh"));

            var sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var winPs = Path.Combine(sysDir, "WindowsPowerShell", "v1.0", "powershell.exe");
            return (AgentShellDialect.PowerShell, (File.Exists(winPs) ? winPs : "powershell.exe", ["-NoLogo", "-NoProfile"], "powershell"));
        }

        if (OperatingSystem.IsMacOS())
        {
            if (File.Exists("/bin/zsh"))
                return (AgentShellDialect.Posix, ("/bin/zsh", ["--no-rcs"], "zsh"));
        }

        if (File.Exists("/bin/bash"))
            return (AgentShellDialect.Posix, ("/bin/bash", ["--norc", "--noprofile"], "bash"));
        if (File.Exists("/usr/bin/bash"))
            return (AgentShellDialect.Posix, ("/usr/bin/bash", ["--norc", "--noprofile"], "bash"));
        return (AgentShellDialect.Posix, ("/bin/sh", [], "sh"));
    }

    private static string? FindExecutableOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir.Trim(), fileName);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private sealed class SessionSlot(string scopeKey, string initialCwd) : IDisposable
    {
        public string ScopeKey { get; } = scopeKey;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public TerminalSession? Session { get; set; }
        public volatile string? CurrentWorkingDirectory = initialCwd;
        public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;
        public volatile bool IsBusy;
        private int _gateDisposed;

        public void DisposeGateOnly()
        {
            if (Interlocked.Exchange(ref _gateDisposed, 1) == 0)
                Gate.Dispose();
        }

        public void Dispose() => DisposeGateOnly();
    }
}
