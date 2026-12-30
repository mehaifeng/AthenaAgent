#pragma warning disable CA2000 // Headless test harness transfers service lifetimes to ServiceProvider and disposes explicitly in finally.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Shell;
using Athena.UI.Services.SubAgents;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using OpenAI.Chat;
using Serilog;

/// <summary>
/// Agent Loop V2 生产 DI 端到端无头校验（ATHENA_HEADLESS_ONLY=agent-loop）：
/// 1. 实测统一工具目录开启前后主对话声明工具数与序列化 JSON Schema 字节/字符数（全开与默认配置双口径）；
/// 2. 校验 search_tools → get_tool_schema（批量）→ invoke_tool 透明解包与 ToolCallDisplay 友好标签；
/// 3. 校验 Automatic 模式下并发模型评审（rendezvous 实证）+ 零本地绕过 + ApprovalQueueViewModel 严格提交序弹窗；
/// 4. 校验 IAgentShellSessionService 与 ToolApprovalService 在真实 DI 下的 live cwd 风险联动。
/// </summary>
internal static class AgentLoopHeadlessTests
{
    public static void Run()
    {
        Pump(VerifyToolCatalogMetricsAndUnwrappingAsync(), "catalog metrics & invoke_tool unwrapping");
        Pump(VerifyAutomaticConcurrentAdjudicationWithRealApprovalQueueAsync(), "Automatic concurrent adjudication with ordered ApprovalQueueViewModel");
        Pump(VerifyShellSessionLiveCwdApprovalWiringAsync(), "persistent PTY live cwd approval wiring");
        Pump(VerifyBackgroundJobBarVisibilityAndStopKillsAllJobsAsync(), "background job bar UI visibility and Stop terminates all background jobs");
        Console.WriteLine("[PASS] agent-loop v2 headless: catalog schema reduction metrics, structured modify_system_file, invoke_tool unwrapping/display, concurrent Automatic adjudication, live PTY cwd approval wiring, and background job UI + Stop termination");
    }

