using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.ExecutionTimeline;

namespace Athena.UI.Services.Interfaces;

/// <summary>Glaux 流式对话事件类型。</summary>
public enum GlauxStreamEventKind
{
    TextDelta,
    ReasoningDelta,
    ToolStarting,
    ToolCompleted,
    Compacting,
    StatusMessage
}

/// <summary>Glaux 流式回复过程事件（零 UI 类型依赖）。</summary>
public sealed record GlauxAgentStreamEvent(
    GlauxStreamEventKind Kind,
    string? Text = null,
    string? ToolName = null,
    bool? ToolSucceeded = null,
    string? ToolCallId = null,
    string? ToolArguments = null,
    string? ToolResultPreview = null);

/// <summary>Glaux 一次对话或后台自主探索的执行结果。</summary>
public sealed record GlauxAgentTurnResult(
    bool Succeeded,
    string ReplyText,
    GlauxMessageRecord? PersistedMessage,
    long PromptTokens,
    long CompletionTokens,
    int ToolCallCount,
    bool WasCancelled,
    string? Error);

/// <summary>Glaux 主对话与后台隔离静默探索代理服务（基于统一 AgentLoopEngine）。</summary>
public interface IGlauxAgentService : IDisposable
{
    bool IsBusy { get; }

    event EventHandler<bool>? BusyChanged;
    event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived;

    /// <summary>
    /// 把一条已经写入永续时间线的主动消息（到点提醒等）转成 <see cref="ProactiveMessageArrived"/> 通知 UI。
    /// C# 的事件只能由声明类型触发，主动引擎自行 AppendMessageAsync 后需要经由这里发布。
    /// </summary>
    void PublishProactiveMessage(GlauxMessageRecord message);

    Task<GlauxAgentTurnResult> SendUserMessageAsync(
        string userText,
        Action<GlauxAgentStreamEvent>? onEvent = null,
        IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default);

    /// <summary>附带可选 <see cref="ExecutionTimelineCollector"/> 观测口（零行为变更；默认退化到常规调用）。</summary>
    Task<GlauxAgentTurnResult> SendUserMessageAsync(
        string userText,
        Action<GlauxAgentStreamEvent>? onEvent,
        IReadOnlyList<ChatAttachment>? attachments,
        ExecutionTimelineCollector? executionTimeline,
        CancellationToken cancellationToken = default)
        => SendUserMessageAsync(userText, onEvent, attachments, cancellationToken);

    void CancelCurrentUserTurn();

    /// <summary>
    /// 在完全隔离的临时上下文中执行后台静默自主探索或任务（不污染主对话热尾）。
    /// 仅当模型产出实质可汇报结论（非 [NO_ACTION] / 空内容）时，向主永续时间线追加一条简明卡片。
    /// </summary>
    Task<GlauxAgentTurnResult> RunSilentAutonomousTurnAsync(
        string triggerPrompt,
        GlauxTriggerSource triggerSource,
        GlauxMessageKind cardKind = GlauxMessageKind.ProactiveCard,
        string? metadataJson = null,
        CancellationToken cancellationToken = default);
}
