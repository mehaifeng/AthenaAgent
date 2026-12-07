using System;
using System.Collections.Generic;
using Athena.UI.Services.Composer;

namespace Athena.UI.Models.Composer;

/// <summary>会话内待发提示词条目的调度状态（纯内存，不落盘）。</summary>
public enum QueuedPromptState
{
    /// <summary>等待当前完整回合结束后按 FIFO 作为独立新回合发送。</summary>
    Queued = 0,

    /// <summary>已标记为立即引导，在当前步骤/工具边界优先注入当前回合（若本轮无工具则作为下一回合最先发送）。</summary>
    SteerPending = 1
}

/// <summary>待发队列自动或手动暂停的原因。</summary>
public enum PromptQueuePauseReason
{
    None = 0,
    Interrupted = 1,
    Failed = 2,
    ResolutionError = 3,
    Manual = 4
}

/// <summary>单条待发消息的不可变快照，用于出队解析、失败放回队首及撤回编辑。</summary>
public sealed record QueuedPromptSnapshot(
    string Id,
    string RawInputText,
    ComposerChipItem? ActiveModeChip,
    IReadOnlyList<ComposerChipItem> PendingChips,
    DateTime EnqueuedAt);

/// <summary>在工具循环安全边界注入当前回合的引导消息（仅限纯文本，不含附件与模式切换）。</summary>
public sealed record SteerMessageInput(string Id, string Content, DateTime Timestamp);

/// <summary>某条输入是否允许以 Steer 方式注入当前回合的判定结果。</summary>
public sealed record SteerEligibilityResult(
    bool CanSteer,
    string? ReasonLocKey = null,
    string? DefaultReason = null)
{
    public static readonly SteerEligibilityResult Allowed = new(true);
}

/// <summary>
/// 集中判定一条输入能否在不重建 <c>EffectiveRequestRuntimeSnapshot</c> 的前提下安全注入当前回合。
/// 含附件、模式芯片、引用/技能芯片、隐藏命令、行首斜杠命令或内联 <c>$skill</c> 标签的输入
/// 均必须走普通队列，等当前回合结束后重新解析发送。
/// </summary>
public static class PromptSteerEligibility
{
    public static SteerEligibilityResult Evaluate(
        string? rawInputText,
        ComposerChipItem? activeModeChip,
        IReadOnlyList<ComposerChipItem>? pendingChips,
        bool hasPendingAttachments)
    {
        if (hasPendingAttachments)
        {
            return new SteerEligibilityResult(
                false,
                "Chat.Queue.SteerBlocked.Attachments",
                "包含附件，需等本轮结束后作为新回合发送");
        }

        if (activeModeChip is not null)
        {
            return new SteerEligibilityResult(
                false,
                "Chat.Queue.SteerBlocked.Mode",
                "包含会话模式（如 /plan），需等本轮结束后作为新回合发送");
        }

        if (pendingChips is { Count: > 0 })
        {
            return new SteerEligibilityResult(
                false,
                "Chat.Queue.SteerBlocked.Chips",
                "包含技能、文件或扩展引用，需等本轮结束后作为新回合发送");
        }

        var trimmed = rawInputText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return new SteerEligibilityResult(false);
        }

        if (ComposerBuiltInCommands.TryMatchHiddenGameModeCommand(trimmed, out _)
            || ComposerTurnResolver.TryExtractLeadingSlashCommand(trimmed, out _, out _)
            || ComposerTurnResolver.ContainsInlineDollarSkillSyntax(trimmed))
        {
            return new SteerEligibilityResult(
                false,
                "Chat.Queue.SteerBlocked.Command",
                "包含斜杠指令或技能标签，需等本轮结束后作为新回合发送");
        }

        return SteerEligibilityResult.Allowed;
    }
}

/// <summary>连按两次 Esc 停止当前回复的单次按键结果。</summary>
public enum DoubleEscapeOutcome
{
    Ignored = 0,
    Armed = 1,
    Confirmed = 2
}

/// <summary>
/// 连按两次 Esc 停止回复的纯状态机：
/// - 第 1 次按下进入预备态并记录单调时间戳，直到收到 <see cref="OnEscapeKeyUp"/> 前忽略 OS 长按连发；
/// - 窗口内（默认 1500 ms）第 2 次按下确认停止并立即复位；
/// - 超时、其他按键、关闭浮层、窗口失活、切换会话或回复结束时调用 <see cref="Disarm"/> 立即复位。
/// </summary>
public sealed class DoubleEscapeStopStateMachine
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMilliseconds(1500);

    private readonly long _windowMs;
    private readonly Func<long> _getTimestampMs;
    private long? _armedAtMs;
    private bool _awaitingFirstKeyUp;

    public DoubleEscapeStopStateMachine(TimeSpan? window = null, Func<long>? getTimestampMs = null)
    {
        var resolved = window ?? DefaultWindow;
        _windowMs = Math.Max(100, (long)resolved.TotalMilliseconds);
        _getTimestampMs = getTimestampMs ?? (() => Environment.TickCount64);
    }

    public TimeSpan Window => TimeSpan.FromMilliseconds(_windowMs);

    public bool IsArmed
    {
        get
        {
            if (_armedAtMs is not { } armedAt) return false;
            return _getTimestampMs() - armedAt <= _windowMs;
        }
    }

    public DoubleEscapeOutcome OnEscapeKeyDown()
    {
        var now = _getTimestampMs();
        if (_armedAtMs is { } armedAt)
        {
            if (_awaitingFirstKeyUp)
            {
                // 仍在长按第一次 Esc 触发的重复 KeyDown：保持提示但不误停。
                return DoubleEscapeOutcome.Ignored;
            }

            if (now - armedAt <= _windowMs)
            {
                Disarm();
                return DoubleEscapeOutcome.Confirmed;
            }
        }

        _armedAtMs = now;
        _awaitingFirstKeyUp = true;
        return DoubleEscapeOutcome.Armed;
    }

    public void OnEscapeKeyUp()
    {
        _awaitingFirstKeyUp = false;
    }

    public void Disarm()
    {
        _armedAtMs = null;
        _awaitingFirstKeyUp = false;
    }
}
