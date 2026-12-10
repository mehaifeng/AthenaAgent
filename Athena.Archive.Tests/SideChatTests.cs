using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Athena.UI.Models;
using Athena.UI.Models.SideChat;
using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.SideChat;
using Serilog;

partial class Program
{
    static async Task TestSideChatReadOnlyToolBoundaryAndAllModesApprovalAsync()
    {
        // 1) ToolRiskClassifier.IsAllowedInSideChat 静态正反矩阵
        var allowedTools = new[]
        {
            "read_system_file", "get_file_info", "search_in_file", "search_in_directory", "list_system_directory",
            "recall_from_memory", "view_self_configuration", "web_search", "list_tasks",
            "inspect_spreadsheet", "validate_spreadsheet", "inspect_document", "validate_document",
            "inspect_presentation", "validate_presentation",
            "search_tools", "get_tool_schema", "activate_skill", "read_skill_resource"
        };
        foreach (var tool in allowedTools)
        {
            AssertTrue(ToolRiskClassifier.IsAllowedInSideChat(tool), $"侧边询问应允许只读探索工具 {tool}");
        }

        AssertTrue(ToolRiskClassifier.IsAllowedInSideChat("invoke_tool"), "声明期应允许 invoke_tool");
        AssertTrue(ToolRiskClassifier.IsAllowedInSideChat("invoke_tool", """{"name":"inspect_spreadsheet","arguments":{"path":"a.xlsx"}}"""),
            "执行期经 invoke_tool 调用本地只读 Office 工具应放行");
        AssertTrue(ToolRiskClassifier.IsAllowedInSideChat("get_document_outline", """{"path":"/tmp/spec.docx"}"""),
            "本地 docx 大纲提取在侧边询问应允许");
        AssertTrue(ToolRiskClassifier.IsAllowedInSideChat("manage_background_jobs", """{"action":"list"}"""),
            "manage_background_jobs(list) 在侧边询问应允许");
        AssertTrue(ToolRiskClassifier.IsAllowedInSideChat("manage_background_jobs", """{"action":"status","jobId":"j1"}"""),
            "manage_background_jobs(status) 在侧边询问应允许");

        // 明确排除项：ask_user、execute_program（PTC）、阻塞 wait、写/删/终端/子代理/外部 MCP/远端上传
        var deniedCalls = new (string Name, string Args)[]
        {
            ("ask_user", """{"questions":[]}"""),
            ("execute_program", """{"code":"text(1);"}"""),
            ("manage_background_jobs", """{"action":"wait","jobId":"j1"}"""),
            ("manage_background_jobs", """{"action":"send_input","jobId":"j1","input":"y"}"""),
            ("manage_background_jobs", """{"action":"stop","jobId":"j1"}"""),
            ("manage_background_jobs", "not-json"),
            ("get_document_outline", """{"path":"/tmp/legacy.doc"}"""),
            ("get_document_outline", """{"path":"/tmp/legacy.xls"}"""),
            ("get_document_outline", """{"path":"/tmp/legacy.ppt"}"""),
            ("write_system_file", """{"path":"/tmp/a.txt","content":"x"}"""),
            ("modify_system_file", """{"path":"/tmp/a.txt"}"""),
            ("delete_system_file", """{"path":"/tmp/a.txt"}"""),
            ("move_system_file", """{"source":"/tmp/a","destination":"/tmp/b"}"""),
            ("copy_system_file", """{"source":"/tmp/a","destination":"/tmp/b"}"""),
            ("create_directory", """{"path":"/tmp/d"}"""),
            ("execute_terminal_command", """{"command":"ls"}"""),
            ("dispatch_subagents", """{"tasks":[]}"""),
            ("run_computer_task", """{"goal":"open"}"""),
            ("create_new_memory", """{"title":"x","content":"y"}"""),
            ("modify_self_configuration", """{"path":"Security.ToolApprovalMode","value":"Off"}"""),
            ("generate_image", """{"prompt":"cat"}"""),
            ("fetch_url_to_file", """{"url":"https://example.com","path":"/tmp/x"}"""),
            ("create_task", """{"name":"t"}"""),
            ("run_task_now", """{"id":"t"}"""),
            ("invoke_tool", """{"name":"create_presentation","arguments":{"outputPath":"a.pptx"}}"""),
            ("invoke_tool", """{"name":"mcp__gh__list_issues","arguments":{}}"""),
            ("invoke_tool", """{"name":"ask_user","arguments":{}}"""),
            ("invoke_tool", """{"name":"execute_program","arguments":{"code":"1"}}"""),
            ("invoke_tool", """{"name":"invoke_tool","arguments":{}}""")
        };
        foreach (var (name, args) in deniedCalls)
        {
            AssertTrue(!ToolRiskClassifier.IsAllowedInSideChat(name, args),
                $"侧边询问必须硬拒绝工具 {name} ({args})");
        }

        // 2) ToolApprovalService：无论主对话处于何种审批模式（Off / Balanced / Strict / Automatic），
        //    侧边白名单只读工具一律免审批直通、不弹主窗审批、不调审批模型；
        //    非只读工具与 ask_user / execute_program / 外部 MCP 一律硬拒绝且零弹窗。
        var modes = new[]
        {
            ToolApprovalMode.Off,
            ToolApprovalMode.Balanced,
            ToolApprovalMode.Strict,
            ToolApprovalMode.Automatic
        };

        foreach (var mode in modes)
        {
            var cfg = new StubComposerConfigService(new AppConfig { ToolApprovalMode = mode });
            var prompter = new FakeApprovalPrompter(ToolApprovalScope.Deny) { ThrowIfCalled = true };
            var evaluator = new AlwaysAllowComposerEvaluator();
            var approval = new ToolApprovalService(cfg, prompter, Log.Logger, aiEvaluator: evaluator);

#pragma warning disable CA2000 // 已由 using 语句确定性释放；Roslyn 循环内 await 误报。
            using (ToolApprovalContext.EnterSideChat("查看 RightPaneViewModel 结构", "/tmp/proj"))
#pragma warning restore CA2000
            {
                AssertTrue(ToolApprovalContext.CurrentMode == ToolApprovalContext.ExecutionMode.SideChat,
                    "EnterSideChat 应设置 ExecutionMode.SideChat");
                AssertTrue(ToolApprovalContext.CurrentIsReadOnlyTurn,
                    "EnterSideChat 应同时置位 CurrentIsReadOnlyTurn 以复用目录/MCP 只读隔离");

                // 白名单只读工具：全模式（含 Strict 与 Automatic）免审批直通
                var readDec = await approval.EvaluateAsync("read_system_file", """{"path":"/tmp/proj/a.cs"}""", CancellationToken.None);
                AssertTrue(readDec.Approved, $"mode={mode} 侧边询问应免审批放行 read_system_file");

                var searchDec = await approval.EvaluateAsync("search_in_directory", """{"path":"/tmp/proj","pattern":"Foo"}""", CancellationToken.None);
                AssertTrue(searchDec.Approved, $"mode={mode} 侧边询问应免审批放行 search_in_directory");

                var catalogReadDec = await approval.EvaluateAsync("invoke_tool", """{"name":"inspect_document","arguments":{"path":"/tmp/proj/a.docx"}}""", CancellationToken.None);
                AssertTrue(catalogReadDec.Approved, $"mode={mode} 侧边询问应免审批放行经 invoke_tool 调用的只读 Office 工具");

                // 非允许工具：全模式（含 Off）一律硬拒绝
                foreach (var (name, args) in new[]
                {
                    ("write_system_file", """{"path":"/tmp/proj/a.cs","content":"x"}"""),
                    ("execute_terminal_command", """{"command":"ls"}"""),
                    ("ask_user", """{"questions":[]}"""),
                    ("execute_program", """{"code":"text(1);"}"""),
                    ("dispatch_subagents", """{"tasks":[]}"""),
                    ("invoke_tool", """{"name":"mcp__srv__read","arguments":{}}"""),
                    ("invoke_tool", """{"name":"create_document","arguments":{"outputPath":"/tmp/a.docx"}}"""),
                    ("manage_background_jobs", """{"action":"wait","jobId":"j1"}""")
                })
                {
                    var deniedDec = await approval.EvaluateAsync(name, args, CancellationToken.None);
                    AssertTrue(!deniedDec.Approved, $"mode={mode} 侧边询问必须硬拒绝 {name}");
                }

                AssertEqual(0, prompter.CallCount, $"mode={mode} 侧边询问绝不得触发主对话审批弹窗");
                AssertEqual(0, evaluator.Calls, $"mode={mode} 侧边询问白名单直通与硬拒绝均不得消耗自动审批模型");
            }
        }
    }

