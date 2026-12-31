using Athena.UI.Models;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Athena.UI.Services.SubAgents;

/// <summary>
/// Active conversation media and path-resolution snapshot propagated into tool execution
/// so tools such as <c>run_computer_task</c> can pass user-uploaded or local reference images
/// directly to the Computer Use vision model.
/// </summary>
public sealed record ToolConversationMediaContext(
    bool AllowImageAccess,
    string? WorkspaceDirectory,
    IReadOnlyList<string> ActiveScopeDirectories,
    IReadOnlyList<ChatAttachment> LatestUserTurnImageAttachments,
    IReadOnlyList<ChatAttachment> ConversationImageAttachments);

/// <summary>
/// 工具执行的环境上下文（AsyncLocal）。主对话循环在执行工具前写入主取消令牌，
/// 长耗时工具（dispatch_subagents、run_computer_task 等）可读取它以响应"停止"。
/// 通过 AsyncLocal 在 await 链中向下游传播，避免给每个工具签名都加 CancellationToken。
/// </summary>
public static class ToolExecutionContext
{
    private static readonly AsyncLocal<CancellationToken> _token = new();
    private static readonly AsyncLocal<string?> _shellScopeKey = new();
    private static readonly AsyncLocal<ToolConversationMediaContext?> _mediaContext = new();
    private static readonly AsyncLocal<string?> _toolCallId = new();
    private static readonly AsyncLocal<bool> _visualToolOutputsSuppressed = new();

    /// <summary>当前工具执行可用的取消令牌；未设置时为 CancellationToken.None。</summary>
    public static CancellationToken CurrentCancellationToken => _token.Value;

    /// <summary>当前工具执行绑定的持久 PTY Shell 作用域键（子代理使用一次性 <c>subagent:&lt;id&gt;</c> 覆盖）。</summary>
    public static string? CurrentShellScopeKey => _shellScopeKey.Value;

    /// <summary>当前主对话回合的媒体附件与路径解析上下文（仅在主对话工具作用域内存在）。</summary>
    public static ToolConversationMediaContext? CurrentMediaContext => _mediaContext.Value;

    /// <summary>当前正在执行的工具调用 ID（用于把实时终端任务流关联到对应 UI 工具行）。</summary>
    public static string? CurrentToolCallId => _toolCallId.Value;

    /// <summary>是否抑制工具返回二进制视觉载荷（例如在 PTC <c>execute_program</c> 子调用或无视觉通道上下文中）。</summary>
    public static bool AreVisualToolOutputsSuppressed => _visualToolOutputsSuppressed.Value;

    /// <summary>进入一个工具执行作用域，设置取消令牌；Dispose 时恢复先前值。</summary>
    public static IDisposable Enter(CancellationToken token)
    {
        var previous = _token.Value;
        _token.Value = token;
        return new Scope(previous);
    }

    /// <summary>进入一个 PTY Shell 作用域（供子代理隔离一次性 shell，绝不与父对话或兄弟子代理共享）。</summary>
    public static IDisposable EnterShellScope(string? scopeKey)
    {
        var previous = _shellScopeKey.Value;
        _shellScopeKey.Value = scopeKey;
        return new ShellScope(previous);
    }

    /// <summary>进入一个媒体附件上下文作用域，供 Computer Use 等工具解析当前会话图片或本地参考图。</summary>
    public static IDisposable EnterMediaContext(ToolConversationMediaContext? mediaContext)
    {
        var previous = _mediaContext.Value;
        _mediaContext.Value = mediaContext;
        return new MediaScope(previous);
    }

    /// <summary>绑定当前工具调用 ID 作用域（供终端流中枢将实时输出精确映射回对应工具行）。</summary>
    public static IDisposable EnterToolCallId(string? toolCallId)
    {
        var previous = _toolCallId.Value;
        _toolCallId.Value = toolCallId;
        return new ToolCallIdScope(previous);
    }

    /// <summary>抑制当前调用链内工具返回二进制视觉载荷（PTC 子调用等仅需纯文本元数据的上下文使用）。</summary>
    public static IDisposable EnterVisualOutputsSuppressed()
    {
        var previous = _visualToolOutputsSuppressed.Value;
        _visualToolOutputsSuppressed.Value = true;
        return new VisualSuppressionScope(previous);
    }

    private sealed class ToolCallIdScope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _toolCallId.Value = previous;
        }
    }

    private sealed class VisualSuppressionScope(bool previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _visualToolOutputsSuppressed.Value = previous;
        }
    }

    private sealed class MediaScope(ToolConversationMediaContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _mediaContext.Value = previous;
        }
    }

    private sealed class ShellScope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _shellScopeKey.Value = previous;
        }
    }

    private sealed class Scope : IDisposable
    {
        private readonly CancellationToken _previous;
        private bool _disposed;

        public Scope(CancellationToken previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _token.Value = _previous;
        }
    }
}
