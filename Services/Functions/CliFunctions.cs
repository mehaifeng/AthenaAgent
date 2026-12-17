using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Shell;
using Athena.UI.Services.SubAgents;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Athena.UI.Services.Functions;

/// <summary>
/// Agent 持久 PTY 终端命令交互工具（完整替代旧无状态 CliService 进程直启；
/// 内部 OS 工具如 SystemAudioService 仍独立保留 ICliService）。
/// 主对话跨轮保留工作目录与环境变量；子代理使用独立一次性 PTY 并在退出时销毁。
/// </summary>
public class CliFunctions
{
    private const int DefaultTimeoutSeconds = 300;
    private readonly IAgentShellSessionService _shellSessions;
    private readonly IConfigService _configService;
    private readonly IConversationSessionAccessor? _sessionAccessor;
    private readonly ILogger _logger;

    // 有一等替代工具的终端命令 → 指名道姓地改派过去。
    // 只匹配顶层可执行名。`git grep`（command=git）、`bash -c "..."`（command=bash）不受影响，
    // 组合命令与管道仍走终端——挡的是"本可以用结构化工具做得更好"的那一类。
    private static readonly Dictionary<string, string> CommandReplacements = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mkdir"] = "create_directory",
        ["rm"] = "delete_system_file",
        ["rmdir"] = "delete_system_file",
        ["del"] = "delete_system_file",
        ["erase"] = "delete_system_file",
        ["ls"] = "list_system_directory",
        ["dir"] = "list_system_directory",
        ["cp"] = "invoke_tool(name=\"copy_system_file\", ...)",
        ["copy"] = "invoke_tool(name=\"copy_system_file\", ...)",
        ["mv"] = "invoke_tool(name=\"move_system_file\", ...)",
        ["move"] = "invoke_tool(name=\"move_system_file\", ...)",
        ["cat"] = "read_system_file",
        ["type"] = "read_system_file",
        ["less"] = "read_system_file",
        ["more"] = "read_system_file",
        ["grep"] = "search_in_directory (or search_in_file for one file)",
        ["egrep"] = "search_in_directory (or search_in_file for one file)",
        ["fgrep"] = "search_in_directory (or search_in_file for one file)",
        ["findstr"] = "search_in_directory (or search_in_file for one file)",
        ["rg"] = "search_in_directory (or search_in_file for one file)"
    };

    public CliFunctions(
        IAgentShellSessionService shellSessions,
        IConfigService configService,
        ILogger logger,
        IConversationSessionAccessor? sessionAccessor = null)
    {
        _shellSessions = shellSessions ?? throw new ArgumentNullException(nameof(shellSessions));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _sessionAccessor = sessionAccessor;
        _logger = logger.ForContext<CliFunctions>();
    }

    /// <summary>
    /// 在当前作用域的持久 PTY Shell 中执行命令并捕获输出（stderr 与 stdout 按真实终端语义合流）。
    /// </summary>
    public async Task<FunctionResult> ExecuteTerminalCommandAsync(
        string command,
        List<string>? arguments = null,
        string? workingDirectory = null,
        bool waitForExit = true,
        int? timeoutSeconds = null,
        bool resetSession = false,
        bool backgroundOnTimeout = false,
        bool isDaemon = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(command))
                return FunctionResult.FailureResult("Error: the 'command' parameter is required.");

            if (CommandReplacements.TryGetValue(command.Trim(), out var replacement))
            {
                return FunctionResult.FailureResult(
                    $"'{command}' 有专用工具，请改用 {replacement}——它带安全策略、结果分页与上下文预算，"
                    + $"比裸终端输出更省上下文也更可控。若确实需要 shell 组合（管道、重定向、多命令），"
                    + $"请把整条命令交给 shell 执行（如 command=\"bash\"、arguments=[\"-c\", \"...\"]）。");
            }

            var cancellationToken = ToolExecutionContext.CurrentCancellationToken;
            var scopeKey = ToolExecutionContext.CurrentShellScopeKey
                ?? AgentShellSessionService.ConversationScopeKey(_sessionAccessor?.CurrentConversationId);
            var defaultCwd = ResolveDefaultWorkingDirectory();

            var req = new AgentShellCommandRequest(
                ScopeKey: scopeKey,
                Command: command.Trim(),
                Arguments: arguments ?? [],
                WorkingDirectory: string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory.Trim(),
                DefaultWorkingDirectory: defaultCwd,
                WaitForExit: waitForExit,
                TimeoutSeconds: timeoutSeconds ?? DefaultTimeoutSeconds,
                ResetSession: resetSession,
                BackgroundOnTimeout: backgroundOnTimeout,
                IsDaemon: isDaemon);

            var result = await _shellSessions.ExecuteAsync(req, cancellationToken);
            var maxChars = _configService.Load().MaxTerminalOutputChars;
            var output = TerminalOutputTruncator.Process(result.Output, maxChars);
            var note = TruncationNote(output.OmittedChars, output.CollapsedLines);

            if (result.Backgrounded)
            {
                var bgMsg = (result.Message ?? $"命令已转入后台任务 ({result.JobId})") + note;
                return FunctionResult.SuccessResult(bgMsg, new
                {
                    stdout = output.Text,
                    stderr = string.Empty,
                    stdoutOmitted = output.OmittedChars,
                    stderrOmitted = 0,
                    stdoutCollapsedLines = output.CollapsedLines,
                    stderrCollapsedLines = 0,
                    runTime = result.RunTime.TotalSeconds + "s",
                    pid = result.ProcessId,
                    cwd = result.WorkingDirectory,
                    sessionReset = result.SessionReset,
                    backgrounded = true,
                    isDaemon,
                    jobId = result.JobId
                });
            }

            if (result.IsSuccess)
            {
                var msg = $"命令执行成功 (ExitCode: {result.ExitCode})" + note;
                return FunctionResult.SuccessResult(msg, new
                {
                    stdout = output.Text,
                    stderr = string.Empty,
                    stdoutOmitted = output.OmittedChars,
                    stderrOmitted = 0,
                    stdoutCollapsedLines = output.CollapsedLines,
                    stderrCollapsedLines = 0,
                    runTime = result.RunTime.TotalSeconds + "s",
                    pid = result.ProcessId,
                    cwd = result.WorkingDirectory,
                    sessionReset = result.SessionReset,
                    backgrounded = false
                });
            }

            var failMsg = result.Message
                ?? (result.TimedOut || result.ExitCode == -2
                    ? "命令执行超时被终止"
                    : $"命令执行失败 (ExitCode: {result.ExitCode})");
            failMsg += note;
            return new FunctionResult
            {
                Success = false,
                Message = failMsg,
                Data = new
                {
                    stdout = output.Text,
                    stderr = string.Empty,
                    stdoutOmitted = output.OmittedChars,
                    stderrOmitted = 0,
                    stdoutCollapsedLines = output.CollapsedLines,
                    stderrCollapsedLines = 0,
                    cwd = result.WorkingDirectory,
                    sessionReset = result.SessionReset,
                    exitCode = result.ExitCode
                }
            };
        }
        catch (AgentShellCancelledException ex)
        {
            var partial = ex.PartialResult;
            var maxChars = _configService.Load().MaxTerminalOutputChars;
            var output = TerminalOutputTruncator.Process(partial.Output, maxChars);
            var note = TruncationNote(output.OmittedChars, output.CollapsedLines);
            var hasOutput = !string.IsNullOrWhiteSpace(output.Text);
            _logger.Information("Terminal command execution cancelled by user stop request (capturedChars={Chars}).", partial.Output.Length);
            var msg = (hasOutput
                ? "Terminal command execution was interrupted by the user. Partial output captured before stopping is preserved in data."
                : "Terminal command execution was interrupted by the user.") + note;
            return new FunctionResult
            {
                Success = false,
                Message = msg,
                Data = new
                {
                    partialProgress = hasOutput,
                    stopReason = "user_stopped",
                    stdout = output.Text,
                    stderr = string.Empty,
                    stdoutOmitted = output.OmittedChars,
                    stderrOmitted = 0,
                    stdoutCollapsedLines = output.CollapsedLines,
                    stderrCollapsedLines = 0,
                    runTime = partial.RunTime.TotalSeconds + "s",
                    pid = partial.ProcessId,
                    cwd = partial.WorkingDirectory,
                    sessionReset = partial.SessionReset,
                    exitCode = partial.ExitCode
                }
            };
        }
        catch (OperationCanceledException)
        {
            _logger.Information("Terminal command execution cancelled by user stop request.");
            return FunctionResult.FailureResult("Terminal command execution was interrupted by the user.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "CLI tool execution exception");
            return FunctionResult.FailureResult($"执行过程中出现异常: {ex.Message}");
        }
    }

    private static string ResolveDefaultWorkingDirectory()
    {
        var scopes = ToolApprovalContext.CurrentActiveScopeDirectories;
        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            var dir = scopes[i];
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                return dir;
        }
        var workspaceDir = ToolApprovalContext.CurrentWorkspaceDirectory;
        if (!string.IsNullOrWhiteSpace(workspaceDir) && Directory.Exists(workspaceDir))
            return workspaceDir;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
            return home;
        return Environment.CurrentDirectory;
    }

    private static string TruncationNote(int omittedChars, int collapsedLines) =>
        omittedChars > 0 || collapsedLines > 0
            ? $" 输出过大，已智能压缩（省略 {omittedChars} 字符、折叠 {collapsedLines} 行重复内容）。如需完整信息，请缩小搜索范围后重试。"
            : string.Empty;
}
