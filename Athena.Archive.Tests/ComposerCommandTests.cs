using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.Models.Mcp;
using Athena.UI.Models.Skills;
using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Serilog;

partial class Program
{
    static Task TestComposerTriggerScannerAndFuzzyMatcherAsync()
    {
        // 1) 行首 / 与空白后 / 均正确识别
        var rootSlash = ComposerTriggerScanner.Scan("/", 1);
        AssertTrue(rootSlash is { Kind: ComposerTriggerKind.Slash, Query: "", StartIndex: 0, Length: 1 },
            "行首 '/' 应命中 Slash 触发");

        var afterSpace = ComposerTriggerScanner.Scan("请用 /pl", 6);
        AssertTrue(afterSpace is { Kind: ComposerTriggerKind.Slash, Query: "pl", StartIndex: 3, Length: 3 },
            "空白后 '/pl' 应命中 Slash 触发");

        // 2) URL、绝对路径、双斜杠注释与邮箱不得误触发
        AssertTrue(ComposerTriggerScanner.Scan("https://example.com/api", 23) is null, "URL 中的 '/' 不得误触发");
        AssertTrue(ComposerTriggerScanner.Scan("/usr/local/bin", 14) is null, "多段路径 '/usr/local/bin' 不得误触发");
        AssertTrue(ComposerTriggerScanner.Scan("// comment", 2) is null, "双斜杠注释不得误触发");
        AssertTrue(ComposerTriggerScanner.Scan("alice@example.com", 17) is null, "邮箱中的 '@' 不得误触发");

        // 3) @ 与 $ 边界正确识别
        var atFile = ComposerTriggerScanner.Scan("检查 @Views/Main", 14);
        AssertTrue(atFile is { Kind: ComposerTriggerKind.At, Query: "Views/Main", StartIndex: 3, Length: 11 },
            "空白后 '@Views/Main' 应命中 At 触发");

        var dollarSkill = ComposerTriggerScanner.Scan("用 $pp", 5);
        AssertTrue(dollarSkill is { Kind: ComposerTriggerKind.Dollar, Query: "pp", StartIndex: 2, Length: 3 },
            "空白后 '$pp' 应命中 Dollar 触发");

        // 4) 二级参数补全上下文（含别名归一化）
        var modelArg = ComposerTriggerScanner.Scan("/model clau", 11);
        AssertTrue(modelArg is { Kind: ComposerTriggerKind.Slash, ArgumentCommandId: "model", Query: "clau", StartIndex: 7, Length: 4 },
            "'/model clau' 应识别为 model 参数补全");

        var permArg = ComposerTriggerScanner.Scan("/permissions st", 15);
        AssertTrue(permArg is { ArgumentCommandId: "approval", Query: "st" },
            "'/permissions' 别名应归一化为 approval 参数补全");

        var ctxArg = ComposerTriggerScanner.Scan("/context ra", 11);
        AssertTrue(ctxArg is { ArgumentCommandId: "inspector", Query: "ra" },
            "'/context' 别名应归一化为 inspector 参数补全");

        // 5) 模糊匹配排序：精确 > 前缀 > basename 前缀 > 子序列
        var exact = ComposerFuzzyMatcher.Score("plan", "plan");
        var prefix = ComposerFuzzyMatcher.Score("plan", "planner");
        var subseq = ComposerFuzzyMatcher.Score("plan", "p_l_a_n_x");
        var miss = ComposerFuzzyMatcher.Score("zzz", "plan");
        AssertTrue(exact > prefix && prefix > subseq && subseq > 0 && miss < 0,
            $"模糊打分排序应严格递增：exact={exact}, prefix={prefix}, subseq={subseq}, miss={miss}");

        return Task.CompletedTask;
    }

