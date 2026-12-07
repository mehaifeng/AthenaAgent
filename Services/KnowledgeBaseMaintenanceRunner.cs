using Athena.UI.Models;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiModelRole = Athena.UI.Models.AiModelRole;
using ReasoningEffort = Athena.UI.Models.ReasoningEffort;
// OpenAI SDK Experimental 面（OPENAI001）：本文件直接使用 Responses 类型。
#pragma warning disable OPENAI001

namespace Athena.UI.Services;

/// <summary>
/// 无 UI 的知识库整理 Agent 执行器：复用统一 <see cref="AgentLoopEngine"/>（双协议流式、
/// 瞬时断流重试、重复失败熔断、单轮只读工具并发与 Layer-1 清理），
/// 严格受限于 <see cref="TrustedRoutineGrant"/>（授权工具名单 + 知识库根目录）与 30 轮上限。
/// </summary>
public sealed class KnowledgeBaseMaintenanceRunner
{
    private const int MaxIterations = 30;

    private static readonly AgentLoopPolicy RunnerPolicy = new()
    {
        MaxIterations = MaxIterations,
        EnableToolResultClearing = true,
        EnableCompaction = false,
        EnableStreamRetries = true,
        EnableTruncationRepair = true,
        EnableContentlessTruncationRepair = false,
        EnableStreamingEarlyDispatch = false,
        ThrowOnStreamFailure = false,
        EmitDiagnosticTextOnStop = false,
        TrackContextMessages = true,
        DefaultEmptyArgumentsToEmptyObject = true,
        SwallowToolExceptions = true,
        ReportContentlessInterruption = false,
        EmitFinalReasoningMessage = false
    };

    private readonly IConfigService _configService;
    private readonly IFunctionRegistry _functionRegistry;
    private readonly IPlatformPathService _pathService;
    private readonly ILogger _logger;
    private readonly ILocalizationService? _localizationService;
    private readonly AgentLoopEngine _loopEngine;

    private string GetLocalized(string key, string defaultValue)
        => _localizationService?.GetString(key, defaultValue) ?? defaultValue;

    // 整理只需读/搜/改/删 —— 明确不含 create_new_memory（整理阶段不应新建）与 dispatch_subagents。
    private static readonly string[] AllowedTools =
    {
        "recall_from_memory", "get_file_info", "search_in_file", "get_document_outline",
        "read_system_file", "list_system_directory", "modify_system_file", "write_system_file",
        "delete_system_file"
    };

    private const string SystemPrompt =
        "You are the knowledge-base maintenance agent. Your ONLY job is to consolidate duplicate or near-duplicate " +
        "memory files into a single canonical file per topic, WITHOUT losing any unique fact.\n\n" +
        "Rules:\n" +
        "- For each duplicate group provided, choose the best canonical file (the most complete, or the most clearly named).\n" +
        "- MERGE every unique fact, nuance, date, and preference from the other files into the canonical file using " +
        "modify_system_file or write_system_file. Lose nothing. When two facts conflict, keep the more recent / more specific one.\n" +
        "- Only AFTER the canonical file safely contains all merged content, delete the now-redundant files with delete_system_file. " +
        "NEVER delete a file before its content has been merged.\n" +
        "- Do NOT invent facts. If a group actually contains files about different topics, skip that group and leave it untouched.\n" +
        "- Memory file paths are relative to the knowledge base root; pass them directly to the file tools.\n" +
        "- Work autonomously; do not ask questions.\n" +
        "- When finished, reply with a concise plain-text summary: which files were merged into which, and which were deleted.";

    public KnowledgeBaseMaintenanceRunner(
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
        _logger = logger.ForContext<KnowledgeBaseMaintenanceRunner>();
        _localizationService = localizationService;
        _loopEngine = loopEngine ?? new AgentLoopEngine();
    }

    /// <summary>
    /// 本例程的全部能力：声明给模型的那几个工具，加上知识库目录。审批闸门只对这份授权自动放行，
    /// 文件工具只能碰知识库之内（含软链解析后的真实位置）。
    /// </summary>
    internal static TrustedRoutineGrant CreateGrant(string knowledgeBaseRoot)
        => new("knowledge-base maintenance", AllowedTools, knowledgeBaseRoot);

