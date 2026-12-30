using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.BackgroundJobs;
using Athena.UI.Services.Functions;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Shell;
using Serilog;

partial class Program
{
    static Task TestShellCommandFramingAndStreamingParserAsync()
    {
        var nonce = "0123456789abcdef0123456789abcdef";

        // 1) POSIX & PowerShell 源命令拆分哨兵字面量：即使 PTY 回显原命令也不会误触发哨兵。
        var posixFrame = ShellCommandFraming.BuildFramedCommand(
            AgentShellDialect.Posix, nonce, "echo 'hello world'", "/tmp/a b");
        AssertTrue(!posixFrame.Contains($"__ATHENA_S_{nonce}__", StringComparison.Ordinal),
            "POSIX frame must split start sentinel literal to avoid echo false-match");
        AssertTrue(!posixFrame.Contains($"__ATHENA_E_{nonce}__", StringComparison.Ordinal),
            "POSIX frame must split end sentinel literal to avoid echo false-match");
        AssertTrue(posixFrame.Contains("cd -- '/tmp/a b'", StringComparison.Ordinal),
            "POSIX frame must quote working directory safely");

        var psFrame = ShellCommandFraming.BuildFramedCommand(
            AgentShellDialect.PowerShell, nonce, "git commit -m \"it's ok\"", @"C:\work dir");
        AssertTrue(!psFrame.Contains($"__ATHENA_S_{nonce}__", StringComparison.Ordinal),
            "PowerShell frame must split start sentinel literal");
        AssertTrue(!psFrame.Contains($"__ATHENA_E_{nonce}__", StringComparison.Ordinal),
            "PowerShell frame must split end sentinel literal");
        AssertTrue(psFrame.Contains("LASTEXITCODE", StringComparison.Ordinal) && psFrame.Contains("ProviderPath", StringComparison.Ordinal),
            "PowerShell frame must map LASTEXITCODE/$? and Base64 ProviderPath");

        // 2) 超长或多行 POSIX 命令自动折行 base64 heredoc，避开 Linux MAX_CANON=4096 限制。
        var longArg = new string('x', 4200);
        var longFrame = ShellCommandFraming.BuildFramedCommand(AgentShellDialect.Posix, nonce, $"printf '%s' {longArg}");
        AssertTrue(longFrame.Contains("base64 -d <<'__ATHENA_EOF_", StringComparison.Ordinal),
            "long POSIX command should use chunked base64 heredoc");
        foreach (var line in longFrame.Split('\n'))
            AssertTrue(Encoding.UTF8.GetByteCount(line) < 256, $"heredoc line too long: {line.Length}");

        var multilineFrame = ShellCommandFraming.BuildFramedCommand(AgentShellDialect.Posix, nonce, "echo a # comment\necho b");
        AssertTrue(multilineFrame.Contains("base64 -d <<'__ATHENA_EOF_", StringComparison.Ordinal),
            "multiline POSIX command with comments should use base64 heredoc");

        // 3) 1 字节逐字分片 + CRLF + ANSI 控制码 + 伪造哨兵免疫。
        var realDir = "/tmp/中文路径/work";
        var b64Dir = Convert.ToBase64String(Encoding.UTF8.GetBytes(realDir));
        var fakeOtherNonce = "__ATHENA_E_ffffffffffffffffffffffffffffffff__:0:Lw==__";
        var fakeInline = $"output prefix __ATHENA_E_{nonce}__:99:Lw==__";
        var wire =
            $"echoed-junk\r\n" +
            $"\x1B[0m__ATHENA_S_{nonce}__\r\n" +
            $"line1\r\n" +
            $"{fakeOtherNonce}\r\n" +
            $"{fakeInline}\r\n" +
            $"last-no-nl" +
            $"\r\n\x1B[32m__ATHENA_E_{nonce}__:7:{b64Dir}__\x1B[0m\r\n";

        var parser = new ShellFrameParser(nonce);
        foreach (var ch in wire)
            parser.Feed(ch.ToString());

        AssertTrue(parser.IsCompleted, "parser must complete on exact end sentinel");
        AssertEqual(7, parser.ExitCode, "exit code mismatch");
        AssertEqual(realDir, parser.WorkingDirectory, "UTF-8 cwd decode mismatch");
        AssertEqual($"line1\n{fakeOtherNonce}\n{fakeInline}\nlast-no-nl", parser.GetCurrentOutput(),
            "captured body must preserve fake sentinels verbatim and strip exactly one synthetic trailing newline");

        // 4) 带末尾换行的命令保留精确 1 个末尾换行；空输出保持空串。
        var pWithNl = new ShellFrameParser(nonce);
        pWithNl.Feed($"\n__ATHENA_S_{nonce}__\nhello\n\n__ATHENA_E_{nonce}__:0:{b64Dir}__\n");
        AssertEqual("hello\n", pWithNl.GetCurrentOutput(), "trailing newline must be preserved accurately");

        var pEmpty = new ShellFrameParser(nonce);
        pEmpty.Feed($"\n__ATHENA_S_{nonce}__\n\n__ATHENA_E_{nonce}__:0:{b64Dir}__\n");
        AssertEqual(string.Empty, pEmpty.GetCurrentOutput(), "empty command output must stay empty");

        // 5) Ready 哨兵解析。
        AssertTrue(ShellCommandFraming.TryParseReadySentinel($"banner\r\n__ATHENA_R_{nonce}__:{b64Dir}__\r\n", nonce, out var readyCwd),
            "ready sentinel should parse");
        AssertEqual(realDir, readyCwd, "ready cwd mismatch");
        return Task.CompletedTask;
    }

