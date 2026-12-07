using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.Interfaces;

/// <summary>单次持久 PTY 终端命令执行请求。</summary>
public sealed record AgentShellCommandRequest(
    string ScopeKey,
    string Command,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    string DefaultWorkingDirectory,
    bool WaitForExit,
    int TimeoutSeconds,
    bool ResetSession,
    bool BackgroundOnTimeout,
    bool IsDaemon = false);

/// <summary>单次持久 PTY 终端命令执行结果。</summary>
public sealed record AgentShellCommandResult(
    bool IsSuccess,
    int ExitCode,
    string Output,
    TimeSpan RunTime,
    int ProcessId,
    string WorkingDirectory,
    bool SessionReset,
    bool Backgrounded,
    bool TimedOut,
    string? JobId = null,
    string? Message = null);

/// <summary>
/// 面向 Agent 的持久 PTY Shell 会话池（复用 <see cref="TerminalSession"/> / Porta.Pty）。
/// 主对话按 <c>conv:&lt;conversationId&gt;</c> 复用会话（跨轮保留 cwd 与环境变量）；
/// 子代理按 <c>subagent:&lt;runId&gt;</c> 使用一次性隔离会话并在退出时立即销毁。
/// 非 Agent 的内部 OS 工具调用（如 SystemAudioService）继续独立使用 <see cref="ICliService"/>。
/// </summary>
public interface IAgentShellSessionService : IAsyncDisposable
{
    Task<AgentShellCommandResult> ExecuteAsync(
        AgentShellCommandRequest request,
        CancellationToken cancellationToken);

    /// <summary>返回指定作用域最近一次哨兵回报的真实工作目录；尚未建立会话时返回 null。</summary>
    string? GetCurrentWorkingDirectory(string? scopeKey);

    /// <summary>显式终止并销毁指定作用域的持久 PTY 会话（用于子代理退出或会话关闭清理）。</summary>
    Task DisposeScopeAsync(string scopeKey);
}