    static async Task TestReadOnlyTurnHardGateAsync()
    {
        // 1) ToolRiskClassifier.IsAllowedInReadOnlyTurn 静态边界
        foreach (var allowed in new[] { "read_system_file", "search_in_directory", "list_system_directory", "recall_from_memory", "ask_user", "activate_skill", "read_skill_resource", "search_tools", "get_tool_schema", "execute_program", "inspect_presentation" })
        {
            AssertTrue(ToolRiskClassifier.IsAllowedInReadOnlyTurn(allowed), $"只读回合应允许只读工具 {allowed}");
        }
        AssertTrue(ToolRiskClassifier.IsAllowedInReadOnlyTurn("invoke_tool"), "声明期应允许 invoke_tool 以访问只读延迟工具");
        AssertTrue(ToolRiskClassifier.IsAllowedInReadOnlyTurn("invoke_tool", """{"name":"inspect_presentation","arguments":{"path":"a.pptx"}}"""),
            "执行期经 invoke_tool 调用只读内置工具应放行");
        AssertTrue(!ToolRiskClassifier.IsAllowedInReadOnlyTurn("invoke_tool", """{"name":"create_presentation","arguments":{"outputPath":"a.pptx"}}"""),
            "执行期经 invoke_tool 调用写入内置工具应硬拒绝");
        AssertTrue(!ToolRiskClassifier.IsAllowedInReadOnlyTurn("invoke_tool", """{"name":"mcp__gh__create_issue","arguments":{}}"""),
            "执行期经 invoke_tool 调用外部 MCP 工具应硬拒绝");
        AssertTrue(!ToolRiskClassifier.IsAllowedInReadOnlyTurn("invoke_tool", """{"name":"invoke_tool","arguments":{}}"""),
            "执行期经 invoke_tool 递归包装应硬拒绝");
        AssertTrue(ToolRiskClassifier.IsAllowedInReadOnlyTurn("get_document_outline", "{\"path\":\"/tmp/a.docx\"}"),
            "本地 docx 大纲提取应允许");
        AssertTrue(!ToolRiskClassifier.IsAllowedInReadOnlyTurn("get_document_outline", "{\"path\":\"/tmp/legacy.doc\"}"),
            "需远端上传的旧版 .doc 大纲提取在只读回合应拒绝");

        foreach (var denied in new[] { "write_system_file", "modify_system_file", "delete_system_file", "execute_terminal_command", "modify_self_configuration", "dispatch_subagents", "run_computer_task", "create_task", "create_new_memory", "create_presentation" })
        {
            AssertTrue(!ToolRiskClassifier.IsAllowedInReadOnlyTurn(denied, "{\"command\":\"ls\"}"),
                $"只读回合必须禁止工具 {denied}");
        }

        // 2) ToolApprovalService 在 Off / Balanced / Strict / Automatic 四种模式下均硬拒绝非只读调用
        var modes = new[] { ToolApprovalMode.Off, ToolApprovalMode.Balanced, ToolApprovalMode.Strict, ToolApprovalMode.Automatic };
        foreach (var mode in modes)
        {
            var cfg = new StubComposerConfigService(new AppConfig { ToolApprovalMode = mode });
            var evaluator = new AlwaysAllowComposerEvaluator();
            var approval = new ToolApprovalService(cfg, prompter: null, Log.Logger, aiEvaluator: evaluator);

            using (ToolApprovalContext.EnterInteractive("规划架构", "/tmp", isReadOnlyTurn: true))
            {
                var writeDec = await approval.EvaluateAsync("write_system_file", "{\"path\":\"/tmp/a.txt\",\"content\":\"x\"}", CancellationToken.None);
                AssertTrue(!writeDec.Approved, $"mode={mode} 只读回合必须硬拒绝 write_system_file");

                var termDec = await approval.EvaluateAsync("execute_terminal_command", "{\"command\":\"ls\"}", CancellationToken.None);
                AssertTrue(!termDec.Approved, $"mode={mode} 只读回合必须硬拒绝 execute_terminal_command（即便命令为 ls）");

                var mcpDec = await approval.EvaluateAsync("invoke_tool", "{\"name\":\"mcp__srv__x\",\"arguments\":{}}", CancellationToken.None);
                AssertTrue(!mcpDec.Approved, $"mode={mode} 只读回合必须硬拒绝经 invoke_tool 调用外部 MCP");

                var writeViaCatalog = await approval.EvaluateAsync("invoke_tool", "{\"name\":\"create_presentation\",\"arguments\":{}}", CancellationToken.None);
                AssertTrue(!writeViaCatalog.Approved, $"mode={mode} 只读回合必须硬拒绝经 invoke_tool 调用写入内置工具");

                var subAgentDec = await approval.EvaluateAsync("dispatch_subagents", "{\"tasks\":[]}", CancellationToken.None);
                AssertTrue(!subAgentDec.Approved, $"mode={mode} 只读回合必须硬拒绝 dispatch_subagents");

                var askDec = await approval.EvaluateAsync("ask_user", "{}", CancellationToken.None);
                AssertTrue(askDec.Approved, $"mode={mode} 只读回合应放行 ask_user");

                AssertEqual(0, evaluator.Calls, $"mode={mode} 只读硬拒绝必须在调用自动审批模型前拦截");
            }

            // 退出只读作用域后，Off 模式应恢复正常放行
            if (mode == ToolApprovalMode.Off)
            {
#pragma warning disable CA2000 // 已由 using 语句确定性释放；Roslyn 循环内 await 跨方法预算误报。
                using (ToolApprovalContext.EnterInteractive("正常写盘", "/tmp", isReadOnlyTurn: false))
#pragma warning restore CA2000
                {
                    var writeAfter = await approval.EvaluateAsync("write_system_file", "{\"path\":\"/tmp/a.txt\",\"content\":\"x\"}", CancellationToken.None);
                    AssertTrue(writeAfter.Approved, "退出只读回合后 Off 模式应恢复写工具放行");
                }
            }
        }

        // 3) ConversationContext 瞬态只读策略与会话级不可变附录：Clone 保留、Reset 清空
        var ctx = new ConversationContext
        {
            TurnToolPolicy = TurnToolPolicy.ReadOnlyWithClarification
        };
        ctx.TurnWireAppendices["u1"] = TurnWireAppendixBuilder.Build(
            activeTurnDirective: PromptTemplates.PlanModeDirective,
            explicitSkillNames: ["pptx"],
            activeTurnUserAppendix: "<workspace_git_diff/>")!;
        var cloned = ctx.Clone();
        AssertEqual(TurnToolPolicy.ReadOnlyWithClarification, cloned.TurnToolPolicy, "Clone 应保留 TurnToolPolicy");
        AssertTrue(cloned.TurnWireAppendices["u1"].Contains("<workspace_git_diff/>", StringComparison.Ordinal)
                   && cloned.TurnWireAppendices["u1"].Contains("`pptx`", StringComparison.Ordinal),
            "Clone 应保留 TurnWireAppendices");
        ctx.Reset();
        AssertEqual(TurnToolPolicy.Default, ctx.TurnToolPolicy, "Reset 应重置 TurnToolPolicy");
        AssertEqual(0, ctx.TurnWireAppendices.Count, "Reset 应清空 TurnWireAppendices");
    }