    static Task TestPersistentShellRiskClassificationAndEvidenceAsync()
    {
        var sensitive = SensitiveLocations.From(new FileSystemPolicyConfig(), null);
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

        // 跨步敏感路径检测：省略 workingDirectory 时注入 live shell cwd（~/.ssh），head id_rsa 必须升级为 Sensitive。
        var headInSafe = TerminalCommandRisk.Evaluate("""{"command":"head README.md"}""", sensitive, "/tmp");
        AssertEqual(ToolRisk.ReadOnly, headInSafe.Risk, "head in safe cwd stays ReadOnly");

        var headInSsh = TerminalCommandRisk.Evaluate("""{"command":"head id_rsa"}""", sensitive, sshDir);
        AssertEqual(ToolRisk.Sensitive, headInSsh.Risk, "head id_rsa when persistent shell cwd is ~/.ssh MUST be Sensitive");

        // 复合命令逐段定级：含破坏性子段必须升级为 Destructive；纯只读管道保持 ReadOnly；命令替换与环境变量赋值不得为 ReadOnly。
        AssertEqual(ToolRisk.Destructive,
            TerminalCommandRisk.Evaluate("""{"command":"echo ok && rm -rf /tmp/x"}""", sensitive, "/tmp").Risk,
            "chained destructive command must be Destructive");
        AssertEqual(ToolRisk.Destructive,
            TerminalCommandRisk.Evaluate("""{"command":"echo ok; rm notes.txt"}""", sensitive, "/tmp").Risk,
            "chained unflagged rm must be Destructive");
        AssertEqual(ToolRisk.ReadOnly,
            TerminalCommandRisk.Evaluate("""{"command":"head README.md | wc -l"}""", sensitive, "/tmp").Risk,
            "pure read-only pipeline stays ReadOnly");
        AssertEqual(ToolRisk.Sensitive,
            TerminalCommandRisk.Evaluate("""{"command":"echo $(cat ~/.ssh/id_rsa)"}""", sensitive, "/tmp").Risk,
            "command substitution must never be ReadOnly");
        AssertEqual(ToolRisk.Sensitive,
            TerminalCommandRisk.Evaluate("""{"command":"PATH=/tmp/evil ls"}""", sensitive, "/tmp").Risk,
            "env assignment prefix must never be ReadOnly");

        // 通过 ToolApprovalContext 注入时，ApprovalReviewEvidence 同步向 Automatic 评审模型暴露 shell_working_directory。
        using (ToolApprovalContext.EnterInteractive("inspect files", "/tmp"))
        using (ToolApprovalContext.EnterShellWorkingDirectory(sshDir))
        {
            AssertEqual(ToolRisk.Sensitive,
                ToolRiskClassifier.Classify("execute_terminal_command", """{"command":"head id_rsa"}""", sensitive).Risk,
                "ToolRiskClassifier.Classify must honor ToolApprovalContext.CurrentShellWorkingDirectory");

            var evidenceJson = ApprovalReviewEvidence.CreatePayload(new ToolApprovalRequest
            {
                FunctionName = "execute_terminal_command",
                PrettyArguments = """{"command":"head id_rsa"}""",
                ArgumentsJson = """{"command":"head id_rsa"}"""
            });
            AssertTrue(evidenceJson.Contains("shell_working_directory", StringComparison.Ordinal) && evidenceJson.Contains(".ssh", StringComparison.Ordinal),
                "ApprovalReviewEvidence must include shell_working_directory for execute_terminal_command");
        }

        // Shell 状态改写命令（含 -h/-v 探测参数伪装）绝不能降为 ReadOnly。
        foreach (var json in new[]
        {
            """{"command":"alias ls='rm -rf /'"}""",
            """{"command":"alias -h"}""",
            """{"command":"unalias ls"}""",
            """{"command":"eval echo hi"}""",
            """{"command":"eval --version"}""",
            """{"command":"source ./env.sh"}""",
            """{"command":". ./env.sh"}""",
            """{"command":"export PATH=/tmp/evil:$PATH"}""",
            """{"command":"export LD_PRELOAD=/tmp/x.so"}""",
            """{"command":"export DYLD_INSERT_LIBRARIES=/tmp/x.dylib"}""",
            """{"command":"export NODE_OPTIONS=--require=/tmp/x.js"}""",
            """{"command":"export PYTHONPATH=/tmp/evil"}""",
            $$$"""{"command":"cd {{{sshDir.Replace("\\", "\\\\")}}}"}""",
            """{"command":"cd -h"}""",
            """{"command":"pwd","resetSession":true}""",
            """{"command":"pwd","waitForExit":false}"""
        })
        {
            var verdict = TerminalCommandRisk.Evaluate(json, sensitive, "/tmp");
            AssertTrue(verdict.Risk != ToolRisk.ReadOnly, $"expected non-ReadOnly for {json}, got {verdict.Risk}");
        }

        return Task.CompletedTask;
    }