    static Task TestSideChatSnapshotBuilderProtocolBoundariesAsync()
    {
        var t0 = new DateTime(2026, 12, 10, 22, 0, 0);
        var tcCompleteJson = """[{"Id":"call_1","FunctionName":"read_system_file","Arguments":"{\"path\":\"a.cs\"}"},{"Id":"call_2","FunctionName":"list_system_directory","Arguments":"{\"path\":\".\"}"}]""";
        var tcIncompleteJson = """[{"Id":"call_3","FunctionName":"read_system_file","Arguments":"{\"path\":\"b.cs\"}"},{"Id":"call_4","FunctionName":"search_in_directory","Arguments":"{\"path\":\".\"}"}]""";

        // 1) 空闲态：完整保真所有非压缩消息、Summary、ClearedToolResultIds、TurnWireAppendices 与工作区状态
        var idleMessages = new List<SideChatSnapshotMessage>
        {
            new("m0", "user", "压缩前的旧请求", t0.AddMinutes(-5), IsCompressed: true),
            new("m1", "user", "请分析项目架构", t0),
            new("m2", "assistant", "", t0.AddSeconds(1), ToolCallsJson: tcCompleteJson, ReasoningContent: "先读文件"),
            new("m3", "tool", """{"ok":true}""", t0.AddSeconds(2), ToolCallId: "call_1"),
            new("m4", "tool", """{"files":["a.cs"]}""", t0.AddSeconds(2), ToolCallId: "call_2"),
            new("m5", "assistant", "项目采用分层 MVVM 架构。", t0.AddSeconds(5))
        };
        var wsState = new SessionWorkspaceKnowledgeState("ws-1", "base knowledge", "hash-1");
        var idleSource = new SideChatSnapshotSource(
            ConversationId: "conv-1",
            Revision: 7,
            Summary: "先前摘要",
            WorkspaceId: "ws-1",
            WorkspaceDirectoryPath: "/repo/project",
            WorkspaceKnowledgeFilePath: "/repo/project/.athena/workspace.md",
            WorkspaceKnowledgeState: wsState,
            ScheduledInstruction: null,
            ClearedToolResultIds: new[] { "m3", "stale-id" },
            TurnWireAppendices: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["m1"] = "<turn_mode>ask</turn_mode>",
                ["m0"] = "compressed-should-prune"
            },
            Messages: idleMessages);

