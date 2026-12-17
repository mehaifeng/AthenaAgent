using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Athena.UI.Services.Functions;

/// <summary>
/// 统一后台任务管理核心工具（<c>manage_background_jobs</c>）：
/// 覆盖非阻塞后台终端命令与后台子代理批次的列举、状态查询、受界等待、交互输入与终止。
/// </summary>
public sealed class BackgroundJobFunctions
{
    public const int DefaultWaitSeconds = 15;
    public const int MaxWaitSeconds = 60;
    private static readonly TimeSpan DefaultCoalesceWindow = TimeSpan.FromMilliseconds(150);

    private readonly IBackgroundJobService _jobService;
    private readonly IConversationSessionAccessor? _sessionAccessor;
    private readonly ConversationExecutionCoordinator? _executionCoordinator;

    public BackgroundJobFunctions(
        IBackgroundJobService jobService,
        IConversationSessionAccessor? sessionAccessor = null,
        ConversationExecutionCoordinator? executionCoordinator = null)
    {
        _jobService = jobService ?? throw new ArgumentNullException(nameof(jobService));
        _sessionAccessor = sessionAccessor;
        _executionCoordinator = executionCoordinator;
    }

    public async Task<FunctionResult> ManageBackgroundJobsAsync(
        string action,
        string? jobId = null,
        int? waitSeconds = null,
        string? input = null)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return FunctionResult.FailureResult("The 'action' parameter is required ('list', 'status', 'wait', 'send_input', or 'stop').");
        }

        var convId = _sessionAccessor?.CurrentConversationId;
        var ct = ToolExecutionContext.CurrentCancellationToken;
        var normalized = action.Trim().ToLowerInvariant();

        switch (normalized)
        {
            case "list":
            {
                var jobs = _jobService.ListJobs(convId);
                return FunctionResult.SuccessResult($"listed {jobs.Count} background job(s)", new
                {
                    count = jobs.Count,
                    running = jobs.Count(j => !j.IsTerminal),
                    jobs = jobs.Select(j => new
                    {
                        jobId = j.JobId,
                        kind = j.Kind.ToString(),
                        title = j.Title,
                        state = j.State.ToString(),
                        exitCode = j.ExitCode,
                        canSendInput = j.CanSendInput,
                        isDaemon = j.IsDaemon,
                        startedAtUtc = j.StartedAtUtc,
                        finishedAtUtc = j.FinishedAtUtc,
                        summary = j.Summary
                    }).ToArray()
                });
            }

            case "status":
            {
                if (string.IsNullOrWhiteSpace(jobId))
                    return FunctionResult.FailureResult("'jobId' is required for action 'status'.");
                var snap = _jobService.GetJob(jobId, convId);
                if (snap == null)
                    return FunctionResult.FailureResult($"Background job '{jobId}' was not found in the current conversation.");
                return FunctionResult.SuccessResult($"{snap.JobId}: {snap.State}", ProjectDetail(snap));
            }

            case "wait":
            {
                var secs = Math.Clamp(waitSeconds ?? DefaultWaitSeconds, 1, MaxWaitSeconds);
                if (string.IsNullOrWhiteSpace(jobId))
                {
                    if (string.IsNullOrWhiteSpace(convId))
                        return FunctionResult.FailureResult("'jobId' is required when no active conversation scope is present.");

                    Task<bool> WaitAnyAsync() => _jobService.WaitForNextCompletionAsync(
                        convId, TimeSpan.FromSeconds(secs), DefaultCoalesceWindow, ct);
                    bool woke;
                    try
                    {
                        woke = _executionCoordinator != null
                            ? await _executionCoordinator.RunWithoutModelSlotAsync(convId, WaitAnyAsync, ct)
                            : await WaitAnyAsync();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        var interruptedJobs = _jobService.ListJobs(convId);
                        return FunctionResult.FailureResult(
                            "Waiting for background jobs was interrupted by the user. Current job states and captured output are preserved in data.",
                            new
                            {
                                partialProgress = interruptedJobs.Count > 0,
                                stopReason = "user_stopped",
                                running = interruptedJobs.Count(j => !j.IsTerminal),
                                runningNonDaemon = interruptedJobs.Count(j => !j.IsTerminal && !j.IsDaemon),
                                jobs = interruptedJobs.Select(ProjectDetail).ToArray()
                            });
                    }

                    var jobs = _jobService.ListJobs(convId);
                    var runningCount = jobs.Count(j => !j.IsTerminal);
                    var nonDaemonRunning = jobs.Count(j => !j.IsTerminal && !j.IsDaemon);
                    var summaryMsg = woke
                        ? $"Background job completion observed ({runningCount} still running, {nonDaemonRunning} non-daemon)."
                        : nonDaemonRunning == 0
                            ? $"No non-daemon running background jobs to wait for ({runningCount} daemon job(s) active)."
                            : $"No background job finished within {secs}s ({nonDaemonRunning} non-daemon still running).";
                    return FunctionResult.SuccessResult(summaryMsg, new
                    {
                        wokeOnCompletion = woke,
                        running = runningCount,
                        runningNonDaemon = nonDaemonRunning,
                        jobs = jobs.Select(ProjectDetail).ToArray()
                    });
                }

                Task<Models.BackgroundJobSnapshot?> WaitOneAsync() =>
                    _jobService.WaitForJobAsync(jobId, TimeSpan.FromSeconds(secs), ct, convId);
                Models.BackgroundJobSnapshot? snap;
                try
                {
                    snap = _executionCoordinator != null
                        ? await _executionCoordinator.RunWithoutModelSlotAsync(convId, WaitOneAsync, ct)
                        : await WaitOneAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    var interruptedSnap = _jobService.GetJob(jobId, convId);
                    if (interruptedSnap == null)
                        return FunctionResult.FailureResult($"Waiting for background job '{jobId}' was interrupted by the user.");
                    return FunctionResult.FailureResult(
                        $"Waiting for background job '{interruptedSnap.JobId}' was interrupted by the user (current state: {interruptedSnap.State}). Captured output and status are preserved in data.",
                        new
                        {
                            partialProgress = true,
                            stopReason = "user_stopped",
                            job = ProjectDetail(interruptedSnap)
                        });
                }

                if (snap == null)
                    return FunctionResult.FailureResult($"Background job '{jobId}' was not found in the current conversation.");
                var msg = snap.IsTerminal
                    ? $"Job '{snap.JobId}' finished ({snap.State})."
                    : $"Job '{snap.JobId}' is still running after waiting {secs}s.";
                return FunctionResult.SuccessResult(msg, ProjectDetail(snap));
            }

            case "send_input":
            {
                if (string.IsNullOrWhiteSpace(jobId))
                    return FunctionResult.FailureResult("'jobId' is required for action 'send_input'.");
                if (input is null)
                    return FunctionResult.FailureResult("'input' is required for action 'send_input'.");
                var (accepted, message) = await _jobService.SendInputAsync(jobId, input, ct, convId);
                return accepted
                    ? FunctionResult.SuccessResult(message, new { jobId })
                    : FunctionResult.FailureResult(message);
            }

            case "stop":
            {
                if (string.IsNullOrWhiteSpace(jobId))
                    return FunctionResult.FailureResult("'jobId' is required for action 'stop'.");
                var stopped = await _jobService.StopJobAsync(jobId, convId);
                if (!stopped)
                    return FunctionResult.FailureResult($"Background job '{jobId}' was not found in the current conversation.");
                var stoppedSnap = _jobService.GetJob(jobId, convId);
                return FunctionResult.SuccessResult(
                    $"Stop requested for background job '{jobId}'.",
                    stoppedSnap != null ? ProjectDetail(stoppedSnap) : new { jobId });
            }

            default:
                return FunctionResult.FailureResult(
                    $"Unknown action '{action}'. Expected one of: 'list', 'status', 'wait', 'send_input', 'stop'.");
        }
    }

    private static object ProjectDetail(Models.BackgroundJobSnapshot snap) => new
    {
        jobId = snap.JobId,
        kind = snap.Kind.ToString(),
        title = snap.Title,
        state = snap.State.ToString(),
        exitCode = snap.ExitCode,
        canSendInput = snap.CanSendInput,
        isDaemon = snap.IsDaemon,
        startedAtUtc = snap.StartedAtUtc,
        finishedAtUtc = snap.FinishedAtUtc,
        summary = snap.Summary,
        outputTail = snap.OutputTail
    };
}