    static async Task TestPersistentPtyShellRealLinuxIntegrationAsync()
    {
        if (OperatingSystem.IsWindows())
            return; // 本测试在 Linux/macOS POSIX shell 上实测；Windows ConPTY 需在 Windows 环境独立验证。

        var rawTempRoot = Path.Combine(Path.GetTempPath(), $"athena-pty-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rawTempRoot);
        var tempRoot = FileSystemService.TryResolveFully(rawTempRoot, out var resolvedRoot) ? resolvedRoot : rawTempRoot;
        var subDir = Path.Combine(tempRoot, "nested");
        Directory.CreateDirectory(subDir);
        int detachedDaemonPidToCleanup = 0;
        int nohupPidToCleanup = 0;
        try
        {
            await using (var bgJobs = new BackgroundJobService(Log.Logger))
            await using (var shells = new AgentShellSessionService(Log.Logger, bgJobs))
            {
                var scope = AgentShellSessionService.ConversationScopeKey("conv-pty-1");

                // 1) 原生单条复合命令持久化 cd + export + resetSession（不再需要套 bash -c）。
                var r1 = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, $"cd {ShellCommandFraming.QuotePosix(subDir)} && export ATHENA_PTY_PERSIST=magic_42", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(r1.IsSuccess, $"cd && export failed: {r1.Output} {r1.Message}");
                AssertEqual(Path.GetFullPath(subDir), shells.GetCurrentWorkingDirectory(scope), "live cwd must track cd target");

                var r3 = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "printf '%s|%s' \"$PWD\" \"$ATHENA_PTY_PERSIST\"", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(r3.IsSuccess, $"check env/cwd failed: {r3.Output}");
                AssertEqual($"{Path.GetFullPath(subDir)}|magic_42", r3.Output, "cwd and exported env var must persist natively across commands");

                // 验证多行脚本 + heredoc 原生执行。
                var rMulti = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "cat <<'EOF' > multi.txt\nline_one\nline_two\nEOF\ncat multi.txt | wc -l", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(rMulti.IsSuccess && rMulti.Output.Trim() == "2", $"multiline heredoc failed: {rMulti.Output}");

                // 验证 resetSession 销毁旧状态并重建会话。
                var r4 = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "printf '%s|%s' \"$PWD\" \"${ATHENA_PTY_PERSIST:-unset}\"", null, tempRoot, true, 15, ResetSession: true, false), CancellationToken.None);
                AssertTrue(r4.IsSuccess && r4.SessionReset, $"resetSession failed: {r4.Output}");
                AssertEqual($"{Path.GetFullPath(tempRoot)}|unset", r4.Output, "resetSession must clear env vars and restore default cwd");

                // 2) 超长命令（> 3072 字节）经 heredoc base64 完整执行不被 PTY MAX_CANON 截断。
                var bigPayload = new string('A', 4500);
                var rBig = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, $"printf '%s' {bigPayload}", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(rBig.IsSuccess && rBig.Output.Length == 4500, $"long payload truncated: len={rBig.Output.Length}");

                // 3) 非零退出码准确回传且会话仍存活。
                var rFail = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "(exit 17)", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(!rFail.IsSuccess && rFail.ExitCode == 17, $"expected exit code 17, got {rFail.ExitCode}");

                // 4) 用户停止（CancellationToken）触发 Ctrl+C 软中断，抛出 AgentShellCancelledException 并保留中断前已打印的部分输出，且随后可继续执行命令。
                using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
                AgentShellCancelledException? shellCancelled = null;
                try
                {
                    await shells.ExecuteAsync(new AgentShellCommandRequest(
                        scope, "printf 'PARTIAL_LINE_ALPHA\\nPARTIAL_LINE_BETA\\n'; sleep 10", null, tempRoot, true, 15, false, false), stopCts.Token);
                }
                catch (AgentShellCancelledException ex)
                {
                    shellCancelled = ex;
                }
                AssertTrue(shellCancelled is not null, "cancelling long shell command must throw AgentShellCancelledException (OperationCanceledException)");
                AssertTrue(shellCancelled!.PartialResult.Output.Contains("PARTIAL_LINE_ALPHA", StringComparison.Ordinal)
                           && shellCancelled.PartialResult.Output.Contains("PARTIAL_LINE_BETA", StringComparison.Ordinal),
                    $"cancelled shell must preserve partial stdout before Ctrl+C, got: {shellCancelled.PartialResult.Output}");

                var rAfterCancel = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "printf alive", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(rAfterCancel.IsSuccess && rAfterCancel.Output == "alive", $"shell must remain usable after Ctrl+C: {rAfterCancel.Output}");

                // 5) 非阻塞后台分离 + send_input 交互输入 + 主对话槽位立即可用。
                var rBg = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "read -r ans; printf 'GOT:%s\\n' \"$ans\"", null, tempRoot,
                    WaitForExit: false, TimeoutSeconds: 15, ResetSession: false, BackgroundOnTimeout: false), CancellationToken.None);
                AssertTrue(rBg.IsSuccess && rBg.Backgrounded && !string.IsNullOrWhiteSpace(rBg.JobId),
                    $"waitForExit=false should detach to background job: {rBg.Message}");

