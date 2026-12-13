using System;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

public interface IConversationReflectionService
{
    ConversationReflectionState State { get; }
    bool IsRunning { get; }
    event EventHandler<ConversationReflectionState>? StateChanged;

    /// <summary>在用户完成一轮对话后递增未反思轮次并在空闲时排队检查触发。</summary>
    void NotifyConversationTurnCompleted(string? historyId, long revision);

    /// <summary>检查是否达到反思阈值并在后台执行一轮增量反思。</summary>
    Task<ConversationReflectionState> RunIfDueAsync(CancellationToken cancellationToken = default);

    /// <summary>用户显式触发立即执行一轮对话反思。</summary>
    Task<ConversationReflectionState> RunNowAsync(CancellationToken cancellationToken = default);
}