    /// <summary>
    /// 运行一轮整理。instruction 由调用方（服务）拼装：知识库根路径 + 疑似重复文件分组清单。
    /// 返回 (是否成功, 简报文本)。
    /// </summary>
    public async Task<(bool Success, string Summary)> RunAsync(string instruction, CancellationToken cancellationToken)
    {
        var config = _configService.Load();
        // Leave reasoning effort at the provider default for maintenance calls; auxiliary role sends no temperature.
        var effective = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.KnowledgeMaintenance)
            with { Effort = ReasoningEffort.Auto };
        var providerId = config.AiModels.KnowledgeMaintenance.ProviderId ?? "kb-maintenance";

        if (string.IsNullOrWhiteSpace(effective.ApiKey) || string.IsNullOrWhiteSpace(effective.Model))
        {
            return (false, GetLocalized("KbMaint.ModelNotConfigured", "Maintenance model is not configured (missing API Key or model)."));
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
            return (false, string.Format(GetLocalized("KbMaint.ClientInitFailed", "Failed to initialize the maintenance model client: {0}"), ex.Message));
        }

        var tools = _functionRegistry.GetToolDefinitions(AllowedTools).OfType<ChatTool>().ToList();
        var runtime = AgentLoopEngine.BuildAuxiliaryRuntimeSnapshot(
            providerId,
            effective,
            chatClient,
            responsesClient,
            tools,
            SystemPrompt,
            config.Timeout,
            config.ContextPolicy);

        var maintContext = new ConversationContext();
        maintContext.AddUserMessage(instruction, isUserAuthored: false);
        var messages = AgentLoopEngine.RebuildSimpleMessages(SystemPrompt, maintContext, runtime.Transport!);
        var grant = CreateGrant(_pathService.GetKnowledgeBaseDirectory());

        var loopRequest = new AgentLoopRequest
        {
            Runtime = runtime,
            Messages = messages,
            Context = maintContext,
            FunctionRegistry = _functionRegistry,
            Policy = RunnerPolicy,
            GetRetryOptions = () => _configService.Load().ProviderRetry,
            GetApprovalMode = () => _configService.Load().ToolApprovalMode,
            GetSensitiveLocations = () => SensitiveLocations.From(_configService.Load().FileSystemPolicy, _configService.ConfigFilePath),
            GetMaxParallelToolCalls = () => Math.Max(1, _configService.Load().MaxParallelToolCalls),
            RebuildMessages = () => AgentLoopEngine.RebuildSimpleMessages(SystemPrompt, maintContext, runtime.Transport!),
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
            GetLocalized = GetLocalized
        };

        var observer = new MaintenanceLoopObserver(_logger);
        using var outerApprovalScope = ToolApprovalContext.EnterTrusted(grant);

        try
        {
            var outcome = await _loopEngine.RunAsync(loopRequest, observer, cancellationToken).ConfigureAwait(false);
            if (outcome.MaxIterationsReached)
            {
                return (false, GetLocalized("KbMaint.MaxStepsReached", "Maximum steps reached before maintenance completed."));
            }
            if (!outcome.Succeeded)
            {
                var err = outcome.Failure?.Message ?? "Unknown model error";
                _logger.Error("Maintenance agent model invocation failed: {Error}", err);
                return (false, string.Format(GetLocalized("KbMaint.ModelCallFailed", "Model call failed: {0}"), err));
            }

            return (true, string.IsNullOrWhiteSpace(outcome.FinalText)
                ? GetLocalized("KbMaint.CompletedNoSummary", "(Maintenance completed, no summary)")
                : outcome.FinalText.Trim());
        }
        catch (OperationCanceledException)
        {
            return (false, GetLocalized("KbMaint.Canceled", "Maintenance was canceled."));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Maintenance agent run exception");
            return (false, string.Format(GetLocalized("KbMaint.Exception", "Maintenance exception: {0}"), ex.Message));
        }
    }

    private sealed class MaintenanceLoopObserver(ILogger logger) : IAgentLoopObserver
    {
        public void OnToolCompleted(ToolCallInfo call, int index, FunctionResult result, string resultJson)
            => logger.Information("Maintenance agent called {Tool} -> {Ok}", call.FunctionName, result.Success);
    }

    private sealed class ActionScope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