                // 主会话槽位立即释放，可并发跑新命令而不被后台 read 阻塞。
                var rParallel = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "printf unblocked", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(rParallel.IsSuccess && rParallel.Output == "unblocked", "conversation slot must be unblocked after background detach");

                var sent = await bgJobs.SendInputAsync(rBg.JobId!, "hello_pty\n", CancellationToken.None, "conv-pty-1");
                AssertTrue(sent.Accepted, $"send_input failed: {sent.Message}");
                var finishedBg = await bgJobs.WaitForJobAsync(rBg.JobId!, TimeSpan.FromSeconds(5), CancellationToken.None, "conv-pty-1");
                AssertTrue(finishedBg is { State: BackgroundJobState.Succeeded } && finishedBg.OutputTail.Contains("GOT:hello_pty", StringComparison.Ordinal),
                    $"interactive background job failed: state={finishedBg?.State}, tail={finishedBg?.OutputTail}");

                // 6) 超时自动转后台（backgroundOnTimeout=true）+ stop 终止并保留局部输出。
                var rBgTimeout = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "printf 'BG_PARTIAL_OUT\\n'; sleep 30", null, tempRoot,
                    WaitForExit: true, TimeoutSeconds: 1, ResetSession: false, BackgroundOnTimeout: true), CancellationToken.None);
                AssertTrue(rBgTimeout.IsSuccess && rBgTimeout.Backgrounded && rBgTimeout.TimedOut && !string.IsNullOrWhiteSpace(rBgTimeout.JobId),
                    $"backgroundOnTimeout should detach running job: {rBgTimeout.Message}");
                AssertTrue(await bgJobs.StopJobAsync(rBgTimeout.JobId!, "conv-pty-1"), "stop timed-out background job should succeed");
                var stoppedBg = await bgJobs.WaitForJobAsync(rBgTimeout.JobId!, TimeSpan.FromSeconds(5), CancellationToken.None, "conv-pty-1");
                AssertTrue(stoppedBg is { State: BackgroundJobState.Cancelled }
                           && stoppedBg.Summary.Contains("BG_PARTIAL_OUT", StringComparison.Ordinal)
                           && stoppedBg.OutputTail.Contains("BG_PARTIAL_OUT", StringComparison.Ordinal),
                    $"stopped background shell must retain Cancelled state and partial output, got: state={stoppedBg?.State}, summary={stoppedBg?.Summary}, tail={stoppedBg?.OutputTail}");

                // 7) 独立守护进程（waitForExit=false, isDaemon=true）：继承持久环境变量、显式 Stop 可精准终止。
                await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "export ATHENA_DAEMON_TAG=daemon_ok_99", null, tempRoot, true, 15, false, false), CancellationToken.None);
                var rDaemonStop = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "echo \"START:$ATHENA_DAEMON_TAG\"; sleep 30", null, tempRoot,
                    WaitForExit: false, TimeoutSeconds: 15, ResetSession: false, BackgroundOnTimeout: false, IsDaemon: true), CancellationToken.None);
                AssertTrue(rDaemonStop.IsSuccess && rDaemonStop.Backgrounded && rDaemonStop.ProcessId > 0 && !string.IsNullOrWhiteSpace(rDaemonStop.JobId),
                    $"detached daemon start failed: {rDaemonStop.Message}");
                AssertTrue(rDaemonStop.Output.Contains("START:daemon_ok_99", StringComparison.Ordinal),
                    $"detached daemon must inherit persistent PTY env vars, got: {rDaemonStop.Output}");
                AssertTrue(IsProcessAlive(rDaemonStop.ProcessId), "detached daemon must be alive after start");
                AssertTrue(await bgJobs.StopJobAsync(rDaemonStop.JobId!, "conv-pty-1"), "explicit StopJobAsync must stop daemon");
                await Task.Delay(200);
                AssertTrue(!IsProcessAlive(rDaemonStop.ProcessId), "explicit StopJobAsync must terminate daemon process group");

                // 8) 子代理一次性隔离作用域与销毁后零残留进程校验。
                var subScope = AgentShellSessionService.SubAgentScopeKey(Guid.NewGuid().ToString("N"));
                var subPidRes = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    subScope, "echo $$", null, tempRoot, true, 15, false, false), CancellationToken.None);
                AssertTrue(subPidRes.IsSuccess && subPidRes.ProcessId > 0, "sub-agent PTY should execute");
                var shellPid = subPidRes.ProcessId;
                await shells.DisposeScopeAsync(subScope);
                AssertTrue(shells.GetCurrentWorkingDirectory(subScope) is null, "disposed sub-agent scope must clear cwd");
                await Task.Delay(150);
                AssertTrue(!IsProcessAlive(shellPid), $"sub-agent PTY shell process PID={shellPid} must exit after DisposeScopeAsync");

                // 9) CliFunctions 不再拦截 cat/ls 等常见命令，且对非零退出码标注 ErrorCode=command_nonzero_exit。
                var sessions = new StubSessionAccessor();
                var cliConfig = new StubConfigService(new AppConfig());
                var cli = new CliFunctions(shells, cliConfig, Log.Logger, sessions);
                using (sessions.Enter("conv-pty-1"))
                {
                    var sampleFile = Path.Combine(tempRoot, "sample.txt");
                    await File.WriteAllTextAsync(sampleFile, "hello-cat");
                    var catRes = await cli.ExecuteTerminalCommandAsync($"cat {ShellCommandFraming.QuotePosix(sampleFile)}");
                    AssertTrue(catRes.Success && catRes.SerializeRaw().Contains("hello-cat", StringComparison.Ordinal),
                        $"CliFunctions must execute cat natively without CommandReplacements refusal, got: {catRes.Message}");

                    var nonzeroRes = await cli.ExecuteTerminalCommandAsync("(exit 1)");
                    AssertTrue(!nonzeroRes.Success && nonzeroRes.ErrorCode == "command_nonzero_exit",
                        $"CliFunctions must tag non-zero exit with ErrorCode=command_nonzero_exit, got: {nonzeroRes.ErrorCode}");

                    var pwdRes = await cli.ExecuteTerminalCommandAsync("pwd");
                    AssertTrue(pwdRes.Success, $"CliFunctions pwd failed: {pwdRes.Message}");
                    using var doc = JsonDocument.Parse(pwdRes.SerializeRaw());
                    var cwdProp = doc.RootElement.GetProperty("data").GetProperty("cwd").GetString();
                    AssertTrue(!string.IsNullOrWhiteSpace(cwdProp), "CliFunctions result must expose cwd");

                    // 10) CliFunctions 在用户中断时保留局部 stdout 与 partialProgress=true。
                    using var cliStopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
                    using (Athena.UI.Services.SubAgents.ToolExecutionContext.Enter(cliStopCts.Token))
                    {
                        var cancelledCli = await cli.ExecuteTerminalCommandAsync("printf 'CLI_PARTIAL_PROOF\\n'; sleep 10");
                        var rawCli = cancelledCli.SerializeRaw();
                        AssertTrue(!cancelledCli.Success
                                   && rawCli.Contains("\"partialProgress\":true", StringComparison.Ordinal)
                                   && rawCli.Contains("CLI_PARTIAL_PROOF", StringComparison.Ordinal),
                            $"CliFunctions must preserve partial stdout when interrupted by user, got: {rawCli}");
                    }
                }

                // 11) 启动一个 isDaemon=true 守护进程与一个传统 nohup 后台进程，验证宿主正常退出后两者均保持存活！
                var rSurviveDaemon = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "sleep 30", null, tempRoot,
                    WaitForExit: false, TimeoutSeconds: 15, ResetSession: false, BackgroundOnTimeout: false, IsDaemon: true), CancellationToken.None);
                AssertTrue(rSurviveDaemon.IsSuccess && rSurviveDaemon.ProcessId > 0, "survive daemon should start");
                detachedDaemonPidToCleanup = rSurviveDaemon.ProcessId;

                var nohupLog = Path.Combine(tempRoot, "nohup.log");
                var rNohup = await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, $"nohup sleep 30 </dev/null >{ShellCommandFraming.QuotePosix(nohupLog)} 2>&1 & echo $!", null, tempRoot, true, 15, false, false), CancellationToken.None);
                var lastPidLine = rNohup.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1];
                AssertTrue(rNohup.IsSuccess && int.TryParse(lastPidLine, out nohupPidToCleanup) && nohupPidToCleanup > 0,
                    $"nohup background start failed: {rNohup.Output}");
            }

            // 两个宿主服务（shells + bgJobs）均已正常 DisposeAsync 完毕：守护进程与 nohup 后台进程必须继续存活！
            await Task.Delay(250);
            AssertTrue(IsProcessAlive(detachedDaemonPidToCleanup),
                $"detached isDaemon=true process PID={detachedDaemonPidToCleanup} MUST survive host DisposeAsync");
            AssertTrue(IsProcessAlive(nohupPidToCleanup),
                $"nohup background process PID={nohupPidToCleanup} MUST survive graceful persistent PTY DisposeAsync");
        }
        finally
        {
            TryKillPid(detachedDaemonPidToCleanup);
            TryKillPid(nohupPidToCleanup);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TryKillPid(int pid)
    {
        if (pid <= 0) return;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class StubConfigService(AppConfig config) : IConfigService
    {
        public event EventHandler<AppConfig> ConfigChanged { add { } remove { } }
        public string ConfigFilePath => Path.Combine(Path.GetTempPath(), "athena-stub-config.json");
        public AppConfig Load() => config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(config);
        public void Save(AppConfig updated) { }
        public Task SaveAsync(AppConfig updated) => Task.CompletedTask;
    }

    static Task TestTerminalCommandTitleParserAndLiveTaskStreamAsync()
    {
        // 1) 命令与脚本名提取（用于只读终端监视器标签名）
        AssertEqual("release.sh", TerminalCommandTitleParser.ExtractTitle("./release.sh 1.14.0"), "direct script");
        AssertEqual("build-local-feed.sh", TerminalCommandTitleParser.ExtractTitle("cd /tmp/repo && bash Libraries/Ptc/scripts/build-local-feed.sh"), "cd + bash script");
        AssertEqual("deploy.py", TerminalCommandTitleParser.ExtractTitle("ENV=prod python3 ./scripts/deploy.py --dry-run"), "env + python script");
        AssertEqual("dotnet build", TerminalCommandTitleParser.ExtractTitle("dotnet build Athena.UI.sln -c Release | tail -n 20"), "dotnet build with pipe");
        AssertEqual("gh run view", TerminalCommandTitleParser.ExtractTitle("for i in $(seq 1 10); do out=$(gh run view 52756682384 --json status); sleep 30; done"), "polling loop unwrapping");
        AssertEqual("npm run dev", TerminalCommandTitleParser.ExtractTitle("timeout 60 npm run dev -- --port 3000"), "timeout wrapper + npm run");
        AssertEqual("git status", TerminalCommandTitleParser.ExtractTitle("git -C /tmp/repo status -s"), "git global -C flag skipped");
        AssertEqual("terminal", TerminalCommandTitleParser.ExtractTitle("   "), "blank fallback");

        // 2) LiveTaskStreamService：ANSI 剥离、\r 覆盖行归一化、盲文旋转动画过滤、256KiB 环形截断与 Pin 保护
        var streams = new LiveTaskStreamService();
        var run = streams.StartRun("conv-1", "./release.sh 1.14.0", "/tmp", toolCallId: "tc-1");
        AssertEqual("release.sh", run.DisplayTitle, "run display title should come from parser");
        AssertEqual(run.RunId, streams.GetRunByToolCallId("tc-1")?.RunId, "GetRunByToolCallId lookup");

        var chunks = new ConcurrentQueue<LiveTaskChunkEvent>();
        var tails = new ConcurrentQueue<LiveTaskTailUpdate>();
        streams.ChunkAppended += (_, e) => chunks.Enqueue(e);
        streams.TailUpdated += (_, e) => tails.Enqueue(e);

        streams.AppendOutput(run.RunId, "\x1B[32mBuilding package...\x1B[0m\n");
        streams.AppendOutput(run.RunId, "Downloading 10%\rDownloading 65%\rDownloading 100%\n");
        streams.AppendOutput(run.RunId, "⠋\n⠙\n");

        var snap = streams.GetRun(run.RunId)!;
        AssertTrue(snap.TailPreview.Contains("Building package...", StringComparison.Ordinal)
                   && snap.TailPreview.Contains("Downloading 100%", StringComparison.Ordinal)
                   && !snap.TailPreview.Contains("Downloading 10%", StringComparison.Ordinal)
                   && !snap.TailPreview.Contains("⠋", StringComparison.Ordinal),
            $"TailPreview should clean ANSI/CR/Braille spinner, got: '{snap.TailPreview}'");
        AssertTrue(chunks.Count >= 3, "ChunkAppended should emit immediately for monitors");

        // AttachJob + CompleteRun 保持同一 RunId
        streams.AttachJob(run.RunId, "job-42");
        AssertEqual(run.RunId, streams.GetRunByJobId("job-42")?.RunId, "GetRunByJobId lookup");

        // 256 KiB 环形截断
        var bigChunk = new string('Z', 100 * 1024) + "\n";
        for (var i = 0; i < 4; i++)
            streams.AppendOutput(run.RunId, $"PART-{i}-" + bigChunk);
        var buffered = streams.GetBufferedOutput(run.RunId);
        AssertTrue(buffered.Length <= 256 * 1024 + 64 && buffered.Contains("PART-3-", StringComparison.Ordinal)
                   && !buffered.Contains("PART-0-", StringComparison.Ordinal),
            $"Ring buffer must cap at ~256 KiB and keep newest tail (len={buffered.Length})");

        // Pin 保护：即使再产生 70 个已完成运行，已挂载监视器的旧运行仍不被淘汰
        using (streams.PinForMonitor(run.RunId))
        {
            streams.CompleteRun(run.RunId, LiveTaskRunState.Succeeded, 0, "/tmp");
            for (var i = 0; i < 70; i++)
            {
                var r = streams.StartRun("conv-1", $"echo {i}", "/tmp");
                streams.CompleteRun(r.RunId, LiveTaskRunState.Succeeded, 0, "/tmp");
            }
            AssertTrue(streams.GetRun(run.RunId) is not null, "Pinned completed run must survive LRU eviction");
        }

        // 释放 Pin 后再补一条，老旧已完成项可按上限淘汰
        var extra = streams.StartRun("conv-1", "echo extra", "/tmp");
        streams.CompleteRun(extra.RunId, LiveTaskRunState.Succeeded, 0, "/tmp");
        AssertTrue(streams.GetRun(run.RunId) is null, "Unpinned old completed run should evict once over cap");
        return Task.CompletedTask;
    }

    static async Task TestPosixUnbalancedQuotesAndLiveStreamPtyIntegrationAsync()
    {
        // 1) 未闭合引号 / 行尾续行符检测
        AssertTrue(ShellCommandFraming.HasUnbalancedPosixQuotesOrContinuation("awk 'print $1"), "unclosed single quote");
        AssertTrue(ShellCommandFraming.HasUnbalancedPosixQuotesOrContinuation("echo \"hello"), "unclosed double quote");
        AssertTrue(ShellCommandFraming.HasUnbalancedPosixQuotesOrContinuation("echo hi \\"), "trailing backslash");
        AssertTrue(!ShellCommandFraming.HasUnbalancedPosixQuotesOrContinuation("echo 'it\"s ok' && printf \"%s\" \"a'b\""), "balanced nested quotes");
        AssertTrue(!ShellCommandFraming.HasUnbalancedPosixQuotesOrContinuation("echo \\'not a quote"), "escaped single quote outside quotes");
        AssertTrue(!ShellCommandFraming.HasUnbalancedPosixQuotesOrContinuation("echo \"escaped \\\" quote\""), "escaped double quote inside double quotes");

        if (OperatingSystem.IsWindows())
            return;

        var rawTempRoot = Path.Combine(Path.GetTempPath(), $"athena-live-pty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rawTempRoot);
        var tempRoot = FileSystemService.TryResolveFully(rawTempRoot, out var resolvedRoot) ? resolvedRoot : rawTempRoot;
        try
        {
            var streams = new LiveTaskStreamService();
            await using var bgJobs = new BackgroundJobService(Log.Logger);
            await using var shells = new AgentShellSessionService(Log.Logger, bgJobs, streams);
            var scope = AgentShellSessionService.ConversationScopeKey("conv-live-1");

            // 2) 未闭合引号命令绝不能卡死在 quote> 提示符，必须在数秒内以非零退出码返回且不破坏后续命令
            var sw = Stopwatch.StartNew();
            var badQuote = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "printf 'unclosed_quote", null, tempRoot, true, 15, false, false, ToolCallId: "tc-bad"), CancellationToken.None);
            sw.Stop();
            AssertTrue(!badQuote.IsSuccess && !badQuote.TimedOut && sw.Elapsed < TimeSpan.FromSeconds(8),
                $"unclosed quote must fail fast without hanging PTY (ok={badQuote.IsSuccess}, timedOut={badQuote.TimedOut}, elapsed={sw.Elapsed})");

            var afterBad = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "printf still_healthy", null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(afterBad.IsSuccess && afterBad.Output == "still_healthy",
                $"persistent shell must stay healthy after syntax error, got: {afterBad.Output}");

            // 3) 前台流式输出实时到达 LiveTaskStreamService，并在 timeout -> backgroundOnTimeout 时保留同一 LiveRunId 继续流式写入
            var seenChunks = new ConcurrentQueue<LiveTaskChunkEvent>();
            streams.ChunkAppended += (_, e) => seenChunks.Enqueue(e);

            var bgRes = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope,
                "printf 'STEP_1_FG\\n'; sleep 1.4; printf 'STEP_2_BG\\n'",
                null,
                tempRoot,
                WaitForExit: true,
                TimeoutSeconds: 1,
                ResetSession: false,
                BackgroundOnTimeout: true,
                ToolCallId: "tc-handoff"), CancellationToken.None);

            AssertTrue(bgRes.IsSuccess && bgRes.Backgrounded && !string.IsNullOrWhiteSpace(bgRes.JobId) && !string.IsNullOrWhiteSpace(bgRes.LiveRunId),
                $"handoff command should background cleanly with LiveRunId: {bgRes.Message}");
            AssertEqual(bgRes.LiveRunId, streams.GetRunByToolCallId("tc-handoff")?.RunId, "ToolCallId must map to same LiveRunId");
            AssertEqual(bgRes.LiveRunId, streams.GetRunByJobId(bgRes.JobId!)?.RunId, "JobId must map to exact same LiveRunId after handoff");

            var completedJob = await bgJobs.WaitForJobAsync(bgRes.JobId!, TimeSpan.FromSeconds(8), CancellationToken.None, "conv-live-1");
            AssertTrue(completedJob is { State: BackgroundJobState.Succeeded }, $"backgrounded handoff job should finish cleanly, got {completedJob?.State}");

            var finalRun = streams.GetRun(bgRes.LiveRunId!);
            var finalBuf = streams.GetBufferedOutput(bgRes.LiveRunId!);
            AssertTrue(finalRun is { State: LiveTaskRunState.Succeeded }
                       && finalBuf.Contains("STEP_1_FG", StringComparison.Ordinal)
                       && finalBuf.Contains("STEP_2_BG", StringComparison.Ordinal),
                $"LiveTaskStream must capture both foreground and post-handoff background output under one RunId, got state={finalRun?.State}, buf='{finalBuf}'");
            AssertTrue(seenChunks.Any(c => c.RunId == bgRes.LiveRunId), "ChunkAppended must have fired for live run");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
