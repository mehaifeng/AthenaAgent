using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Athena.UI.Services;

/// <summary>
/// 当前工具执行流所处的审批环境（AsyncLocal）。决定 chokepoint 在需要人工确认时，
/// 走「弹窗询问用户」还是「无人值守的静态策略」。
///
/// - Interactive：主对话循环。有 UI，可弹审批窗。
/// - NonInteractive：并发子代理。无 UI，破坏性/敏感按静态策略处理，绝不弹窗。
/// - Trusted：知识库定期整理。只对 <see cref="TrustedRoutineGrant"/> 里的工具自动放行，
///   文件操作限定在授权目录内，绝不弹窗。
///
/// 通过 AsyncLocal 在 await 链中向下游传播，无需给 FunctionRegistry.ExecuteAsync 增加参数，
/// 因此三条调用路径（主对话 / 子代理 / 维护）统一走同一个 chokepoint 而互不串扰。
/// 仿 <see cref="Athena.UI.Services.SubAgents.ToolExecutionContext"/> 的作用域范式。
/// </summary>
public static class ToolApprovalContext
{
    public enum ExecutionMode
    {
        /// <summary>未显式设置。审批入口视为无人值守。</summary>
        Unset,
        /// <summary>主对话循环。有 UI，可弹审批窗。</summary>
        Interactive,
        /// <summary>并发子代理。没有交互审批渠道。</summary>
        NonInteractive,
        /// <summary>
        /// 第一方、用户已显式开启的后台例程（知识库定期整理）。审批闸门只对授权
        /// （<see cref="TrustedRoutineGrant"/>）里的工具自动放行，文件路径由 FileSystemService
        /// 限定在授权目录内。
        /// </summary>
        Trusted,
        /// <summary>定时触发的回合，其指令来自调度器。</summary>
        Scheduled,
        /// <summary>右侧边栏「侧边询问」只读探索会话：不弹窗，白名单只读工具免审批直通，其余一律硬拒。</summary>
        SideChat,
        /// <summary>
        /// Glaux 完全运行模式：经用户首次入场显式确认后激活，不再逐项弹审批或调用审批模型；
        /// 所有调用全量写入 Glaux 操作账本，受一键静默开关与底层防自毁规则约束。
        /// </summary>
        GlauxAutonomous
    }

    private sealed record State(ExecutionMode Mode, string? UserTask, string? WorkspaceDirectory,
        string? AgentInstruction = null, TrustedRoutineGrant? Grant = null, bool IsReadOnlyTurn = false,
        IApprovalPromptBarrier? PromptBarrier = null, string? ShellWorkingDirectory = null,
        IReadOnlyList<string>? ActiveScopeDirectories = null,
        Athena.UI.Models.AppMode SessionMode = Athena.UI.Models.AppMode.Ergasterion,
        Athena.UI.Models.GlauxTriggerSource GlauxSource = Athena.UI.Models.GlauxTriggerSource.UserChat);
    private static readonly AsyncLocal<State?> Current = new();

    public static ExecutionMode CurrentMode => Current.Value?.Mode ?? ExecutionMode.Unset;
    public static TrustedRoutineGrant? CurrentTrustedGrant => Current.Value?.Grant;
    public static string? CurrentDelegatedTask => Current.Value?.UserTask;
    public static string? CurrentWorkspaceDirectory => Current.Value?.WorkspaceDirectory;
    public static IReadOnlyList<string> CurrentActiveScopeDirectories =>
        Current.Value?.ActiveScopeDirectories is { Count: > 0 } list
            ? list
            : string.IsNullOrWhiteSpace(Current.Value?.WorkspaceDirectory)
                ? Array.Empty<string>()
                : new[] { Current.Value!.WorkspaceDirectory! };
    public static Athena.UI.Models.AppMode CurrentSessionMode => Current.Value?.SessionMode ?? Athena.UI.Models.AppMode.Ergasterion;
    public static Athena.UI.Models.GlauxTriggerSource CurrentGlauxSource => Current.Value?.GlauxSource ?? Athena.UI.Models.GlauxTriggerSource.UserChat;
    public static string? CurrentAgentInstruction => Current.Value?.AgentInstruction;
    public static bool CurrentIsReadOnlyTurn => Current.Value?.IsReadOnlyTurn ?? false;
    public static IApprovalPromptBarrier? CurrentPromptBarrier => Current.Value?.PromptBarrier;
    public static string? CurrentShellWorkingDirectory => Current.Value?.ShellWorkingDirectory;

