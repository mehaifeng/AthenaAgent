using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>Glaux 跨模式单条会话派发规格。</summary>
public sealed record GlauxSessionDispatchSpec(
    AppMode TargetMode,
    string? WorkspaceId,
    string Title,
    string Instruction);

/// <summary>Glaux 派发或续跑单个会话的执行结果（含末轮正文与提取的产物路径）。</summary>
public sealed record GlauxSessionRunOutcome(
    bool Succeeded,
    string HistoryId,
    string ConversationId,
    AppMode SessionMode,
    string? WorkspaceId,
    string Title,
    string FinalReplyText,
    IReadOnlyList<string> ArtifactPaths,
    string? Error);

/// <summary>宿主层暴露给 Glaux 的活动会话健康快照（用于卡点代盯与状态汇报，零 ViewModel 依赖）。</summary>
public sealed record GlauxLiveSessionSummary(
    string HistoryId,
    string ConversationId,
    AppMode SessionMode,
    string? WorkspaceId,
    string Title,
    bool IsSending,
    bool HasPendingApproval,
    bool HasPendingClarification,
    bool LastRunFailed,
    bool IsOperatedByGlaux,
    DateTimeOffset LastActivityUtc);

/// <summary>意图匹配工作区的候选结果。</summary>
public sealed record GlauxWorkspaceIntentCandidate(
    string WorkspaceId,
    string WorkspaceName,
    string DirectoryPath,
    double Score,
    string Reason);

/// <summary>意图解析结果（推荐模式、命中工作区及原因）。</summary>
public sealed record GlauxWorkspaceIntentResolution(
    AppMode RecommendedMode,
    string? RecommendedWorkspaceId,
    string? RecommendedWorkspaceName,
    string Rationale,
    IReadOnlyList<GlauxWorkspaceIntentCandidate> Candidates);

/// <summary>
/// UI 壳层向 Glaux 服务层挂载的反向宿主接口（仿 <see cref="ICronSessionHost"/>，零 Avalonia/VM 依赖）。
/// </summary>
public interface IGlauxSessionHost
{
    Task<GlauxSessionRunOutcome> CreateAndRunSessionAsync(
        GlauxSessionDispatchSpec spec,
        bool waitForCompletion,
        string glauxOperationNote,
        CancellationToken cancellationToken = default);

    Task<GlauxSessionRunOutcome> ContinueSessionAsync(
        string historyId,
        string instruction,
        bool waitForCompletion,
        string glauxOperationNote,
        CancellationToken cancellationToken = default);

    Task<bool> MarkSessionOperatedByGlauxAsync(
        string historyId,
        string operationKind,
        string? note,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveSessionFromTreeAsync(string historyId, CancellationToken cancellationToken = default);
    Task RefreshWorkspacesAsync(CancellationToken cancellationToken = default);
    Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default);
}

/// <summary>Glaux 派发工作区/漫游会话的实时阶段状态（供 Glaux 弹窗工具行内联透传进展）。</summary>
public sealed record GlauxDispatchedSessionProgress(
    string? ToolCallId,
    string Title,
    AppMode TargetMode,
    string? HistoryId,
    bool IsCompleted,
    bool Succeeded,
    string StatusLine);

/// <summary>Glaux 跨模式会话与工作区编排核心服务（删除直接生效，是否提前备份由 LLM 自主决断）。</summary>
public interface IGlauxSessionOrchestrator
{
    bool IsHostReady { get; }
    event EventHandler<GlauxDispatchedSessionProgress>? DispatchProgressChanged;
    void AttachHost(IGlauxSessionHost host);
    void DetachHost(IGlauxSessionHost host);

    Task<GlauxWorkspaceIntentResolution> ResolveWorkspaceForIntentAsync(string intent, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GlauxSessionRunOutcome>> DispatchSessionsAsync(
        IReadOnlyList<GlauxSessionDispatchSpec> specs,
        bool waitForAll = true,
        CancellationToken cancellationToken = default);

    Task<GlauxSessionRunOutcome> ContinueSessionAsync(
        string historyId,
        string instruction,
        bool waitForCompletion = true,
        CancellationToken cancellationToken = default);

    Task<bool> AdoptSessionAsync(string historyId, string? note = null, CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string Message)> DeleteSessionAsync(
        string historyId,
        string reason,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, WorkspaceProfile? Workspace, string Message)> CreateWorkspaceAsync(
        string name,
        string directoryPath,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string Message)> DeleteWorkspaceAsync(
        string workspaceId,
        string reason,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default);
    Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default);
}
