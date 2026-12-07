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

    private readonly IBackgroundJobService _jobService;
    private readonly IConversationSessionAccessor? _sessionAccessor;

    public BackgroundJobFunctions(
        IBackgroundJobService jobService,
        IConversationSessionAccessor? sessionAccessor = null)
    {
        _jobService = jobService ?? throw new ArgumentNullException(nameof(jobService));
        _sessionAccessor = sessionAccessor;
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
                if (string.IsNullOrWhiteSpace(jobId))
                    return FunctionResult.FailureResult("'jobId' is required for action 'wait'.");
                var secs = Math.Clamp(waitSeconds ?? DefaultWaitSeconds, 1, MaxWaitSeconds);
                var snap = await _jobService.WaitForJobAsync(jobId, TimeSpan.FromSeconds(secs), ct, convId);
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
                return stopped
                    ? FunctionResult.SuccessResult($"Stop requested for background job '{jobId}'.", new { jobId })
                    : FunctionResult.FailureResult($"Background job '{jobId}' was not found in the current conversation.");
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
        startedAtUtc = snap.StartedAtUtc,
        finishedAtUtc = snap.FinishedAtUtc,
        summary = snap.Summary,
        outputTail = snap.OutputTail
    };
}
