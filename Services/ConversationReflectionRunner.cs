using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;
using AiModelRole = Athena.UI.Models.AiModelRole;
using ReasoningEffort = Athena.UI.Models.ReasoningEffort;
#pragma warning disable OPENAI001

namespace Athena.UI.Services;

/// <summary>
/// 无 UI 的后台对话反思 Agent 执行器：完全复用统一 <see cref="AgentLoopEngine"/>，
/// 受 <see cref="TrustedRoutineGrant"/> 严格限定：仅可只读检索归档会话，并仅在 KnowledgeBase 根目录内更新记忆与 UserProfile.md；
/// 禁止终端、外部写、创建 Skill 或触碰知识库外任意路径。
/// </summary>
public sealed class ConversationReflectionRunner
{
    private const int MaxIterations = 20;

    private static readonly AgentLoopPolicy RunnerPolicy = new()
    {
        MaxIterations = MaxIterations,
        EnableToolResultClearing = true,
        EnableCompaction = false,
        EnableStreamRetries = true,
        EnableTruncationRepair = true,
        EnableContentlessTruncationRepair = false,
        EnableStreamingEarlyDispatch = true,
        ThrowOnStreamFailure = false,
        EmitDiagnosticTextOnStop = false,
        TrackContextMessages = true,
        DefaultEmptyArgumentsToEmptyObject = true,
        SwallowToolExceptions = true,
        ReportContentlessInterruption = false,
        EmitFinalReasoningMessage = false
    };

    // 严格只读归档检索 + 知识库内记忆读写（不含 delete、terminal、create_or_update_skill 或 dispatch_subagents）。
    public static readonly string[] AllowedTools =
    {
        "list_conversations", "search_conversations", "read_conversation",
        "recall_from_memory", "read_system_file", "list_system_directory",
        "modify_system_file", "create_new_memory"
    };

    private const string SystemPrompt =
        "You are AthenaAgent's asynchronous reflection routine. Review the newly updated conversations listed in the user prompt, " +
        "extract durable, evidence-backed insights about the user's personality, communication style, working habits, decision principles, " +
        "preferences, and hard-won lessons, and consolidate them into the knowledge base.\n\n" +
        "Strict Rules:\n" +
        "- ONLY record facts with explicit evidence from the inspected conversations. Never fabricate or over-generalize personality traits.\n" +
        "- Inspect conversations efficiently using `read_conversation` (read summary first, paginate messages).\n" +
        "- Update `UserProfile.md` via `modify_system_file` when clear new preferences or enduring habits appear; keep it concise and well-structured.\n" +
        "- For topic-specific reusable lessons, first check `recall_from_memory` and update existing notes instead of creating duplicates.\n" +
        "- Never touch files outside the KnowledgeBase root; memory file paths are relative to KnowledgeBase.\n" +
        "- Work autonomously without asking questions. Finish with a concise plain-text summary of what was refined (or 'No durable updates needed').";

    private readonly IConfigService _configService;
    private readonly IFunctionRegistry _functionRegistry;
    private readonly IPlatformPathService _pathService;
    private readonly ILogger _logger;
    private readonly ILocalizationService? _localizationService;
    private readonly AgentLoopEngine _loopEngine;

    public ConversationReflectionRunner(
        IConfigService configService,
        IFunctionRegistry functionRegistry,
        IPlatformPathService pathService,
        ILogger logger,
        ILocalizationService? localizationService = null,
        AgentLoopEngine? loopEngine = null)
    {
        _configService = configService;
        _functionRegistry = functionRegistry;
        _pathService = pathService;
        _logger = logger.ForContext<ConversationReflectionRunner>();
        _localizationService = localizationService;
        _loopEngine = loopEngine ?? new AgentLoopEngine();
    }

    public static TrustedRoutineGrant CreateGrant(string knowledgeBaseRoot)
        => new("conversation reflection", AllowedTools, knowledgeBaseRoot);

    public async Task<(bool Success, string Summary)> RunAsync(string instruction, CancellationToken cancellationToken)
    {
        var config = _configService.Load();
        // 辅助角色（KnowledgeMaintenance）严禁发送 temperature（与 AGENTS.md 铁律一致）。
        var effective = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.KnowledgeMaintenance)
            with { Effort = ReasoningEffort.Auto };
        var providerId = config.AiModels.KnowledgeMaintenance.ProviderId ?? "kb-reflection";

