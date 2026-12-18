using Athena.UI.Services.Interfaces;
using Athena.UI.Models;
using Serilog;
using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.ComputerUse;

public sealed record ComputerUseTarget(int Pid, long WindowId, string Title, string App, Uri? BrowserUri = null)
{
    public static ComputerUseTarget Desktop { get; } = new(0, 0, "Current desktop", "");
    public bool IsDesktop => BrowserUri is null && Pid == 0 && WindowId == 0;
    public string DisplayName => string.IsNullOrWhiteSpace(App) ? Title : $"{Title} · {App}";

    public static ComputerUseTarget? FromBrowserAddress(string address) =>
        Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) && EmbeddedBrowser.IsPageUri(uri)
            ? new ComputerUseTarget(0, 0, uri.Host, "Chrome", uri) : null;
}

public sealed record ComputerUseFrame(byte[] Image, string MimeType, int Width, int Height, string Tree,
    string? CaptureId, IReadOnlyList<ComputerUseElement> Elements, Uri? BrowserUri = null, bool IsDesktop = false)
{
    internal Avalonia.PixelRect? PortalMonitor { get; init; }
    internal bool FromPortal { get; init; }
    internal string? FrontmostWindowKey { get; init; }
    internal IReadOnlyList<DesktopWindowInfo>? VisibleWindows { get; init; }
    internal DesktopFrameFingerprint? VisualFingerprint { get; init; }
}

public sealed record ComputerUseElement(int Index, string Token, string Role, string Label, double? X = null, double? Y = null,
    double? Width = null, double? Height = null);

public sealed record ComputerUseAction(string Action, double? X = null, double? Y = null,
    int? Element = null, string? Text = null, string? Key = null, string? Direction = null,
    bool Success = false, string? Summary = null, string? Url = null);

public enum ComputerUsePhase { Observing, Moving, Clicking, Typing, Navigating, OtherAction, Paused, Resumed, Completed, Stopped, Failed, TimedOut, Thinking, Scrolling, Waiting, Extracting }

public sealed record ComputerUseProgress(ComputerUsePhase Phase, ComputerUseFrame? Frame = null,
    double? X = null, double? Y = null, string? Detail = null, bool InBrowser = false,
    Uri? Address = null)
{
    internal ComputerUseCursor? DesktopCursor { get; init; }
}

internal interface IDesktopCursorDisplay
{
    Task ShowAsync(ComputerUseFrame frame, ComputerUseCursor cursor);
    Task<bool> HideForCaptureAsync();
    Task CloseAsync();
}

internal interface IComputerUseSession : IAsyncDisposable
{
    Task<ComputerUseFrame> ObserveAsync(CancellationToken token);
    Task<string> ActAsync(ComputerUseFrame frame, ComputerUseAction action, double x, double y, CancellationToken token);
    Task EndAsync(CancellationToken token);
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await EndAsync(cleanup.Token).ConfigureAwait(false); }
        catch (Exception exception) { Log.Debug(exception, "Computer Use session cleanup ended"); }
    }
}

