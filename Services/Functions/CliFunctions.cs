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
    /// 在当前作用域的持久 PTY Shell 中直接执行完整命令或脚本（stderr 与 stdout 按真实终端语义合流）。
    /// </summary>
    public async Task<FunctionResult> ExecuteTerminalCommandAsync(
        string command,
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

            var cancellationToken = ToolExecutionContext.CurrentCancellationToken;
            var scopeKey = ToolExecutionContext.CurrentShellScopeKey
                ?? AgentShellSessionService.ConversationScopeKey(_sessionAccessor?.CurrentConversationId);
            var defaultCwd = ResolveDefaultWorkingDirectory();

            var req = new AgentShellCommandRequest(
                ScopeKey: scopeKey,
                Command: command,
                WorkingDirectory: string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory.Trim(),
                DefaultWorkingDirectory: defaultCwd,
                WaitForExit: waitForExit,
                TimeoutSeconds: timeoutSeconds ?? DefaultTimeoutSeconds,
                ResetSession: resetSession,
                BackgroundOnTimeout: backgroundOnTimeout,
                IsDaemon: isDaemon,
                ToolCallId: ToolExecutionContext.CurrentToolCallId);

            var result = await _shellSessions.ExecuteAsync(req, cancellationToken);
            var maxChars = _configService.Load().MaxTerminalOutputChars;
            var output = TerminalOutputTruncator.Process(result.Output, maxChars);
            SpillFileInfo? spill = output.OmittedChars > 0
                ? ToolOutputSpillStore.TrySpill(scopeKey, "terminal", result.Output)
                : null;
            var note = TruncationNote(output.OmittedChars, output.CollapsedLines, spill);

            if (result.Backgrounded)
            {
                var bgMsg = (result.Message ?? $"命令已转入后台任务 ({result.JobId})") + note;
                return FunctionResult.SuccessResult(bgMsg, BuildTerminalData(
                    output,
                    spill,
                    cwd: result.WorkingDirectory,
                    runTime: result.RunTime,
                    pid: result.ProcessId,
                    sessionReset: result.SessionReset,
                    backgrounded: true,
                    isDaemon: isDaemon,
                    jobId: result.JobId));
            }

            if (result.IsSuccess)
            {
                var msg = $"命令执行成功 (ExitCode: {result.ExitCode})" + note;
                return FunctionResult.SuccessResult(msg, BuildTerminalData(
                    output,
                    spill,
                    cwd: result.WorkingDirectory,
                    runTime: result.RunTime,
                    pid: result.ProcessId,
                    sessionReset: result.SessionReset));
            }

            var isTimeout = result.TimedOut || result.ExitCode == -2;
            var failMsg = result.Message
                ?? (isTimeout
                    ? "命令执行超时被终止"
                    : $"命令执行失败 (ExitCode: {result.ExitCode})");
            failMsg += note;
            return new FunctionResult
            {
                Success = false,
                Message = failMsg,
                ErrorCode = isTimeout
                    ? "command_timeout"
                    : (result.ExitCode > 0 ? "command_nonzero_exit" : null),
                Data = BuildTerminalData(
                    output,
                    spill,
                    cwd: result.WorkingDirectory,
                    sessionReset: result.SessionReset,
                    exitCode: result.ExitCode)
            };
        }
        catch (AgentShellCancelledException ex)
        {
            var partial = ex.PartialResult;
            var maxChars = _configService.Load().MaxTerminalOutputChars;
            var output = TerminalOutputTruncator.Process(partial.Output, maxChars);
            var cancelScopeKey = ToolExecutionContext.CurrentShellScopeKey
                ?? AgentShellSessionService.ConversationScopeKey(_sessionAccessor?.CurrentConversationId);
            SpillFileInfo? spill = output.OmittedChars > 0
                ? ToolOutputSpillStore.TrySpill(cancelScopeKey, "terminal", partial.Output)
                : null;
            var note = TruncationNote(output.OmittedChars, output.CollapsedLines, spill);
            var hasOutput = !string.IsNullOrWhiteSpace(output.Text);
            _logger.Information("Terminal command execution cancelled by user stop request (capturedChars={Chars}).", partial.Output.Length);
            var msg = (hasOutput
                ? "Terminal command execution was interrupted by the user. Partial output captured before stopping is preserved in data."
                : "Terminal command execution was interrupted by the user.") + note;
            return new FunctionResult
            {
                Success = false,
                Message = msg,
                Data = BuildTerminalData(
                    output,
                    spill,
                    cwd: partial.WorkingDirectory,
                    runTime: partial.RunTime,
                    pid: partial.ProcessId,
                    sessionReset: partial.SessionReset,
                    exitCode: partial.ExitCode,
                    partialProgress: hasOutput,
                    stopReason: "user_stopped")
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

    private static Dictionary<string, object?> BuildTerminalData(
        TerminalOutputTruncator.ProcessResult output,
        SpillFileInfo? spill,
        string? cwd,
        TimeSpan? runTime = null,
        int? pid = null,
        bool sessionReset = false,
        bool backgrounded = false,
        bool isDaemon = false,
        string? jobId = null,
        int? exitCode = null,
        bool partialProgress = false,
        string? stopReason = null)
    {
        var data = new Dictionary<string, object?>(12)
        {
            ["stdout"] = output.Text
        };
        if (output.OmittedChars > 0) data["stdoutOmitted"] = output.OmittedChars;
        if (output.CollapsedLines > 0) data["stdoutCollapsedLines"] = output.CollapsedLines;
        if (spill is { } spillInfo)
        {
            data["fullOutputPath"] = spillInfo.FilePath;
            data["fullOutputLines"] = spillInfo.TotalLines;
            data["fullOutputBytes"] = spillInfo.TotalBytes;
        }
        if (runTime.HasValue) data["runTime"] = runTime.Value.TotalSeconds + "s";
        if (pid.HasValue && pid.Value > 0) data["pid"] = pid.Value;
        if (!string.IsNullOrEmpty(cwd)) data["cwd"] = cwd;
        if (sessionReset) data["sessionReset"] = true;
        if (backgrounded) data["backgrounded"] = true;
        if (isDaemon) data["isDaemon"] = true;
        if (!string.IsNullOrEmpty(jobId)) data["jobId"] = jobId;
        if (exitCode.HasValue) data["exitCode"] = exitCode.Value;
        if (partialProgress) data["partialProgress"] = true;
        if (!string.IsNullOrEmpty(stopReason)) data["stopReason"] = stopReason;
        return data;
    }

    private static string TruncationNote(int omittedChars, int collapsedLines, SpillFileInfo? spill)
    {
        if (omittedChars <= 0 && collapsedLines <= 0) return string.Empty;
        var baseNote = $" 输出过大，已智能压缩（省略 {omittedChars} 字符、折叠 {collapsedLines} 行重复内容）。";
        return spill is { } spillInfo
            ? baseNote + $"完整输出已保存至 {spillInfo.FilePath}（{spillInfo.TotalLines} 行，{spillInfo.TotalBytes} 字节），可用 read_system_file 或 search_in_file 按需读取切片。"
            : baseNote + "如需完整信息，请缩小搜索范围后重试。";
    }
}