        if (string.IsNullOrWhiteSpace(effective.ApiKey) || string.IsNullOrWhiteSpace(effective.Model))
        {
            return (false, "Reflection model is not configured (missing KnowledgeMaintenance API Key or model).");
        }

        var isResponses = ResponsesCallHelpers.ShouldUseResponses(effective);
        ChatClient chatClient;
        ResponsesClient? responsesClient = null;
        try
        {
            var client = OpenAiModelRuntimeFactory.CreateClient(effective, config.Timeout);
            chatClient = client.GetChatClient(effective.Model);
            if (isResponses)
            {
                responsesClient = ResponsesCallHelpers.CreateResponsesClient(effective, config.Timeout);
            }
        }
        catch (Exception ex)
        {
            return (false, $"Failed to initialize reflection model client: {ex.Message}");
        }

        var tools = _functionRegistry.GetToolDefinitions(AllowedTools).OfType<ChatTool>().ToList();
        var runtime = AgentLoopEngine.BuildAuxiliaryRuntimeSnapshot(
            providerId, effective, chatClient, responsesClient, tools, SystemPrompt, config.Timeout, config.ContextPolicy);

        var ctx = new ConversationContext { SessionMode = AppMode.Peripatos };
        ctx.AddUserMessage(instruction, isUserAuthored: false);
        var messages = AgentLoopEngine.RebuildSimpleMessages(SystemPrompt, ctx, runtime.Transport!);
        var grant = CreateGrant(_pathService.GetKnowledgeBaseDirectory());

        var loopRequest = new AgentLoopRequest
        {
            Runtime = runtime,
            Messages = messages,
            Context = ctx,
            FunctionRegistry = _functionRegistry,
            Policy = RunnerPolicy,
            GetRetryOptions = () => _configService.Load().ProviderRetry,
            GetApprovalMode = () => _configService.Load().ToolApprovalMode,
            GetSensitiveLocations = () => SensitiveLocations.From(_configService.Load().FileSystemPolicy, _configService.ConfigFilePath),
            GetMaxParallelToolCalls = () => Math.Max(1, _configService.Load().MaxParallelToolCalls),
            RebuildMessages = () => AgentLoopEngine.RebuildSimpleMessages(SystemPrompt, ctx, runtime.Transport!),
            EnterToolScope = scopeReq =>
            {
                var cancelScope = ToolExecutionContext.Enter(scopeReq.CancellationToken);
                var approvalScope = ToolApprovalContext.EnterTrusted(grant);
                return new ActionScope(() =>
                {
                    approvalScope.Dispose();
                    cancelScope.Dispose();
                });
            },
            GetLocalized = (key, fallback) => _localizationService?.GetString(key, fallback) ?? fallback
        };

        var observer = new ReflectionObserver(_logger);
        using var outerScope = ToolApprovalContext.EnterTrusted(grant);

        try
        {
            var outcome = await _loopEngine.RunAsync(loopRequest, observer, cancellationToken).ConfigureAwait(false);
            if (outcome.MaxIterationsReached)
                return (false, "Reflection reached max step budget before finishing.");
            if (!outcome.Succeeded)
                return (false, $"Reflection model call failed: {outcome.Failure?.Message ?? "Unknown error"}");

            return (true, string.IsNullOrWhiteSpace(outcome.FinalText)
                ? "(Reflection completed with no summary)"
                : outcome.FinalText.Trim());
        }
        catch (OperationCanceledException)
        {
            return (false, "Reflection canceled.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Conversation reflection run exception");
            return (false, $"Reflection exception: {ex.Message}");
        }
    }

    private sealed class ReflectionObserver(ILogger logger) : IAgentLoopObserver
    {
        public void OnToolCompleted(ToolCallInfo call, int index, FunctionResult result, string resultJson)
            => logger.Debug("Reflection runner called {Tool} -> {Ok}", call.FunctionName, result.Success);
    }

    private sealed class ActionScope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