        var idleSnap = SideChatSnapshotBuilder.BuildProtocolSafeSnapshot(idleSource);
        AssertTrue(!idleSnap.TruncatedIncompleteTail, "空闲态快照不应发生截断");
        AssertEqual("conv-1", idleSnap.Context.ConversationId, "应保留主对话 ConversationId 以复用官方 prompt_cache_key");
        AssertEqual("先前摘要", idleSnap.Context.Summary, "应保留主对话 Summary");
        AssertEqual("/repo/project", idleSnap.Context.WorkspaceDirectoryPath, "应保留工作区路径");
        AssertTrue(ReferenceEquals(wsState, idleSnap.Context.WorkspaceKnowledgeState), "应保留固定工作区知识基线");
        AssertEqual(5, idleSnap.Context.Messages.Count, "空闲态应保留全部 5 条未压缩消息");
        AssertEqual("m5", idleSnap.AnchorLastCompletedMessageId, "锚点尾 ID 应为 m5");
        AssertEqual(1, idleSnap.Context.ClearedToolResultIds.Count, "应裁剪掉不存在于快照中的 ClearedToolResultIds");
        AssertEqual("m3", idleSnap.Context.ClearedToolResultIds[0], "应保留仍存活的 ClearedToolResultIds");
        AssertTrue(idleSnap.Context.TurnWireAppendices.ContainsKey("m1") && !idleSnap.Context.TurnWireAppendices.ContainsKey("m0"),
            "应保留存活消息的 TurnWireAppendices 并裁剪已压缩条目");
        AssertTrue(idleSnap.Context.ApprovalUserRequests.Contains("压缩前的旧请求") && idleSnap.Context.ApprovalUserRequests.Contains("请分析项目架构"),
            "应同步保留压缩用户请求证据");

        // 2) 运行中态：含部分完成的工具批次 + 流式尾气泡 → 精准裁断到 m6（最新 user）且无悬空 tool_call
        var inFlightMessages = new List<SideChatSnapshotMessage>(idleMessages)
        {
            new("m6", "user", "继续检查 SideChat", t0.AddMinutes(1)),
            new("m7", "assistant", "", t0.AddMinutes(1).AddSeconds(1), ToolCallsJson: tcIncompleteJson),
            new("m8", "tool", """{"ok":true}""", t0.AddMinutes(1).AddSeconds(2), ToolCallId: "call_3"),
            // call_4 尚未返回，且末尾还有正在流式中的气泡 m9
            new("m9", "assistant", "正在思考一半…", t0.AddMinutes(1).AddSeconds(3), IsInFlight: true)
        };
        var inFlightSource = idleSource with { Revision = 8, Messages = inFlightMessages };
        var inFlightSnap = SideChatSnapshotBuilder.BuildProtocolSafeSnapshot(inFlightSource);
        AssertTrue(inFlightSnap.TruncatedIncompleteTail, "主对话未闭合工具批次与流式气泡应被标记截断");
        AssertEqual(6, inFlightSnap.Context.Messages.Count, "应精准保留到 m6，剔除未配对的 m7/m8 与流式气泡 m9");
        AssertEqual("m6", inFlightSnap.AnchorLastCompletedMessageId, "截断后的锚点尾 ID 应为 m6");