    // 用户常整段粘贴日志或代码，审批只需要知道「要做什么」，所以两条各自截断。
    private const int LatestTaskMaxChars = 1000;
    private const int PreviousTaskMaxChars = 300;

    /// <summary>
    /// 主对话的委托任务：最近两条非空用户消息，各自截断；没有用户消息时为 null。
    /// 只取最新一条不够——「继续」「好的」这类跟进会把任务本身丢掉。
    /// 自 2026-07-19 自动审批上线起，主对话从没把任务传进来过，审批模型的提示词要求它
    /// 「对照委托任务判断」，拿到的却始终是 null。
    /// </summary>
    public static string? DescribeTask(IEnumerable<string?> userMessagesOldestFirst)
    {
        string? latest = null;
        string? previous = null;
        foreach (var message in userMessagesOldestFirst)
        {
            if (string.IsNullOrWhiteSpace(message)) continue;
            previous = latest;
            latest = message.Trim();
        }

        if (latest is null) return null;
        var task = "Latest user message: " + Truncate(latest, LatestTaskMaxChars);
        return previous is null
            ? task
            : task + "\nPrevious user message: " + Truncate(previous, PreviousTaskMaxChars);
    }

    private static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        // 不把代理对切成两半：半个 emoji 进了 JSON 载荷就是一个非法字符。
        var cut = char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars;
        return text[..cut] + "…";
    }

    /// <summary>进入交互式作用域（主对话循环）。Dispose 时恢复先前值。</summary>
    public static IDisposable EnterInteractive(
        string? delegatedTask = null,
        string? workspaceDirectory = null,
        bool isReadOnlyTurn = false,
        IReadOnlyList<string>? activeScopeDirectories = null,
        Athena.UI.Models.AppMode sessionMode = Athena.UI.Models.AppMode.Ergasterion)
    {
        var scopes = NormalizeScopes(workspaceDirectory, activeScopeDirectories);
        var primary = !string.IsNullOrWhiteSpace(workspaceDirectory)
            ? workspaceDirectory
            : scopes.Count > 0 ? scopes[0] : null;
        return Enter(new(ExecutionMode.Interactive, delegatedTask, primary, IsReadOnlyTurn: isReadOnlyTurn,
            ActiveScopeDirectories: scopes, SessionMode: sessionMode));
    }

    /// <summary>子任务继承用户授权的来源，派发模型编写的指令独立传递。</summary>
    public static IDisposable EnterNonInteractive(string? instruction = null) =>
        Enter(new(ExecutionMode.NonInteractive, CurrentDelegatedTask, CurrentWorkspaceDirectory, instruction,
            IsReadOnlyTurn: CurrentIsReadOnlyTurn,
            ActiveScopeDirectories: CurrentActiveScopeDirectories,
            SessionMode: CurrentSessionMode));

    private static IReadOnlyList<string> NormalizeScopes(string? workspaceDirectory, IReadOnlyList<string>? extraScopes)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(workspaceDirectory) && seen.Add(workspaceDirectory.Trim()))
            result.Add(workspaceDirectory.Trim());
        if (extraScopes != null)
        {
            foreach (var dir in extraScopes)
            {
                if (!string.IsNullOrWhiteSpace(dir) && seen.Add(dir.Trim()))
                    result.Add(dir.Trim());
            }
        }
        return result;
    }

    /// <summary>子任务在显式捕获的父上下文快照上进入非交互作用域（供跨异步任务/后台子代理恢复来源）。</summary>
    internal static IDisposable EnterNonInteractive(
        string? instruction,
        string? inheritedUserTask,
        string? inheritedWorkspaceDirectory,
        bool inheritedReadOnlyTurn) =>
        Enter(new(ExecutionMode.NonInteractive, inheritedUserTask, inheritedWorkspaceDirectory, instruction, IsReadOnlyTurn: inheritedReadOnlyTurn));

    public static IDisposable EnterScheduled(string instruction, string? workspaceDirectory) =>
        Enter(new(ExecutionMode.Scheduled, null, workspaceDirectory, instruction));

    /// <summary>进入侧边询问只读探索作用域：禁止交互审批与澄清弹窗，强制只读探索边界。</summary>
    public static IDisposable EnterSideChat(string? delegatedTask = null, string? workspaceDirectory = null) =>
        Enter(new(ExecutionMode.SideChat, delegatedTask, workspaceDirectory, IsReadOnlyTurn: true));

    /// <summary>进入 Glaux 完全运行作用域（交互对话、静默探索或定时任务触发）。</summary>
    public static IDisposable EnterGlauxAutonomous(
        Athena.UI.Models.GlauxTriggerSource source = Athena.UI.Models.GlauxTriggerSource.UserChat,
        string? delegatedTask = null,
        IReadOnlyList<string>? activeScopeDirectories = null)
    {
        var scopes = NormalizeScopes(null, activeScopeDirectories);
        var primary = scopes.Count > 0 ? scopes[0] : null;
        return Enter(new(
            ExecutionMode.GlauxAutonomous,
            delegatedTask,
            primary,
            ActiveScopeDirectories: scopes,
            SessionMode: Athena.UI.Models.AppMode.Peripatos,
            GlauxSource: source));
    }

    public static IDisposable EnterTrusted(TrustedRoutineGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return Enter(new(ExecutionMode.Trusted, null, grant.ConfinementRoot, Grant: grant));
    }

    /// <summary>在现有审批作用域上挂载本调用的弹窗排序与并发协调槽位（不改变 ExecutionMode/Grant）。</summary>
    public static IDisposable EnterPromptBarrier(IApprovalPromptBarrier? barrier)
    {
        if (barrier == null) return new Scope(Current.Value);
        var current = Current.Value ?? new State(ExecutionMode.Unset, null, null);
        return Enter(current with { PromptBarrier = barrier });
    }

    /// <summary>在现有审批作用域上挂载持久 PTY Shell 最近回报的真实工作目录（供风险分级与 Automatic 评审证据使用）。</summary>
    public static IDisposable EnterShellWorkingDirectory(string? shellWorkingDirectory)
    {
        if (string.IsNullOrWhiteSpace(shellWorkingDirectory)) return new Scope(Current.Value);
        var current = Current.Value ?? new State(ExecutionMode.Unset, null, null);
        return Enter(current with { ShellWorkingDirectory = shellWorkingDirectory });
    }

    private static IDisposable Enter(State state)
    {
        var previous = Current.Value;
        Current.Value = state;
        return new Scope(previous);
    }

    private sealed class Scope(State? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Current.Value = previous;
        }
    }
}