    private static void Pump(Task task, string label, int timeoutMs = 30_000)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (task.IsCompleted) break;
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"AgentLoopHeadlessTests timed out after {timeoutMs}ms while running: {label}");
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    private static async Task VerifyToolCatalogMetricsAndUnwrappingAsync()
    {
        var root = CreateTempRoot("catalog");
        try
        {
            var defaultConfig = new AppConfig();
            await using var defaultSp = BuildProvider(root, defaultConfig, out _, out _);
            var defaultReg = defaultSp.GetRequiredService<IFunctionRegistry>();
            var defaultCore = defaultReg.GetToolDefinitions().Cast<ChatTool>().ToArray();
            var defaultAll = defaultReg.GetAllAvailableToolDefinitions().Cast<ChatTool>().ToArray();
            var (defCoreChars, defCoreBytes) = MeasureToolDeclarations(defaultCore);
            var (defAllChars, defAllBytes) = MeasureToolDeclarations(defaultAll);

            // 全功能开关打开（模拟最重工具前缀，与历史全量声明对比）
            var fullConfig = new AppConfig
            {
                PtcEnabled = true,
                ImageGenerationEnabled = true,
                WebSearchEnabled = true,
                EnableSubAgents = true,
                DocumentParserEnabled = true,
                EnableMcp = true,
                EnableSkills = true,
                OfficeToolsMode = OfficeToolsMode.Always,
                ToolApprovalMode = ToolApprovalMode.Off
            };
            if (root.StartsWith("/var/", StringComparison.Ordinal))
            {
                fullConfig.FileSystemPolicy.Platforms.Linux.ReadAccess.BlockedDirectories.Remove("/var");
                fullConfig.FileSystemPolicy.Platforms.Linux.WriteAccess.BlockedDirectories.Remove("/var");
            }
            if (OperatingSystem.IsMacOS())
            {
                fullConfig.FileSystemPolicy.Platforms.MacOS.ReadAccess.BlockedDirectories.Remove("/private/var");
                fullConfig.FileSystemPolicy.Platforms.MacOS.WriteAccess.BlockedDirectories.Remove("/private");
            }
            await using var fullSp = BuildProvider(root, fullConfig, out var sessions, out _);
            var reg = fullSp.GetRequiredService<IFunctionRegistry>();
            var core = reg.GetToolDefinitions().Cast<ChatTool>().ToArray();
            var all = reg.GetAllAvailableToolDefinitions().Cast<ChatTool>().ToArray();
            var (fullCoreChars, fullCoreBytes) = MeasureToolDeclarations(core);
            var (fullAllChars, fullAllBytes) = MeasureToolDeclarations(all);

            var reductionPct = (1.0 - (double)fullCoreBytes / fullAllBytes) * 100.0;
            var defReductionPct = (1.0 - (double)defCoreBytes / defAllBytes) * 100.0;
            Console.WriteLine(
                $"[METRIC] agent-loop catalog (default flags): core={defaultCore.Length} tools ({defCoreChars} chars / {defCoreBytes} UTF-8 bytes) vs all={defaultAll.Length} tools ({defAllChars} chars / {defAllBytes} UTF-8 bytes), reduction={defReductionPct:F1}%");
            Console.WriteLine(
                $"[METRIC] agent-loop catalog (all enabled flags): core={core.Length} tools ({fullCoreChars} chars / {fullCoreBytes} UTF-8 bytes) vs all={all.Length} tools ({fullAllChars} chars / {fullAllBytes} UTF-8 bytes), reduction={reductionPct:F1}%");

            Check(core.Length == 21, $"expected 21 core tools when all flags enabled, got {core.Length}: {string.Join(", ", core.Select(t => t.FunctionName))}");
            Check(all.Length >= 53, $"expected >= 53 total registered tools, got {all.Length}");
            Check(fullCoreBytes < fullAllBytes * 0.5, $"expected >50% schema byte reduction, got {reductionPct:F1}%");

            // Schema 契约澄清校验（write_system_file 自动建目录、dispatch_subagents 顶层 background、execute_terminal_command isDaemon）。
            var writeTool = core.First(t => t.FunctionName == "write_system_file");
            Check(writeTool.FunctionDescription.Contains("Parent directories are created automatically", StringComparison.Ordinal),
                "write_system_file description must state parent directories are created automatically");
            var subTool = core.First(t => t.FunctionName == "dispatch_subagents");
            Check(subTool.FunctionDescription.Contains("top-level background=true", StringComparison.OrdinalIgnoreCase)
                  && subTool.FunctionParameters.ToString().Contains("TOP-LEVEL boolean", StringComparison.Ordinal),
                "dispatch_subagents schema must clarify top-level background parameter");
            var termTool = core.First(t => t.FunctionName == "execute_terminal_command");
            Check(termTool.FunctionParameters.ToString().Contains("\"isDaemon\"", StringComparison.Ordinal),
                "execute_terminal_command schema must expose isDaemon boolean parameter");
            var modTool = core.First(t => t.FunctionName == "modify_system_file");
            var modSchemaText = modTool.FunctionParameters.ToString();
            Check(modSchemaText.Contains("\"oldString\"", StringComparison.Ordinal)
                  && modSchemaText.Contains("\"newString\"", StringComparison.Ordinal)
                  && modSchemaText.Contains("\"edits\"", StringComparison.Ordinal)
                  && !modSchemaText.Contains("\"diffContent\"", StringComparison.Ordinal),
                $"modify_system_file must use structured JSON schema without diffContent, got: {modSchemaText}");

            // 验证 structured modify_system_file 真实执行：单处 snake_case 兼容 + 批量 edits[] 原子编辑 + CRLF/BOM 保真。
            var editFile = Path.Combine(root, "sample_crlf.txt");
            var bomPrefix = new byte[] { 0xEF, 0xBB, 0xBF };
            var initialBytes = bomPrefix.Concat(Encoding.UTF8.GetBytes("alpha = 1\r\nbeta = 2\r\ngamma = 3\r\n")).ToArray();
            await File.WriteAllBytesAsync(editFile, initialBytes);
            using (var convEdit = sessions.Enter("conv-hl-edit"))
            using (var apprEdit = ToolApprovalContext.EnterInteractive("edit sample file", root))
            using (var tokEdit = ToolExecutionContext.Enter(CancellationToken.None))
            {
                var singleRes = await reg.ExecuteAsync("modify_system_file",
                    JsonSerializer.Serialize(new { path = editFile, old_string = "alpha = 1", new_string = "alpha = 10" }));
                Check(singleRes.Success, $"structured single modify_system_file (snake_case) failed: {singleRes.Message}");

                var batchRes = await reg.ExecuteAsync("modify_system_file",
                    JsonSerializer.Serialize(new
                    {
                        path = editFile,
                        edits = new object[]
                        {
                            new { old_string = "beta = 2", new_string = "beta = 20" },
                            new { oldString = "gamma = 3", newString = "gamma = 30" }
                        }
                    }));
                Check(batchRes.Success, $"structured batch modify_system_file failed: {batchRes.Message}");

                var badMix = await reg.ExecuteAsync("modify_system_file",
                    JsonSerializer.Serialize(new { path = editFile, oldString = "a", newString = "b", edits = new[] { new { oldString = "a", newString = "b" } } }));
                Check(!badMix.Success, "mixing oldString/newString and edits must be rejected by schema");
            }
            var finalBytes = await File.ReadAllBytesAsync(editFile);
            Check(finalBytes.Length >= 3 && finalBytes[0] == 0xEF && finalBytes[1] == 0xBB && finalBytes[2] == 0xBF,
                "modify_system_file must preserve original UTF-8 BOM");
            var finalText = Encoding.UTF8.GetString(finalBytes, 3, finalBytes.Length - 3);
            Check(finalText == "alpha = 10\r\nbeta = 20\r\ngamma = 30\r\n",
                $"modify_system_file must preserve CRLF and apply all structured edits, got: {finalText.Replace("\r", "\\r").Replace("\n", "\\n")}");

            // 确定性排序：连续两次快照字节完全一致，保护前缀缓存。
            var coreAgain = reg.GetToolDefinitions().Cast<ChatTool>().ToArray();
            Check(core.Select(t => t.FunctionName).SequenceEqual(coreAgain.Select(t => t.FunctionName), StringComparer.Ordinal),
                "core tool declarations must stay deterministically ordered");
            var sorted = core.Select(t => t.FunctionName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Check(core.Select(t => t.FunctionName).SequenceEqual(sorted, StringComparer.Ordinal),
                "core tool declarations must be sorted ordinally by name");

            // search_tools → get_tool_schema（批量）→ invoke_tool 真实解包调用 view_self_configuration（只读）。
            using var conv = sessions.Enter("conv-hl-catalog");
            using var approval = ToolApprovalContext.EnterInteractive("inspect config and spreadsheets", root);
            using var tok = ToolExecutionContext.Enter(CancellationToken.None);

            var searchRes = await reg.ExecuteAsync("search_tools", """{"category":"office","limit":20}""");
            Check(searchRes.Success && searchRes.SerializeRaw().Contains("inspect_spreadsheet", StringComparison.Ordinal),
                "search_tools(category=office) should surface inspect_spreadsheet");

            var schemaRes = await reg.ExecuteAsync("get_tool_schema", """{"names":["inspect_spreadsheet","view_self_configuration"]}""");
            Check(schemaRes.Success
                  && schemaRes.SerializeRaw().Contains("inspect_spreadsheet", StringComparison.Ordinal)
                  && schemaRes.SerializeRaw().Contains("view_self_configuration", StringComparison.Ordinal),
                "batch get_tool_schema must return both requested deferred schemas");

            var invokeRes = await reg.ExecuteAsync("invoke_tool", """{"name":"view_self_configuration","arguments":{}}""");
            Check(invokeRes.Success, $"invoke_tool unwrap for view_self_configuration failed: {invokeRes.Message}");

            // ToolCallDisplay 卡片摘要应透明显示内部目标工具，而不是裸 "invoke_tool"。
            var summary = ToolCallDisplay.Summarize(
                "invoke_tool",
                """{"name":"inspect_spreadsheet","arguments":{"path":"report.xlsx"}}""");
            Check(!summary.Contains("invoke_tool", StringComparison.OrdinalIgnoreCase),
                $"ToolCallDisplay should unwrap invoke_tool label, got: {summary}");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static async Task VerifyAutomaticConcurrentAdjudicationWithRealApprovalQueueAsync()
    {
        var root = CreateTempRoot("auto-queue");
        try
        {
            var file0 = Path.Combine(root, "f0.txt");
            var file1 = Path.Combine(root, "f1.txt");
            var file2 = Path.Combine(root, "f2.txt");
            File.WriteAllText(file0, "zero");
            File.WriteAllText(file1, "one");
            File.WriteAllText(file2, "two");

            var config = new AppConfig
            {
                ToolApprovalMode = ToolApprovalMode.Automatic,
                MaxParallelToolCalls = 4
            };

            var judgeInFlight = 0;
            var maxJudgeInFlight = 0;
            var allThreeInJudge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseF0Judge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var evaluator = new StubJudge(async (req, ct) =>
            {
                var cur = Interlocked.Increment(ref judgeInFlight);
                UpdateMax(ref maxJudgeInFlight, cur);
                if (cur >= 3) allThreeInJudge.TrySetResult();
                await allThreeInJudge.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                try
                {
                    if (req.ArgumentsJson!.Contains("f0.txt", StringComparison.Ordinal))
                    {
                        await releaseF0Judge.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        return ToolApprovalDecision.AskUser("need confirm f0");
                    }
                    if (req.ArgumentsJson!.Contains("f1.txt", StringComparison.Ordinal))
                    {
                        return ToolApprovalDecision.AllowOnce("f1 ok");
                    }
                    // f2 最早返回 AskUser，必须等待 f0 先弹出并解决！
                    return ToolApprovalDecision.AskUser("need confirm f2");
                }
                finally
                {
                    Interlocked.Decrement(ref judgeInFlight);
                }
            });

            await using var sp = BuildProvider(root, config, out var sessions, out var queueVm, evaluator);
            var reg = sp.GetRequiredService<IFunctionRegistry>();
            var promptOrder = new ConcurrentQueue<string>();

            using var gate = new OrderedApprovalPromptGate(maxParallel: 4, startStreamReleased: true);
            var b0 = gate.GetSlot(0);
            var b1 = gate.GetSlot(1);
            var b2 = gate.GetSlot(2);

            Task<FunctionResult> RunOne(string path, IApprovalPromptBarrier barrier) => Task.Run(async () =>
            {
                using var c = sessions.Enter("conv-auto");
                using var a = ToolApprovalContext.EnterInteractive("read three files", root);
                using var b = ToolApprovalContext.EnterPromptBarrier(barrier);
                using var t = ToolExecutionContext.Enter(CancellationToken.None);
                return await reg.ExecuteAsync("read_system_file", JsonSerializer.Serialize(new { path }));
            });

            var t0 = RunOne(file0, b0);
            var t1 = RunOne(file1, b1);
            var t2 = RunOne(file2, b2);

            // 等待全部 3 个只读调用同时进入 AI 审批模型（真实并发 rendezvous，非猜测毫秒）。
            await allThreeInJudge.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(maxJudgeInFlight == 3, $"expected all 3 Automatic judges concurrent, got peak={maxJudgeInFlight}");

            // f1 自动放行完成；f2 虽已返回 AskUser，但因 f0 仍在评审，ApprovalQueueViewModel 必须为空！
            var r1 = await t1.WaitAsync(TimeSpan.FromSeconds(5));
            Check(r1.Success, "f1 allowed by Automatic judge should complete immediately");
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Check(queueVm.Pending.Count == 0, $"f2 must NOT prompt before f0 resolves (Pending.Count={queueVm.Pending.Count})");

            // 放行 f0 评审 → ApprovalQueueViewModel 必须先出现 f0，批准后再出现 f2。
            releaseF0Judge.TrySetResult();

            await WaitForUiConditionAsync(() => queueVm.Pending.Count > 0, TimeSpan.FromSeconds(5));
            var firstItem = queueVm.Pending[0];
            promptOrder.Enqueue(firstItem.Request.ArgumentsJson!.Contains("f0.txt", StringComparison.Ordinal) ? "f0" : "other");
            firstItem.AllowOnceCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            await WaitForUiConditionAsync(() => queueVm.Pending.Count > 0 && queueVm.Pending[0] != firstItem, TimeSpan.FromSeconds(5));
            var secondItem = queueVm.Pending[0];
            promptOrder.Enqueue(secondItem.Request.ArgumentsJson!.Contains("f2.txt", StringComparison.Ordinal) ? "f2" : "other");
            secondItem.AllowOnceCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            var r0 = await t0.WaitAsync(TimeSpan.FromSeconds(5));
            var r2 = await t2.WaitAsync(TimeSpan.FromSeconds(5));
            Check(r0.Success && r2.Success, "both approved calls should succeed");
            Check(string.Join("->", promptOrder) == "f0->f2",
                $"ApprovalQueueViewModel must receive deferred popups in exact submission order f0->f2, got {string.Join("->", promptOrder)}");
            Console.WriteLine($"[METRIC] agent-loop automatic approval: peakConcurrentJudges={maxJudgeInFlight}/3, popupOrder={string.Join("->", promptOrder)}");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static async Task VerifyShellSessionLiveCwdApprovalWiringAsync()
    {
        if (!OperatingSystem.IsLinux()) return;

        var root = CreateTempRoot("shell-di");
        var fakeSensitiveDir = Path.Combine(root, "secret-dir");
        Directory.CreateDirectory(fakeSensitiveDir);
        try
        {
            var config = new AppConfig
            {
                ToolApprovalMode = ToolApprovalMode.Balanced,
                SubAgentsInheritApproval = false
            };
            config.FileSystemPolicy.Platforms.Linux.ReadAccess.BlockedDirectories.Add(fakeSensitiveDir);

            await using var sp = BuildProvider(root, config, out var sessions, out _);
            var shells = sp.GetRequiredService<IAgentShellSessionService>();
            var approval = sp.GetRequiredService<IToolApprovalService>();
            var scope = AgentShellSessionService.ConversationScopeKey("conv-di-shell");

            var cd = await shells.ExecuteAsync(new AgentShellCommandRequest(
                scope, $"cd {ShellCommandFraming.QuotePosix(fakeSensitiveDir)}", null, root, true, 15, false, false), CancellationToken.None);
            Check(cd.IsSuccess, $"DI shell cd failed: {cd.Output} {cd.Message}");
            Check(shells.GetCurrentWorkingDirectory(scope) == Path.GetFullPath(fakeSensitiveDir), "DI shell cwd mismatch");

            // 未传 workingDirectory 时，ToolApprovalService 必须读取 live shell cwd 并把 head 升格为 Sensitive（NonInteractive 下因不继承审批而被拒）。
            using var conv = sessions.Enter("conv-di-shell");
            using var mode = ToolApprovalContext.EnterNonInteractive("check file");
            var decision = await approval.EvaluateAsync("execute_terminal_command", """{"command":"head token.txt"}""", CancellationToken.None);
            Check(!decision.Approved, "head inside persistent shell's blacklisted cwd MUST NOT auto-allow as ReadOnly in Balanced mode");

            // 新终端契约完整替代旧 arguments[]（不再共存），read_system_file 支持仅传 endLine，且 TUN Fake-IP 识别准确。
            var registry = sp.GetRequiredService<IFunctionRegistry>();
            var legacyArgRes = await registry.ExecuteAsync("execute_terminal_command", """{"command":"pwd","arguments":[]}""");
            Check(!legacyArgRes.Success && legacyArgRes.ErrorCode == "schema_invalid",
                $"legacy arguments[] field must be rejected with schema_invalid, got ok={legacyArgRes.Success} code={legacyArgRes.ErrorCode}");

            var samplePath = Path.Combine(root, "lines.txt");
            await File.WriteAllTextAsync(samplePath, "lineA\nlineB\nlineC\n");
            var endOnlyRes = await registry.ExecuteAsync("read_system_file", JsonSerializer.Serialize(new { path = samplePath, endLine = 2 }));
            Check(endOnlyRes.Success && endOnlyRes.SerializeRaw().Contains("1 | lineA", StringComparison.Ordinal)
                  && !endOnlyRes.SerializeRaw().Contains("3 | lineC", StringComparison.Ordinal),
                $"read_system_file with endLine-only must default startLine=1, got: {endOnlyRes.SerializeRaw()}");

            Check(Athena.UI.Services.Functions.WebFetchFunctions.IsTunFakeIp(System.Net.IPAddress.Parse("198.18.1.202")),
                "198.18.1.202 must be recognized as TUN Fake-IP");
            Check(!Athena.UI.Services.Functions.WebFetchFunctions.IsTunFakeIp(System.Net.IPAddress.Parse("127.0.0.1"))
                  && !Athena.UI.Services.Functions.WebFetchFunctions.IsTunFakeIp(System.Net.IPAddress.Parse("169.254.169.254")),
                "loopback and cloud metadata must never be treated as TUN Fake-IP");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static ServiceProvider BuildProvider(
        string root,
        AppConfig config,
        out ConversationSessionAccessor sessions,
        out ApprovalQueueViewModel queueVm,
        IAiToolApprovalEvaluator? evaluator = null)
    {
        var paths = new TempPaths(root);
        var cfg = new StaticConfig(config, paths.GetConfigFilePath());
        sessions = new ConversationSessionAccessor();
        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
        configure.Invoke(null, [services]);
        services.AddSingleton<IConfigService>(cfg);
        services.AddSingleton<IPlatformPathService>(paths);
        services.AddSingleton<IConversationSessionAccessor>(sessions);
        services.AddSingleton<IKnowledgeBaseService>(_ => new KnowledgeBaseService(Log.Logger, platformPathService: paths));
        services.AddSingleton<ISystemNotificationService>(new RecordingNotificationService());
        if (evaluator != null)
            services.AddSingleton(evaluator);
        var sp = services.BuildServiceProvider();
        queueVm = sp.GetRequiredService<ApprovalQueueViewModel>();
        return sp;
    }

    private static (int Chars, int Utf8Bytes) MeasureToolDeclarations(IReadOnlyList<ChatTool> tools)
    {
        var payload = tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.FunctionName,
                description = t.FunctionDescription,
                parameters = JsonSerializer.Deserialize<JsonElement>(t.FunctionParameters.ToString())
            }
        }).ToArray();
        var json = JsonSerializer.Serialize(payload);
        return (json.Length, Encoding.UTF8.GetByteCount(json));
    }

    private static async Task VerifyBackgroundJobBarVisibilityAndStopKillsAllJobsAsync()
    {
        var root = CreateTempRoot("bg-bar");
        try
        {
            await using var bgJobs = new Athena.UI.Services.BackgroundJobs.BackgroundJobService(Log.Logger);
            var streamWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var chat = new BackgroundWaitTestChatService(streamWaiting);
            var localization = new LocalizationService();
            var vm = new MainConversationViewModel(
                chat,
                new StaticConfig(new AppConfig(), Path.Combine(root, "config.json")),
                new HeadlessPromptService(),
                null,
                new TokenService(),
                localization,
                backgroundJobService: bgJobs);

            var view = new MainConversationView { DataContext = vm };
            var window = new Window { Width = 1000, Height = 720, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            try
            {
                var convId = vm.ConversationId;
                var bar = view.FindControl<BackgroundJobBarView>("InlineBackgroundJobBar")
                          ?? throw new InvalidOperationException("InlineBackgroundJobBar not found in MainConversationView.");
                var header = bar.FindControl<TextBlock>("BackgroundJobHeaderText")
                             ?? throw new InvalidOperationException("BackgroundJobHeaderText not found.");

                Check(!vm.BackgroundJobs.HasActiveJobs && !bar.IsVisible, "background job bar must stay hidden when no jobs run");

                var normalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var daemonGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var otherGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var normalCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var daemonCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                bgJobs.StartJob(convId, BackgroundJobKind.ShellCommand, "dotnet test full-suite", async (_, ct) =>
                {
                    try { await normalGate.Task.WaitAsync(ct); return new BackgroundJobCompletion(BackgroundJobState.Succeeded, "ok", 0); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { normalCancelled.TrySetResult(); throw; }
                }, isDaemon: false);

                bgJobs.StartJob(convId, BackgroundJobKind.ShellCommand, "vite dev server", async (_, ct) =>
                {
                    try { await daemonGate.Task.WaitAsync(ct); return new BackgroundJobCompletion(BackgroundJobState.Succeeded, "ok", 0); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { daemonCancelled.TrySetResult(); throw; }
                }, isDaemon: true);

                var otherJob = bgJobs.StartJob("conv-unrelated", BackgroundJobKind.ShellCommand, "other-session-job", async (_, ct) =>
                {
                    await otherGate.Task.WaitAsync(ct);
                    return new BackgroundJobCompletion(BackgroundJobState.Succeeded, "ok", 0);
                }, isDaemon: false);

                await WaitForUiConditionAsync(() => vm.BackgroundJobs.ActiveJobs.Count == 2 && bar.IsVisible, TimeSpan.FromSeconds(3));
                Check(vm.BackgroundJobs.ShowStopAllButton, "header Stop All button should appear when >= 2 background jobs run");

                // 发起一轮流式对话并模拟进入 background_job_wait：状态条文案应切至等待唤醒提示。
                vm.InputText = "run checks";
                var sendTask = vm.SendMessageCommand.ExecuteAsync(null);
                await streamWaiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await WaitForUiConditionAsync(
                    () => vm.IsSending && vm.BackgroundJobs.IsWaitingForWakeup && !string.IsNullOrWhiteSpace(header.Text),
                    TimeSpan.FromSeconds(3));

                // 点击主停止按钮：应立即结束本轮并终止当前会话的一切后台任务（含常驻服务），且不影响其他会话。
                vm.StopResponseCommand.Execute(null);
                await Task.WhenAll(
                    normalCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)),
                    daemonCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)),
                    sendTask.WaitAsync(TimeSpan.FromSeconds(5)));

                await WaitForUiConditionAsync(
                    () => !vm.IsSending && !vm.BackgroundJobs.HasActiveJobs && !vm.BackgroundJobs.IsWaitingForWakeup && !bar.IsVisible,
                    TimeSpan.FromSeconds(3));
                Check(bgJobs.ListJobs(convId).All(j => j.IsTerminal), "all background jobs for stopped conversation must terminate");
                Check(bgJobs.GetJob(otherJob.JobId, "conv-unrelated")?.State == BackgroundJobState.Running,
                    "stopping one conversation must not terminate another conversation's background job");

                await bgJobs.StopConversationJobsAsync("conv-unrelated");
            }
            finally
            {
                window.Close();
                vm.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private sealed class BackgroundWaitTestChatService(TaskCompletionSource waitEntered) : HeadlessChatService
    {
        public override async IAsyncEnumerable<string> StreamMessageAsync(
            string userMessage,
            ConversationContext context,
            IReadOnlyList<ChatAttachment>? attachments = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
            Action<Athena.UI.Models.ChatMessage>? onMessageAdded = null,
            Action<TokenUsageSnapshot>? onUsageReported = null,
            Action<string>? onToolCallArgumentsStreaming = null,
            Action<string>? onReasoningDelta = null,
            bool addToContext = true,
            Func<CompressionTransition, CancellationToken, Task<CompressionCommitResult>>? onCompressionTransition = null,
            Action<string>? onContextWarning = null,
            Action<ContextAnchorRecord>? onAnchorObserved = null,
            Action<CompressionProgress>? onCompressionProgress = null,
            CancellationToken skipCompressionToken = default,
            Action<ChatTurnFailure>? onProviderError = null,
            Action<ProviderRetryNotice>? onProviderRetry = null,
            Action<IReadOnlyList<string>>? onToolResultsCleared = null,
            Action<PtcProgress>? onPtcProgress = null,
            Athena.UI.Services.ExecutionTimeline.ExecutionTimelineCollector? executionTimeline = null,
            ChatTurnSteerHooks? steerHooks = null,
            Action<bool>? onBackgroundJobWaitChanged = null)
        {
            yield return "Final summary emitted; waiting for background job.";
            onBackgroundJobWaitChanged?.Invoke(true);
            waitEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                onBackgroundJobWaitChanged?.Invoke(false);
            }
        }
    }

    private static async Task WaitForUiConditionAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        if (!predicate())
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F1}s waiting for UI condition.");
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < candidate)
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current) break;
        }
    }

    private static string CreateTempRoot(string tag)
    {
        var tempBase = OperatingSystem.IsMacOS() ? "/tmp" : Path.GetTempPath();
        var dir = Path.Combine(tempBase, $"athena-hl-loop-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("AgentLoopHeadlessTests failed: " + message);
    }

    private sealed class StubJudge(Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>> fn) : IAiToolApprovalEvaluator
    {
        public Task<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class StaticConfig(AppConfig config, string path) : IConfigService
    {
        public event EventHandler<AppConfig> ConfigChanged { add { } remove { } }
        public string ConfigFilePath => path;
        public AppConfig Load() => config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(config);
        public void Save(AppConfig updated) { }
        public Task SaveAsync(AppConfig updated) => Task.CompletedTask;
    }

    private sealed class TempPaths(string root) : IPlatformPathService
    {
        public string GetAppDataDirectory() => root;
        public string GetConfigFilePath() => Path.Combine(root, "config.json");
        public string GetLogDirectory() => Path.Combine(root, "logs");
        public string GetKnowledgeBaseDirectory() => Path.Combine(root, "knowledge");
        public string GetHistoryDirectory() => Path.Combine(root, "history");
        public string GetPendingArchiveDirectory() => Path.Combine(root, "pending-archive");
        public string GetAttachmentDirectory() => Path.Combine(root, "attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(root, "images");
        public string GetCronTasksFilePath() => Path.Combine(root, "cron.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(root, "scheduled.json");
        public string GetVectorStoreFilePath() => Path.Combine(root, "vectors.db");
        public string GetWorkspacesDirectory() => Path.Combine(root, "workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(root, "workspaces", workspaceId, "knowledge");
    }
}