public sealed class ComputerUseService(IConfigService config, ILogger logger, EmbeddedBrowser browser,
    ModelRoleProbeService roleProbes, PipelineTransport? modelTransport = null) : IAsyncDisposable
{
    private const int MaxWindowSteps = 16;
    private const int MaxImageDimension = 1440;
    private static readonly HashSet<string> NavigationKeys = new(StringComparer.Ordinal)
    {
        "Return", "Tab", "Escape", "Left", "Right", "Up", "Down",
        "Home", "End", "Page_Up", "Page_Down", "BackSpace", "Delete", "space"
    };

    private readonly Lazy<CuaDriverNative> _driver = new(() => new CuaDriverNative());
    private readonly object _gate = new();
    private CancellationTokenSource? _activeRun;
    private TaskCompletionSource? _runEnded;
    private bool _activeRunInBrowser;
    private BrowserTaskControl? _browserControl;
    private DesktopTaskControl? _desktopControl;
    private bool _disposed;
    private ComputerUseTarget? _selectedTarget;
    internal IDesktopCursorDisplay? CursorDisplay { get; init; }
    private ComputerUseCursor? _desktopCursor;

    public event Action<ComputerUseProgress>? ProgressChanged;
    public bool HasWindowDriver => File.Exists(CuaDriverNative.LibraryPath);
    public bool IsDesktopAvailable => PortalDesktopSession.IsWayland || HasWindowDriver;
    public bool IsAvailable => IsDesktopAvailable || browser.IsAvailable;
    internal bool HasBrowserTask => Volatile.Read(ref _browserControl) != null;
    internal bool IsBrowserPaused => Volatile.Read(ref _browserControl)?.IsPaused == true;
    internal string? BrowserPauseReason => Volatile.Read(ref _browserControl)?.PauseReason;
    internal BrowserPauseKind? ActiveBrowserPauseKind => Volatile.Read(ref _browserControl)?.PauseKind;
    internal bool IsBrowserTaskRunning => Volatile.Read(ref _browserControl) is { IsPaused: false };
    internal void RequestBrowserTakeover(string? reason = null, BrowserPauseKind kind = BrowserPauseKind.UserTakeover) =>
        Volatile.Read(ref _browserControl)?.Pause(reason, kind);
    internal void TouchBrowserHumanActivity() => Volatile.Read(ref _browserControl)?.TouchHumanActivity();
    internal void BrowserTaskPageChanged() => Volatile.Read(ref _browserControl)?.PageChanged();
    internal Task ResumeBrowserAsync(CancellationToken token) =>
        Volatile.Read(ref _browserControl)?.ResumeAsync(token) ?? Task.CompletedTask;
    internal bool HasDesktopTask => Volatile.Read(ref _desktopControl) != null;
    internal bool IsDesktopPaused => Volatile.Read(ref _desktopControl)?.IsPaused == true;
    internal string? DesktopPauseReason => Volatile.Read(ref _desktopControl)?.PauseReason;
    internal DesktopPauseKind? ActiveDesktopPauseKind => Volatile.Read(ref _desktopControl)?.PauseKind;
    internal bool IsDesktopTaskRunning => Volatile.Read(ref _desktopControl) is { IsPaused: false };
    internal void RequestDesktopTakeover(string? reason = null, DesktopPauseKind kind = DesktopPauseKind.UserTakeover) =>
        Volatile.Read(ref _desktopControl)?.Pause(reason, kind);
    internal Task ResumeDesktopAsync(CancellationToken token) =>
        Volatile.Read(ref _desktopControl)?.ResumeAsync(token) ?? Task.CompletedTask;

    internal async Task<DesktopPermissionStatus> CheckMacPermissionsAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS() || !HasWindowDriver)
            return new(ScreenRecording: true, Accessibility: true, PostEvent: true);
        try
        {
            return await NativeDesktopSession.CheckPermissionsAsync(CallAsync, cancellationToken, probeLiveMacPostEvent: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Debug(ex, "macOS permission probe failed");
            return new(ScreenRecording: false, Accessibility: false, Note: ex.Message, PostEvent: false);
        }
    }
    internal void StopBrowser()
    {
        lock (_gate)
        {
            if (_activeRunInBrowser)
                _activeRun?.Cancel();
        }
    }
    internal Task WithManualBrowserInputAsync(ChromeBrowserPage page, Func<Task> send, CancellationToken token, bool changesPage = true) =>
        page.IsTask && Volatile.Read(ref _browserControl) is { } control
            ? control.WithHumanInputAsync(send, token, changesPage) : send();
    public ComputerUseTarget? SelectedTarget
    {
        get => Volatile.Read(ref _selectedTarget);
        set => Volatile.Write(ref _selectedTarget, value);
    }

    internal ComputerUseTarget? CurrentBrowserTarget =>
        (browser.BrowsingPage ?? browser.TaskPage)?.Address is { } address
            ? ComputerUseTarget.FromBrowserAddress(address.AbsoluteUri)
            : null;

    internal ComputerUseTarget? DefaultBrowserTarget =>
        browser.HomePage is { } home
            ? ComputerUseTarget.FromBrowserAddress(home.AbsoluteUri)
            : null;

    public async Task<IReadOnlyList<ComputerUseTarget>> ListWindowsAsync(
        CancellationToken cancellationToken, int? pid = null)
    {
        if (!HasWindowDriver)
            return [];
        var arguments = new Dictionary<string, object> { ["on_screen_only"] = true };
        if (pid is not null)
            arguments["pid"] = pid.Value;
        var result = await CallAsync("list_windows", arguments, cancellationToken).ConfigureAwait(false);
        return result.GetProperty("structuredContent").GetProperty("windows").EnumerateArray()
            .Select(window => new ComputerUseTarget(window.GetProperty("pid").GetInt32(),
                window.GetProperty("window_id").GetInt64(), ReadString(window, "title"), ReadString(window, "app_name")))
            .Where(window => window.Pid > 0 && window.WindowId > 0 && !string.IsNullOrWhiteSpace(window.Title))
            .Where(window => pid == Environment.ProcessId || window.Pid != Environment.ProcessId)
            .ToArray();
    }

    internal SensitiveLocations GetSensitiveLocations() =>
        SensitiveLocations.From(config.Load().FileSystemPolicy, config.ConfigFilePath);

    public Task<FunctionResult> RunAsync(
        ComputerUseTarget target,
        string goal,
        CancellationToken cancellationToken,
        IReadOnlyList<ComputerUseReferenceMedia>? referenceMedia = null)
    {
        var current = config.Load();
        var browserSettings = current.EmbeddedBrowser;
        var model = roleProbes.Resolve(current, AiModelRole.ComputerUse);
        var needsProof = roleProbes.NeedsVisionProof(model);
        Func<CancellationToken, Task>? prepare = needsProof ? token => roleProbes.TestAsync(model, token, modelTransport) : null;

        if (target.BrowserUri is not null)
        {
            var browserPlanner = new BrowserUsePlanner(model, goal, modelTransport,
                browserSettings.ActionRetryCount,
                onStructuredOutputRejected: () => roleProbes.MarkStructuredOutputUnsupported(model),
                onEffortResolved: working => roleProbes.RecordWorkingEffort(model, working),
                referenceMedia: referenceMedia);
            return RunBrowserPlanAsync(target, browserPlanner, cancellationToken,
                TimeSpan.FromMinutes(browserSettings.TaskTimeoutMinutes), prepare);
        }

        var desktopPlanner = new DesktopUsePlanner(model, goal, isDesktop: target.IsDesktop, modelTransport,
            browserSettings.ActionRetryCount,
            onStructuredOutputRejected: () => roleProbes.MarkStructuredOutputUnsupported(model),
            onEffortResolved: working => roleProbes.RecordWorkingEffort(model, working),
            referenceMedia: referenceMedia);
        return RunDesktopPlanAsync(target, desktopPlanner, cancellationToken,
            TimeSpan.FromMinutes(browserSettings.TaskTimeoutMinutes), prepare);
    }

    internal async Task<FunctionResult> RunDesktopPlanAsync(
        ComputerUseTarget target,
        DesktopUsePlanner planner,
        CancellationToken cancellationToken,
        TimeSpan? desktopTimeLimit = null,
        Func<CancellationToken, Task>? prepare = null,
        TimeSpan? handoffIdleLimit = null,
        Func<CancellationToken, Task<IDesktopBatchSession>>? sessionFactory = null)
    {
        var timeLimit = desktopTimeLimit ?? TimeSpan.FromMinutes(config.Load().EmbeddedBrowser.TaskTimeoutMinutes);
        using var deadline = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        DesktopTaskControl control;
        ComputerUseFrame? lastObservedFrame = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeRun is not null)
                return FunctionResult.FailureResult("Another Computer Use task is running.");
            _activeRun = run;
            _activeRunInBrowser = false;
            _runEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _desktopControl = control = new DesktopTaskControl(run.Token, deadline, timeLimit,
                (reason, kind) =>
                {
                    logger.Information("Desktop task paused ({Kind}): {Reason}", kind, reason ?? "(manual takeover)");
                    if (target.IsDesktop && lastObservedFrame is { } curFrame)
                        _ = ShowCursorAsync(curFrame, ComputerUseCursor.Pause(_desktopCursor, reason ?? "Paused"));
                    Publish(new(ComputerUsePhase.Paused, lastObservedFrame, Detail: reason, InBrowser: false));
                },
                () =>
                {
                    logger.Information("Desktop task resumed by user");
                    Publish(new(ComputerUsePhase.Resumed, lastObservedFrame, InBrowser: false));
                },
                handoffIdleLimit: handoffIdleLimit);
        }

        var token = run.Token;
        var taskSw = Stopwatch.StartNew();
        var stagnation = new DesktopStagnationGuard();
        var progressTracker = new DesktopRunProgressTracker();
        ComputerUseFrame? frame = null;
        ComputerUseFrame? pendingNextFrame = null;
        var completedTurns = 0;
        planner.SetTaskTimeLimit(timeLimit);

        logger.Information("Desktop task started on {Target} (isDesktop={IsDesktop}, limit={LimitSec:F0}s, effort={Effort}, wire={Wire}, refMedia={RefMedia})",
            target.DisplayName, target.IsDesktop, timeLimit.TotalSeconds, planner.ActiveEffort, planner.WireMode, planner.ReferenceMediaCount);

        try
        {
            if (OperatingSystem.IsMacOS() && sessionFactory is null)
            {
                var perms = await CheckMacPermissionsAsync(token).ConfigureAwait(false);
                if (!perms.IsReady)
                {
                    var hostLabel = !string.IsNullOrWhiteSpace(perms.ResponsibleBundleId)
                        ? perms.ResponsibleBundleId
                        : "Athena";
                    string msg;
                    if (perms.NeedsRestartForPostEvent)
                    {
                        msg = $"macOS input-posting permission (CGEventPost / PostEvent) is not active yet in host '{hostLabel}' even though Accessibility is enabled. Quit (Cmd+Q) and reopen '{hostLabel}' (and verify Accessibility / Input Monitoring in System Settings → Privacy & Security) so mouse clicks and keyboard events are delivered.";
                    }
                    else
                    {
                        var missing = new List<string>(3);
                        if (!perms.ScreenRecording) missing.Add("Screen Recording / 屏幕录制");
                        if (!perms.Accessibility) missing.Add("Accessibility / 辅助功能");
                        if (!perms.PostEvent) missing.Add("Input Posting (PostEvent) / 输入投递");
                        msg = $"macOS permission required before running desktop Computer Use: missing {string.Join(" & ", missing)} for host '{hostLabel}'. Open System Settings → Privacy & Security to grant access, then restart '{hostLabel}'.";
                    }
                    logger.Warning("Desktop task pre-flight failed: {Message}", msg);
                    Publish(new(ComputerUsePhase.Failed, Detail: msg, InBrowser: false));
                    return FunctionResult.FailureResult(msg);
                }
            }

            Publish(new(ComputerUsePhase.Observing, Detail: target.Title, InBrowser: false));
            if (prepare is not null) await prepare(token).ConfigureAwait(false);

            await using var session = sessionFactory is not null
                ? await sessionFactory(token).ConfigureAwait(false)
                : await OpenDesktopBatchSessionAsync(target, token).ConfigureAwait(false);

            var previousResult = "";
            var generation = 0;
            for (var step = 0; ;)
            {
                var (observedGeneration, observationToken, afterTakeover) =
                    await control.NextObservationAsync(token).ConfigureAwait(false);
                if (observedGeneration != generation)
                {
                    generation = observedGeneration;
                    stagnation.Reset();
                    pendingNextFrame = null;
                    previousResult = afterTakeover
                        ? "The user returned control. Observe the current desktop carefully before acting."
                        : "Desktop control resumed. Observe the current desktop before acting.";
                }

                DesktopPlanDecision decision;
                var turnSw = Stopwatch.StartNew();
                try
                {
                    if (pendingNextFrame is not null)
                    {
                        frame = pendingNextFrame;
                        pendingNextFrame = null;
                    }
                    else
                    {
                        if (target.IsDesktop && lastObservedFrame is { } prevFrame)
                            await ShowCursorAsync(prevFrame, ComputerUseCursor.Observe(_desktopCursor, "Observing")).ConfigureAwait(false);
                        frame = await ObserveAsync(session, target.IsDesktop, observationToken).ConfigureAwait(false);
                    }
                    observationToken.ThrowIfCancellationRequested();
                    lastObservedFrame = frame;
                    progressTracker.RecordObservation(frame);
                    Publish(new(ComputerUsePhase.Observing, frame, Detail: target.Title, InBrowser: false));

                    if (target.IsDesktop)
                        await ShowCursorAsync(frame, ComputerUseCursor.Think(_desktopCursor, "Thinking")).ConfigureAwait(false);
                    Publish(new(ComputerUsePhase.Thinking, frame, Detail: target.Title, InBrowser: false));

                    decision = await planner.DecideAsync(frame, previousResult, step, observationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && observationToken.IsCancellationRequested)
                {
                    continue;
                }
                token.ThrowIfCancellationRequested();

                using (var input = await control.BeginAgentInputAsync(generation, token).ConfigureAwait(false))
                {
                    if (input is null) continue;
                    if (decision.Kind == DesktopDecisionKind.Handoff)
                    {
                        var reason = string.IsNullOrWhiteSpace(decision.Summary)
                            ? "The desktop task requires your direct input (password, OS authorization, or confirmation)."
                            : decision.Summary;
                        pendingNextFrame = null;
                        control.Pause(reason, DesktopPauseKind.AgentHandoff);
                        continue;
                    }
                    if (decision.Kind == DesktopDecisionKind.Finish)
                    {
                        var summary = string.IsNullOrWhiteSpace(decision.Summary) ? "Computer Use finished." : decision.Summary;
                        logger.Information("Desktop task finished (success={Success}, turns={Turns}, elapsed={ElapsedMs}ms, effort={Effort}, wire={Wire})",
                            decision.Success, completedTurns + 1, taskSw.ElapsedMilliseconds, planner.ActiveEffort, planner.WireMode);
                        Publish(new(decision.Success ? ComputerUsePhase.Completed : ComputerUsePhase.Failed, frame,
                            Detail: summary, InBrowser: false));
                        if (decision.Success)
                            return FunctionResult.SuccessResult(summary);
                        var partialOnFinishFail = progressTracker.BuildFailurePayload(
                            "agent_reported_failure", taskSw.ElapsedMilliseconds, completedTurns + 1, planner.Notes);
                        return FunctionResult.FailureResult(summary, partialOnFinishFail);
                    }

                    progressTracker.SetInFlightDecision(step + 1, decision.Intention);
                    var batchResult = await session.ExecuteBatchAsync(
                        frame,
                        decision,
                        isSuperseded: () => control.IsSuperseded(generation),
                        onPhase: async (phase, detail, cursor) =>
                        {
                            if (target.IsDesktop && cursor is not null)
                                await ShowCursorAsync(frame, cursor).ConfigureAwait(false);
                            var cx = cursor?.X ?? _desktopCursor?.X;
                            var cy = cursor?.Y ?? _desktopCursor?.Y;
                            Publish(new(phase, frame, cx, cy, Detail: detail, InBrowser: false));
                        },
                        observeFresh: ct => ObserveAsync(session, target.IsDesktop, ct),
                        token).ConfigureAwait(false);

                    pendingNextFrame = batchResult.StoppedForHuman ? null : batchResult.NextFrame;
                    if (pendingNextFrame is not null)
                    {
                        lastObservedFrame = pendingNextFrame;
                        progressTracker.RecordObservation(pendingNextFrame);
                    }

                    progressTracker.RecordTurn(step + 1, frame, decision, batchResult);
                    token.ThrowIfCancellationRequested();

                    var (hasSecurityGate, gateSummary) = DesktopFrameAnalyzer.DetectSecurityGate(
                        (pendingNextFrame ?? frame).VisibleWindows,
                        (pendingNextFrame ?? frame).Elements,
                        (pendingNextFrame ?? frame).Tree);
                    var stag = stagnation.Evaluate(frame.VisualFingerprint, batchResult, hasSecurityGate, gateSummary);
                    if (stag.ShouldHandoff)
                    {
                        var handoffReason = string.IsNullOrWhiteSpace(stag.Message)
                            ? "系统安全或密码认证弹窗需要您亲自操作，请完成后点击「继续」。"
                            : stag.Message;
                        logger.Information("Auto-escalating persistent desktop security gate at turn {Turn} to AgentHandoff", step + 1);
                        planner.RecordExecution(frame, decision, batchResult);
                        completedTurns++;
                        pendingNextFrame = null;
                        control.Pause(handoffReason, DesktopPauseKind.AgentHandoff);
                        step++;
                        continue;
                    }
                    if (stag.ShouldAbort)
                    {
                        logger.Warning("Desktop task aborted due to stagnation at turn {Turn}: {Reason}",
                            step + 1, stag.Message);
                        Publish(new(ComputerUsePhase.Failed, lastObservedFrame ?? frame, Detail: stag.Message, InBrowser: false));
                        var partialOnStag = progressTracker.BuildFailurePayload(
                            "stagnation_abort", taskSw.ElapsedMilliseconds, completedTurns + 1, planner.Notes);
                        return FunctionResult.FailureResult(stag.Message, partialOnStag);
                    }

                    var enrichedReport = string.IsNullOrEmpty(stag.Warning)
                        ? batchResult.Report
                        : $"{batchResult.Report}\n{stag.Warning}";
                    var enrichedBatch = string.IsNullOrEmpty(stag.Warning)
                        ? batchResult
                        : batchResult with { Report = enrichedReport };

                    planner.RecordExecution(frame, decision, enrichedBatch);
                    previousResult = enrichedReport;
                    completedTurns++;
                    logger.Information("Desktop turn {Turn}: steps={Exec}/{Total} effect={Effect} winChange={WinChange} elapsed={TurnMs}ms effort={Effort} intent={Intent}",
                        step + 1, batchResult.ExecutedCount, batchResult.TotalCount, batchResult.HadAnyEffect,
                        batchResult.StoppedForWindowChange, turnSw.ElapsedMilliseconds, planner.ActiveEffort, decision.Intention ?? "");
                }

                step++;
                await Task.Delay(80, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                var timeoutMessage = control.TimedOutWhilePaused
                    ? $"The desktop task timed out while waiting for user action ({control.PauseReason ?? "paused for takeover"})."
                    : "The desktop task reached its active time limit.";
                logger.Warning("Desktop task timed out after {ElapsedMs}ms (whilePaused={WhilePaused}): {Msg}",
                    taskSw.ElapsedMilliseconds, control.TimedOutWhilePaused, timeoutMessage);
                Publish(new(ComputerUsePhase.TimedOut, lastObservedFrame ?? frame, Detail: timeoutMessage, InBrowser: false));
                var partialOnTimeout = progressTracker.BuildFailurePayload(
                    control.TimedOutWhilePaused ? "paused_timeout" : "active_timeout",
                    taskSw.ElapsedMilliseconds, completedTurns, planner.Notes);
                return FunctionResult.FailureResult(timeoutMessage, partialOnTimeout);
            }
            logger.Information("Desktop task stopped after {ElapsedMs}ms", taskSw.ElapsedMilliseconds);
            Publish(new(ComputerUsePhase.Stopped, lastObservedFrame ?? frame, InBrowser: false));
            var partialOnStop = progressTracker.BuildFailurePayload(
                "user_stopped", taskSw.ElapsedMilliseconds, completedTurns, planner.Notes,
                control.IsPaused ? control.PauseReason : null);
            var stopMessage = partialOnStop is not null
                ? "Computer Use was interrupted by user. Partial progress gathered before stopping is preserved in data."
                : "Computer Use was interrupted by user.";
            return FunctionResult.FailureResult(stopMessage, partialOnStop);
        }
        catch (Exception exception)
        {
            logger.Warning("Desktop Computer Use task failed after {ElapsedMs}ms: {Error}", taskSw.ElapsedMilliseconds, exception.Message);
            Publish(new(ComputerUsePhase.Failed, lastObservedFrame ?? frame, Detail: exception.Message, InBrowser: false));
            var partialOnError = progressTracker.BuildFailurePayload(
                "runtime_error", taskSw.ElapsedMilliseconds, completedTurns, planner.Notes);
            return FunctionResult.FailureResult(exception.Message, partialOnError);
        }
        finally
        {
            if (target.IsDesktop)
            {
                _desktopCursor = null;
                if (CursorDisplay is { } display)
                {
                    try { await display.CloseAsync().ConfigureAwait(false); }
                    catch (Exception e) { logger.Debug(e, "Desktop cursor presentation ended during shutdown"); }
                }
            }
            lock (_gate)
            {
                _desktopControl = null;
                control.Dispose();
                _activeRun = null;
                _runEnded?.TrySetResult();
                _runEnded = null;
            }
        }
    }

    internal sealed class DesktopStagnationGuard
    {
        private const int WarnSameTargetNoOps = 3;
        private const int AbortSameTargetNoOps = 4;
        private const int WarnUnchangedFrames = 4;
        private const int AbortUnchangedFrames = 6;
        private const int MaxSecurityGateTurns = 2;
        private const int WindowCycleHistorySize = 20;
        private const int WarnWindowCycleRevisits = 3;

        private string? _lastNoOpTarget;
        private int _sameTargetNoOpCount;
        private DesktopFrameFingerprint? _anchorFingerprint;
        private int _unchangedFrames;
        private int _securityGateTurns;
        private readonly Queue<string> _recentWindowStates = new();
        private string? _lastRecordedWindowState;

        public void Reset()
        {
            _lastNoOpTarget = null;
            _sameTargetNoOpCount = 0;
            _anchorFingerprint = null;
            _unchangedFrames = 0;
            _securityGateTurns = 0;
            _recentWindowStates.Clear();
            _lastRecordedWindowState = null;
        }

        private void ResetSingleWindowState()
        {
            _lastNoOpTarget = null;
            _sameTargetNoOpCount = 0;
            _anchorFingerprint = null;
            _unchangedFrames = 0;
            _securityGateTurns = 0;
        }

        public StagnationOutcome Evaluate(
            DesktopFrameFingerprint? beforeFrame,
            DesktopBatchExecutionResult result,
            bool hasSecurityGate = false,
            string? securityGateSummary = null)
        {
            if (result.StoppedForHuman)
            {
                Reset();
                return new(false, false, null, "");
            }

            string? windowCycleWarning = null;
            if (result.StoppedForWindowChange)
            {
                ResetSingleWindowState();
                var winKey = result.FrontmostWindowKey ?? result.FinalFingerprint?.FrontmostWindowKey;
                if (!string.IsNullOrWhiteSpace(winKey) && result.FinalFingerprint is { Sha256.Length: >= 8 } fp)
                {
                    var stateKey = $"{winKey}|{Convert.ToHexString(fp.Sha256.AsSpan(0, 8))}";
                    if (!string.Equals(stateKey, _lastRecordedWindowState, StringComparison.Ordinal))
                    {
                        _lastRecordedWindowState = stateKey;
                        _recentWindowStates.Enqueue(stateKey);
                        while (_recentWindowStates.Count > WindowCycleHistorySize)
                            _recentWindowStates.Dequeue();
                        var visits = _recentWindowStates.Count(k => string.Equals(k, stateKey, StringComparison.Ordinal));
                        if (visits >= WarnWindowCycleRevisits)
                        {
                            windowCycleWarning =
                                $"[CYCLE WARNING] You have switched back to the exact same unchanged window state ({winKey}) {visits} times. Stop toggling back and forth — earlier window facts are retained in your archived history and notes. Consolidate your confirmed values in notes and finish the remaining actions.";
                        }
                    }
                }
                return new(false, false, windowCycleWarning, "");
            }

            if (hasSecurityGate)
            {
                _securityGateTurns++;
                if (_securityGateTurns >= MaxSecurityGateTurns)
                {
                    var detail = string.IsNullOrWhiteSpace(securityGateSummary) ? "" : $" ({securityGateSummary})";
                    return new(false, true, null,
                        $"检测到系统安全/密码验证弹窗，需要您亲自输入密码或完成认证后点击「继续」{detail}");
                }
            }
            else
            {
                _securityGateTurns = 0;
            }

            if (result.FinalFingerprint is { } after && result.InspectedRegions is not { Count: > 0 })
            {
                var baseline = _anchorFingerprint ?? beforeFrame;
                var diff = DesktopFrameAnalyzer.Compare(baseline, after);
                if (diff.VisuallyChanged)
                {
                    _anchorFingerprint = after;
                    _unchangedFrames = 0;
                }
                else
                {
                    _anchorFingerprint ??= baseline;
                    _unchangedFrames++;
                }
            }

            if (result.HadAnyEffect && string.IsNullOrEmpty(result.NoOpTargetKey))
            {
                _lastNoOpTarget = null;
                _sameTargetNoOpCount = 0;
            }
            else if (!result.HadAnyEffect && !string.IsNullOrEmpty(result.NoOpTargetKey))
            {
                if (string.Equals(_lastNoOpTarget, result.NoOpTargetKey, StringComparison.Ordinal))
                    _sameTargetNoOpCount++;
                else
                {
                    _lastNoOpTarget = result.NoOpTargetKey;
                    _sameTargetNoOpCount = 1;
                }
            }

            if (_sameTargetNoOpCount >= AbortSameTargetNoOps)
            {
                return new(true, false, null,
                    $"Desktop task stopped to prevent a dead-end loop: repeated {_sameTargetNoOpCount} ineffective interactions on the same target ({_lastNoOpTarget}) with no visual change.");
            }
            if (_unchangedFrames >= AbortUnchangedFrames)
            {
                return new(true, false, null,
                    $"Desktop task stopped to prevent a dead-end loop: the desktop view did not change visually across {_unchangedFrames} consecutive turns.");
            }

            if (_sameTargetNoOpCount >= WarnSameTargetNoOps)
            {
                return new(false, false,
                    $"[STAGNATION WARNING] Your last {_sameTargetNoOpCount} clicks on ({_lastNoOpTarget}) produced ZERO visual change. Stop clicking that spot — check foreground focus, use focus_window, pick a different control, or call desktop_finish(success=false) if blocked.",
                    "");
            }
            if (_unchangedFrames >= WarnUnchangedFrames)
            {
                return new(false, false,
                    $"[STAGNATION WARNING] The desktop has not visibly changed across {_unchangedFrames} consecutive turns. Try a different control or window, call desktop_handoff if blocked by a security/login prompt, or call desktop_finish now.",
                    "");
            }

            return new(false, false, null, "");
        }
    }

    internal sealed class DesktopRunProgressTracker
    {
        private const int MaxVisitedWindows = 12;
        private const int MaxRecentActions = 10;
        private const int MaxClipboardEntries = 4;
        private const int MaxClipboardChars = 1200;
        private const int MaxObservationExcerptChars = 1600;

        private readonly List<string> _observedWindows = [];
        private readonly Queue<string> _recentActions = new();
        private readonly List<string> _clipboardReads = [];
        private string? _lastFrontmostWindow;
        private string? _lastObservationExcerpt;
        private string? _inFlightAction;

        public void SetInFlightDecision(int turn, string? intention)
        {
            var label = string.IsNullOrWhiteSpace(intention) ? "desktop_act" : Clip(intention, 60);
            _inFlightAction = $"Turn {turn}: {label}";
        }

        public void RecordObservation(ComputerUseFrame frame)
        {
            var win = frame.FrontmostWindowKey;
            if (!string.IsNullOrWhiteSpace(win))
            {
                _lastFrontmostWindow = win;
                if (!_observedWindows.Contains(win, StringComparer.Ordinal))
                {
                    _observedWindows.Add(win);
                    if (_observedWindows.Count > MaxVisitedWindows)
                        _observedWindows.RemoveAt(0);
                }
            }
            if (!string.IsNullOrWhiteSpace(frame.Tree))
                _lastObservationExcerpt = Clip(frame.Tree, MaxObservationExcerptChars);
        }

        public void RecordTurn(int turn, ComputerUseFrame frame, DesktopPlanDecision decision, DesktopBatchExecutionResult batch)
        {
            _inFlightAction = null;
            var intent = string.IsNullOrWhiteSpace(decision.Intention) ? "desktop_act" : Clip(decision.Intention, 40);
            var reportLine = Clip(batch.Report.Replace('\r', ' ').Replace('\n', ' '), 180);
            _recentActions.Enqueue($"Turn {turn} [{intent}]: {reportLine}");
            while (_recentActions.Count > MaxRecentActions)
                _recentActions.Dequeue();

            if (!string.IsNullOrWhiteSpace(batch.ClipboardData))
            {
                var snippet = Clip(batch.ClipboardData, MaxClipboardChars);
                if (!_clipboardReads.Contains(snippet, StringComparer.Ordinal))
                {
                    _clipboardReads.Add(snippet);
                    if (_clipboardReads.Count > MaxClipboardEntries)
                        _clipboardReads.RemoveAt(0);
                }
            }
        }

        public object? BuildFailurePayload(
            string stopReason,
            long elapsedMs,
            int completedTurns,
            IReadOnlyDictionary<string, string>? notes,
            string? pauseReason = null)
        {
            var hasNotes = notes is { Count: > 0 };
            var hasPauseReason = !string.IsNullOrWhiteSpace(pauseReason);
            if (_observedWindows.Count == 0 && _recentActions.Count == 0 && _clipboardReads.Count == 0
                && !hasNotes && _lastObservationExcerpt is null && _inFlightAction is null && !hasPauseReason)
                return null;

            return new
            {
                partialProgress = true,
                note = "The desktop task did not complete normally, but the exploratory observations and actions gathered before stopping are preserved below. Reuse these findings or resume from the current window instead of repeating earlier steps.",
                stopReason,
                pauseReason = hasPauseReason ? Clip(pauseReason!, 400) : null,
                inFlightAction = _inFlightAction,
                completedTurns,
                elapsedMs,
                observedWindows = _observedWindows.ToArray(),
                recordedNotes = hasNotes
                    ? notes!.ToDictionary(kv => kv.Key, kv => Clip(kv.Value, 600), StringComparer.Ordinal)
                    : null,
                clipboardReads = _clipboardReads.Count > 0 ? _clipboardReads.ToArray() : null,
                recentActions = _recentActions.Count > 0 ? _recentActions.ToArray() : null,
                lastObservedState = new
                {
                    frontmostWindow = _lastFrontmostWindow ?? "",
                    observationExcerpt = _lastObservationExcerpt ?? ""
                }
            };
        }

        private static string Clip(string text, int max)
        {
            var trimmed = text.Trim();
            return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
        }
    }

    internal async Task<FunctionResult> RunBrowserPlanAsync(
        ComputerUseTarget target,
        BrowserUsePlanner planner,
        CancellationToken cancellationToken,
        TimeSpan? browserTimeLimit = null,
        Func<CancellationToken, Task>? prepare = null,
        TimeSpan? handoffIdleLimit = null)
    {
        var timeLimit = browserTimeLimit ?? TimeSpan.FromMinutes(config.Load().EmbeddedBrowser.TaskTimeoutMinutes);
        using var deadline = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        BrowserTaskControl control;
        BrowserComputerUseSession? activeSession = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeRun is not null)
                return FunctionResult.FailureResult("Another Computer Use task is running.");
            _activeRun = run;
            _activeRunInBrowser = true;
            _runEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _browserControl = control = new BrowserTaskControl(run.Token, deadline, timeLimit,
                (reason, kind) =>
                {
                    logger.Information("Browser task paused ({Kind}): {Reason}", kind, reason ?? "(manual takeover)");
                    activeSession?.SetPausedCursor(reason);
                    Publish(new(ComputerUsePhase.Paused, Detail: reason, InBrowser: true));
                },
                () =>
                {
                    logger.Information("Browser task resumed by user");
                    Publish(new(ComputerUsePhase.Resumed, InBrowser: true));
                },
                handoffIdleLimit: handoffIdleLimit);
        }

        var token = run.Token;
        var taskSw = Stopwatch.StartNew();
        var stagnation = new BrowserStagnationGuard();
        var progressTracker = new BrowserRunProgressTracker();
        ComputerUseFrame? frame = null;
        var completedTurns = 0;
        planner.SetTaskTimeLimit(timeLimit);
        logger.Information("Browser task started on {Url} (limit={LimitSec:F0}s, effort={Effort}, wire={Wire}, refMedia={RefMedia})",
            target.BrowserUri, timeLimit.TotalSeconds, planner.ActiveEffort, planner.WireMode, planner.ReferenceMediaCount);
        try
        {
            Publish(new(ComputerUsePhase.Observing, Detail: target.Title, InBrowser: true, Address: target.BrowserUri));
            if (prepare is not null) await prepare(token).ConfigureAwait(false);
            var browserSession = new BrowserComputerUseSession(browser,
                await browser.OpenTaskAsync(target.BrowserUri!, token).ConfigureAwait(false));
            activeSession = browserSession;
            await using var _ = browserSession;

            var previousResult = "";
            var generation = 0;
            DesktopFrameFingerprint? prevDragFrameFp = null;
            var prevTurnExecutedDragStrokes = false;
            for (var step = 0; ;)
            {
                var (observedGeneration, observationToken, afterTakeover) =
                    await control.NextObservationAsync(token).ConfigureAwait(false);
                if (observedGeneration != generation)
                {
                    generation = observedGeneration;
                    stagnation.Reset();
                    previousResult = afterTakeover
                        ? "The user returned control. Observe the current page before acting."
                        : "The user interacted with the browser. Observe the current page before acting.";
                }

                BrowserPlanDecision decision;
                var turnSw = Stopwatch.StartNew();
                try
                {
                    browserSession.SetObservingCursor();
                    frame = await browserSession.ObserveAsync(observationToken).ConfigureAwait(false);
                    observationToken.ThrowIfCancellationRequested();
                    progressTracker.RecordObservation(frame);
                    Publish(new(ComputerUsePhase.Observing, frame, Detail: target.Title, InBrowser: true));

                    if (prevTurnExecutedDragStrokes && prevDragFrameFp is not null && frame.VisualFingerprint is not null)
                    {
                        var strokeVisualDiff = DesktopFrameAnalyzer.Compare(prevDragFrameFp, frame.VisualFingerprint);
                        if (!strokeVisualDiff.VisuallyChanged)
                        {
                            previousResult = string.IsNullOrEmpty(previousResult)
                                ? "[VISUAL WARNING] Your previous drag/drag_path stroke(s) produced NO visible change on the screen! Check whether the active tool's Outline/Stroke opacity is 0%, the color matches the background, or a floating panel/non-drawing tool intercepted the drags."
                                : $"{previousResult}\n[VISUAL WARNING] Your previous drag/drag_path stroke(s) produced NO visible change on the screen! Check whether the active tool's Outline/Stroke opacity is 0%, the color matches the background, or a floating panel/non-drawing tool intercepted the drags.";
                        }
                    }
                    prevTurnExecutedDragStrokes = false;
                    prevDragFrameFp = null;

                    browserSession.SetThinkingCursor();
                    Publish(new(ComputerUsePhase.Thinking, frame, Detail: target.Title, InBrowser: true));
                    decision = await planner.DecideAsync(frame, previousResult, step, observationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && observationToken.IsCancellationRequested)
                {
                    continue;
                }
                token.ThrowIfCancellationRequested();

                using (var input = await control.BeginAgentInputAsync(generation, token).ConfigureAwait(false))
                {
                    if (input is null) continue;
                    if (decision.Kind == BrowserDecisionKind.Handoff)
                    {
                        var reason = string.IsNullOrWhiteSpace(decision.Summary)
                            ? "The webpage requires your direct input (login, CAPTCHA, or confirmation)."
                            : decision.Summary;
                        control.Pause(reason, BrowserPauseKind.AgentHandoff);
                        continue;
                    }
                    if (decision.Kind == BrowserDecisionKind.Finish)
                    {
                        var summary = string.IsNullOrWhiteSpace(decision.Summary) ? "Computer Use finished." : decision.Summary;
                        logger.Information("Browser task finished (success={Success}, turns={Turns}, elapsed={ElapsedMs}ms, effort={Effort}, wire={Wire})",
                            decision.Success, completedTurns + 1, taskSw.ElapsedMilliseconds, planner.ActiveEffort, planner.WireMode);
                        Publish(new(decision.Success ? ComputerUsePhase.Completed : ComputerUsePhase.Failed, frame,
                            Detail: summary, InBrowser: true));
                        if (decision.Success)
                            return FunctionResult.SuccessResult(summary);
                        var partialOnFinishFail = progressTracker.BuildFailurePayload(
                            "agent_reported_failure", taskSw.ElapsedMilliseconds, completedTurns + 1, planner.PageNotes, browser.Tabs(true));
                        return FunctionResult.FailureResult(summary, partialOnFinishFail);
                    }

                    progressTracker.SetInFlightDecision(step + 1, decision.Intention);
                    var batchResult = await browserSession.ExecuteBatchAsync(
                        frame,
                        decision,
                        isSuperseded: () => control.IsSuperseded(generation),
                        onPhase: (phase, detail) => Publish(new(phase, frame, Detail: detail, InBrowser: true)),
                        token).ConfigureAwait(false);

                    progressTracker.RecordTurn(step + 1, frame, decision, batchResult);
                    token.ThrowIfCancellationRequested();

                    var stag = stagnation.Evaluate(batchResult, frame.VisualFingerprint);
                    if (stag.ShouldHandoff)
                    {
                        var handoffReason = string.IsNullOrWhiteSpace(stag.Message)
                            ? "The webpage is blocked by a login or human-verification gate that cannot be dismissed automatically. Please complete it in the browser, then resume."
                            : stag.Message;
                        logger.Information("Auto-escalating persistent blocking gate at turn {Turn} on {Url} to AgentHandoff",
                            step + 1, frame.BrowserUri);
                        planner.RecordExecution(frame, decision, batchResult);
                        completedTurns++;
                        control.Pause(handoffReason, BrowserPauseKind.AgentHandoff);
                        step++;
                        continue;
                    }
                    if (stag.ShouldAbort)
                    {
                        logger.Warning("Browser task aborted due to stagnation loop at turn {Turn} on {Url}: {Reason}",
                            step + 1, frame.BrowserUri, stag.Message);
                        Publish(new(ComputerUsePhase.Failed, frame, Detail: stag.Message, InBrowser: true));
                        var partialOnStag = progressTracker.BuildFailurePayload(
                            "stagnation_abort", taskSw.ElapsedMilliseconds, completedTurns + 1, planner.PageNotes, browser.Tabs(true));
                        return FunctionResult.FailureResult(stag.Message, partialOnStag);
                    }

                    var enrichedReport = string.IsNullOrEmpty(stag.Warning)
                        ? batchResult.Report
                        : $"{batchResult.Report}\n{stag.Warning}";
                    var enrichedBatch = string.IsNullOrEmpty(stag.Warning)
                        ? batchResult
                        : batchResult with { Report = enrichedReport };

                    planner.RecordExecution(frame, decision, enrichedBatch);
                    prevTurnExecutedDragStrokes = batchResult.ExecutedCount > 0
                        && decision.Steps.Take(batchResult.ExecutedCount).Any(s => s.Action is "drag" or "drag_path");
                    prevDragFrameFp = prevTurnExecutedDragStrokes ? frame.VisualFingerprint : null;
                    previousResult = enrichedReport;
                    completedTurns++;
                    logger.Information("Browser turn {Turn}: steps={Exec}/{Total} effect={Effect} nonInteractive={NonInteractive} elapsed={TurnMs}ms effort={Effort} intent={Intent}",
                        step + 1, batchResult.ExecutedCount, batchResult.TotalCount, batchResult.HadAnyEffect,
                        batchResult.HitNonInteractiveElement, turnSw.ElapsedMilliseconds, planner.ActiveEffort, decision.Intention ?? "");
                }
                step++;
                await Task.Delay(80, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                var timeoutMessage = control.TimedOutWhilePaused
                    ? $"The browser task timed out while waiting for user action ({control.PauseReason ?? "paused for takeover"})."
                    : "The browser task reached its active time limit.";
                logger.Warning("Browser task timed out after {ElapsedMs}ms (whilePaused={WhilePaused}): {Msg}",
                    taskSw.ElapsedMilliseconds, control.TimedOutWhilePaused, timeoutMessage);
                Publish(new(ComputerUsePhase.TimedOut, frame, Detail: timeoutMessage, InBrowser: true));
                var partialOnTimeout = progressTracker.BuildFailurePayload(
                    control.TimedOutWhilePaused ? "paused_timeout" : "active_timeout",
                    taskSw.ElapsedMilliseconds, completedTurns, planner.PageNotes, browser.Tabs(true));
                return FunctionResult.FailureResult(timeoutMessage, partialOnTimeout);
            }
            logger.Information("Browser task stopped after {ElapsedMs}ms", taskSw.ElapsedMilliseconds);
            Publish(new(ComputerUsePhase.Stopped, frame, InBrowser: true));
            var partialOnStop = progressTracker.BuildFailurePayload(
                "user_stopped", taskSw.ElapsedMilliseconds, completedTurns, planner.PageNotes, browser.Tabs(true),
                control.IsPaused ? control.PauseReason : null);
            var stopMessage = partialOnStop is not null
                ? "Computer Use was interrupted by user. Partial progress gathered before stopping is preserved in data."
                : "Computer Use was interrupted by user.";
            return FunctionResult.FailureResult(stopMessage, partialOnStop);
        }
        catch (Exception exception)
        {
            logger.Warning("Computer Use task failed after {ElapsedMs}ms: {Error}", taskSw.ElapsedMilliseconds, exception.Message);
            Publish(new(ComputerUsePhase.Failed, frame, Detail: exception.Message, InBrowser: true));
            var partialOnError = progressTracker.BuildFailurePayload(
                "runtime_error", taskSw.ElapsedMilliseconds, completedTurns, planner.PageNotes, browser.Tabs(true));
            return FunctionResult.FailureResult(exception.Message, partialOnError);
        }
        finally
        {
            lock (_gate)
            {
                _browserControl = null;
                control.Dispose();
                _activeRun = null;
                _runEnded?.TrySetResult();
                _runEnded = null;
            }
        }
    }

    internal sealed record StagnationOutcome(bool ShouldAbort, bool ShouldHandoff, string? Warning, string Message);

    internal sealed class BrowserStagnationGuard
    {
        private const int MaxSameTargetNoOps = 3;
        private const int MaxConsecutiveNoOpTurns = 5;
        private const int MaxSameFingerprintTurns = 6;
        private const int MaxBlockingGateTurns = 3;
        private const int CycleWindowSize = 24;
        private const int WarnPageCycleRevisits = 3;
        private const int AbortPageCycleRevisits = 7;

        private string? _lastNoOpTarget;
        private int _sameTargetNoOpCount;
        private int _consecutiveNoOpTurns;
        private int _consecutiveNonInteractiveHits;
        private string? _lastFingerprint;
        private DesktopFrameFingerprint? _lastVisualFingerprint;
        private int _sameFingerprintTurns;
        private int _blockingGateTurns;
        private readonly Queue<string> _recentPageStates = new();
        private string? _lastObservedUrl;

        public void Reset()
        {
            _lastNoOpTarget = null;
            _sameTargetNoOpCount = 0;
            _consecutiveNoOpTurns = 0;
            _consecutiveNonInteractiveHits = 0;
            _lastFingerprint = null;
            _lastVisualFingerprint = null;
            _sameFingerprintTurns = 0;
            _blockingGateTurns = 0;
            _recentPageStates.Clear();
            _lastObservedUrl = null;
        }

        private StagnationOutcome EvaluateCrossPageCycle(string? compactFingerprint)
        {
            var (cycleKey, pageUrl) = ExtractPageCycleKey(compactFingerprint);
            if (string.IsNullOrEmpty(cycleKey) || string.IsNullOrEmpty(pageUrl))
                return new(false, false, null, "");
            if (string.Equals(pageUrl, _lastObservedUrl, StringComparison.Ordinal))
                return new(false, false, null, "");

            _lastObservedUrl = pageUrl;
            _recentPageStates.Enqueue(cycleKey);
            while (_recentPageStates.Count > CycleWindowSize)
                _recentPageStates.Dequeue();

            var revisits = _recentPageStates.Count(k => string.Equals(k, cycleKey, StringComparison.Ordinal));
            if (revisits >= AbortPageCycleRevisits)
            {
                return new(true, false, null,
                    $"Browser task stopped to prevent a cross-page revisit loop: returned to the exact same unchanged page ({pageUrl}) {revisits} times without making new progress.");
            }
            if (revisits >= WarnPageCycleRevisits)
            {
                return new(false, false,
                    $"[CYCLE WARNING] You have revisited the exact same unchanged page ({pageUrl}) {revisits} times! STOP looping back to re-read pages you already inspected — compact page text and extracted data are preserved in your archived turns and notes. Consolidate all verified values into notes (or use tab(op=\"new\") to reference another page without losing unsaved form inputs) and complete the remaining steps now.",
                    "");
            }
            return new(false, false, null, "");
        }

        private static (string? CycleKey, string? PageUrl) ExtractPageCycleKey(string? compactFingerprint)
        {
            if (string.IsNullOrWhiteSpace(compactFingerprint))
                return (null, null);
            var parts = compactFingerprint.Split('|');
            if (parts.Length < 9 || string.IsNullOrWhiteSpace(parts[0]))
                return (null, null);
            return ($"{parts[0]}|{parts[7]}|{parts[8]}", parts[0]);
        }

        public StagnationOutcome Evaluate(BrowserBatchExecutionResult result, DesktopFrameFingerprint? currentVisualFingerprint = null)
        {
            if (result.StoppedForHuman)
            {
                Reset();
                return new(false, false, null, "");
            }

            // Detect real visual canvas/pixel progress (e.g. HTML5 <canvas> drawing, maps, sliders)
            // even when DOM text/control fingerprints remain unchanged across turns.
            var visuallyChangedSinceLastTurn = false;
            if (currentVisualFingerprint is not null)
            {
                if (_lastVisualFingerprint is not null)
                {
                    var visualDiff = DesktopFrameAnalyzer.Compare(_lastVisualFingerprint, currentVisualFingerprint);
                    visuallyChangedSinceLastTurn = visualDiff.VisuallyChanged;
                }
                _lastVisualFingerprint = currentVisualFingerprint;
            }

            // 1. Track persistent blocking login / CAPTCHA gates across turns (even across reloads or URL workarounds)
            if (result.HasBlockingGate)
            {
                _blockingGateTurns++;
                if (_blockingGateTurns >= MaxBlockingGateTurns)
                {
                    var kind = string.IsNullOrWhiteSpace(result.BlockingGateKind) ? "login/verification" : result.BlockingGateKind;
                    var detail = string.IsNullOrWhiteSpace(result.BlockingGateSummary) ? "" : $" ({result.BlockingGateSummary})";
                    return new(false, true, null,
                        $"网页持续被 {kind} 弹窗拦截，自动关闭无效。请在浏览器中完成登录或人机验证后点击「继续」{detail}");
                }
            }
            else
            {
                _blockingGateTurns = 0;
            }

            // 2. Track identical PageFingerprint across consecutive turns (catches infinite extract/wait/scroll-at-edge loops on dead-end pages)
            if (visuallyChangedSinceLastTurn)
            {
                _lastFingerprint = result.FinalFingerprint;
                _sameFingerprintTurns = 0;
                _lastNoOpTarget = null;
                _sameTargetNoOpCount = 0;
                _consecutiveNoOpTurns = 0;
                _consecutiveNonInteractiveHits = 0;
            }
            else if (!result.StoppedForNavigation && !string.IsNullOrEmpty(result.FinalFingerprint))
            {
                if (string.Equals(_lastFingerprint, result.FinalFingerprint, StringComparison.Ordinal))
                    _sameFingerprintTurns++;
                else
                {
                    _lastFingerprint = result.FinalFingerprint;
                    _sameFingerprintTurns = 1;
                }
            }
            else if (result.StoppedForNavigation)
            {
                _lastFingerprint = result.FinalFingerprint;
                _sameFingerprintTurns = string.IsNullOrEmpty(result.FinalFingerprint) ? 0 : 1;
            }

            var cycleOutcome = EvaluateCrossPageCycle(result.FinalFingerprint);
            if (cycleOutcome.ShouldAbort)
                return cycleOutcome;

            if (result.StoppedForNavigation)
            {
                _lastNoOpTarget = null;
                _sameTargetNoOpCount = 0;
                _consecutiveNoOpTurns = 0;
                _consecutiveNonInteractiveHits = 0;
                var gateAfterNav = BuildGateWarningIfNeeded(result);
                if (!string.IsNullOrEmpty(gateAfterNav.Warning))
                    return gateAfterNav;
                return cycleOutcome;
            }

            // 3. Track ineffective actions & non-interactive clicks
            if (result.HadAnyEffect && string.IsNullOrEmpty(result.NoOpTargetKey) && !result.HitNonInteractiveElement)
            {
                _lastNoOpTarget = null;
                _sameTargetNoOpCount = 0;
                _consecutiveNoOpTurns = 0;
                _consecutiveNonInteractiveHits = 0;
            }
            else if (!result.HadAnyEffect)
            {
                _consecutiveNoOpTurns++;
                if (result.HitNonInteractiveElement)
                    _consecutiveNonInteractiveHits++;
                else
                    _consecutiveNonInteractiveHits = 0;

                if (!string.IsNullOrEmpty(result.NoOpTargetKey))
                {
                    if (string.Equals(_lastNoOpTarget, result.NoOpTargetKey, StringComparison.Ordinal))
                        _sameTargetNoOpCount++;
                    else
                    {
                        _lastNoOpTarget = result.NoOpTargetKey;
                        _sameTargetNoOpCount = 1;
                    }
                }
            }

            if (_sameTargetNoOpCount >= MaxSameTargetNoOps)
            {
                return new(true, false, null,
                    $"Browser task stopped to prevent an infinite loop: repeated {_sameTargetNoOpCount} ineffective interactions on the same target ({_lastNoOpTarget}) with zero page change.");
            }
            if (_consecutiveNoOpTurns >= MaxConsecutiveNoOpTurns)
            {
                return new(true, false, null,
                    $"Browser task stopped to prevent an infinite loop: {_consecutiveNoOpTurns} consecutive turns produced no observable page progress.");
            }
            if (_sameFingerprintTurns >= MaxSameFingerprintTurns)
            {
                if (result.HasBlockingGate)
                {
                    return new(false, true, null,
                        "网页持续被登录或验证弹窗阻塞，请在浏览器中完成操作后点击「继续」。");
                }
                return new(true, false, null,
                    $"Browser task stopped to prevent a dead-end loop: the webpage state did not change across {_sameFingerprintTurns} consecutive turns.");
            }

            var gateWarning = BuildGateWarningIfNeeded(result);
            if (!string.IsNullOrEmpty(gateWarning.Warning))
                return gateWarning;

            if (_sameTargetNoOpCount == 2 || _consecutiveNonInteractiveHits >= 2)
            {
                return new(false, false,
                    "[STAGNATION WARNING] Your recent click(s) hit a non-interactive element or caused ZERO page change. Do NOT click the same target again — choose a different listed [eN] interactive control, scroll, navigate to another URL, or call browser_finish(success=false) if blocked.",
                    "");
            }
            if (_sameFingerprintTurns >= MaxSameFingerprintTurns - 2)
            {
                return new(false, false,
                    $"[STAGNATION WARNING] The webpage state has not changed across {_sameFingerprintTurns} consecutive turns. Stop repeating passive extract/wait/clicks on an unchanging page — either interact with a different listed [eN] control, navigate to a better page, call browser_handoff if login/CAPTCHA blocks you, or call browser_finish now with what you have confirmed.",
                    "");
            }

            if (!string.IsNullOrEmpty(cycleOutcome.Warning))
                return cycleOutcome;

            return new(false, false, null, "");
        }

        private StagnationOutcome BuildGateWarningIfNeeded(BrowserBatchExecutionResult result)
        {
            if (!result.HasBlockingGate)
                return new(false, false, null, "");
            if (_blockingGateTurns == 1 && !result.BlockingGateDismissible)
            {
                return new(false, false,
                    "[BLOCKING GATE] A mandatory login or verification overlay with NO close button is blocking this page. Call browser_handoff IMMEDIATELY on your next turn — do NOT reload, click the backdrop, or try alternate URLs.",
                    "");
            }
            if (_blockingGateTurns >= 2)
            {
                return new(false, false,
                    "[BLOCKING GATE WARNING] The login/verification gate is STILL blocking the page after your previous attempt. Call browser_handoff IMMEDIATELY so the user can sign in or complete verification.",
                    "");
            }
            return new(false, false, null, "");
        }
    }

    /// <summary>
    /// Accumulates compact exploratory findings during a browser Computer Use session so that if the task
    /// times out, hits a stagnation/loop abort, is stopped by the user, or encounters a runtime error,
    /// the main conversation model still receives every visited URL, recorded note, extracted table/list,
    /// recent action trail, and the last observed page excerpt instead of losing all progress.
    /// </summary>
    internal sealed class BrowserRunProgressTracker
    {
        private const int MaxVisitedPages = 12;
        private const int MaxRecentActions = 10;
        private const int MaxRecentExtracts = 4;
        private const int MaxExtractChars = 1400;
        private const int MaxVisibleExcerptChars = 1600;

        private readonly List<(string Url, string Title)> _visitedPages = [];
        private readonly Queue<string> _recentActions = new();
        private readonly List<(string Url, string Content)> _recentExtracts = [];
        private string? _lastUrl;
        private string? _lastTitle;
        private string? _lastVisibleExcerpt;
        private string? _inFlightAction;

        public void SetInFlightDecision(int turn, string? intention)
        {
            var label = string.IsNullOrWhiteSpace(intention) ? "browser_act" : Clip(intention, 60);
            _inFlightAction = $"Turn {turn}: {label}";
        }

        public void RecordObservation(ComputerUseFrame frame)
        {
            var url = frame.BrowserUri?.AbsoluteUri;
            if (string.IsNullOrWhiteSpace(url)) return;
            var (title, excerpt) = ParseObservationTree(frame.Tree);
            _lastUrl = url;
            _lastTitle = title;
            _lastVisibleExcerpt = excerpt;

            var existingIndex = _visitedPages.FindIndex(p => string.Equals(p.Url, url, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                if (!string.IsNullOrWhiteSpace(title))
                    _visitedPages[existingIndex] = (url, title);
            }
            else
            {
                _visitedPages.Add((url, title));
                if (_visitedPages.Count > MaxVisitedPages)
                    _visitedPages.RemoveAt(0);
            }
        }

        public void RecordTurn(int turn, ComputerUseFrame frame, BrowserPlanDecision decision, BrowserBatchExecutionResult batch)
        {
            _inFlightAction = null;
            var url = frame.BrowserUri?.AbsoluteUri ?? _lastUrl ?? "";
            var intent = string.IsNullOrWhiteSpace(decision.Intention) ? "browser_act" : Clip(decision.Intention, 40);
            var reportLine = Clip(batch.Report.Replace('\r', ' ').Replace('\n', ' '), 180);
            _recentActions.Enqueue($"Turn {turn} [{intent}]: {reportLine}");
            while (_recentActions.Count > MaxRecentActions)
                _recentActions.Dequeue();

            if (!string.IsNullOrWhiteSpace(batch.ExtractedData))
            {
                var snippet = Clip(batch.ExtractedData, MaxExtractChars);
                var dupIdx = _recentExtracts.FindIndex(e => string.Equals(e.Url, url, StringComparison.Ordinal)
                    && string.Equals(e.Content, snippet, StringComparison.Ordinal));
                if (dupIdx >= 0)
                    _recentExtracts.RemoveAt(dupIdx);
                _recentExtracts.Add((url, snippet));
                if (_recentExtracts.Count > MaxRecentExtracts)
                    _recentExtracts.RemoveAt(0);
            }
        }

        public object? BuildFailurePayload(
            string stopReason,
            long elapsedMs,
            int completedTurns,
            IReadOnlyDictionary<string, string>? pageNotes,
            IReadOnlyList<ChromeBrowserPage>? openTabs,
            string? pauseReason = null)
        {
            var hasNotes = pageNotes is { Count: > 0 };
            var hasPauseReason = !string.IsNullOrWhiteSpace(pauseReason);
            if (_visitedPages.Count == 0 && _recentActions.Count == 0 && _recentExtracts.Count == 0
                && !hasNotes && _lastUrl is null && _inFlightAction is null && !hasPauseReason)
                return null;

            return new
            {
                partialProgress = true,
                note = "The browser task did not complete normally, but the exploratory findings gathered before stopping are preserved below. Reuse these verified URLs/extracts directly or resume from the last page instead of starting over from scratch.",
                stopReason,
                pauseReason = hasPauseReason ? Clip(pauseReason!, 400) : null,
                inFlightAction = _inFlightAction,
                completedTurns,
                elapsedMs,
                visitedPages = _visitedPages.Select(p => new { url = p.Url, title = p.Title }).ToArray(),
                openTabs = (openTabs ?? []).Select(t => new { id = t.Id, url = t.Address.AbsoluteUri, title = t.Title }).ToArray(),
                recordedNotes = pageNotes is { Count: > 0 }
                    ? pageNotes.ToDictionary(kv => kv.Key, kv => Clip(kv.Value, 600), StringComparer.Ordinal)
                    : null,
                recentExtracts = _recentExtracts.Count > 0
                    ? _recentExtracts.Select(e => new { url = e.Url, content = e.Content }).ToArray()
                    : null,
                recentActions = _recentActions.Count > 0 ? _recentActions.ToArray() : null,
                lastObservedPage = _lastUrl is not null
                    ? new { url = _lastUrl, title = _lastTitle ?? "", visibleTextExcerpt = _lastVisibleExcerpt ?? "" }
                    : null
            };
        }

        private static (string Title, string Excerpt) ParseObservationTree(string? tree)
        {
            if (string.IsNullOrWhiteSpace(tree)) return ("", "");
            var lines = tree.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var title = lines.Length > 0 ? Clip(lines[0].Trim(), 120) : "";
            var sb = new System.Text.StringBuilder();
            for (var i = 2; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                // Skip raw element-coordinate catalog lines and viewport boilerplate so the excerpt focuses on readable content.
                if (line.StartsWith("[e", StringComparison.Ordinal)
                    || line.StartsWith("Viewport:", StringComparison.Ordinal)
                    || line.StartsWith("Open task tabs:", StringComparison.Ordinal)
                    || line.StartsWith("Horizontal page scroll", StringComparison.Ordinal))
                    continue;
                if (sb.Length + line.Length + 1 > MaxVisibleExcerptChars)
                {
                    var rem = MaxVisibleExcerptChars - sb.Length;
                    if (rem > 24) sb.Append(line.AsSpan(0, Math.Min(line.Length, rem - 1))).Append('…');
                    break;
                }
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
            }
            return (title, sb.ToString());
        }

        private static string Clip(string text, int max)
        {
            var trimmed = text.Trim();
            return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
        }
    }

    internal async Task<FunctionResult> RunAsync(ComputerUseTarget target,
        Func<ComputerUseFrame, string, int, CancellationToken, Task<ComputerUseAction>> decide,
        CancellationToken cancellationToken, Action<ComputerUseFrame, ComputerUseAction>? remember = null,
        TimeSpan? browserTimeLimit = null, Func<CancellationToken, Task>? prepare = null)
    {
        var inBrowser = target.BrowserUri is not null;
        var timeLimit = inBrowser
            ? browserTimeLimit ?? TimeSpan.FromMinutes(config.Load().EmbeddedBrowser.TaskTimeoutMinutes)
            : TimeSpan.FromMinutes(target.IsDesktop ? 10 : 3);
        using var deadline = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        BrowserTaskControl? control = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeRun is not null)
                return FunctionResult.FailureResult("Another Computer Use task is running.");
            _activeRun = run;
            _activeRunInBrowser = inBrowser;
            _runEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (inBrowser)
                _browserControl = control = new BrowserTaskControl(run.Token, deadline, timeLimit,
                    (reason, _) => Publish(new(ComputerUsePhase.Paused, Detail: reason, InBrowser: true)),
                    () => Publish(new(ComputerUsePhase.Resumed, InBrowser: true)));
        }

        if (control == null) deadline.CancelAfter(timeLimit);
        var token = run.Token;
        ComputerUseFrame? frame = null;
        try
        {
            Publish(new(ComputerUsePhase.Observing, Detail: target.Title, InBrowser: inBrowser, Address: target.BrowserUri));
            if (prepare is not null) await prepare(token).ConfigureAwait(false);
            await using var session = await OpenSessionAsync(target, token).ConfigureAwait(false);
            var previousResult = "";
            var generation = 0;
            for (var step = 0; ;)
            {
                var (observedGeneration, observationToken, afterTakeover) = control != null
                    ? await control.NextObservationAsync(token).ConfigureAwait(false) : (0, token, false);
                if (observedGeneration != generation)
                {
                    generation = observedGeneration;
                    previousResult = afterTakeover
                        ? "The user returned control. Observe the current page before acting."
                        : "The user interacted with the browser. Observe the current page before acting.";
                }
                ComputerUseAction action;
                try
                {
                    frame = await ObserveAsync(session, target.IsDesktop, observationToken).ConfigureAwait(false);
                    observationToken.ThrowIfCancellationRequested();
                    Publish(new(ComputerUsePhase.Observing, frame, Detail: target.Title, InBrowser: inBrowser));
                    action = await decide(frame, previousResult, step, observationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && observationToken.IsCancellationRequested)
                {
                    continue;
                }
                token.ThrowIfCancellationRequested();
                using (var input = control == null ? null : await control.BeginAgentInputAsync(generation, token).ConfigureAwait(false))
                {
                    if (control != null && input == null) continue;
                    if (control != null && action.Action == "handoff")
                    {
                        control.Pause(action.Summary, BrowserPauseKind.AgentHandoff);
                        continue;
                    }
                    if (action.Action == "finish")
                    {
                        var summary = string.IsNullOrWhiteSpace(action.Summary) ? "Computer Use finished." : action.Summary;
                        Publish(new(action.Success ? ComputerUsePhase.Completed : ComputerUsePhase.Failed, frame,
                            Detail: summary, InBrowser: inBrowser));
                        return action.Success ? FunctionResult.SuccessResult(summary) : FunctionResult.FailureResult(summary);
                    }
                    if (!inBrowser && !target.IsDesktop && step == MaxWindowSteps)
                        throw new InvalidOperationException("Computer Use reached its action limit.");
                    remember?.Invoke(frame, action);
                    previousResult = await ExecuteAsync(session, frame, action, token).ConfigureAwait(false);
                }
                step++;
                // A desktop compositor can still show the outgoing window during a focus or overview animation.
                await Task.Delay(target.IsDesktop ? 500 : 160, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if ((inBrowser || target.IsDesktop) && deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Publish(new(ComputerUsePhase.TimedOut, frame, InBrowser: inBrowser));
                return FunctionResult.FailureResult(inBrowser ? "The browser task reached its active time limit." : "The desktop task reached its time limit.");
            }
            Publish(new(ComputerUsePhase.Stopped, frame, InBrowser: inBrowser));
            return FunctionResult.FailureResult("Computer Use was interrupted by user.");
        }
        catch (Exception exception)
        {
            logger.Warning("Computer Use task failed: {Error}", exception.Message);
            Publish(new(ComputerUsePhase.Failed, frame, Detail: exception.Message, InBrowser: inBrowser));
            return FunctionResult.FailureResult(exception.Message);
        }
        finally
        {
            if (target.IsDesktop)
            {
                _desktopCursor = null;
                if (CursorDisplay is { } display)
                {
                    try { await display.CloseAsync().ConfigureAwait(false); }
                    catch (Exception e) { logger.Debug(e, "Desktop cursor presentation ended during shutdown"); }
                }
            }
            lock (_gate)
            {
                _browserControl = null;
                control?.Dispose();
                _activeRun = null;
                _runEnded?.TrySetResult();
                _runEnded = null;
            }
        }
    }

    public void StopDesktop()
    {
        lock (_gate)
        {
            if (!_activeRunInBrowser)
                _activeRun?.Cancel();
        }
    }

    private async Task<IComputerUseSession> OpenSessionAsync(ComputerUseTarget target, CancellationToken token)
    {
        if (target.BrowserUri is { } address) return await OpenBrowserAsync(address, token).ConfigureAwait(false);
        return await OpenDesktopBatchSessionAsync(target, token).ConfigureAwait(false);
    }

    private async Task<IDesktopBatchSession> OpenDesktopBatchSessionAsync(ComputerUseTarget target, CancellationToken token)
    {
        if (target.IsDesktop && PortalDesktopSession.IsWayland)
            return await PortalDesktopSession.OpenAsync(token).ConfigureAwait(false);
        return await OpenWindowAsync(target, token).ConfigureAwait(false);
    }

    private async Task<IDesktopBatchSession> OpenWindowAsync(ComputerUseTarget target, CancellationToken token)
    {
        var session = $"athena-{Guid.NewGuid():N}";
        await CallAsync("start_session", new { session }, token).ConfigureAwait(false);
        if (!target.IsDesktop) return new WindowSession(this, target, session);
        var desktop = new NativeDesktopSession(session, CallAsync);
        if (CursorDisplay is not null)
        {
            await TryDisableDriverCursorAsync(CallAsync, session, logger, token).ConfigureAwait(false);
        }
        return desktop;
    }

    internal static async Task TryDisableDriverCursorAsync(
        Func<string, object, CancellationToken, Task<JsonElement>> driverCall,
        string session,
        ILogger log,
        CancellationToken token)
    {
        try
        {
            await driverCall("set_agent_cursor_enabled", new { session, enabled = false }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // In embedded C ABI mode on macOS, Cua Driver's built-in cursor overlay is already unavailable
            // ("no certified AppKit main-thread host adapter"); Athena renders its own DesktopCursorDisplay,
            // so failing to disable a cursor overlay that is not running is harmless.
            log.Debug("Cua Driver built-in cursor overlay disable skipped (already unavailable): {Reason}", ex.Message);
        }
    }

    private async Task<IComputerUseSession> OpenBrowserAsync(Uri address, CancellationToken token) =>
        new BrowserComputerUseSession(browser, await browser.OpenTaskAsync(address, token).ConfigureAwait(false));

    private sealed class WindowSession(ComputerUseService owner, ComputerUseTarget target, string id) : IDesktopBatchSession
    {
        private ComputerUseFrame? _latest;
        private int _captureWidth, _captureHeight;

        public async Task<ComputerUseFrame> ObserveAsync(CancellationToken token)
        {
            var (frame, rawW, rawH) = await owner.ReadFrameWithRawSizeAsync(target, id, token).ConfigureAwait(false);
            _captureWidth = rawW;
            _captureHeight = rawH;
            _latest = frame;
            return frame;
        }

        public Task<string> ActAsync(ComputerUseFrame frame, ComputerUseAction action, double x, double y, CancellationToken token) =>
            owner.ActOnWindowAsync(target, id, frame, action, x, y, token);

        public async Task<DesktopBatchExecutionResult> ExecuteBatchAsync(
            ComputerUseFrame frame,
            DesktopPlanDecision decision,
            Func<bool> isSuperseded,
            Func<ComputerUsePhase, string?, ComputerUseCursor?, Task> onPhase,
            Func<CancellationToken, Task<ComputerUseFrame>> observeFresh,
            CancellationToken token)
        {
            if (!ReferenceEquals(frame, _latest))
                throw new InvalidOperationException("Observe the window again before sending input.");
            _latest = null;

            var steps = decision.Steps;
            var logLines = new List<string>(steps.Count + 2);
            var executed = 0;
            var allSucceeded = true;
            var stoppedForHuman = false;
            var captureIdAvailable = !string.IsNullOrWhiteSpace(frame.CaptureId);
            string? clipboardData = null;
            string? lastClickTargetKey = null;
            var onlyPassiveActions = true;
            var intention = decision.Intention;

            try
            {
                for (var i = 0; i < steps.Count; i++)
            {
                if (isSuperseded())
                {
                    stoppedForHuman = true;
                    logLines.Add($"Step {i + 1}: paused for human takeover.");
                    break;
                }
                token.ThrowIfCancellationRequested();

                var step = steps[i];
                try
                {
                    switch (step.Action)
                    {
                        case "click":
                        {
                            onlyPassiveActions = false;
                            var elem = ResolveElement(frame, step);
                            var args = new Dictionary<string, object> { ["session"] = id };
                            if (elem is not null && step.ClickCount == 1 && !string.Equals(step.Button, "right", StringComparison.OrdinalIgnoreCase))
                            {
                                args["element_token"] = elem.Token;
                                args["delivery_mode"] = "background";
                                lastClickTargetKey = NativeDesktopSession.BuildTargetBucketKey(elem, elem.X ?? 0, elem.Y ?? 0);
                            }
                            else
                            {
                                var (x, y) = ResolvePixel(frame, step, elem);
                                var (dx, dy) = MapCapture(frame, x, y);
                                args["pid"] = target.Pid;
                                args["window_id"] = target.WindowId;
                                args["delivery_mode"] = "foreground";
                                args["x"] = dx;
                                args["y"] = dy;
                                if (step.ClickCount >= 2) args["count"] = 2;
                                if (string.Equals(step.Button, "right", StringComparison.OrdinalIgnoreCase)) args["button"] = "right";
                                if (captureIdAvailable && !string.IsNullOrWhiteSpace(frame.CaptureId))
                                {
                                    args["capture_id"] = frame.CaptureId!;
                                    captureIdAvailable = false;
                                }
                                lastClickTargetKey = NativeDesktopSession.BuildTargetBucketKey(elem, x, y);
                            }
                            await onPhase(ComputerUsePhase.Clicking, intention ?? step.Describe(), null).ConfigureAwait(false);
                            await owner.CallAsync("click", args, token).ConfigureAwait(false);
                            executed++;
                            logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                            break;
                        }

                        case "hover":
                        {
                            onlyPassiveActions = false;
                            var elem = ResolveElement(frame, step);
                            var (x, y) = ResolvePixel(frame, step, elem);
                            var (dx, dy) = MapCapture(frame, x, y);
                            await onPhase(ComputerUsePhase.Moving, step.Describe(), null).ConfigureAwait(false);
                            await owner.CallAsync("move_cursor", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["target"] = new Dictionary<string, object> { ["kind"] = "window", ["pid"] = target.Pid, ["window_id"] = target.WindowId },
                                ["x"] = dx,
                                ["y"] = dy
                            }, token).ConfigureAwait(false);
                            executed++;
                            logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                            break;
                        }

                        case "drag":
                        {
                            onlyPassiveActions = false;
                            var (fx, fy) = ResolvePixel(frame, step.X, step.Y);
                            var (tx, ty) = ResolvePixel(frame, step.ToX, step.ToY);
                            var (dfx, dfy) = MapCapture(frame, fx, fy);
                            var (dtx, dty) = MapCapture(frame, tx, ty);
                            await onPhase(ComputerUsePhase.OtherAction, step.Describe(), null).ConfigureAwait(false);
                            var dragDurationMs = Math.Clamp(step.DurationMs ?? 420, 80, 2000);
                            var dragSteps = Math.Clamp(dragDurationMs / 20, 6, 40);
                            await owner.CallAsync("drag", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["pid"] = target.Pid,
                                ["window_id"] = target.WindowId,
                                ["delivery_mode"] = "foreground",
                                ["from_x"] = dfx,
                                ["from_y"] = dfy,
                                ["to_x"] = dtx,
                                ["to_y"] = dty,
                                ["duration_ms"] = dragDurationMs,
                                ["steps"] = dragSteps
                            }, token).ConfigureAwait(false);
                            executed++;
                            logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                            break;
                        }

                        case "drag_path":
                        {
                            onlyPassiveActions = false;
                            if (step.Points is not { Count: >= 2 } pts)
                                throw new InvalidOperationException("drag_path requires at least 2 points.");
                            await onPhase(ComputerUsePhase.OtherAction, step.Describe(), null).ConfigureAwait(false);
                            var segCount = pts.Count - 1;
                            var segDurationMs = Math.Clamp((step.DurationMs ?? Math.Min(1200, segCount * 90)) / segCount, 40, 600);
                            var segSteps = Math.Clamp(segDurationMs / 20, 4, 20);
                            for (var k = 0; k < segCount; k++)
                            {
                                var (fx, fy) = ResolvePixel(frame, pts[k].X, pts[k].Y);
                                var (tx, ty) = ResolvePixel(frame, pts[k + 1].X, pts[k + 1].Y);
                                var (dfx, dfy) = MapCapture(frame, fx, fy);
                                var (dtx, dty) = MapCapture(frame, tx, ty);
                                await owner.CallAsync("drag", new Dictionary<string, object>
                                {
                                    ["session"] = id,
                                    ["pid"] = target.Pid,
                                    ["window_id"] = target.WindowId,
                                    ["delivery_mode"] = "foreground",
                                    ["from_x"] = dfx,
                                    ["from_y"] = dfy,
                                    ["to_x"] = dtx,
                                    ["to_y"] = dty,
                                    ["duration_ms"] = segDurationMs,
                                    ["steps"] = segSteps
                                }, token).ConfigureAwait(false);
                            }
                            executed++;
                            logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                            break;
                        }

                        case "type_text":
                        {
                            onlyPassiveActions = false;
                            var elem = ResolveElement(frame, step);
                            await onPhase(ComputerUsePhase.Typing, intention ?? step.Describe(), null).ConfigureAwait(false);
                            if (step.Clear)
                            {
                                if (elem is not null)
                                {
                                    await owner.CallAsync("click", new Dictionary<string, object>
                                    {
                                        ["session"] = id,
                                        ["element_token"] = elem.Token,
                                        ["delivery_mode"] = "foreground"
                                    }, token).ConfigureAwait(false);
                                }
                                else if (step.X is not null && step.Y is not null)
                                {
                                    var (cx, cy) = ResolvePixel(frame, step.X, step.Y);
                                    var (dcx, dcy) = MapCapture(frame, cx, cy);
                                    await owner.CallAsync("click", new Dictionary<string, object>
                                    {
                                        ["session"] = id,
                                        ["pid"] = target.Pid,
                                        ["window_id"] = target.WindowId,
                                        ["delivery_mode"] = "foreground",
                                        ["x"] = dcx,
                                        ["y"] = dcy
                                    }, token).ConfigureAwait(false);
                                }
                                var selectAll = OperatingSystem.IsMacOS() ? new[] { "cmd", "a" } : new[] { "ctrl", "a" };
                                await owner.CallAsync("hotkey", new Dictionary<string, object>
                                {
                                    ["session"] = id,
                                    ["pid"] = target.Pid,
                                    ["window_id"] = target.WindowId,
                                    ["delivery_mode"] = "foreground",
                                    ["keys"] = selectAll
                                }, token).ConfigureAwait(false);
                                await owner.CallAsync("press_key", new Dictionary<string, object>
                                {
                                    ["session"] = id,
                                    ["pid"] = target.Pid,
                                    ["window_id"] = target.WindowId,
                                    ["delivery_mode"] = "foreground",
                                    ["key"] = "backspace"
                                }, token).ConfigureAwait(false);
                            }

                            var args = new Dictionary<string, object> { ["session"] = id, ["text"] = step.Text! };
                            if (elem is not null)
                            {
                                args["element_token"] = elem.Token;
                                args["delivery_mode"] = "background";
                            }
                            else
                            {
                                args["pid"] = target.Pid;
                                args["window_id"] = target.WindowId;
                                args["delivery_mode"] = "foreground";
                                if (step.X is not null && step.Y is not null)
                                {
                                    var (tx, ty) = ResolvePixel(frame, step.X, step.Y);
                                    var (dtx, dty) = MapCapture(frame, tx, ty);
                                    args["x"] = dtx;
                                    args["y"] = dty;
                                }
                            }
                            await owner.CallAsync("type_text", args, token).ConfigureAwait(false);

                            if (step.PressEnter)
                            {
                                await Task.Delay(60, token).ConfigureAwait(false);
                                await owner.CallAsync("press_key", new Dictionary<string, object>
                                {
                                    ["session"] = id,
                                    ["pid"] = target.Pid,
                                    ["window_id"] = target.WindowId,
                                    ["delivery_mode"] = "foreground",
                                    ["key"] = "enter"
                                }, token).ConfigureAwait(false);
                            }
                            executed++;
                            logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                            break;
                        }

                        case "press_key":
                        {
                            onlyPassiveActions = false;
                            if (!DesktopKeys.TryParse(step.Key, out var keys))
                                throw new InvalidOperationException($"Unsupported key '{step.Key}'.");
                            await onPhase(ComputerUsePhase.OtherAction, step.Describe(), null).ConfigureAwait(false);
                            if (keys.Length == 1)
                            {
                                await owner.CallAsync("press_key", new Dictionary<string, object>
                                {
                                    ["session"] = id,
                                    ["pid"] = target.Pid,
                                    ["window_id"] = target.WindowId,
                                    ["delivery_mode"] = "foreground",
                                    ["key"] = keys[0]
                                }, token).ConfigureAwait(false);
                            }
                            else
                            {
                                await owner.CallAsync("hotkey", new Dictionary<string, object>
                                {
                                    ["session"] = id,
                                    ["pid"] = target.Pid,
                                    ["window_id"] = target.WindowId,
                                    ["delivery_mode"] = "foreground",
                                    ["keys"] = keys
                                }, token).ConfigureAwait(false);
                            }
                            executed++;
                            logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                            break;
                        }

                        case "scroll":
                        {
                            onlyPassiveActions = false;
                            var elem = ResolveElement(frame, step);
                            await onPhase(ComputerUsePhase.Scrolling, step.Describe(), null).ConfigureAwait(false);
                            var args = new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["direction"] = step.Direction!,
                                ["amount"] = step.Amount ?? 3
                            };
                            if (elem is not null)
                            {
                                args["element_token"] = elem.Token;
                                args["delivery_mode"] = "background";
                            }
                            else
                            {
                                var (sx, sy) = step.X is not null && step.Y is not null
                                    ? ResolvePixel(frame, step.X, step.Y)
                                    : (frame.Width / 2.0, frame.Height / 2.0);
                                var (dsx, dsy) = MapCapture(frame, sx, sy);
                                args["pid"] = target.Pid;
                                args["window_id"] = target.WindowId;
                                args["delivery_mode"] = "foreground";
                                args["x"] = dsx;
                                args["y"] = dsy;
                            }
                            await owner.CallAsync("scroll", args, token).ConfigureAwait(false);
                            executed++;
                            logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                            break;
                        }

                        case "wait":
                        {
                            var ms = Math.Clamp(step.WaitMs ?? 600, 100, 5000);
                            await onPhase(ComputerUsePhase.Waiting, step.Describe(), null).ConfigureAwait(false);
                            await Task.Delay(ms, token).ConfigureAwait(false);
                            executed++;
                            logLines.Add($"Step {i + 1}: waited {ms}ms");
                            break;
                        }

                        case "clipboard_read":
                        {
                            await onPhase(ComputerUsePhase.Extracting, step.Describe(), null).ConfigureAwait(false);
                            var clipRes = await owner.CallAsync("clipboard_read", new { session = id, include_text = true }, token).ConfigureAwait(false);
                            var (supported, privacy, text) = NativeDesktopSession.ParseClipboardRead(clipRes);
                            if (supported && !privacy)
                            {
                                clipboardData = text ?? "";
                                logLines.Add($"Step {i + 1}: clipboard_read -> read {clipboardData.Length} chars.");
                            }
                            else
                            {
                                logLines.Add($"Step {i + 1}: clipboard_read -> unavailable or privacy-sensitive.");
                            }
                            executed++;
                            break;
                        }

                        case "focus_window":
                        case "launch_app":
                            logLines.Add($"Step {i + 1}: {step.Action} is only available in full-desktop mode; stay within the selected window '{target.Title}'.");
                            break;

                        default:
                            throw new InvalidOperationException($"Unsupported window action '{step.Action}'.");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    allSucceeded = false;
                    logLines.Add($"Step {i + 1} ({step.Describe()}) FAILED: {ex.Message}");
                    break;
                }
                if (i + 1 < steps.Count)
                    await Task.Delay(80, token).ConfigureAwait(false);
            }

                if (!stoppedForHuman && executed > 0)
                    await Task.Delay(180, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (executed == 0 && logLines.Count == 0 && string.IsNullOrEmpty(clipboardData))
                    throw;
                logLines.Add($"Interrupted by user after executing {executed}/{steps.Count} step(s).");
                return new DesktopBatchExecutionResult(
                    AllSucceeded: false,
                    ExecutedCount: executed,
                    TotalCount: steps.Count,
                    StoppedForWindowChange: false,
                    StoppedForHuman: stoppedForHuman,
                    Report: string.Join('\n', logLines),
                    ClipboardData: clipboardData,
                    HadAnyEffect: executed > 0 || !string.IsNullOrEmpty(clipboardData),
                    NoOpTargetKey: null,
                    FinalFingerprint: null,
                    FrontmostWindowKey: frame.FrontmostWindowKey,
                    NextFrame: null);
            }

            DesktopFrameFingerprint? finalFingerprint = null;
            ComputerUseFrame? nextFrame = null;
            var hadVisualEffect = !string.IsNullOrEmpty(clipboardData);
            string? noOpTargetKey = null;

            if (!stoppedForHuman && executed > 0)
            {
                try
                {
                    var afterFrame = await observeFresh(token).ConfigureAwait(false);
                    nextFrame = afterFrame;
                    finalFingerprint = afterFrame.VisualFingerprint;
                    var diff = DesktopFrameAnalyzer.Compare(frame.VisualFingerprint, finalFingerprint);
                    if (diff.VisuallyChanged)
                        hadVisualEffect = true;
                    else if (!onlyPassiveActions && string.IsNullOrEmpty(clipboardData))
                    {
                        hadVisualEffect = false;
                        noOpTargetKey = lastClickTargetKey;
                        logLines.Add("NO VISUAL CHANGE detected in the target window after executing this batch.");
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    logLines.Add($"Interrupted by user after executing {executed}/{steps.Count} step(s).");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Debug(ex, "Post-batch window verification frame skipped");
                }
            }

            return new DesktopBatchExecutionResult(
                AllSucceeded: allSucceeded,
                ExecutedCount: executed,
                TotalCount: steps.Count,
                StoppedForWindowChange: false,
                StoppedForHuman: stoppedForHuman,
                Report: string.Join('\n', logLines),
                ClipboardData: clipboardData,
                HadAnyEffect: hadVisualEffect,
                NoOpTargetKey: noOpTargetKey,
                FinalFingerprint: finalFingerprint,
                FrontmostWindowKey: frame.FrontmostWindowKey,
                NextFrame: nextFrame);
        }

        public Task EndAsync(CancellationToken token) => owner.CallAsync("end_session", new { session = id }, token);

        private static ComputerUseElement? ResolveElement(ComputerUseFrame frame, DesktopStepAction step)
        {
            if (step.EffectiveElementIndex is not { } idx) return null;
            return frame.Elements.FirstOrDefault(e => e.Index == idx)
                ?? throw new InvalidOperationException($"Control [e{idx}] is not present in the current window observation.");
        }

        private static (double X, double Y) ResolvePixel(ComputerUseFrame frame, DesktopStepAction step, ComputerUseElement? elem)
        {
            if (step.X is not null && step.Y is not null)
                return ResolvePixel(frame, step.X, step.Y);
            if (elem?.X is { } ex && elem.Y is { } ey && double.IsFinite(ex) && double.IsFinite(ey))
                return (Math.Clamp(ex, 0, frame.Width - 1), Math.Clamp(ey, 0, frame.Height - 1));
            throw new InvalidOperationException("Action requires screenshot coordinates or a control with a valid bounding box.");
        }

        private static (double X, double Y) ResolvePixel(ComputerUseFrame frame, double? x, double? y)
        {
            if (x is not double vx || y is not double vy || !double.IsFinite(vx) || !double.IsFinite(vy)
                || vx < 0 || vy < 0 || vx >= frame.Width || vy >= frame.Height)
                throw new InvalidOperationException("Coordinates must lie inside the latest window screenshot.");
            return (vx, vy);
        }

        private (double X, double Y) MapCapture(ComputerUseFrame frame, double x, double y) =>
            _captureWidth <= 0 || _captureHeight <= 0 || (_captureWidth == frame.Width && _captureHeight == frame.Height)
                ? (x, y)
                : (x * _captureWidth / frame.Width, y * _captureHeight / frame.Height);
    }

    private async Task<(ComputerUseFrame Frame, int RawWidth, int RawHeight)> ReadFrameWithRawSizeAsync(
        ComputerUseTarget target, string session, CancellationToken token)
    {
        var result = await CallAsync("get_window_state", new
        {
            pid = target.Pid,
            window_id = target.WindowId,
            session,
            tree_format = "both",
            max_elements = 60,
            max_image_dimension = MaxImageDimension
        }, token).ConfigureAwait(false);
        var state = result.GetProperty("structuredContent");
        var image = result.GetProperty("content").EnumerateArray()
            .FirstOrDefault(part => ReadString(part, "type") == "image");
        if (image.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Cua Driver could not capture '{target.Title}'. Select a visible capture-capable window.");

        var rawW = state.GetProperty("screenshot_width").GetInt32();
        var rawH = state.GetProperty("screenshot_height").GetInt32();
        var rawBytes = image.GetProperty("data").GetBytesFromBase64();
        var rawMime = ReadString(image, "mimeType");
        var optimized = DesktopFrameAnalyzer.OptimizeScreenshot(rawBytes, rawMime, rawW, rawH);
        var windowKey = $"{target.App} — {target.Title} (#{target.Pid}:{target.WindowId})";
        var fingerprint = DesktopFrameAnalyzer.ComputeFingerprint(optimized.Bytes, windowKey, optimized.Width, optimized.Height);

        var frame = new ComputerUseFrame(
            optimized.Bytes,
            optimized.MimeType,
            optimized.Width,
            optimized.Height,
            ReadString(state, "tree_markdown"),
            ReadString(state, "capture_id"),
            NativeDesktopSession.ReadAxElements(state))
        {
            FrontmostWindowKey = windowKey,
            VisualFingerprint = fingerprint
        };
        return (frame, rawW, rawH);
    }

    private async Task<string> ExecuteAsync(IComputerUseSession session, ComputerUseFrame frame, ComputerUseAction action,
        CancellationToken token)
    {
        if (session is BrowserComputerUseSession page && action.Action == "navigate")
        {
            if (!Uri.TryCreate(action.Url?.Trim(), UriKind.Absolute, out var address) || !EmbeddedBrowser.IsPageUri(address))
                return "No navigation occurred. Use a complete HTTP or HTTPS URL without embedded credentials.";

            Publish(new(ComputerUsePhase.Navigating, frame, InBrowser: true, Address: address));
            return await page.NavigateAsync(address, token).ConfigureAwait(false);
        }

        var validAction = action.Action switch
        {
            "click" => true,
            "double_click" or "right_click" => frame.IsDesktop,
            "type_text" => action.Text is { Length: > 0 and <= 4000 },
            "press_key" => action.Key is { } key && (NavigationKeys.Contains(key) || frame.IsDesktop && DesktopKeys.TryParse(key, out _)),
            "scroll" => action.Direction is "up" or "down" or "left" or "right",
            _ => false
        };
        var inBrowser = frame.BrowserUri is not null;
        if (!validAction && (inBrowser || frame.IsDesktop))
            return "No input was sent. Choose one supported action in the requested JSON format.";
        if (!validAction)
            throw new InvalidOperationException("The model returned an unsupported Computer Use action.");

        double x, y;
        try
        {
            (x, y) = ResolveActionPoint(frame, action);
        }
        catch (InvalidOperationException) when (inBrowser || frame.IsDesktop)
        {
            return "No input was sent. Pick a numbered control from the new observation or give x and y in screenshot pixels.";
        }
        var px = x / frame.Width;
        var py = y / frame.Height;
        bool hasDesktopTypePoint = frame.IsDesktop && action.Action == "type_text" && action.X is not null && action.Y is not null;
        bool usesPointer = !frame.IsDesktop || action.Action is "click" or "double_click" or "right_click" or "scroll" || hasDesktopTypePoint;
        if (usesPointer && frame.IsDesktop)
            await ShowCursorAsync(frame, ComputerUseCursor.Move(_desktopCursor, px, py)).ConfigureAwait(false);
        var cursorX = usesPointer ? px : _desktopCursor?.X;
        var cursorY = usesPointer ? py : _desktopCursor?.Y;
        Publish(new(ComputerUsePhase.Moving, frame, cursorX, cursorY, InBrowser: inBrowser));
        if (usesPointer && !inBrowser) await Task.Delay(ComputerUseCursor.MoveMilliseconds, token).ConfigureAwait(false);
        if (hasDesktopTypePoint)
        {
            if (_desktopCursor is { } focusPointer)
                await ShowCursorAsync(frame, focusPointer.Click()).ConfigureAwait(false);
            Publish(new(ComputerUsePhase.Clicking, frame, cursorX, cursorY, InBrowser: inBrowser));
        }
        if (action.Action == "type_text")
        {
            if (frame.IsDesktop && _desktopCursor is { } cursor)
                await ShowCursorAsync(frame, cursor with { IsTyping = true }).ConfigureAwait(false);
            Publish(new(ComputerUsePhase.Typing, frame, cursorX, cursorY, InBrowser: inBrowser));
        }
        var result = await session.ActAsync(frame, action, x, y, token).ConfigureAwait(false);
        if (frame.IsDesktop && _desktopCursor is { } pointer && action.Action is "click" or "double_click" or "right_click")
            await ShowCursorAsync(frame, pointer.Click()).ConfigureAwait(false);
        Publish(new(action.Action is "click" or "double_click" or "right_click" ? ComputerUsePhase.Clicking
            : action.Action == "type_text" ? ComputerUsePhase.Typing : ComputerUsePhase.OtherAction,
            frame, cursorX, cursorY, Detail: frame.IsDesktop ? ComputerUsePlanner.DescribeDesktopInput(action) : null, InBrowser: inBrowser));
        return result;
    }

    private async Task<ComputerUseFrame> ObserveAsync(IComputerUseSession session, bool desktop, CancellationToken token)
    {
        if (!desktop)
            return await session.ObserveAsync(token).ConfigureAwait(false);
        var cursor = _desktopCursor ?? ComputerUseCursor.Resting;
        bool hidden = _desktopCursor != null && CursorDisplay is { } display && await display.HideForCaptureAsync().ConfigureAwait(false);
        if (hidden) await Task.Delay(40, token).ConfigureAwait(false);
        var frame = hidden && session is PortalDesktopSession portal
            ? await portal.ObserveAsync(token, fresh: true).ConfigureAwait(false)
            : await session.ObserveAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await ShowCursorAsync(frame, cursor.IsTyping ? cursor with { IsTyping = false } : cursor).ConfigureAwait(false);
        return frame;
    }

    private Task ShowCursorAsync(ComputerUseFrame frame, ComputerUseCursor cursor)
    {
        _desktopCursor = cursor;
        return CursorDisplay?.ShowAsync(frame, cursor) ?? Task.CompletedTask;
    }

    internal static (double X, double Y) ResolveActionPoint(ComputerUseFrame frame, ComputerUseAction action)
    {
        var inBrowser = frame.BrowserUri is not null;
        if (frame.IsDesktop && action.Element is not null)
            throw new InvalidOperationException("Desktop actions use the latest screenshot and keyboard focus.");
        if (frame.IsDesktop && (action.Action == "press_key" || action.Action == "type_text" && action.X is null && action.Y is null))
            return (frame.Width / 2.0, frame.Height / 2.0);
        if (inBrowser && action is { Action: "scroll" or "press_key", Element: null, X: null, Y: null })
            return (frame.Width / 2.0, frame.Height / 2.0);

        var element = action.Element is { } index && inBrowser
            ? frame.Elements.FirstOrDefault(item => item.Index == index)
                ?? throw new InvalidOperationException("The selected control is absent from the current observation.")
            : null;
        if ((element?.X ?? action.X) is not double x || (element?.Y ?? action.Y) is not double y
            || !double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x >= frame.Width || y >= frame.Height)
            throw new InvalidOperationException("The action must point to a valid pixel in the current observation.");
        return (x, y);
    }

    private async Task<string> ActOnWindowAsync(ComputerUseTarget target, string session, ComputerUseFrame frame,
        ComputerUseAction action, double x, double y, CancellationToken token)
    {
        var arguments = new Dictionary<string, object>
        {
            ["pid"] = target.Pid, ["window_id"] = target.WindowId, ["session"] = session
        };
        if (action.Element is { } index)
        {
            var element = frame.Elements.FirstOrDefault(item => item.Index == index)
                ?? throw new InvalidOperationException("The selected control is absent from the current observation.");
            arguments["element_token"] = element.Token;
            arguments["delivery_mode"] = "background";
        }
        else
        {
            arguments["delivery_mode"] = "foreground";
            arguments["x"] = x;
            arguments["y"] = y;
            if (action.Action == "click" && !string.IsNullOrWhiteSpace(frame.CaptureId))
                arguments["capture_id"] = frame.CaptureId;
        }

        switch (action.Action)
        {
            case "type_text":
                arguments["text"] = action.Text!;
                break;
            case "press_key":
                arguments["key"] = action.Key!;
                break;
            case "scroll":
                arguments["direction"] = action.Direction!;
                break;
        }
        return ReadText(await CallAsync(action.Action, arguments, token).ConfigureAwait(false));
    }

    private async Task<JsonElement> CallAsync(string tool, object arguments, CancellationToken token)
    {
        if (!HasWindowDriver)
            throw new InvalidOperationException("The native desktop driver is missing from this Athena installation.");
        var result = await _driver.Value.CallAsync(tool, arguments, token).ConfigureAwait(false);
        if (result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException(ReadText(result));
        return result;
    }

    private static string ReadText(JsonElement result) => result.TryGetProperty("content", out var content)
        ? string.Join("\n", content.EnumerateArray().Where(part => ReadString(part, "type") == "text")
            .Select(part => ReadString(part, "text")))
        : "Cua Driver returned no text.";

    private static string ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private void Publish(ComputerUseProgress progress) => ProgressChanged?.Invoke(
        progress.Frame?.IsDesktop == true ? progress with { DesktopCursor = _desktopCursor } : progress);

    public async ValueTask DisposeAsync()
    {
        Task? wait;
        lock (_gate)
        {
            _disposed = true;
            _activeRun?.Cancel();
            wait = _runEnded?.Task;
        }
        if (wait is not null)
            await wait.ConfigureAwait(false);
        if (_driver.IsValueCreated)
            await _driver.Value.DisposeAsync().ConfigureAwait(false);
    }
}