/// <summary>
/// 受信任后台例程的授权：能调用哪些工具、文件操作限定在哪个目录。审批闸门对 Trusted 自动放行，
/// 所以这份授权就是该例程全部的能力边界。此前 Trusted 既不看工具名也不看路径：
/// FunctionRegistry.ExecuteAsync 只按名字找执行器，模型输出一个没声明过的工具名
/// （execute_terminal_command、modify_self_configuration）照样执行；文件工具则能删改知识库之外的
/// 任意文件。整理 Agent 读的记忆文件可能来自网页，其中被注入的指令会借它的手完成这些事。
/// </summary>
public sealed class TrustedRoutineGrant
{
    private readonly HashSet<string> _tools;

    public TrustedRoutineGrant(string routine, IEnumerable<string> tools, string confinementRoot)
    {
        if (string.IsNullOrWhiteSpace(routine))
            throw new ArgumentException("A trusted routine must be named.", nameof(routine));
        ArgumentNullException.ThrowIfNull(tools);
        // 相对路径会按进程当前目录展开，限定到哪里就成了偶然。
        if (string.IsNullOrWhiteSpace(confinementRoot) || !Path.IsPathFullyQualified(confinementRoot))
            throw new ArgumentException("A trusted routine must be confined to an absolute directory.", nameof(confinementRoot));

        Routine = routine;
        ToolNames = tools.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).ToArray();
        if (ToolNames.Count == 0)
            throw new ArgumentException("A trusted routine must be granted at least one tool.", nameof(tools));
        // 与 FunctionRegistry 的执行器字典同一种比较：授权的就是这几个确切的名字。
        _tools = new HashSet<string>(ToolNames, StringComparer.Ordinal);
        ConfinementRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(confinementRoot));
    }

    /// <summary>例程名，写进审计日志与拒绝信息。</summary>
    public string Routine { get; }

    /// <summary>授权的工具，保持声明顺序（拒绝信息原样列出）。</summary>
    public IReadOnlyList<string> ToolNames { get; }

    /// <summary>文件操作的限定目录（规范化的绝对路径，不带末尾分隔符）。</summary>
    public string ConfinementRoot { get; }

    public bool Allows(string functionName) => _tools.Contains(functionName);
}
