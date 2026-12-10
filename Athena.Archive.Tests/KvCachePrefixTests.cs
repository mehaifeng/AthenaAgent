using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.BackgroundJobs;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Context;
using OpenAI.Chat;
using Serilog;
using ModelChatMessage = Athena.UI.Models.ChatMessage;

partial class Program
{
    static Task TestTurnWireAppendixBuilderAndLifecycleAsync()
    {
        // 1) 空输入返回 null（普通回合零多余字符）
        var empty = TurnWireAppendixBuilder.Build();
        AssertEqual<string?>(null, empty, "全部为空时不应产出附录");
        AssertFalse(TurnWireAppendixBuilder.HasReadOnlyTurnMode(empty), "空附录不应判定为只读模式");

        // 2) /plan + $pptx + workspace 增量 + @refs 严格按顺序组合，且不内联 SKILL.md 正文
        var planCombined = TurnWireAppendixBuilder.Build(
            activeTurnDirective: PromptTemplates.PlanModeDirective,
            previousTurnWasReadOnly: true, // 本轮仍为只读，不应同时输出退出过渡提示
            explicitSkillNames: ["pptx"],
            enableSkills: true,
            workspaceKnowledgeUpdated: true,
            updatedWorkspaceKnowledge: "### workspace\nUpdated note v2",
            activeTurnUserAppendix: "<referenced_paths>Program.cs</referenced_paths>");

        AssertTrue(planCombined is not null, "组合附录不应为空");
        AssertTrue(TurnWireAppendixBuilder.HasReadOnlyTurnMode(planCombined), "带 PlanModeDirective 时应识别为只读回合");
        AssertFalse(planCombined!.Contains(TurnWireAppendixBuilder.TurnModeTransitionOpenTag, StringComparison.Ordinal),
            "本回合本身是只读模式时不得输出退出过渡提示");
        var idxMode = planCombined.IndexOf(TurnWireAppendixBuilder.TurnModeOpenTag, StringComparison.Ordinal);
        var idxSkill = planCombined.IndexOf(TurnWireAppendixBuilder.ExplicitSkillsOpenTag, StringComparison.Ordinal);
        var idxWs = planCombined.IndexOf(TurnWireAppendixBuilder.WorkspaceKnowledgeUpdatedOpenTag, StringComparison.Ordinal);
        var idxRef = planCombined.IndexOf("<referenced_paths>", StringComparison.Ordinal);
        AssertTrue(idxMode >= 0 && idxSkill > idxMode && idxWs > idxSkill && idxRef > idxWs,
            $"块顺序应为 turn_mode -> explicit_skills -> workspace_knowledge_updated -> refs (idx={idxMode},{idxSkill},{idxWs},{idxRef})");
        AssertTrue(planCombined.Contains("activate_skill", StringComparison.Ordinal) && planCombined.Contains("`pptx`", StringComparison.Ordinal),
            "显式技能附录必须只提示调用 activate_skill");

        // 3) 退出只读模式切回普通回合时，附带单行过渡提示；再下一轮不再出现
        var exitNotice = TurnWireAppendixBuilder.Build(previousTurnWasReadOnly: true);
        AssertTrue(exitNotice is not null
                   && exitNotice.Contains(TurnWireAppendixBuilder.TurnModeTransitionOpenTag, StringComparison.Ordinal)
                   && exitNotice.Contains(PromptTemplates.ReadOnlyModeExitNotice, StringComparison.Ordinal),
            "切回普通回合时应附带 ReadOnlyModeExitNotice");
        AssertFalse(TurnWireAppendixBuilder.HasReadOnlyTurnMode(exitNotice), "退出过渡提示本身不是只读模式");

        // 4) 工作区知识被清空时给出明确的清空说明
        var clearedWs = TurnWireAppendixBuilder.Build(workspaceKnowledgeUpdated: true, updatedWorkspaceKnowledge: null);
        AssertTrue(clearedWs is not null && clearedWs.Contains("cleared or removed", StringComparison.Ordinal),
            "工作区知识被删除/清空时应明确告知模型");

        // 5) Prune / CaptureForPersistence / ComputeDigest / ComputeContentHash 确定性
        var dict = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["m2"] = "b",
            ["m1"] = "a",
            ["m3"] = "   "
        };
        var pruned = TurnWireAppendixBuilder.Prune(dict, ["m1", "m3"]);
        AssertEqual(1, pruned.Count, "Prune 应剔除已删除 ID 及空白值");
        AssertEqual("a", pruned["m1"], "Prune 应保留有效条目");
        AssertTrue(TurnWireAppendixBuilder.CaptureForPersistence(new Dictionary<string, string>()) is null,
            "空映射 CaptureForPersistence 应返回 null 以便落盘省略");

