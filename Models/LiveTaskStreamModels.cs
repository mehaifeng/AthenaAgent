using System;

namespace Athena.UI.Models;

/// <summary>实时终端/命令任务流的运行状态（纯内存瞬态，不落盘）。</summary>
public enum LiveTaskRunState
{
    Running = 0,
    Succeeded = 1,
    Failed = 2,
    Cancelled = 3,
    TimedOut = 4
}

/// <summary>单个终端命令运行实例的不可变快照。</summary>
public sealed record LiveTaskRunSnapshot(
    string RunId,
    string ConversationId,
    string? ToolCallId,
    string? JobId,
    string DisplayTitle,
    string Command,
    string WorkingDirectory,
    LiveTaskRunState State,
    int? ExitCode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastOutputAtUtc,
    DateTimeOffset? FinishedAtUtc,
    string TailPreview,
    int TotalLines,
    int BufferedChars,
    bool OutputTruncated,
    bool IsDaemon)
{
    public bool IsRunning => State == LiveTaskRunState.Running;
    public bool IsTerminal => !IsRunning;
}

/// <summary>实时输出增量事件（推送给右侧只读监视器订阅者）。</summary>
public sealed record LiveTaskChunkEvent(
    string RunId,
    string ConversationId,
    string TextChunk,
    LiveTaskRunSnapshot Snapshot);

/// <summary>节流后的尾行与状态心跳事件（推送给主对话/Glaux 运行中工具行）。</summary>
public sealed record LiveTaskTailUpdate(
    string RunId,
    string ConversationId,
    string? ToolCallId,
    string? JobId,
    string DisplayTitle,
    string TailPreview,
    LiveTaskRunState State,
    int? ExitCode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastOutputAtUtc,
    DateTimeOffset? FinishedAtUtc);
