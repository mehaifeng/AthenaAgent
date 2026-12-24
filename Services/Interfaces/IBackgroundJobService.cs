using Athena.UI.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Interfaces;

/// <summary>后台任务运行期间向管理器推送增量输出与摘要的写入端。</summary>
public interface IBackgroundJobSink
{
    void AppendOutput(string chunk);
    void UpdateSummary(string summary);

    /// <summary>
    /// 若任务取消源于宿主正常关闭且该任务为独立守护进程（<c>isDaemon=true</c>），为 <c>true</c>；
    /// 运行器应仅停止日志监听而保留已脱离的后台进程继续运行。
    /// </summary>
    bool IsHostShutdownDetach => false;
}

/// <summary>
/// 会话级纯内存后台任务管理器（统一托管非阻塞终端命令与后台子代理批次）。
/// 严守 Rule 2（不落盘）与 Rule 4（签名不含 ViewModel / Avalonia 类型）。
/// </summary>
public interface IBackgroundJobService : IAsyncDisposable
{
    event EventHandler<BackgroundJobSnapshot>? JobUpdated;

    /// <summary>启动一个受界后台任务并立即返回初始快照；超过单会话并发上限时抛出 <see cref="InvalidOperationException"/>。</summary>
    BackgroundJobSnapshot StartJob(
        string conversationId,
        BackgroundJobKind kind,
        string title,
        Func<IBackgroundJobSink, CancellationToken, Task<BackgroundJobCompletion>> runner,
        Func<string, CancellationToken, Task<bool>>? sendInput = null,
        TimeSpan? timeout = null,
        bool isDaemon = false);

    /// <summary>列举指定会话（或全部会话）的活动与近期已完成任务快照。</summary>
    IReadOnlyList<BackgroundJobSnapshot> ListJobs(string? conversationId = null);

    /// <summary>按 ID 查询单个任务快照；若传入 <paramref name="conversationId"/> 则强制校验归属。</summary>
    BackgroundJobSnapshot? GetJob(string jobId, string? conversationId = null);

    /// <summary>等待任务结束或达到 <paramref name="timeout"/>，返回最新快照。</summary>
    Task<BackgroundJobSnapshot?> WaitForJobAsync(
        string jobId,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? conversationId = null);

    /// <summary>向支持交互输入的后台任务（如分离后的 PTY Shell）写入标准输入。</summary>
    Task<(bool Accepted, string Message)> SendInputAsync(
        string jobId,
        string input,
        CancellationToken cancellationToken,
        string? conversationId = null);

    /// <summary>请求停止指定后台任务。</summary>
    Task<bool> StopJobAsync(string jobId, string? conversationId = null);

    /// <summary>取消并清理指定会话关联的全部后台任务（会话关闭/删除时调用）。</summary>
    Task StopConversationJobsAsync(string conversationId);

    /// <summary>
    /// 原子取出指定会话中已终结且尚未通知模型的后台任务快照（每条至多出队一次）。
    /// 注意：回注模型时必须标记 <c>IsUserAuthored = false</c>，绝不写入 <c>ApprovalUserRequests</c>。
    /// </summary>
    IReadOnlyList<BackgroundJobSnapshot> DequeueCompletedNotifications(string conversationId);

    /// <summary>
    /// 探测指定会话是否存在需要事件驱动唤醒的任务：运行中的非守护任务，或已终结但尚未出队通知的任务。
    /// 仅运行 <c>IsDaemon = true</c> 守护进程时返回 <c>false</c>，避免主对话回合被永久挂起。
    /// </summary>
    bool HasPendingWakeupJobs(string conversationId);

    /// <summary>
    /// 挂起等待指定会话中任意非守护后台任务完成（或已有未通知的终结任务）；
    /// 首个任务完成后，若仍有同会话其他运行中的非守护任务，额外合批等待至多 <paramref name="coalesceWindow"/>。
    /// 无可等待任务或达到 <paramref name="timeout"/> 时返回 <c>false</c>；取消令牌触发时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    Task<bool> WaitForNextCompletionAsync(
        string conversationId,
        TimeSpan? timeout,
        TimeSpan coalesceWindow,
        CancellationToken cancellationToken);
}