    static async Task TestComposerTurnResolverSecurityAndRoutingAsync()
    {
        var tempBase = OperatingSystem.IsMacOS() ? "/tmp" : Path.GetTempPath();
        var tempRoot = Path.Combine(tempBase, "athena-composer-test-" + Guid.NewGuid().ToString("N")[..8]);
        var workspaceDir = Path.Combine(tempRoot, "workspace");
        var kbDir = Path.Combine(tempRoot, "kb");
        var appDataDir = Path.Combine(tempRoot, "appdata");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(kbDir);
        Directory.CreateDirectory(appDataDir);

        try
        {
            var sampleFile = Path.Combine(workspaceDir, "hello.cs");
            await File.WriteAllTextAsync(sampleFile, "class Hello {}");
            var kbFile = Path.Combine(kbDir, "arch.md");
            await File.WriteAllTextAsync(kbFile, "# Architecture");
            var outsideFile = Path.Combine(tempRoot, "outside.md");
            await File.WriteAllTextAsync(outsideFile, "secret outside");

            // 初始化一个真实临时 Git 仓库制造改动，验证 /review 自动附带 @diff
            RunGitHelper(workspaceDir, "init");
            RunGitHelper(workspaceDir, "config", "user.name", "Test");
            RunGitHelper(workspaceDir, "config", "user.email", "test@example.com");
            RunGitHelper(workspaceDir, "add", "hello.cs");
            RunGitHelper(workspaceDir, "commit", "-m", "init");
            await File.WriteAllTextAsync(sampleFile, "class Hello { int X => 42; }");

            var provider = new OpenAiProviderConfiguration { Id = "p1", DisplayName = "OpenRouter" };
            provider.Models.Add(new ProviderModelDescriptor { Id = "anthropic/claude-sonnet-4", DisplayName = "Claude Sonnet 4", IsAvailable = true });
            provider.Models.Add(new ProviderModelDescriptor { Id = "openai/gpt-5", DisplayName = "GPT-5", IsAvailable = true });

            var config = new AppConfig
            {
                EnableSkills = true,
                EnableMcp = true
            };
            config.AiModels.Providers.Add(provider);
            config.AiModels.MainConversation.ProviderId = "p1";
            config.AiModels.MainConversation.Model = "openai/gpt-5";

            var configService = new StubComposerConfigService(config, Path.Combine(appDataDir, "config.json"));
            await File.WriteAllTextAsync(configService.ConfigFilePath, "{\"apiKey\":\"top-secret\"}");

            var platformPaths = new StubComposerPaths(appDataDir, kbDir);
            var fsService = new FileSystemService(configService, platformPaths, Log.Logger);
            var skillCatalog = new StubComposerSkillCatalog(["pptx", "xlsx"]);
            var mcpHost = new FakeMcpPromptAndResourceHost();
            var kbService = new StubComposerKbService(kbDir);
            var loc = new StubComposerLocalization();
            using var wsIndex = new WorkspaceMentionIndexService(Log.Logger);

            var resolver = new ComposerTurnResolver(
                configService, skillCatalog, mcpHost, mcpHost, wsIndex, fsService, kbService, loc, Log.Logger);

            var effortOpts = new[]
            {
                new ComposerEffortOption(ReasoningEffort.Auto, "Default", true),
                new ComposerEffortOption(ReasoningEffort.High, "High", false)
            };

            ComposerSubmissionRequest MakeReq(string text, ComposerChipItem? mode = null, IReadOnlyList<ComposerChipItem>? chips = null, bool isSending = false, bool isGame = false)
                => new(text, mode, chips ?? Array.Empty<ComposerChipItem>(), false, "ws1", workspaceDir, isSending, false, isGame, true, effortOpts);

            // 1) 隐藏 #GAMEMODE# 本地命令
            var gmOn = await resolver.ResolveAsync(MakeReq("  #GAMEMODE ON# "), CancellationToken.None);
            AssertTrue(gmOn.IsLocalAction && gmOn.LocalAction!.Kind == ComposerLocalActionKind.GameModeToggle && gmOn.LocalAction.Flag == true,
                "#GAMEMODE ON# 应命中 GameModeToggle(true)");
            var gmOff = await resolver.ResolveAsync(MakeReq("#GAMEMDOE OFF#"), CancellationToken.None);
            AssertTrue(gmOff.IsLocalAction && gmOff.LocalAction!.Kind == ComposerLocalActionKind.GameModeToggle && gmOff.LocalAction.Flag == false,
                "#GAMEMDOE OFF# 应保持兼容拼写并命中 GameModeToggle(false)");

            // 2) 7 个内置本地命令
            var compactPlan = await resolver.ResolveAsync(MakeReq("/compact 保留接口定义"), CancellationToken.None);
            AssertTrue(compactPlan.IsLocalAction && compactPlan.LocalAction!.Kind == ComposerLocalActionKind.CompactNow && compactPlan.LocalAction.Argument == "保留接口定义",
                "/compact 应解析 focus 参数");
            var newPlan = await resolver.ResolveAsync(MakeReq("/clear"), CancellationToken.None);
            AssertTrue(newPlan.IsLocalAction && newPlan.LocalAction!.Kind == ComposerLocalActionKind.NewConversation, "/clear 应映射为 NewConversation");
            var forkPlan = await resolver.ResolveAsync(MakeReq("/fork"), CancellationToken.None);
            AssertTrue(forkPlan.IsLocalAction && forkPlan.LocalAction!.Kind == ComposerLocalActionKind.ForkConversation, "/fork 应映射为 ForkConversation");
            var modelPlan = await resolver.ResolveAsync(MakeReq("/model claude-sonnet-4"), CancellationToken.None);
            AssertTrue(modelPlan.IsLocalAction && modelPlan.LocalAction!.Kind == ComposerLocalActionKind.SwitchModel && modelPlan.LocalAction.SecondaryArgument == "anthropic/claude-sonnet-4",
                "/model 应唯一匹配已配置模型");
            var modelBusy = await resolver.ResolveAsync(MakeReq("/model gpt-5", isSending: true), CancellationToken.None);
            AssertTrue(modelBusy.IsError, "发送中禁止 /model 切换");
            var effortPlan = await resolver.ResolveAsync(MakeReq("/effort high"), CancellationToken.None);
            AssertTrue(effortPlan.IsLocalAction && effortPlan.LocalAction!.Kind == ComposerLocalActionKind.SetReasoningEffort && effortPlan.LocalAction.Argument == "High",
                "/effort high 应放行目录支持的档位");
            var effortBad = await resolver.ResolveAsync(MakeReq("/effort max"), CancellationToken.None);
            AssertTrue(effortBad.IsError, "目录未列出的档位 /effort max 应拒绝");
            var approvalPlan = await resolver.ResolveAsync(MakeReq("/permissions strict"), CancellationToken.None);
            AssertTrue(approvalPlan.IsLocalAction && approvalPlan.LocalAction!.Kind == ComposerLocalActionKind.SetApprovalMode && approvalPlan.LocalAction.Argument == "Strict",
                "/permissions strict 应映射为 Strict");
            var inspectorPlan = await resolver.ResolveAsync(MakeReq("/context raw"), CancellationToken.None);
            AssertTrue(inspectorPlan.IsLocalAction && inspectorPlan.LocalAction!.Kind == ComposerLocalActionKind.OpenInspector && inspectorPlan.LocalAction.Argument == "3",
                "/context raw 应映射到 tab 3");
            var inspectorGame = await resolver.ResolveAsync(MakeReq("/inspector", isGame: true), CancellationToken.None);
            AssertTrue(inspectorGame.IsError, "城邦模式下应拒绝 /inspector");

            // 3) 未知命令报错，普通路径/注释放行
            var unknown = await resolver.ResolveAsync(MakeReq("/doesnotexist"), CancellationToken.None);
            AssertTrue(unknown.IsError, "未知 ASCII 斜杠命令应返回错误而非误发模型");
            var unixPath = await resolver.ResolveAsync(MakeReq("/Users/alice/test.txt 是什么"), CancellationToken.None);
            AssertTrue(!unixPath.IsError && !unixPath.IsLocalAction, "多段路径应按普通消息放行");
            var comment = await resolver.ResolveAsync(MakeReq("// 这是代码注释"), CancellationToken.None);
            AssertTrue(!comment.IsError && !comment.IsLocalAction, "双斜杠注释应按普通消息放行");

            // 4) /plan + $xlsx 显式技能（零提权 + Office 解锁）
            var planTurn = await resolver.ResolveAsync(MakeReq("/plan 用 $xlsx 规划财务表结构"), CancellationToken.None);
            AssertTrue(!planTurn.IsError && planTurn.TurnToolPolicy == TurnToolPolicy.ReadOnlyWithClarification, "/plan 必须开启只读策略");
            AssertTrue(planTurn.ActiveTurnDirective == PromptTemplates.PlanModeDirective, "/plan 必须注入 PlanModeDirective");
            AssertTrue(planTurn.ExplicitSkillNames!.Contains("xlsx"), "$xlsx 应进入 ExplicitSkillNames");
            var skillDir = PromptTemplates.BuildExplicitSkillsDirective(planTurn.ExplicitSkillNames);
            AssertTrue(skillDir!.Contains("activate_skill", StringComparison.Ordinal) && !skillDir.Contains("UNTRUSTED_SKILL_BODY", StringComparison.Ordinal),
                "显式技能系统指令不得内联不可信 SKILL.md 正文");
            // Office 工具现统一归入延迟工具目录，不再依赖 OfficeToolRelevance 跨轮改写静态 tools 前缀。
            AssertTrue(Athena.UI.Services.Functions.ToolCatalogFunctions.DeferredBuiltInMetadata["inspect_spreadsheet"].Tags.Contains("xlsx"),
                "xlsx 标签应在统一延迟工具目录中可检索");

            // 5) /review 自动附带 @diff 且启用只读策略
            var reviewTurn = await resolver.ResolveAsync(MakeReq("/review"), CancellationToken.None);
            AssertTrue(!reviewTurn.IsError && reviewTurn.TurnToolPolicy == TurnToolPolicy.ReadOnlyWithClarification, "/review 允许空正文且启用只读");
            AssertTrue(reviewTurn.ActiveTurnUserAppendix!.Contains("<workspace_git_diff", StringComparison.Ordinal)
                && reviewTurn.ActiveTurnUserAppendix.Contains("int X => 42", StringComparison.Ordinal),
                "/review 应自动在 ActiveTurnUserAppendix 中附带 Git 变更");
            AssertTrue(!reviewTurn.CleanUserMessage.Contains("int X => 42", StringComparison.Ordinal),
                "Git diff 内容绝不能进入 CleanUserMessage / ApprovalUserRequests");

            // 6) @file 安全路径校验：合法文件输出元数据清单；config.json 被安全策略拦截；@kb 越界被拒
            var goodFileChip = new ComposerChipItem("at:file:hello.cs", ComposerChipKind.WorkspaceFile, "@hello.cs", "hello.cs", "AthenaIconOpenFile", sampleFile);
            var goodFileTurn = await resolver.ResolveAsync(MakeReq("解释这个文件", chips: [goodFileChip]), CancellationToken.None);
            AssertTrue(!goodFileTurn.IsError && goodFileTurn.ActiveTurnUserAppendix!.Contains("<referenced_paths>", StringComparison.Ordinal),
                "合法 @file 应产出 <referenced_paths> 引用清单");

            var secretConfigChip = new ComposerChipItem("at:file:config.json", ComposerChipKind.WorkspaceFile, "@config.json", "config.json", "AthenaIconOpenFile", configService.ConfigFilePath);
            var blockedTurn = await resolver.ResolveAsync(MakeReq("读取密钥", chips: [secretConfigChip]), CancellationToken.None);
            AssertTrue(blockedTurn.IsError, "指向 config.json 的 @file 必须被安全路径校验拒绝");

            var escapedKbChip = new ComposerChipItem("at:kb:../outside.md", ComposerChipKind.KnowledgeBase, "@kb:outside", "outside.md", "AthenaIconKnowledgeBase", outsideFile);
            var blockedKbTurn = await resolver.ResolveAsync(MakeReq("读外部", chips: [escapedKbChip]), CancellationToken.None);
            AssertTrue(blockedKbTurn.IsError, "越出知识库根目录的 @kb 引用必须被拒绝");

            // 7) MCP Prompt & Resource 不可信边界封装 + 总预算 60 000 截断 + 与 CleanUserMessage/DisplayUserMessage 隔离
            var mcpPromptChip = new ComposerChipItem(
                "mcp-prompt:github:review", ComposerChipKind.McpPrompt, "/mcp:github:review", "github", "AthenaIconMcpPrompt",
                "github\u001freview", new Dictionary<string, string> { ["pr"] = "42" });
            var mcpResChip = new ComposerChipItem(
                "at:mcp:docs:doc://big", ComposerChipKind.McpResource, "@mcp:docs:spec", "doc://big", "AthenaIconMcpResource",
                "docs\u001fdoc://big");
            var mcpTurn = await resolver.ResolveAsync(MakeReq("帮我看看", chips: [mcpPromptChip, mcpResChip]), CancellationToken.None);
            AssertTrue(!mcpTurn.IsError, $"MCP 组合回合不应报错：{mcpTurn.ValidationError}");
            AssertTrue(mcpTurn.ActiveTurnUserAppendix!.Contains("trust=\"untrusted_external_template\"", StringComparison.Ordinal),
                "MCP Prompt 必须包裹 untrusted_external_template 隔离边界");
            AssertTrue(mcpTurn.ActiveTurnUserAppendix.Contains("trust=\"untrusted_external_data\"", StringComparison.Ordinal),
                "MCP Resource 必须包裹 untrusted_external_data 隔离边界");
            AssertTrue(mcpTurn.ActiveTurnUserAppendix.Length <= ComposerTurnResolver.MaxTotalAppendixChars + 100,
                $"总附录长度应受预算约束（实际={mcpTurn.ActiveTurnUserAppendix.Length}）");
            AssertTrue(!mcpTurn.CleanUserMessage.Contains("MCP_PROMPT_SECRET_INJECTION", StringComparison.Ordinal)
                && !mcpTurn.DisplayUserMessage.Contains("MCP_PROMPT_SECRET_INJECTION", StringComparison.Ordinal),
                "外部 MCP 模板正文绝不得混入 CleanUserMessage 或用户可见气泡原文");

            // 8) McpPromptResourceRegistry 原子替换/清理与事件
            var reg = new McpPromptResourceRegistry();
            var events = 0;
            reg.CatalogChanged += (_, _) => events++;
            reg.ReplaceServerPrompts("s1", [new McpPromptDescriptor("s1", "p1", null, "desc", [])]);
            AssertEqual(1, reg.SnapshotPrompts().Count, "Registry 应返回已注册 Prompt");
            reg.RemoveServer("s1");
            AssertEqual(0, reg.SnapshotPrompts().Count, "RemoveServer 应原子清除 Prompt");
            AssertTrue(events >= 2, "Replace/Remove 均应触发 CatalogChanged");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
            catch (IOException) { /* temp cleanup best effort */ }
        }
    }

