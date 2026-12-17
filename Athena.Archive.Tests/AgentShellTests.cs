using System;
using System.Diagnostics;
using System.IO;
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
            AgentShellDialect.Posix, nonce, "echo", ["hello 'world'"], "/tmp/a b");
        AssertTrue(!posixFrame.Contains($"__ATHENA_S_{nonce}__", StringComparison.Ordinal),
            "POSIX frame must split start sentinel literal to avoid echo false-match");
        AssertTrue(!posixFrame.Contains($"__ATHENA_E_{nonce}__", StringComparison.Ordinal),
            "POSIX frame must split end sentinel literal to avoid echo false-match");
        AssertTrue(posixFrame.Contains("'hello '\\''world'\\'''", StringComparison.Ordinal),
            "POSIX quoting must safely escape embedded single quotes");

        var psFrame = ShellCommandFraming.BuildFramedCommand(
            AgentShellDialect.PowerShell, nonce, "git", ["commit", "-m", "it's ok"], @"C:\work dir");
        AssertTrue(!psFrame.Contains($"__ATHENA_S_{nonce}__", StringComparison.Ordinal),
            "PowerShell frame must split start sentinel literal");
        AssertTrue(!psFrame.Contains($"__ATHENA_E_{nonce}__", StringComparison.Ordinal),
            "PowerShell frame must split end sentinel literal");
        AssertTrue(psFrame.Contains("'it''s ok'", StringComparison.Ordinal),
            "PowerShell quoting must double embedded single quotes");
        AssertTrue(psFrame.Contains("LASTEXITCODE", StringComparison.Ordinal) && psFrame.Contains("ProviderPath", StringComparison.Ordinal),
            "PowerShell frame must map LASTEXITCODE/$? and Base64 ProviderPath");

        // 2) 超长 POSIX 命令（> 3072 字节）自动折行 base64 heredoc，避开 Linux MAX_CANON=4096 限制。
        var longArg = new string('x', 4200);
        var longFrame = ShellCommandFraming.BuildFramedCommand(AgentShellDialect.Posix, nonce, "printf", [longArg]);
        AssertTrue(longFrame.Contains("base64 -d <<'__ATHENA_EOF_", StringComparison.Ordinal),
            "long POSIX command should use chunked base64 heredoc");
        foreach (var line in longFrame.Split('\n'))
            AssertTrue(Encoding.UTF8.GetByteCount(line) < 256, $"heredoc line too long: {line.Length}");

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
        var headInSafe = TerminalCommandRisk.Evaluate("""{"command":"head","arguments":["README.md"]}""", sensitive, "/tmp");
        AssertEqual(ToolRisk.ReadOnly, headInSafe.Risk, "head in safe cwd stays ReadOnly");

        var headInSsh = TerminalCommandRisk.Evaluate("""{"command":"head","arguments":["id_rsa"]}""", sensitive, sshDir);
        AssertEqual(ToolRisk.Sensitive, headInSsh.Risk, "head id_rsa when persistent shell cwd is ~/.ssh MUST be Sensitive");

        // 通过 ToolApprovalContext 注入时，ApprovalReviewEvidence 同步向 Automatic 评审模型暴露 shell_working_directory。
        using (ToolApprovalContext.EnterInteractive("inspect files", "/tmp"))
        using (ToolApprovalContext.EnterShellWorkingDirectory(sshDir))
        {
            AssertEqual(ToolRisk.Sensitive,
                ToolRiskClassifier.Classify("execute_terminal_command", """{"command":"head","arguments":["id_rsa"]}""", sensitive).Risk,
                "ToolRiskClassifier.Classify must honor ToolApprovalContext.CurrentShellWorkingDirectory");

            var evidenceJson = ApprovalReviewEvidence.CreatePayload(new ToolApprovalRequest
            {
                FunctionName = "execute_terminal_command",
                PrettyArguments = """{"command":"head","arguments":["id_rsa"]}""",
                ArgumentsJson = """{"command":"head","arguments":["id_rsa"]}"""
            });
            AssertTrue(evidenceJson.Contains("shell_working_directory", StringComparison.Ordinal) && evidenceJson.Contains(".ssh", StringComparison.Ordinal),
                "ApprovalReviewEvidence must include shell_working_directory for execute_terminal_command");
        }

        // Shell 状态改写命令（含 -h/-v 探测参数伪装）绝不能降为 ReadOnly。
        foreach (var json in new[]
        {
            """{"command":"alias","arguments":["ls=rm -rf /"]}""",
            """{"command":"alias","arguments":["-h"]}""",
            """{"command":"unalias","arguments":["ls"]}""",
            """{"command":"eval","arguments":["echo hi"]}""",
            """{"command":"eval","arguments":["--version"]}""",
            """{"command":"source","arguments":["./env.sh"]}""",
            """{"command":".","arguments":["./env.sh"]}""",
            """{"command":"export","arguments":["PATH=/tmp/evil:$PATH"]}""",
            """{"command":"export","arguments":["LD_PRELOAD=/tmp/x.so"]}""",
            """{"command":"export","arguments":["DYLD_INSERT_LIBRARIES=/tmp/x.dylib"]}""",
            """{"command":"export","arguments":["NODE_OPTIONS=--require=/tmp/x.js"]}""",
            """{"command":"export","arguments":["PYTHONPATH=/tmp/evil"]}""",
            $$$"""{"command":"cd","arguments":["{{{sshDir.Replace("\\", "\\\\")}}}"]}""",
            """{"command":"cd","arguments":["-h"]}""",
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
        try
        {
            await using var bgJobs = new BackgroundJobService(Log.Logger);
            await using var shells = new AgentShellSessionService(Log.Logger, bgJobs);
            var scope = AgentShellSessionService.ConversationScopeKey("conv-pty-1");

            // 1) 持久化 cd + export + resetSession + PATH 继承。
            var r1 = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "cd", [subDir], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(r1.IsSuccess, $"cd failed: {r1.Output} {r1.Message}");
            AssertEqual(Path.GetFullPath(subDir), shells.GetCurrentWorkingDirectory(scope), "live cwd must track cd target");

            var r2 = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "export", ["ATHENA_PTY_PERSIST=magic_42"], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(r2.IsSuccess, $"export failed: {r2.Output}");

            var r3 = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "bash", ["-c", "printf '%s|%s' \"$PWD\" \"$ATHENA_PTY_PERSIST\""], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(r3.IsSuccess, $"check env/cwd failed: {r3.Output}");
            AssertEqual($"{Path.GetFullPath(subDir)}|magic_42", r3.Output, "cwd and exported env var must persist across commands");

            // 验证 resetSession 销毁旧状态并重建会话。
            var r4 = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "bash", ["-c", "printf '%s|%s' \"$PWD\" \"${ATHENA_PTY_PERSIST:-unset}\""], null, tempRoot, true, 15, ResetSession: true, false), CancellationToken.None);
            AssertTrue(r4.IsSuccess && r4.SessionReset, $"resetSession failed: {r4.Output}");
            AssertEqual($"{Path.GetFullPath(tempRoot)}|unset", r4.Output, "resetSession must clear env vars and restore default cwd");

            // 2) 超长命令（> 3072 字节）经 heredoc base64 完整执行不被 PTY MAX_CANON 截断。
            var bigPayload = new string('A', 4500);
            var rBig = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "printf", ["%s", bigPayload], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(rBig.IsSuccess && rBig.Output.Length == 4500, $"long payload truncated: len={rBig.Output.Length}");

            // 3) 非零退出码准确回传且会话仍存活。
            var rFail = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "bash", ["-c", "exit 17"], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(!rFail.IsSuccess && rFail.ExitCode == 17, $"expected exit code 17, got {rFail.ExitCode}");

            // 4) 用户停止（CancellationToken）触发 Ctrl+C 软中断，抛出 AgentShellCancelledException 并保留中断前已打印的部分输出，且随后可继续执行命令。
            using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
            AgentShellCancelledException? shellCancelled = null;
            try
            {
                await shells.ExecuteAsync(new AgentShellCommandRequest(
                    scope, "bash", ["-c", "printf 'PARTIAL_LINE_ALPHA\\nPARTIAL_LINE_BETA\\n'; sleep 10"], null, tempRoot, true, 15, false, false), stopCts.Token);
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
                scope, "printf", ["alive"], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(rAfterCancel.IsSuccess && rAfterCancel.Output == "alive", $"shell must remain usable after Ctrl+C: {rAfterCancel.Output}");

            // 5) 非阻塞后台分离 + send_input 交互输入 + 主对话槽位立即可用。
            var rBg = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "bash", ["-c", "read -r ans; printf 'GOT:%s\\n' \"$ans\""], null, tempRoot,
                WaitForExit: false, TimeoutSeconds: 15, ResetSession: false, BackgroundOnTimeout: false), CancellationToken.None);
            AssertTrue(rBg.IsSuccess && rBg.Backgrounded && !string.IsNullOrWhiteSpace(rBg.JobId),
                $"waitForExit=false should detach to background job: {rBg.Message}");

            // 主会话槽位立即释放，可并发跑新命令而不被后台 read 阻塞。
            var rParallel = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "printf", ["unblocked"], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(rParallel.IsSuccess && rParallel.Output == "unblocked", "conversation slot must be unblocked after background detach");

            var sent = await bgJobs.SendInputAsync(rBg.JobId!, "hello_pty\n", CancellationToken.None, "conv-pty-1");
            AssertTrue(sent.Accepted, $"send_input failed: {sent.Message}");
            var finishedBg = await bgJobs.WaitForJobAsync(rBg.JobId!, TimeSpan.FromSeconds(5), CancellationToken.None, "conv-pty-1");
            AssertTrue(finishedBg is { State: BackgroundJobState.Succeeded } && finishedBg.OutputTail.Contains("GOT:hello_pty", StringComparison.Ordinal),
                $"interactive background job failed: state={finishedBg?.State}, tail={finishedBg?.OutputTail}");

            // 6) 超时自动转后台（backgroundOnTimeout=true）+ stop 终止并保留局部输出。
            var rBgTimeout = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, "bash", ["-c", "printf 'BG_PARTIAL_OUT\\n'; sleep 30"], null, tempRoot,
                WaitForExit: true, TimeoutSeconds: 1, ResetSession: false, BackgroundOnTimeout: true), CancellationToken.None);
            AssertTrue(rBgTimeout.IsSuccess && rBgTimeout.Backgrounded && rBgTimeout.TimedOut && !string.IsNullOrWhiteSpace(rBgTimeout.JobId),
                $"backgroundOnTimeout should detach running job: {rBgTimeout.Message}");
            AssertTrue(await bgJobs.StopJobAsync(rBgTimeout.JobId!, "conv-pty-1"), "stop timed-out background job should succeed");
            var stoppedBg = await bgJobs.WaitForJobAsync(rBgTimeout.JobId!, TimeSpan.FromSeconds(5), CancellationToken.None, "conv-pty-1");
            AssertTrue(stoppedBg is { State: BackgroundJobState.Cancelled }
                       && stoppedBg.Summary.Contains("BG_PARTIAL_OUT", StringComparison.Ordinal)
                       && stoppedBg.OutputTail.Contains("BG_PARTIAL_OUT", StringComparison.Ordinal),
                $"stopped background shell must retain Cancelled state and partial output, got: state={stoppedBg?.State}, summary={stoppedBg?.Summary}, tail={stoppedBg?.OutputTail}");

            // 7) 子代理一次性隔离作用域与销毁后零残留进程校验。
            var subScope = AgentShellSessionService.SubAgentScopeKey(Guid.NewGuid().ToString("N"));
            var subPidRes = await shells.ExecuteAsync(new AgentShellCommandRequest(
                subScope, "bash", ["-c", "echo $$"], null, tempRoot, true, 15, false, false), CancellationToken.None);
            AssertTrue(subPidRes.IsSuccess && subPidRes.ProcessId > 0, "sub-agent PTY should execute");
            var shellPid = subPidRes.ProcessId;
            await shells.DisposeScopeAsync(subScope);
            AssertTrue(shells.GetCurrentWorkingDirectory(subScope) is null, "disposed sub-agent scope must clear cwd");
            await Task.Delay(150);
            AssertTrue(!IsProcessAlive(shellPid), $"sub-agent PTY shell process PID={shellPid} must exit after DisposeScopeAsync");

            // 8) CliFunctions 保留一等替代命令改派（cat -> read_system_file）并透传 cwd。
            var sessions = new StubSessionAccessor();
            var cliConfig = new StubConfigService(new AppConfig());
            var cli = new CliFunctions(shells, cliConfig, Log.Logger, sessions);
            using (sessions.Enter("conv-pty-1"))
            {
                var catRes = await cli.ExecuteTerminalCommandAsync("cat", ["foo.txt"]);
                AssertTrue(!catRes.Success && catRes.Message.Contains("read_system_file", StringComparison.Ordinal),
                    "CliFunctions must retain CommandReplacements refusal for cat");

                var pwdRes = await cli.ExecuteTerminalCommandAsync("pwd");
                AssertTrue(pwdRes.Success, $"CliFunctions pwd failed: {pwdRes.Message}");
                using var doc = JsonDocument.Parse(pwdRes.SerializeRaw());
                var cwdProp = doc.RootElement.GetProperty("data").GetProperty("cwd").GetString();
                AssertTrue(!string.IsNullOrWhiteSpace(cwdProp), "CliFunctions result must expose cwd");

                // 9) CliFunctions 在用户中断时保留局部 stdout 与 partialProgress=true。
                using var cliStopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
                using (Athena.UI.Services.SubAgents.ToolExecutionContext.Enter(cliStopCts.Token))
                {
                    var cancelledCli = await cli.ExecuteTerminalCommandAsync("bash", ["-c", "printf 'CLI_PARTIAL_PROOF\\n'; sleep 10"]);
                    var rawCli = cancelledCli.SerializeRaw();
                    AssertTrue(!cancelledCli.Success
                               && rawCli.Contains("\"partialProgress\":true", StringComparison.Ordinal)
                               && rawCli.Contains("CLI_PARTIAL_PROOF", StringComparison.Ordinal),
                        $"CliFunctions must preserve partial stdout when interrupted by user, got: {rawCli}");
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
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
}