        // 3) ComputeProgressFingerprint 与 BuildProtocolSafeSnapshot 完全一致（主对话未新进展时不误报过期）
        var fpSame = SideChatSnapshotBuilder.ComputeProgressFingerprint(8, inFlightMessages);
        AssertEqual(inFlightSnap.AnchorRevision, fpSame.Revision, "同状态下 Revision 应一致");
        AssertEqual(inFlightSnap.AnchorCompletedMessageCount, fpSame.CompletedCount, "同状态下 CompletedCount 应一致（零误报过期）");
        AssertEqual(inFlightSnap.AnchorLastCompletedMessageId, fpSame.LastCompletedId, "同状态下 LastCompletedId 应一致");

        // 当 call_4 返回并完成 m9 后，指纹推进，准确识别为过期
        var advancedMessages = new List<SideChatSnapshotMessage>(idleMessages)
        {
            new("m6", "user", "继续检查 SideChat", t0.AddMinutes(1)),
            new("m7", "assistant", "", t0.AddMinutes(1).AddSeconds(1), ToolCallsJson: tcIncompleteJson),
            new("m8", "tool", """{"ok":true}""", t0.AddMinutes(1).AddSeconds(2), ToolCallId: "call_3"),
            new("m8b", "tool", """{"matches":1}""", t0.AddMinutes(1).AddSeconds(3), ToolCallId: "call_4"),
            new("m9", "assistant", "已完成检查。", t0.AddMinutes(1).AddSeconds(4), IsInFlight: false)
        };
        var fpAdvanced = SideChatSnapshotBuilder.ComputeProgressFingerprint(9, advancedMessages);
        AssertTrue(fpAdvanced.CompletedCount == 10 && fpAdvanced.LastCompletedId == "m9",
            $"主对话完成后指纹应推进至 m9（实际 Count={fpAdvanced.CompletedCount}, Last={fpAdvanced.LastCompletedId}）");

        // 4) TrimContextToLastValidProtocolBoundary：修复侧聊中途取消留下的悬空 tool_calls / 孤立 tool
        var broken = idleSnap.Context.Clone();
        broken.AddUserMessage("侧聊提问", t0.AddMinutes(2), id: "sq1");
        broken.TurnWireAppendices["sq1"] = TurnWireAppendixBuilder.BuildSideChatDirective();
        broken.AddAssistantMessage("", toolCallsJson: tcIncompleteJson, id: "sa_tc");
        broken.AddToolMessage("""{"ok":true}""", toolCallId: "call_3", id: "st_3");
        var trimmed = SideChatSnapshotBuilder.TrimContextToLastValidProtocolBoundary(broken);
        AssertTrue(trimmed, "应检测到并裁掉侧聊末尾未闭合工具轮");
        AssertEqual(6, broken.Messages.Count, "应保留原始 5 条 + sq1，裁掉 sa_tc 与 st_3");
        AssertEqual("sq1", broken.Messages[^1].Id, "末尾消息应回到 sq1");
        AssertTrue(broken.TurnWireAppendices.ContainsKey("sq1"), "保留的 sq1 侧聊模式附录不应丢失");

        return Task.CompletedTask;
    }

    static Task TestLocaleParityForSideChatKeysAsync()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var zhPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.zh-CN.axaml");
        var enPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.en-US.axaml");
        AssertTrue(File.Exists(zhPath) && File.Exists(enPath), "双语字典文件必须存在");

        static HashSet<string> ReadSideChatKeys(string path)
        {
            var doc = XDocument.Load(path);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            return doc.Descendants()
                .Select(e => e.Attribute(x + "Key")?.Value)
                .Where(k => !string.IsNullOrEmpty(k) && k!.StartsWith("RightPane.SideChat.", StringComparison.Ordinal))
                .Cast<string>()
                .ToHashSet(StringComparer.Ordinal);
        }

        var zhKeys = ReadSideChatKeys(zhPath);
        var enKeys = ReadSideChatKeys(enPath);
        AssertTrue(zhKeys.Count >= 15, $"侧边询问本地化 key 数量异常偏少：{zhKeys.Count}");
        var missingInEn = zhKeys.Except(enKeys).ToList();
        var missingInZh = enKeys.Except(zhKeys).ToList();
        AssertTrue(missingInEn.Count == 0 && missingInZh.Count == 0,
            $"RightPane.SideChat.* 双语 key 必须严格一致（en 缺: [{string.Join(", ", missingInEn)}], zh 缺: [{string.Join(", ", missingInZh)}]）");

        return Task.CompletedTask;
    }
}