        var dictReversed = new Dictionary<string, string>(StringComparer.Ordinal) { ["m1"] = "a", ["m2"] = "b" };
        AssertEqual(TurnWireAppendixBuilder.ComputeDigest(dict), TurnWireAppendixBuilder.ComputeDigest(dictReversed),
            "ComputeDigest 必须与字典插入顺序无关");
        AssertEqual(string.Empty, TurnWireAppendixBuilder.ComputeContentHash(null), "null 内容哈希应为空串");
        AssertTrue(TurnWireAppendixBuilder.ComputeContentHash("v1") != TurnWireAppendixBuilder.ComputeContentHash("v2"),
            "不同工作区知识文本哈希必须不同");

        return Task.CompletedTask;
    }

    static async Task TestKvCacheSessionStatePersistenceRoundTripAsync()
    {
        // 1) ConversationContext 生命周期：Clear 不清、Clone 深拷贝、Reset 清空
        var ctx = new ConversationContext
        {
            WorkspaceKnowledgeState = new SessionWorkspaceKnowledgeState("ws-1", "### workspace\nv1", "hash-v1")
        };
        ctx.TurnWireAppendices["u1"] = "<turn_mode scope=\"this_turn_only\">plan</turn_mode>";
        ctx.AddUserMessage("规划一下", id: "u1");

        var clone = ctx.Clone();
        clone.TurnWireAppendices["u2"] = "<referenced_paths>a.cs</referenced_paths>";
        AssertEqual(1, ctx.TurnWireAppendices.Count, "Clone 必须深拷贝 TurnWireAppendices，修改副本不得污染原上下文");
        AssertEqual("hash-v1", clone.WorkspaceKnowledgeState?.LastDeliveredHash, "Clone 必须保留 WorkspaceKnowledgeState");

        ctx.Clear();
        AssertEqual(1, ctx.TurnWireAppendices.Count, "Clear 重建消息列表时不得丢失 TurnWireAppendices");
        AssertTrue(ctx.WorkspaceKnowledgeState != null, "Clear 重建消息列表时不得丢失 WorkspaceKnowledgeState");

        ctx.Reset();
        AssertEqual(0, ctx.TurnWireAppendices.Count, "Reset 必须清空 TurnWireAppendices");
        AssertTrue(ctx.WorkspaceKnowledgeState is null, "Reset 必须清空 WorkspaceKnowledgeState");

        // 2) JSON 序列化形状：空值省去整个字段，有值完整往返，且不污染 ChatMessage 白名单（Rule-2）
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var emptyJson = JsonSerializer.Serialize(new ConversationHistoryItem(), json);
        AssertFalse(emptyJson.Contains("turnWireAppendices", StringComparison.Ordinal), "无附录的会话不得写出 turnWireAppendices");
        AssertFalse(emptyJson.Contains("workspaceKnowledgeState", StringComparison.Ordinal), "未固定知识基线的会话不得写出 workspaceKnowledgeState");

        var filled = new ConversationHistoryItem
        {
            TurnWireAppendices = new Dictionary<string, string>(StringComparer.Ordinal) { ["u1"] = "<referenced_paths>a.cs</referenced_paths>" },
            WorkspaceKnowledgeState = new SessionWorkspaceKnowledgeState("ws-1", "### workspace\nbase", "h1")
        };
        var filledJson = JsonSerializer.Serialize(filled, json);
        var restored = JsonSerializer.Deserialize<ConversationHistoryItem>(filledJson, json)!;
        AssertEqual("<referenced_paths>a.cs</referenced_paths>", restored.TurnWireAppendices!["u1"], "TurnWireAppendices 应完整 JSON 往返");
        AssertEqual("ws-1", restored.WorkspaceKnowledgeState!.WorkspaceId, "WorkspaceKnowledgeState.WorkspaceId 应完整往返");
        AssertEqual("### workspace\nbase", restored.WorkspaceKnowledgeState.PinnedContent, "WorkspaceKnowledgeState.PinnedContent 应完整往返");

        // Draft 快照同样往返
        var draftJson = JsonSerializer.Serialize(new ConversationDraftSnapshot
        {
            TurnWireAppendices = filled.TurnWireAppendices,
            WorkspaceKnowledgeState = filled.WorkspaceKnowledgeState
        }, json);
        AssertTrue(draftJson.Contains("turnWireAppendices", StringComparison.Ordinal)
                   && draftJson.Contains("workspaceKnowledgeState", StringComparison.Ordinal),
            "草稿快照必须携带会话级缓存状态");

        // 3) 归档链路：StageArchiveAsync -> UpsertFromSnapshotAsync -> Store 完整透传
        using var harness = new TestHarness();
        var snapshot = new ConversationArchiveSnapshot
        {
            CapturedAt = DateTime.Now,
            ForceGenerateSummary = false,
            TurnWireAppendices = new Dictionary<string, string>(StringComparer.Ordinal) { ["u1"] = "<turn_mode scope=\"this_turn_only\">x</turn_mode>" },
            WorkspaceKnowledgeState = new SessionWorkspaceKnowledgeState("ws-1", null, string.Empty),
            Messages = [new ModelChatMessage { Id = "u1", Role = "user", Content = "hello", Timestamp = DateTime.Now }]
        };
        var store = new QueueArchiveStore();
        using var service = new ConversationArchiveService(store, store, new TestTitleGenerator(), harness.PathService, Log.ForContext<ConversationArchiveService>());
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ArchiveCompleted += (_, _) => completion.TrySetResult(true);
        await service.StageArchiveAsync(snapshot);
        await AwaitWithTimeout(completion.Task, "kv-cache archive completion");
        var saved = store.SavedItems.Single();
        AssertEqual("<turn_mode scope=\"this_turn_only\">x</turn_mode>", saved.TurnWireAppendices!["u1"], "归档服务应透传 TurnWireAppendices");
        AssertEqual("ws-1", saved.WorkspaceKnowledgeState!.WorkspaceId, "归档服务应透传空基线 WorkspaceKnowledgeState");
        AssertEqual<string?>(null, saved.WorkspaceKnowledgeState.PinnedContent, "空基线的 PinnedContent=null 应保持 null");

        AssertFalse(typeof(ModelChatMessage).GetProperties().Any(p =>
                p.Name.Contains("Appendix", StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains("WorkspaceKnowledge", StringComparison.OrdinalIgnoreCase)),
            "会话级 KV 缓存状态绝不得添加到 ChatMessage 上（Rule-2 白名单）");
    }

    static async Task TestBackgroundJobBoundaryPersistenceAndTitleFilterAsync()
    {
        await using var jobs = new BackgroundJobService(Log.Logger);
        var job = jobs.StartJob(
            conversationId: "conv-bg-kv",
            kind: BackgroundJobKind.ShellCommand,
            title: "dotnet test",
            runner: (_, _) => Task.FromResult(new BackgroundJobCompletion(BackgroundJobState.Succeeded, "all passed", 0)),
            isDaemon: false);
        await jobs.WaitForJobAsync(job.JobId, TimeSpan.FromSeconds(5), CancellationToken.None, "conv-bg-kv");

        var added = new List<ModelChatMessage>();
        static string FormatTs(DateTime ts) => $"[消息元数据] 发送时间：{ts:yyyy-MM-dd HH:mm:ss}\n";

        var injector = new BackgroundJobBoundaryInjector(jobs, "conv-bg-kv", FormatTs, added.Add);
        var dequeued = injector.DequeueBoundaryMessages();
        AssertEqual(1, dequeued.Count, "完成的非守护后台任务应出队 1 条通知");
        var boundary = dequeued[0];
        AssertFalse(boundary.IsUserAuthored, "后台通知绝不得标记为 IsUserAuthored");
        AssertEqual(FormatTs(boundary.Timestamp) + boundary.Content, boundary.WireText,
            "后台通知 WireText 必须与 BuildMessagesCore 时间戳前缀逐字节一致");

        injector.OnBoundaryMessageInjected(boundary, currentTimeline: null);
        AssertEqual(1, added.Count, "OnBoundaryMessageInjected 应回调 onMessageAdded 持久化隐藏消息");
        var hiddenMsg = added[0];
        AssertEqual(boundary.Id, hiddenMsg.Id, "持久化消息 ID 必须与边界消息一致");
        AssertEqual("user", hiddenMsg.Role, "隐藏消息角色应为 user");
        AssertTrue(hiddenMsg.IsHidden, "后台通知落入会话历史必须标记 IsHidden=true");
        AssertFalse(hiddenMsg.IsBubbleVisible, "隐藏后台通知不得在 UI 气泡中可见");
        AssertEqual(boundary.Timestamp, hiddenMsg.Timestamp, "持久化时间戳必须与 WireText 匹配");

        // 标题生成过滤：跳过隐藏的 <background_job_completed>，但保留普通定时任务隐藏指令
        var titleContext = ConversationTitleGenerator.BuildContext(
        [
            new ModelChatMessage { Role = "user", Content = "帮我修复缓存命中率问题" },
            hiddenMsg,
            new ModelChatMessage { Role = "assistant", Content = "已完成修复" }
        ]);
        AssertEqual(2, titleContext.Count, "BuildContext 应跳过隐藏的后台任务完成通知");
        AssertFalse(titleContext.Any(e => e.Content.Contains("<background_job_completed", StringComparison.Ordinal)),
            "标题生成上下文不得混入后台任务通知");

        var cronContext = ConversationTitleGenerator.BuildContext(
        [
            new ModelChatMessage { Role = "user", Content = "定时巡检日报", IsHidden = true },
            new ModelChatMessage { Role = "assistant", Content = "一切正常" }
        ]);
        AssertEqual(2, cronContext.Count, "定时任务的普通隐藏指令仍应参与标题生成");
    }

    static Task TestOpenRouterAnthropicCacheControlGatingAndSerializationAsync()
    {
        static EffectiveOpenAiModel MakeModel(string preset, string baseUrl, string modelId)
            => new(preset, preset, baseUrl, "sk-test", modelId, 0.7, 64000, ProviderProtocol.ChatCompletions, ReasoningEffort.Auto);

        static ResolvedModelMetadata MakeMeta(string? selectedOpenRouterId)
            => new(
                "p1",
                "custom-alias",
                new ModelMatchResult(
                    selectedOpenRouterId == null ? ModelMatchStatus.Unmatched : ModelMatchStatus.Matched,
                    selectedOpenRouterId,
                    null, null, null, null, true, [], [], "rev", false, false),
                new ResolvedMetadataValue<long>(200_000, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<long?>(64_000, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault),
                new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault),
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                []);

        // OpenRouter + Anthropic -> 启用
        AssertTrue(ChatCompletionsTransport.ShouldEnableOpenRouterAnthropicCacheControl(
                MakeModel("OpenRouter", "https://openrouter.ai/api/v1", "anthropic/claude-sonnet-4"), null),
            "OpenRouter + anthropic/* 必须启用顶层 cache_control");
        AssertTrue(ChatCompletionsTransport.ShouldEnableOpenRouterAnthropicCacheControl(
                MakeModel("Custom", "https://openrouter.ai/api/v1", "claude-alias"), MakeMeta("anthropic/claude-opus-4.5")),
            "openrouter.ai 主机 + 元数据命中 anthropic/* 应启用顶层 cache_control");

        // 非 Anthropic / 非 OpenRouter -> 严格关闭（避免第三方端点 400）
        AssertFalse(ChatCompletionsTransport.ShouldEnableOpenRouterAnthropicCacheControl(
                MakeModel("OpenRouter", "https://openrouter.ai/api/v1", "openai/gpt-5"), MakeMeta("openai/gpt-5")),
            "OpenRouter 非 Anthropic 模型不得注入 cache_control");
        AssertFalse(ChatCompletionsTransport.ShouldEnableOpenRouterAnthropicCacheControl(
                MakeModel("OrcaRouter", "https://api.orcarouter.ai/v1", "anthropic/claude-sonnet-4"), MakeMeta("anthropic/claude-sonnet-4")),
            "OrcaRouter 端点绝不得注入 OpenRouter 顶层 cache_control");
        AssertFalse(ChatCompletionsTransport.ShouldEnableOpenRouterAnthropicCacheControl(
                MakeModel("OpenAI", "https://api.openai.com/v1", "gpt-5"), null),
            "官方 OpenAI 端点不得注入 cache_control");

        // 序列化验证：启用时正确写出 {"cache_control":{"type":"ephemeral"}}，关闭时完全不含
        var baseOptions = new ChatCompletionOptions { MaxOutputTokenCount = 4096 };
        var disabled = ChatCompletionsTransport.PrepareOptions(baseOptions, 4096, promptCacheKey: null, enableOpenRouterAnthropicCacheControl: false);
        var disabledJson = ModelReaderWriter.Write(disabled).ToString();
        AssertFalse(disabledJson.Contains("cache_control", StringComparison.Ordinal), "未启用时不得序列化 cache_control");

        var enabled = ChatCompletionsTransport.PrepareOptions(baseOptions, 4096, promptCacheKey: null, enableOpenRouterAnthropicCacheControl: true);
        var enabledJson = ModelReaderWriter.Write(enabled).ToString();
        using var doc = JsonDocument.Parse(enabledJson);
        AssertTrue(doc.RootElement.TryGetProperty("cache_control", out var cc)
                   && cc.TryGetProperty("type", out var ccType)
                   && ccType.GetString() == "ephemeral",
            $"启用时必须序列化标准顶层 cache_control.type=ephemeral，实际 JSON={enabledJson}");

        return Task.CompletedTask;
    }
}