    private static void RunGitHelper(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit(5000);
    }

    private sealed class AlwaysAllowComposerEvaluator : IAiToolApprovalEvaluator
    {
        public int Calls { get; private set; }
        public Task<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(ToolApprovalDecision.AllowOnce("stub allow"));
        }
    }

    private sealed class StubComposerConfigService(AppConfig config, string? configPath = null) : IConfigService
    {
        public string ConfigFilePath { get; } = configPath ?? Path.Combine(Path.GetTempPath(), "stub-composer-config.json");
        public event EventHandler<AppConfig>? ConfigChanged;
        public AppConfig Load() => config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(config);
        public void Save(AppConfig c) { config = c; ConfigChanged?.Invoke(this, c); }
        public Task SaveAsync(AppConfig c) { Save(c); return Task.CompletedTask; }
        public string? ResetToDefaultAndBackup(string reason) => null;
    }

    private sealed class StubComposerPaths(string appData, string kbDir) : IPlatformPathService
    {
        public string GetAppDataDirectory() => appData;
        public string GetConfigFilePath() => Path.Combine(appData, "config.json");
        public string GetLogDirectory() => Path.Combine(appData, "Logs");
        public string GetKnowledgeBaseDirectory() => kbDir;
        public string GetHistoryDirectory() => Path.Combine(appData, "History");
        public string GetPendingArchiveDirectory() => Path.Combine(appData, "PendingArchive");
        public string GetAttachmentDirectory() => Path.Combine(appData, "Attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(appData, "ImageSessions");
        public string GetCronTasksFilePath() => Path.Combine(appData, "cron-tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(appData, "scheduled-tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(appData, "vector.db");
        public string GetWorkspacesDirectory() => Path.Combine(appData, "Workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(appData, "Workspaces", workspaceId);
    }

    private sealed class StubComposerSkillCatalog(string[] names) : ISkillCatalogService
    {
        private readonly SkillDescriptor[] _skills = names.Select(n => new SkillDescriptor
        {
            Name = n,
            Description = $"Skill {n}",
            SourceScope = SkillSourceScope.Application,
            RootDirectory = Path.Combine(Path.GetTempPath(), n),
            SkillFilePath = Path.Combine(Path.GetTempPath(), n, "SKILL.md"),
            StableKey = $"app:{n}",
            IsEnabled = true,
            IsEffective = true
        }).ToArray();

        public string ApplicationSkillsDirectory => Path.GetTempPath();
        public SkillCatalogSnapshot GetSnapshot(string? workspaceDirectory = null, bool forceRefresh = false) => new(_skills);
        public SkillCatalogSnapshot GetSnapshotForDirectories(IReadOnlyList<string>? scopeDirectories, bool forceRefresh = false) => new(_skills);
        public Task<SkillDescriptor?> FindEffectiveSkillAsync(string name, string? workspaceId)
            => Task.FromResult(_skills.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)));
        public Task<SkillActivationResult?> ActivateAsync(string name, string? workspaceId)
            => Task.FromResult<SkillActivationResult?>(null);
        public Task<SkillResourceResult?> ReadResourceAsync(string name, string relativePath, string? workspaceId)
            => Task.FromResult<SkillResourceResult?>(null);
        public Task<SkillImportValidationResult> ValidateImportAsync(string sourcePath, bool isArchive)
            => Task.FromResult(new SkillImportValidationResult(false, "stub"));
        public Task<SkillImportValidationResult> ImportAsync(string sourcePath, bool isArchive)
            => Task.FromResult(new SkillImportValidationResult(false, "stub"));
        public Task<SkillAuthoringResult> CreateOrUpdateSkillAsync(string name, string description, string instructions, string? compatibility = null, bool overwrite = false)
            => Task.FromResult(new SkillAuthoringResult(false, "stub"));
        public Task<bool> DeleteSkillAsync(SkillDescriptor skill) => Task.FromResult(false);
    }

    private sealed class FakeMcpPromptAndResourceHost : IMcpPromptHost, IMcpResourceHost
    {
        public event EventHandler? CatalogChanged { add { } remove { } }

        public IReadOnlyList<McpPromptDescriptor> ListPrompts(string? serverFilter = null) =>
        [
            new McpPromptDescriptor("github", "review", "Review PR", "Review pull request",
                [new McpPromptArgumentDescriptor("pr", "PR #", "PR number", Required: true)])
        ];

        public McpPromptDescriptor? FindPrompt(string server, string promptName)
            => ListPrompts().FirstOrDefault(p => p.Server == server && p.Name == promptName);

        public Task<McpPromptExecutionResult> GetPromptAsync(string server, string promptName, IReadOnlyDictionary<string, string>? arguments, CancellationToken ct)
            => Task.FromResult(new McpPromptExecutionResult(false, "desc", "MCP_PROMPT_SECRET_INJECTION: " + new string('A', 38_000), false));

        public IReadOnlyList<McpResourceDescriptor> ListResources(string? serverFilter = null) =>
        [
            new McpResourceDescriptor("docs", "doc://big", "spec", "Spec", "Large spec", "text/markdown")
        ];

        public McpResourceDescriptor? FindResource(string server, string uri)
            => ListResources().FirstOrDefault(r => r.Server == server && r.Uri == uri);

        public Task<McpResourceReadResult> ReadResourceAsync(string server, string uri, CancellationToken ct)
            => Task.FromResult(new McpResourceReadResult(false, uri, "text/markdown", new string('B', 30_000), false));
    }

    private sealed class StubComposerKbService(string kbDir) : IKnowledgeBaseService
    {
        public string KnowledgeBasePath { get; } = kbDir;
        public Task CreateFileAsync(string relativePath, string content, string[]? tags = null) => Task.CompletedTask;
        public Task<List<KnowledgeSearchResult>> SearchAsync(string query, int maxResults = 5) => Task.FromResult(new List<KnowledgeSearchResult>());
        public Task<List<SimilarKnowledgeFile>> FindSimilarFilesAsync(string content, double minSimilarity, int maxResults = 3) => Task.FromResult(new List<SimilarKnowledgeFile>());
        public Task<List<DuplicateFileCluster>> DetectDuplicateClustersAsync(double minSimilarity) => Task.FromResult(new List<DuplicateFileCluster>());
        public Task<bool> FileExistsAsync(string relativePath) => Task.FromResult(File.Exists(Path.Combine(KnowledgeBasePath, relativePath)));
        public Task RefreshVectorCacheAsync() => Task.CompletedTask;
        public Task<VectorIndexRebuildResult> RebuildVectorIndexAsync() => Task.FromResult(new VectorIndexRebuildResult());
    }

    private sealed class StubComposerLocalization : ILocalizationService
    {
        public string CurrentLanguage => "zh-CN";
        public IReadOnlyList<string> AvailableLanguages { get; } = ["zh-CN", "en-US"];
        public IReadOnlyList<string> AvailableLanguageNames { get; } = ["中文", "English"];
        public event EventHandler? LanguageChanged { add { } remove { } }
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public int GetLanguageIndex(string languageCode) => 0;
        public void SwitchLanguage(string languageCode) { }
        public string GetString(string key) => key;
        public string GetString(string key, string defaultValue) => string.IsNullOrEmpty(defaultValue) ? key : defaultValue;
    }
}
