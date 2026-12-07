using System;

namespace Athena.UI.Models;

/// <summary>统一后台任务类别（纯内存态，不落盘，不污染 ChatMessage 持久化白名单）。</summary>
public enum BackgroundJobKind
{
    ShellCommand,
    SubAgentBatch
}

/// <summary>后台任务生命周期状态。</summary>
public enum BackgroundJobState
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
    TimedOut
}

/// <summary>后台任务不可变快照（无 ViewModel / Avalonia 依赖，供服务层与 UI 投影共用）。</summary>
public sealed record BackgroundJobSnapshot(
    string JobId,
    string ConversationId,
    BackgroundJobKind Kind,
    string Title,
    BackgroundJobState State,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    int? ExitCode,
    string OutputTail,
    string Summary,
    bool CanSendInput,
    bool Notified,
    bool IsDaemon = false)
{
    public bool IsTerminal => State is not BackgroundJobState.Running;
}

/// <summary>后台任务运行体结束时返回的结构化终态。</summary>
public sealed record BackgroundJobCompletion(
    BackgroundJobState State,
    string Summary,
    int? ExitCode = null);
