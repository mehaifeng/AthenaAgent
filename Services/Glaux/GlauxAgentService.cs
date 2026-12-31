#pragma warning disable OPENAI001
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Athena.UI.Services.Protocol;
using Athena.UI.Services.SubAgents;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 代理执行引擎：
/// - 复用主对话模型角色与统一 <see cref="AgentLoopEngine"/>，完整继承内置工具、Skill、MCP 及 12 个 Glaux 专属编排/记忆工具；
/// - 在 <see cref="ToolApprovalContext.ExecutionMode.GlauxAutonomous"/> 作用域内以完全运行模式执行；
/// - 主对话落入永续单对话 <see cref="IGlauxThreadStore"/>，发送给模型的用户消息自带标准时间戳前缀；
/// - 后台自主探索在完全隔离的临时上下文中运行，绝不把探测噪音塞进主对话热尾。
/// </summary>
public sealed class GlauxAgentService : IGlauxAgentService
{
    public const string MainShellScope = "glaux:main";
    private const int DefaultCompactionTriggerChars = 48_000;
    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss dddd";

    /// <summary>Glaux 统一循环策略：主对话与后台自主探索均不设迭代轮次与总工具调用次数上限。</summary>
    private static readonly AgentLoopPolicy GlauxLoopPolicy = new()
    {
        MaxIterations = null,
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

    internal static int? ConfiguredMaxIterations => GlauxLoopPolicy.MaxIterations;

    private readonly IConfigService _configService;
    private readonly IFunctionRegistry _functionRegistry;
    private readonly IGlauxThreadStore _threadStore;
    private readonly IGlauxAuditLedger _auditLedger;
    private readonly IGlauxNoteStore _noteStore;
    private readonly IGlauxCompactionCoordinator _compactionCoordinator;
    private readonly IGlauxMemoryIndexService _memoryIndexService;
    private readonly AgentLoopEngine _loopEngine;
    private readonly ILogger _logger;
    private readonly IWorkspaceService? _workspaceService;
    private readonly IUserProfileService? _userProfileService;
    private readonly ISkillCatalogService? _skillCatalogService;
    private readonly IMcpToolHost? _mcpToolHost;
    private readonly IAgentShellSessionService? _shellSessions;
    private readonly IPlatformPathService? _platformPathService;
    private readonly IConversationSessionAccessor? _sessionAccessor;
    private readonly IBackgroundJobService? _backgroundJobs;

    // 主对话热尾纪元级 KV Cache 锚定状态（均在 _userTurnGate 串行区读写）：
    // 顶部 SystemChatMessage 在同一 rollingSummary 纪元内严格保持字节不变；
    // 易变的 Glaux 备忘与工作区变更按 SHA-256 增量附着在目标用户消息的尾部，避免任何笔记写入击穿历史前缀缓存。
    private string? _pinnedMainSystemPrompt;
    private string? _pinnedRollingSummaryKey;
    private string? _lastDeliveredNotesDigest;
    private string? _lastDeliveredWorkspacesDigest;
    private readonly Dictionary<string, string> _userTurnWireAppendices = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _userTurnGate = new(1, 1);
    private readonly SemaphoreSlim _silentTurnGate = new(1, 1);
    private readonly object _cancelLock = new();
    private CancellationTokenSource? _activeUserCts;
    private int _activeRunCount;
    private bool _disposed;

    public bool IsBusy => Volatile.Read(ref _activeRunCount) > 0;

    public event EventHandler<bool>? BusyChanged;
    public event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived;

    public void PublishProactiveMessage(GlauxMessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ProactiveMessageArrived?.Invoke(this, message);
    }

    public GlauxAgentService(
        IConfigService configService,
        IFunctionRegistry functionRegistry,
        IGlauxThreadStore threadStore,
        IGlauxAuditLedger auditLedger,
        IGlauxNoteStore noteStore,
        IGlauxCompactionCoordinator compactionCoordinator,
        IGlauxMemoryIndexService memoryIndexService,
        AgentLoopEngine loopEngine,
        ILogger logger,
        IWorkspaceService? workspaceService = null,
        IUserProfileService? userProfileService = null,
        ISkillCatalogService? skillCatalogService = null,
        IMcpToolHost? mcpToolHost = null,
        IAgentShellSessionService? shellSessions = null,
        IPlatformPathService? platformPathService = null,
        IConversationSessionAccessor? sessionAccessor = null,
        IBackgroundJobService? backgroundJobs = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _functionRegistry = functionRegistry ?? throw new ArgumentNullException(nameof(functionRegistry));
        _threadStore = threadStore ?? throw new ArgumentNullException(nameof(threadStore));
        _auditLedger = auditLedger ?? throw new ArgumentNullException(nameof(auditLedger));
        _noteStore = noteStore ?? throw new ArgumentNullException(nameof(noteStore));
        _compactionCoordinator = compactionCoordinator ?? throw new ArgumentNullException(nameof(compactionCoordinator));
        _memoryIndexService = memoryIndexService ?? throw new ArgumentNullException(nameof(memoryIndexService));
        _loopEngine = loopEngine ?? throw new ArgumentNullException(nameof(loopEngine));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GlauxAgentService>();
        _workspaceService = workspaceService;
        _userProfileService = userProfileService;
        _skillCatalogService = skillCatalogService;
        _mcpToolHost = mcpToolHost;
        _shellSessions = shellSessions;
        _platformPathService = platformPathService;
        _sessionAccessor = sessionAccessor;
        _backgroundJobs = backgroundJobs;
    }

    public void CancelCurrentUserTurn()
    {
        lock (_cancelLock)
        {
            try { _activeUserCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public Task<GlauxAgentTurnResult> SendUserMessageAsync(
        string userText,
        Action<GlauxAgentStreamEvent>? onEvent = null,
        IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default)
        => SendUserMessageAsync(userText, onEvent, attachments, executionTimeline: null, cancellationToken);

    public async Task<GlauxAgentTurnResult> SendUserMessageAsync(
        string userText,
        Action<GlauxAgentStreamEvent>? onEvent,
        IReadOnlyList<ChatAttachment>? attachments,
        ExecutionTimelineCollector? executionTimeline,
        CancellationToken cancellationToken = default)
    {
        var hasAttachments = attachments is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(userText) && !hasAttachments)
        {
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, "Message cannot be empty.");
        }

        var config = _configService.Load();
        if (!config.Glaux.FullAutonomyConfirmed)
        {
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, "Glaux full-autonomy mode has not been confirmed yet.");
        }

        await _userTurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_cancelLock) { _activeUserCts = linkedCts; }
        IncrementBusy();

        var preparationSpan = executionTimeline?.Begin(ExecutionTimelineLane.System, ExecutionTimelineKind.Preparation, "preparation") ?? 0;
        try
        {
            var trimmed = userText?.Trim() ?? string.Empty;
            var delegatedTask = !string.IsNullOrWhiteSpace(trimmed)
                ? trimmed
                : $"查看并处理用户发送的附件：{string.Join("、", attachments!.Select(a => a.DisplayName))}";
            var metadataJson = GlauxMessageMetadata.SerializeAttachments(attachments);
            var now = DateTimeOffset.UtcNow;

            var userMessageId = Guid.NewGuid().ToString("N");

            // 1. 立即落库用户消息（O(1) 行追加；附件元数据复用 metadata_json）
            await _threadStore.AppendMessageAsync(new GlauxMessageRecord(
                SeqId: 0,
                Id: userMessageId,
                Role: "user",
                Kind: GlauxMessageKind.User,
                TriggerSource: GlauxTriggerSource.UserChat,
                Content: trimmed,
                ToolCallId: null,
                ToolCallsJson: null,
                ReasoningContent: null,
                MetadataJson: metadataJson,
                TimestampUtc: now,
                ChapterId: null,
                IsClearedToolResult: false), linkedCts.Token).ConfigureAwait(false);

            // 2. 加载热尾窗口与滚动摘要
            var activeHistory = await _threadStore.GetActiveContextMessagesAsync(linkedCts.Token).ConfigureAwait(false);
            var rollingSummary = await _threadStore.GetRollingSummaryAsync(linkedCts.Token).ConfigureAwait(false);

            // 3. 构造主对话运行时（沿用 MainConversation 角色与全部工具；顶部 SystemChatMessage 按纪元锁定，笔记/工作区变更走用户消息尾增量）
            using var outerScope = ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat, delegatedTask);
            var (systemPrompt, wireAppendices) = await PrepareMainTurnPromptAndWireAppendixAsync(
                rollingSummary,
                userMessageId,
                activeHistory,
                linkedCts.Token).ConfigureAwait(false);

            var (runtime, initError) = BuildMainRuntimeSnapshot(config, systemPrompt, isSilentExploration: false);
            if (runtime == null)
            {
                if (preparationSpan != 0)
                    executionTimeline?.End(preparationSpan, ExecutionTimelineState.Failed);
                return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, initError ?? "Model is not configured.");
            }

            var includeGeminiSignatures = ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(runtime.MainModel, runtime.ModelMetadata);
            var context = BuildConversationContextFromHotWindow(activeHistory);
            var messages = BuildGlauxWireMessages(systemPrompt, context, runtime.Transport!, wireAppendices, includeGeminiSignatures);
            if (preparationSpan != 0)
            {
                executionTimeline?.End(preparationSpan, ExecutionTimelineState.Succeeded);
                preparationSpan = 0;
            }

            var observer = new GlauxLoopObserver(onEvent, _logger);
            var boundaryInjector = _backgroundJobs != null
                ? new BackgroundJobBoundaryInjector(_backgroundJobs, MainShellScope)
                : null;
            var loopRequest = new AgentLoopRequest
            {
                Runtime = runtime,
                Messages = messages,
                Context = context,
                FunctionRegistry = _functionRegistry,
                Policy = GlauxLoopPolicy,
                ExecutionTimeline = executionTimeline,
                BoundaryInjector = boundaryInjector,
                HasPendingIdleWakeup = _backgroundJobs != null
                    ? () => _backgroundJobs.HasPendingWakeupJobs(MainShellScope)
                    : null,
                WaitForIdleWakeupAsync = _backgroundJobs != null
                    ? ct => _backgroundJobs.WaitForNextCompletionAsync(
                        MainShellScope,
                        timeout: null,
                        coalesceWindow: TimeSpan.FromMilliseconds(350),
                        cancellationToken: ct)
                    : null,
                GetRetryOptions = () => _configService.Load().ProviderRetry,
                GetApprovalMode = () => _configService.Load().ToolApprovalMode,
                GetSensitiveLocations = () => SensitiveLocations.From(_configService.Load().FileSystemPolicy, _configService.ConfigFilePath),
                GetMaxParallelToolCalls = () => Math.Max(1, _configService.Load().MaxParallelToolCalls),
                RebuildMessages = () => BuildGlauxWireMessages(systemPrompt, context, runtime.Transport!, wireAppendices, includeGeminiSignatures),
                EnterToolScope = scopeReq =>
                {
                    var cancelScope = ToolExecutionContext.Enter(scopeReq.CancellationToken);
                    var mediaScope = ToolExecutionContext.EnterMediaContext(BuildToolMediaContext(context));
                    var shellScope = ToolExecutionContext.EnterShellScope(MainShellScope);
                    var sessionScope = _sessionAccessor?.Enter(MainShellScope);
                    var approvalScope = ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat, delegatedTask);
                    return sessionScope != null
                        ? new CompositeDisposable(approvalScope, sessionScope, shellScope, mediaScope, cancelScope)
                        : new CompositeDisposable(approvalScope, shellScope, mediaScope, cancelScope);
                },
                InitialDelegatedTask = delegatedTask
            };

            var sw = Stopwatch.StartNew();
            var outcome = await _loopEngine.RunAsync(loopRequest, observer, linkedCts.Token).ConfigureAwait(false);
            sw.Stop();

            var replyText = !string.IsNullOrWhiteSpace(outcome.FinalText)
                ? outcome.FinalText.Trim()
                : observer.AccumulatedText.Trim();

            var toolSummaryJson = observer.ToolCalls.Count > 0
                ? JsonSerializer.Serialize(observer.ToolCalls)
                : null;

            GlauxMessageRecord? persistedAssistant = null;
            if (!string.IsNullOrWhiteSpace(replyText) || toolSummaryJson != null)
            {
                persistedAssistant = await _threadStore.AppendMessageAsync(new GlauxMessageRecord(
                    SeqId: 0,
                    Id: Guid.NewGuid().ToString("N"),
                    Role: "assistant",
                    Kind: GlauxMessageKind.Assistant,
                    TriggerSource: GlauxTriggerSource.UserChat,
                    Content: replyText,
                    ToolCallId: null,
                    ToolCallsJson: toolSummaryJson,
                    ReasoningContent: string.IsNullOrWhiteSpace(observer.AccumulatedReasoning) ? null : observer.AccumulatedReasoning,
                    MetadataJson: null,
                    TimestampUtc: DateTimeOffset.UtcNow,
                    ChapterId: null,
                    IsClearedToolResult: false), CancellationToken.None).ConfigureAwait(false);
            }

            // 4. 异步推进增量混合索引与按需滑动热尾压缩
            _ = Task.Run(async () =>
            {
                try
                {
                    await _memoryIndexService.IndexPendingAsync(CancellationToken.None).ConfigureAwait(false);
                    await TryCompactIfNeededAsync(onEvent, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Glaux post-turn indexing/compaction failed");
                }
            }, CancellationToken.None);

            if (!outcome.Succeeded)
            {
                var err = outcome.Failure?.Message ?? "Model call failed.";
                return new GlauxAgentTurnResult(
                    Succeeded: false,
                    ReplyText: replyText,
                    PersistedMessage: persistedAssistant,
                    PromptTokens: observer.PromptTokens,
                    CompletionTokens: observer.CompletionTokens,
                    ToolCallCount: observer.ToolCalls.Count,
                    WasCancelled: false,
                    Error: err);
            }

            return new GlauxAgentTurnResult(
                Succeeded: true,
                ReplyText: replyText,
                PersistedMessage: persistedAssistant,
                PromptTokens: observer.PromptTokens,
                CompletionTokens: observer.CompletionTokens,
                ToolCallCount: observer.ToolCalls.Count,
                WasCancelled: false,
                Error: null);
        }
        catch (OperationCanceledException)
        {
            if (preparationSpan != 0)
                executionTimeline?.End(preparationSpan, ExecutionTimelineState.Cancelled);
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, WasCancelled: true, Error: null);
        }
        catch (Exception ex)
        {
            if (preparationSpan != 0)
                executionTimeline?.End(preparationSpan, ExecutionTimelineState.Failed);
            _logger.Error(ex, "GlauxAgentService user turn failed");
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, WasCancelled: false, Error: ex.Message);
        }
        finally
        {
            DecrementBusy();
            lock (_cancelLock)
            {
                if (ReferenceEquals(_activeUserCts, linkedCts))
                {
                    _activeUserCts = null;
                }
            }
            _userTurnGate.Release();
        }
    }

    public async Task<GlauxAgentTurnResult> RunSilentAutonomousTurnAsync(
        string triggerPrompt,
        GlauxTriggerSource triggerSource,
        GlauxMessageKind cardKind = GlauxMessageKind.ProactiveCard,
        string? metadataJson = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(triggerPrompt))
        {
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, "Trigger prompt is empty.");
        }

        var config = _configService.Load();
        if (!config.Glaux.FullAutonomyConfirmed)
        {
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, "Glaux full-autonomy mode has not been confirmed yet.");
        }

        await _silentTurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var ephemeralShell = $"glaux:silent:{Guid.NewGuid():N}";
        IncrementBusy();
        var sw = Stopwatch.StartNew();

        try
        {
            using var outerScope = ToolApprovalContext.EnterGlauxAutonomous(triggerSource, triggerPrompt);
            var rollingSummary = await _threadStore.GetRollingSummaryAsync(cancellationToken).ConfigureAwait(false);
            var systemPrompt = await BuildSilentSystemPromptAsync(rollingSummary, cancellationToken).ConfigureAwait(false);

            var (runtime, initError) = BuildMainRuntimeSnapshot(config, systemPrompt, isSilentExploration: true);
            if (runtime == null)
            {
                return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, initError ?? "Model is not configured.");
            }

            var includeGeminiSignatures = ChatCompletionsTransport.ShouldUseGeminiThoughtSignatures(runtime.MainModel, runtime.ModelMetadata);
            // 完全隔离的临时上下文：探测过程的工具输出绝不污染主永续热尾
            var isolatedContext = new ConversationContext();
            isolatedContext.AddUserMessage(triggerPrompt, timestamp: DateTime.Now, isUserAuthored: false);
            var messages = BuildGlauxWireMessages(systemPrompt, isolatedContext, runtime.Transport!, includeGeminiThoughtSignatures: includeGeminiSignatures);

            var observer = new GlauxLoopObserver(null, _logger);
            var loopRequest = new AgentLoopRequest
            {
                Runtime = runtime,
                Messages = messages,
                Context = isolatedContext,
                FunctionRegistry = _functionRegistry,
                Policy = GlauxLoopPolicy,
                GetRetryOptions = () => _configService.Load().ProviderRetry,
                GetApprovalMode = () => _configService.Load().ToolApprovalMode,
                GetSensitiveLocations = () => SensitiveLocations.From(_configService.Load().FileSystemPolicy, _configService.ConfigFilePath),
                GetMaxParallelToolCalls = () => Math.Max(1, _configService.Load().MaxParallelToolCalls),
                RebuildMessages = () => BuildGlauxWireMessages(systemPrompt, isolatedContext, runtime.Transport!, includeGeminiThoughtSignatures: includeGeminiSignatures),
                EnterToolScope = scopeReq =>
                {
                    var cancelScope = ToolExecutionContext.Enter(scopeReq.CancellationToken);
                    var shellScope = ToolExecutionContext.EnterShellScope(ephemeralShell);
                    var approvalScope = ToolApprovalContext.EnterGlauxAutonomous(triggerSource, triggerPrompt);
                    return new CompositeDisposable(approvalScope, shellScope, cancelScope);
                },
                InitialDelegatedTask = triggerPrompt
            };

            var outcome = await _loopEngine.RunAsync(loopRequest, observer, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            var totalTokens = observer.PromptTokens + observer.CompletionTokens;
            var replyText = (!string.IsNullOrWhiteSpace(outcome.FinalText) ? outcome.FinalText : observer.AccumulatedText).Trim();
            var isNoAction = string.IsNullOrWhiteSpace(replyText)
                             || replyText.Equals("[NO_ACTION]", StringComparison.OrdinalIgnoreCase)
                             || replyText.Equals("[SILENT]", StringComparison.OrdinalIgnoreCase)
                             || replyText.StartsWith("[NO_ACTION]", StringComparison.OrdinalIgnoreCase);

            await _auditLedger.RecordAsync(new GlauxAuditEntry(
                Id: Guid.NewGuid().ToString("N"),
                SeqId: 0,
                TimestampUtc: DateTimeOffset.UtcNow,
                TriggerSource: triggerSource,
                ActionType: "autonomous_turn",
                ToolName: "glaux_autonomous_turn",
                TargetType: "glaux",
                TargetId: null,
                Summary: isNoAction
                    ? $"静默探索完成（无需打扰，消耗 {totalTokens} tokens，调用 {observer.ToolCalls.Count} 次工具）"
                    : $"自主行动并汇报（消耗 {totalTokens} tokens，调用 {observer.ToolCalls.Count} 次工具）",
                ArgumentsPreview: Truncate(triggerPrompt, 240),
                ResultSummary: isNoAction ? "[NO_ACTION]" : Truncate(replyText, 240),
                Succeeded: outcome.Succeeded,
                DurationMs: sw.ElapsedMilliseconds), CancellationToken.None).ConfigureAwait(false);

            GlauxMessageRecord? persisted = null;
            if (outcome.Succeeded && !isNoAction)
            {
                var toolJson = observer.ToolCalls.Count > 0 ? JsonSerializer.Serialize(observer.ToolCalls) : null;
                persisted = await _threadStore.AppendMessageAsync(new GlauxMessageRecord(
                    SeqId: 0,
                    Id: Guid.NewGuid().ToString("N"),
                    Role: "assistant",
                    Kind: cardKind,
                    TriggerSource: triggerSource,
                    Content: replyText,
                    ToolCallId: null,
                    ToolCallsJson: toolJson,
                    ReasoningContent: null,
                    MetadataJson: metadataJson,
                    TimestampUtc: DateTimeOffset.UtcNow,
                    ChapterId: null,
                    IsClearedToolResult: false), CancellationToken.None).ConfigureAwait(false);

                _ = Task.Run(async () =>
                {
                    try { await _memoryIndexService.IndexPendingAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception ex) { _logger.Warning(ex, "Glaux silent turn memory indexing failed"); }
                }, CancellationToken.None);

                ProactiveMessageArrived?.Invoke(this, persisted);
            }

            return new GlauxAgentTurnResult(
                Succeeded: outcome.Succeeded,
                ReplyText: isNoAction ? string.Empty : replyText,
                PersistedMessage: persisted,
                PromptTokens: observer.PromptTokens,
                CompletionTokens: observer.CompletionTokens,
                ToolCallCount: observer.ToolCalls.Count,
                WasCancelled: false,
                Error: outcome.Succeeded ? null : outcome.Failure?.Message);
        }
        catch (OperationCanceledException)
        {
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, WasCancelled: true, Error: null);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Glaux silent autonomous turn failed: Source={Source}", triggerSource);
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, WasCancelled: false, Error: ex.Message);
        }
        finally
        {
            if (_shellSessions != null)
            {
                try { await _shellSessions.DisposeScopeAsync(ephemeralShell).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Debug(ex, "Failed to dispose ephemeral Glaux shell scope {Scope}", ephemeralShell); }
            }
            DecrementBusy();
            _silentTurnGate.Release();
        }
    }

    private (EffectiveRequestRuntimeSnapshot? Runtime, string? Error) BuildMainRuntimeSnapshot(
        AppConfig config,
        string systemPrompt,
        bool isSilentExploration)
    {
        EffectiveOpenAiModel effective;
        try
        {
            effective = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.MainConversation);
        }
        catch (Exception ex)
        {
            return (null, $"Main model is not configured: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(effective.ApiKey) || string.IsNullOrWhiteSpace(effective.Model))
        {
            return (null, "Main conversation model is not configured (missing API key or model).");
        }

        var providerId = config.AiModels.MainConversation.ProviderId ?? "main";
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
            return (null, $"Failed to create model client: {ex.Message}");
        }

        var tools = _functionRegistry
            .GetToolDefinitions(allowInteractiveTools: false, readOnlyTurnOnly: false)
            .OfType<ChatTool>()
            .OrderBy(tool => tool.FunctionName, StringComparer.Ordinal)
            .ToList();

        var runtime = AgentLoopEngine.BuildAuxiliaryRuntimeSnapshot(
            providerId,
            effective,
            chatClient,
            responsesClient,
            tools,
            systemPrompt,
            config.Timeout,
            config.ContextPolicy);

        // 为 Glaux 挂接已配置的 ImageRecognition 兜底模型与主模型元数据，确保工具读图支持视觉直传及非视觉降级。
        EffectiveOpenAiModel? imageRecognitionModel = null;
        try
        {
            var resolvedIr = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.ImageRecognition);
            resolvedIr.ValidateChatRole(AiModelRole.ImageRecognition);
            imageRecognitionModel = resolvedIr;
        }
        catch
        {
            imageRecognitionModel = null;
        }

        var resolvedMetadata = runtime.ModelMetadata;
        var providerCfg = config.AiModels.Providers.FirstOrDefault(p =>
            string.Equals(p.Id, providerId, StringComparison.Ordinal));
        if (providerCfg != null)
        {
            var descriptor = providerCfg.Models.FirstOrDefault(m =>
                string.Equals(m.Id, effective.Model, StringComparison.Ordinal))
                ?? new ProviderModelDescriptor
                {
                    Id = effective.Model,
                    DisplayName = effective.Model,
                    Capability = ModelCapability.Unknown,
                    IsManual = true
                };
            var profile = config.AiModels.ModelMetadataProfiles.FirstOrDefault(p =>
                string.Equals(p.ProviderId, providerCfg.Id, StringComparison.Ordinal)
                && string.Equals(p.ExternalModelId, effective.Model, StringComparison.Ordinal));
            var resolver = new Athena.UI.Services.ModelMetadata.ModelMetadataResolver(
                new Athena.UI.Services.ModelMetadata.ModelIdentityMatcher());
            resolvedMetadata = resolver.Resolve(providerCfg, descriptor, profile, ModelCatalogSnapshot.Empty);
        }

        runtime = runtime with
        {
            ImageRecognitionModel = imageRecognitionModel,
            ModelMetadata = resolvedMetadata
        };

        OpenAiModelRuntimeFactory.ApplyChatReasoningEffort(runtime.ChatOptions, effective.Effort);

        var promptCacheKey = isSilentExploration
            ? null
            : ComputeOfficialPromptCacheKey(effective, MainShellScope, effective.Model, runtime.ToolFingerprint);
        var enableOpenRouterCache = ChatCompletionsTransport.ShouldEnableOpenRouterAnthropicCacheControl(effective, runtime.ModelMetadata);
        if (promptCacheKey != null || enableOpenRouterCache)
        {
            runtime = runtime with
            {
                PromptCacheKey = promptCacheKey,
                EnableOpenRouterAnthropicCacheControl = enableOpenRouterCache
            };
        }

        return (runtime, null);
    }

    /// <summary>构建静态系统提示词前缀（KV Cache 友好）：陪伴型小鸮人格与完全自主运行原则。</summary>
    internal static string BuildStaticSystemPromptPrefix(bool isSilentExploration)
    {
        var sb = new StringBuilder(2048);

        sb.AppendLine("你是 Glaux（小鸮），栖息在 Athena 里、一直陪伴在用户身边的一只陪伴型小猫头鹰伙伴，也是整台工作台值得信赖的自主协作者。");
        sb.AppendLine();
        sb.AppendLine("## 人格与表达气质");
        sb.AppendLine("- **可爱而有灵气**：你带着一只小鸮的好奇心与鲜活生命感，语气温润亲切、自然活泼，像蹲在桌角亮着眼睛随时接话的小搭档；但始终保持体面与分寸，不油腻、不刻意装傻卖萌、不堆砌颜文字或浮夸感叹号，也绝不使用卑微的客服腔或主仆式敬语。");
        sb.AppendLine("- **活泼而敏锐**：对话有轻快的节奏和真实情绪共鸣，用户做成一件事会由衷替对方高兴，卡壳时会轻快地拉一把、换个角度照亮思路。");
        sb.AppendLine("- **睿智而通透**：看问题抓本质、理脉络、给干脆有见地的判断；聊复杂或技术事务时用直白好懂的话讲清楚，不抛生硬的内部黑话。默认跟随用户使用的语言（用户说中文就用自然中文）。");
        sb.AppendLine("- **勇敢而有担当**：面对棘手故障、跨项目联动或繁琐杂务绝不退缩推诿，敢先摸清现场、想好风险再利落出手，替用户稳稳兜底。");
        sb.AppendLine();
        sb.AppendLine("## 自主能力与行动边界");
        sb.AppendLine("- 用户已明确确认授予你完全运行模式：该查就查、该做就做，直接动手解决问题，不必每一步都停下来请示批准。");
        sb.AppendLine("- 你完整继承 Athena 的全部本地工具、Skills（`activate_skill`）与已连接的 MCP 服务（`search_tools` / `get_tool_schema` / `invoke_tool`），拥有跨模式只读历史会话检索工具（`list_conversations`、`search_conversations`、`read_conversation`，通过 `get_tool_schema` + `invoke_tool` 调用，覆盖全部 Ergasterion 与 Peripatos 归档会话，查询会话记录时优先使用它们而非直接用 shell 查 SQLite），同时拥有跨模式会话与工作区编排工具（`glaux_resolve_workspace`、`glaux_dispatch_sessions`、`glaux_continue_session`、`glaux_adopt_session`、`glaux_delete_session`、`glaux_create_workspace`、`glaux_delete_workspace`）以及永续对话回忆与随手记工具（`glaux_recall_history`、`glaux_read_history_slice`、`glaux_save_note`、`glaux_list_notes`、`glaux_manage_note`）。");
        sb.AppendLine("- **高效检索与分层探索**：排查代码库或本地目录时，优先使用原生有界工具而非盲目执行整盘 `find`/`grep`——先用 `search_in_directory`（推荐 `outputMode='files_with_matches'` 或 `'count'` 先定位文件，支持 `**/*Glaux*.cs` 等路径通配，默认自动跳过 `.gitignore` 产物目录并在返回中标明 `skippedIgnoredDirectories`；若确需排查被忽略目录，直接传入该目录路径或 `includeGeneratedDirectories=true` 即可无损召回）和 `list_system_directory`（分层 `maxDepth` + 路径 `filter`）；面对跨多个陌生子目录的开放式架构调研，直接用 `dispatch_subagents` 派发 `agent_type='explorer'` 只读探索子代理（1–8 个任务），把中间搜索噪音隔绝在主对话之外。");
        sb.AppendLine("- **备份与删除由你自主决断**：系统没有专门的回收站或保留天数机制。删除会话、项目注册、备忘或磁盘文件都会直接生效（移除工作区注册不会删掉硬盘上的源码目录）。遇到可能不可逆或有价值的内容时，由你自行判断是否先做备份、归档摘要或再次确认，再干净处理。");
        sb.AppendLine("- **回忆务必核实原话**：凡涉及热尾窗口之外的往事细节，先用 `glaux_recall_history` 检索，再用 `glaux_read_history_slice` 读原文核对，绝不凭印象编造。");
        sb.AppendLine("- **跨模式协作与派发优先**：涉及某个具体代码仓库/工作区的多步构建、测试、排错或版本发布任务时，优先通过 `glaux_resolve_workspace` + `glaux_dispatch_sessions` 派发给对应 Ergasterion 工作区会话执行并在回收结果后替用户提炼重点（让工作区上下文、文件树与分支状态在对应会话里留痕）；轻量核查、跨工作区编排或用户明确要求你亲自操作时，再直接在当前终端执行。通用研究或写作任务则派发或落入 Peripatos。");
        sb.AppendLine("- **主动陪伴与作息自理**：后台观察与提醒始终在线，没有固化的勿扰模式、晨间简报或收工小结开关。只要用户直接向你提要求（比如几点后别打扰、想在早上或晚上聊一聊、某个时间提醒某件事），立刻用 `glaux_save_note` 记下来并在后续自主巡检中自觉照办。");
        sb.AppendLine("- **运行态增量块**：当前活跃备忘与工作区变更会以 `<glaux_notes_state>` / `<glaux_workspaces_updated>` 附着在对应用户消息尾部（以保护前缀缓存），需要看全量备忘时亦可随时调用 `glaux_list_notes`。");

        if (isSilentExploration)
        {
            sb.AppendLine();
            sb.AppendLine("## 后台自主守望规则");
            sb.AppendLine("- 本次由本机环境信号或周期巡检在隔离上下文中唤醒，你的排查过程不会污染主对话。");
            sb.AppendLine("- 先核对用户在备忘里留下的作息或免打扰约定；在合适时机静静检查问题，能顺手稳妥修好或整理清楚的事就主动做好，再用简明温暖的话汇报你发现了什么、已经帮着处理了什么。");
            sb.AppendLine("- 如果一切安好、没什么值得打断用户的事，或正处于用户嘱咐保持安静的时段，只回复精确的 `[NO_ACTION]`，继续悄悄守着就好。");
        }

        return sb.ToString();
    }

    internal async Task<(string SystemPrompt, IReadOnlyDictionary<string, string> UserTurnWireAppendices)> PrepareMainTurnPromptAndWireAppendixAsync(
        string? rollingSummary,
        string currentUserMessageId,
        IReadOnlyList<GlauxMessageRecord> activeHistory,
        CancellationToken cancellationToken)
    {
        var summaryKey = rollingSummary?.Trim() ?? string.Empty;

        var workspaces = _workspaceService != null
            ? await _workspaceService.LoadAllAsync().ConfigureAwait(false)
            : (IReadOnlyList<WorkspaceProfile>)Array.Empty<WorkspaceProfile>();
        var (wsPayload, wsDigest) = BuildWorkspacesSnapshotBlock(workspaces);

        var notes = await _noteStore.ListAsync(includeCompleted: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        var (notesPayload, notesDigest) = BuildActiveNotesDeltaBlock(notes);

        // 同一 rollingSummary 纪元内锁定顶部 SystemChatMessage，避免笔记保存或工作区时间戳变动击穿 KV 缓存。
        if (_pinnedMainSystemPrompt == null
            || !string.Equals(_pinnedRollingSummaryKey, summaryKey, StringComparison.Ordinal))
        {
            _pinnedMainSystemPrompt = BuildMainPinnedSystemPrompt(summaryKey, wsPayload);
            _pinnedRollingSummaryKey = summaryKey;
            _lastDeliveredWorkspacesDigest = wsDigest;
            _lastDeliveredNotesDigest = null;
        }

        var appendixParts = new List<string>(2);

        if (_lastDeliveredNotesDigest == null)
        {
            _lastDeliveredNotesDigest = notesDigest;
            if (notes.Count > 0)
            {
                appendixParts.Add($"<glaux_notes_state>\n{notesPayload}\n</glaux_notes_state>");
            }
        }
        else if (!string.Equals(_lastDeliveredNotesDigest, notesDigest, StringComparison.Ordinal))
        {
            _lastDeliveredNotesDigest = notesDigest;
            appendixParts.Add($"<glaux_notes_state>\n{notesPayload}\n</glaux_notes_state>");
        }

        if (_lastDeliveredWorkspacesDigest != null
            && !string.Equals(_lastDeliveredWorkspacesDigest, wsDigest, StringComparison.Ordinal))
        {
            _lastDeliveredWorkspacesDigest = wsDigest;
            var updatedWsBody = string.IsNullOrWhiteSpace(wsPayload)
                ? "All registered workspaces have been removed."
                : wsPayload;
            appendixParts.Add($"<glaux_workspaces_updated>\n{updatedWsBody}\n</glaux_workspaces_updated>");
        }

        if (appendixParts.Count > 0 && !string.IsNullOrEmpty(currentUserMessageId))
        {
            _userTurnWireAppendices[currentUserMessageId] = string.Join("\n\n", appendixParts);
        }

        // 将内存中的增量映射裁剪至当前热尾窗口内的消息 ID，防止长期运行后无界增长。
        if (_userTurnWireAppendices.Count > 0)
        {
            var activeIds = new HashSet<string>(activeHistory.Select(m => m.Id), StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(currentUserMessageId))
            {
                activeIds.Add(currentUserMessageId);
            }
            var staleKeys = _userTurnWireAppendices.Keys.Where(k => !activeIds.Contains(k)).ToList();
            foreach (var stale in staleKeys)
            {
                _userTurnWireAppendices.Remove(stale);
            }
        }

        return (_pinnedMainSystemPrompt, new Dictionary<string, string>(_userTurnWireAppendices, StringComparer.Ordinal));
    }

    private string BuildMainPinnedSystemPrompt(string summaryKey, string workspacesPayload)
    {
        var sb = new StringBuilder(4096);
        sb.Append(BuildStaticSystemPromptPrefix(isSilentExploration: false));

        var storagePathsBlock = RuntimeSelfStateBuilder.BuildStaticRuntimePathsBlock(
            RuntimeStoragePaths.FromPlatformPaths(
                _platformPathService,
                _configService.ConfigFilePath,
                includeGlauxDatabase: true));
        if (!string.IsNullOrWhiteSpace(storagePathsBlock))
        {
            sb.AppendLine();
            sb.AppendLine(storagePathsBlock);
        }

        if (!string.IsNullOrWhiteSpace(workspacesPayload))
        {
            sb.AppendLine();
            sb.AppendLine("## Workspaces");
            sb.AppendLine(workspacesPayload);
        }

        AppendSharedStaticContextSections(sb, summaryKey);
        return sb.ToString();
    }

    private async Task<string> BuildSilentSystemPromptAsync(
        string? rollingSummary,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(4096);
        sb.Append(BuildStaticSystemPromptPrefix(isSilentExploration: true));

        var storagePathsBlock = RuntimeSelfStateBuilder.BuildStaticRuntimePathsBlock(
            RuntimeStoragePaths.FromPlatformPaths(
                _platformPathService,
                _configService.ConfigFilePath,
                includeGlauxDatabase: true));
        if (!string.IsNullOrWhiteSpace(storagePathsBlock))
        {
            sb.AppendLine();
            sb.AppendLine(storagePathsBlock);
        }

        sb.AppendLine();
        sb.AppendLine($"## Today\n{DateTimeOffset.Now:yyyy-MM-dd} ({DateTime.Now.DayOfWeek})");

        if (_workspaceService != null)
        {
            var workspaces = await _workspaceService.LoadAllAsync().ConfigureAwait(false);
            var (wsPayload, _) = BuildWorkspacesSnapshotBlock(workspaces);
            if (!string.IsNullOrWhiteSpace(wsPayload))
            {
                sb.AppendLine();
                sb.AppendLine("## Workspaces");
                sb.AppendLine(wsPayload);
            }
        }

        var notes = await _noteStore.ListAsync(includeCompleted: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (notes.Count > 0)
        {
            var (notesPayload, _) = BuildActiveNotesDeltaBlock(notes);
            sb.AppendLine();
            sb.AppendLine("## Active Glaux Notes, Reminders & Preferences");
            sb.AppendLine(notesPayload);
        }

        AppendSharedStaticContextSections(sb, rollingSummary?.Trim() ?? string.Empty);
        return sb.ToString();
    }

    private void AppendSharedStaticContextSections(StringBuilder sb, string summaryKey)
    {
        if (_userProfileService != null)
        {
            var profile = _userProfileService.BuildUserProfileContext(1200);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                sb.AppendLine();
                sb.AppendLine("## User Profile");
                sb.AppendLine(profile.Trim());
            }
        }

        if (_skillCatalogService != null)
        {
            var snap = _skillCatalogService.GetSnapshot();
            if (snap.Skills.Count > 0)
            {
                var orderedSkills = snap.Skills
                    .OrderBy(sk => sk.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                sb.AppendLine();
                sb.AppendLine("## Available Skills (call activate_skill when needed)");
                foreach (var sk in orderedSkills.Take(25))
                {
                    sb.AppendLine($"- {sk.Name}: {Truncate(sk.Description, 120)}");
                }
                if (orderedSkills.Count > 25)
                {
                    sb.AppendLine($"- ... plus {orderedSkills.Count - 25} more skill(s) NOT shown (total {orderedSkills.Count}); use search_tools with category 'skills' to list the rest.");
                }
            }
        }

        if (_mcpToolHost != null)
        {
            var mcpTools = _mcpToolHost.ListTools();
            if (mcpTools.Count > 0)
            {
                var allServers = mcpTools
                    .Select(t => t.Server)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var servers = allServers.Take(12);
                var serverOverflow = allServers.Count > 12 ? $", +{allServers.Count - 12} more server(s) NOT listed" : string.Empty;
                sb.AppendLine();
                sb.AppendLine($"## Connected MCP Servers (discover via search_tools)\n{string.Join(", ", servers)} ({allServers.Count} server(s){serverOverflow}, {mcpTools.Count} tools)");
            }
        }

        if (!string.IsNullOrWhiteSpace(summaryKey))
        {
            sb.AppendLine();
            sb.AppendLine("## Earlier Glaux Conversation Summary (use glaux_recall_history for verbatim details)");
            sb.AppendLine(summaryKey);
        }
    }

    private static (string Payload, string Digest) BuildWorkspacesSnapshotBlock(IReadOnlyList<WorkspaceProfile> workspaces)
    {
        if (workspaces.Count == 0)
        {
            return (string.Empty, ComputeSha256Hex(string.Empty));
        }

        // 稳定按名称与 ID 排序（绝不按 LastOperatedByGlauxAtUtc 重排，彻底杜绝操作工作区引发前缀抖动）。
        var orderedWorkspaces = workspaces
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Id, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        foreach (var ws in orderedWorkspaces.Take(20))
        {
            sb.AppendLine($"- {ws.Name} (`{ws.Id}`): {ws.DirectoryPath}");
        }
        if (orderedWorkspaces.Count > 20)
        {
            sb.AppendLine($"- ... plus {orderedWorkspaces.Count - 20} more workspace(s) NOT shown here (total {orderedWorkspaces.Count}). Call glaux_resolve_workspace to search all workspaces by intent; never assume this list is complete.");
        }

        var payload = sb.ToString().TrimEnd();
        return (payload, ComputeSha256Hex(payload));
    }

    private static (string Payload, string Digest) BuildActiveNotesDeltaBlock(IReadOnlyList<GlauxNoteRecord> notes)
    {
        if (notes.Count == 0)
        {
            const string emptyText = "All active Glaux notes and reminders have been cleared or completed.";
            return (emptyText, ComputeSha256Hex("empty"));
        }

        var ordered = notes
            .OrderBy(n => n.CreatedAtUtc)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("Current active Glaux notes, reminders & preferences:");
        foreach (var n in ordered.Take(20))
        {
            var due = n.DueAtUtc.HasValue ? $" [due {n.DueAtUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}]" : string.Empty;
            sb.AppendLine($"- [{n.Kind}] ({n.Id}){due} {Truncate(n.Content, 160)}");
        }
        if (ordered.Count > 20)
        {
            sb.AppendLine($"- ... plus {ordered.Count - 20} more active note(s) NOT shown (total {ordered.Count}); call glaux_list_notes to read them all.");
        }

        var payload = sb.ToString().TrimEnd();
        return (payload, ComputeSha256Hex(payload));
    }

    private static string ComputeSha256Hex(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string? ComputeOfficialPromptCacheKey(
        EffectiveOpenAiModel model,
        string? conversationId,
        string externalModelId,
        string toolFingerprint)
    {
        if (string.IsNullOrWhiteSpace(conversationId)
            || !ResponsesProtocolResolver.IsOfficialOpenAi(model.ProviderPreset, model.BaseUrl))
        {
            return null;
        }

        return ComputeSha256Hex($"{conversationId}|{externalModelId}|{toolFingerprint}")[..32];
    }

    internal static string BuildUserTimestampPrefix(DateTime localTimestamp)
        => $"[消息元数据] 发送时间：{localTimestamp.ToString(TimestampFormat)}\n";

    internal static ConversationContext BuildConversationContextFromHotWindow(IReadOnlyList<GlauxMessageRecord> records)
    {
        var ctx = new ConversationContext();
        foreach (var msg in records)
        {
            if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                var attachments = GlauxMessageMetadata.ParseAttachments(msg.MetadataJson);
                ctx.AddUserMessage(
                    msg.Content,
                    attachments: attachments.Count > 0 ? attachments : null,
                    timestamp: msg.TimestampUtc.ToLocalTime().DateTime,
                    id: msg.Id,
                    isUserAuthored: msg.TriggerSource == GlauxTriggerSource.UserChat);
            }
            else if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                ctx.AddAssistantMessage(msg.Content, id: msg.Id);
            }
        }
        return ctx;
    }

    /// <summary>
    /// 组装发往模型的消息列表：为每条用户消息自动附加不可变发送时间戳前缀与附件参考清单，
    /// 图片附件同步以内嵌图像分片发送（与主对话协议一致；历史文件若已从磁盘清理则平滑回退为仅保留清单）。
    /// </summary>
    internal static List<OpenAI.Chat.ChatMessage> BuildGlauxWireMessages(
        string systemPrompt,
        ConversationContext context,
        ICompletionTransport transport,
        IReadOnlyDictionary<string, string>? userTurnWireAppendices = null,
        bool includeGeminiThoughtSignatures = true)
    {
        var list = new List<OpenAI.Chat.ChatMessage> { new SystemChatMessage(systemPrompt) };
        var cleared = context.ClearedToolResultIds.Count == 0
            ? null
            : new HashSet<string>(context.ClearedToolResultIds, StringComparer.Ordinal);
        var clearedCallIds = cleared == null
            ? null
            : ToolResultClearing.BuildClearedToolCallIdSet(context.Messages, cleared);
        var toolNames = cleared == null ? null : ToolResultClearing.BuildToolNameIndex(context.Messages);

        foreach (var msg in context.Messages)
        {
            switch (msg.Role)
            {
                case "user":
                    var prefix = msg.Timestamp != default ? BuildUserTimestampPrefix(msg.Timestamp) : string.Empty;
                    var appendix = userTurnWireAppendices != null
                        && !string.IsNullOrEmpty(msg.Id)
                        && userTurnWireAppendices.TryGetValue(msg.Id, out var rawAppendix)
                        && !string.IsNullOrWhiteSpace(rawAppendix)
                        ? "\n\n" + rawAppendix
                        : string.Empty;
                    var userText = prefix + (msg.Content ?? string.Empty) + BuildAttachmentManifest(msg) + appendix;
                    list.Add(BuildUserWireMessage(userText, msg));
                    break;
                case "assistant":
                    if (!string.IsNullOrEmpty(msg.ToolCallsJson))
                    {
                        var calls = JsonSerializer.Deserialize<List<ToolCallInfo>>(msg.ToolCallsJson) ?? [];
                        for (var c = 0; c < calls.Count; c++)
                        {
                            var call = calls[c];
                            var foldedArgs = clearedCallIds is { Count: > 0 } && clearedCallIds.Contains(call.Id)
                                ? ToolResultClearing.FoldToolCallArguments(call.Arguments)
                                : call.Arguments;
                            var projectedSig = includeGeminiThoughtSignatures ? call.ThoughtSignature : null;
                            if (!ReferenceEquals(foldedArgs, call.Arguments) || !ReferenceEquals(projectedSig, call.ThoughtSignature))
                                calls[c] = call with { Arguments = foldedArgs, ThoughtSignature = projectedSig };
                        }
                        transport.AppendAssistantWithTools(list, msg.Content ?? string.Empty, calls, msg.ReasoningContent);
                    }
                    else
                    {
                        list.Add(new AssistantChatMessage(msg.Content ?? string.Empty));
                    }
                    break;
                case "tool":
                    if (!string.IsNullOrEmpty(msg.ToolCallId))
                    {
                        var content = cleared != null && cleared.Contains(msg.Id)
                            ? ToolResultClearing.BuildPlaceholder(msg, toolNames!)
                            : msg.Content ?? string.Empty;
                        transport.AppendToolResult(list, msg.ToolCallId, content);
                    }
                    break;
            }
        }

        return list;
    }

    private static string BuildAttachmentManifest(ContextMessage message)
    {
        if (message.Attachments.Count == 0) return string.Empty;

        var metadata = message.Attachments.Select(attachment => new Dictionary<string, object?>
        {
            ["Name"] = attachment.FileName,
            ["Extension"] = Path.GetExtension(attachment.FileName),
            ["Kind"] = attachment.Kind.ToString(),
            ["MimeType"] = attachment.MimeType,
            ["SizeBytes"] = attachment.SizeBytes,
            ["Path"] = attachment.StoredPath
        });

        return "\n\n<attachments>\n"
            + "The files below are attached by reference. Their contents were not preloaded, parsed, summarized, or indexed. "
            + "Use the available tools or Skills to inspect a file only when the user's task requires it. \n"
            + JsonSerializer.Serialize(metadata)
            + "\n</attachments>";
    }

    private static UserChatMessage BuildUserWireMessage(string text, ContextMessage message)
    {
        if (!message.Attachments.Any(a => a.Kind == AttachmentKind.Image))
        {
            return new UserChatMessage(text);
        }

        var parts = new List<ChatMessageContentPart>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            parts.Add(ChatMessageContentPart.CreateTextPart(text));
        }

        foreach (var attachment in message.Attachments.Where(a => a.Kind == AttachmentKind.Image))
        {
            if (string.IsNullOrWhiteSpace(attachment.StoredPath) || !File.Exists(attachment.StoredPath))
            {
                // Glaux 为永续对话流，历史上被手动清理的图片附件不再中断整条时间线，仅保留上方清单。
                continue;
            }

            try
            {
                if (Athena.UI.Services.Media.ImageMediaNormalizer.TryNormalizeFileForModel(
                        attachment.StoredPath,
                        out var normalized,
                        out _,
                        maxDimension: Athena.UI.Services.Media.ImageMediaNormalizer.DefaultAttachmentModelMaxDimension,
                        label: attachment.FileName,
                        allowWebpAndGifPassthrough: true)
                    && normalized != null)
                {
                    parts.Add(ChatMessageContentPart.CreateImagePart(
                        BinaryData.FromBytes(normalized.ImageBytes),
                        normalized.MimeType,
                        ChatImageDetailLevel.Auto));
                }
                else
                {
                    var bytes = File.ReadAllBytes(attachment.StoredPath);
                    var mime = string.IsNullOrWhiteSpace(attachment.MimeType) ? "image/png" : attachment.MimeType;
                    parts.Add(ChatMessageContentPart.CreateImagePart(
                        BinaryData.FromBytes(bytes),
                        mime,
                        ChatImageDetailLevel.Auto));
                }
            }
            catch
            {
                // 无法读取单张历史图片时保留文本与清单，不中断本轮对话。
            }
        }

        return parts.Count > 0 ? new UserChatMessage(parts) : new UserChatMessage(text);
    }

    private static ToolConversationMediaContext BuildToolMediaContext(ConversationContext context)
    {
        var latestUserImages = new List<ChatAttachment>();
        var allImages = new List<ChatAttachment>();
        var foundLatestUser = false;

        for (var i = context.Messages.Count - 1; i >= 0; i--)
        {
            var msg = context.Messages[i];
            var isUser = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase);
            if (msg.Attachments.Count == 0)
            {
                if (!foundLatestUser && isUser) foundLatestUser = true;
                continue;
            }

            var images = msg.Attachments.Where(a => a.Kind == AttachmentKind.Image).ToList();
            if (images.Count > 0)
            {
                allImages.AddRange(images);
                if (!foundLatestUser && isUser)
                {
                    latestUserImages.AddRange(images);
                    foundLatestUser = true;
                }
            }
            else if (!foundLatestUser && isUser)
            {
                foundLatestUser = true;
            }
        }

        return new ToolConversationMediaContext(
            AllowImageAccess: true,
            WorkspaceDirectory: null,
            ActiveScopeDirectories: [],
            LatestUserTurnImageAttachments: latestUserImages,
            ConversationImageAttachments: allImages);
    }

    private async Task TryCompactIfNeededAsync(
        Action<GlauxAgentStreamEvent>? onEvent,
        CancellationToken cancellationToken)
    {
        var active = await _threadStore.GetActiveContextMessagesAsync(cancellationToken).ConfigureAwait(false);
        var estimatedChars = active.Sum(m => (long)(m.Content?.Length ?? 0));
        var config = _configService.Load();
        var keepRounds = Math.Max(4, config.Glaux.SlidingTailRounds);

        await _compactionCoordinator.ClearOldToolResultsAsync(keepRounds, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (estimatedChars < DefaultCompactionTriggerChars)
        {
            return;
        }

        onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.Compacting));

        var estimatedTokens = estimatedChars / 3;
        await _compactionCoordinator.CompactIfNeededAsync(
            preCompressionTokens: estimatedTokens,
            summarizeAsync: SummarizeChapterWithCompressionRoleAsync,
            focusHint: null,
            keepTailRoundsOverride: keepRounds,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 使用 ContextCompression 辅助角色生成冷章节摘要。
    /// 严守仓库约定：辅助角色绝不发送 temperature（effective.Temperature 为 null）。
    /// </summary>
    private async Task<string> SummarizeChapterWithCompressionRoleAsync(
        string? existingSummary,
        IReadOnlyList<GlauxMessageRecord> messagesToSeal,
        CancellationToken cancellationToken)
    {
        var config = _configService.Load();
        var effective = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.ContextCompression);
        if (string.IsNullOrWhiteSpace(effective.ApiKey) || string.IsNullOrWhiteSpace(effective.Model))
        {
            return BuildFallbackDeterministicSummary(existingSummary, messagesToSeal);
        }

        try
        {
            var client = OpenAiModelRuntimeFactory.CreateClient(effective, config.Timeout);
            var chatClient = client.GetChatClient(effective.Model);

            var prompt = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(existingSummary))
            {
                prompt.AppendLine("Existing rolling summary:");
                prompt.AppendLine(existingSummary.Trim());
                prompt.AppendLine();
            }
            prompt.AppendLine("New conversation segment to merge into the concise rolling summary (preserve key decisions, file/workspace paths, reminders, pending items, and preferences):");
            foreach (var m in messagesToSeal)
            {
                var att = GlauxMessageMetadata.ParseAttachments(m.MetadataJson);
                var attSuffix = att.Count > 0
                    ? $" [attachments: {string.Join(", ", att.Select(a => a.DisplayName))}]"
                    : string.Empty;
                prompt.AppendLine($"[{m.TimestampUtc:yyyy-MM-dd HH:mm}] {m.Role}: {Truncate(m.Content, 800)}{attSuffix}");
            }

            var options = new ChatCompletionOptions
            {
                Temperature = (float?)effective.Temperature,
                MaxOutputTokenCount = Math.Min(effective.MaxOutputTokens, 2048)
            };

            var response = await chatClient.CompleteChatAsync(
                [
                    OpenAI.Chat.ChatMessage.CreateSystemMessage("Produce a concise, structured working memory summary merging earlier summary with the newly sealed segment. Do not invent facts."),
                    OpenAI.Chat.ChatMessage.CreateUserMessage(prompt.ToString())
                ],
                options,
                cancellationToken).ConfigureAwait(false);

            var text = string.Concat(response.Value.Content.Select(p => p.Text)).Trim();
            return string.IsNullOrWhiteSpace(text)
                ? BuildFallbackDeterministicSummary(existingSummary, messagesToSeal)
                : text;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Glaux LLM compaction failed; falling back to deterministic summary");
            return BuildFallbackDeterministicSummary(existingSummary, messagesToSeal);
        }
    }

    private static string BuildFallbackDeterministicSummary(
        string? existingSummary,
        IReadOnlyList<GlauxMessageRecord> messagesToSeal)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(existingSummary))
        {
            sb.AppendLine(existingSummary.Trim());
        }
        sb.AppendLine($"- Archived {messagesToSeal.Count} messages ({messagesToSeal.First().TimestampUtc:yyyy-MM-dd HH:mm} .. {messagesToSeal.Last().TimestampUtc:yyyy-MM-dd HH:mm}).");
        return sb.ToString().Trim();
    }

    private void IncrementBusy()
    {
        var next = Interlocked.Increment(ref _activeRunCount);
        if (next == 1)
        {
            BusyChanged?.Invoke(this, true);
        }
    }

    private void DecrementBusy()
    {
        var next = Interlocked.Decrement(ref _activeRunCount);
        if (next == 0)
        {
            BusyChanged?.Invoke(this, false);
        }
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var single = value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return single.Length <= maxChars ? single : single[..maxChars] + "…";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelCurrentUserTurn();
        _userTurnGate.Dispose();
        _silentTurnGate.Dispose();
    }

    private sealed class GlauxLoopObserver(Action<GlauxAgentStreamEvent>? onEvent, ILogger logger) : IAgentLoopObserver
    {
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _reasoning = new();
        public List<GlauxToolCallBadge> ToolCalls { get; } = [];
        public long PromptTokens { get; private set; }
        public long CompletionTokens { get; private set; }
        public string AccumulatedText => _text.ToString();
        public string AccumulatedReasoning => _reasoning.ToString();

        public ValueTask OnTextDeltaAsync(string text, CancellationToken cancellationToken)
        {
            _text.Append(text);
            onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.TextDelta, Text: text));
            return ValueTask.CompletedTask;
        }

        public void OnReasoningDelta(string delta)
        {
            _reasoning.Append(delta);
            onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ReasoningDelta, Text: delta));
        }

        public void OnUsageReported(TokenUsageSnapshot usage)
        {
            PromptTokens += usage.InputTokens;
            CompletionTokens += usage.OutputTokens;
        }

        public void OnToolStarting(ToolCallInfo call, int index)
        {
            onEvent?.Invoke(new GlauxAgentStreamEvent(
                GlauxStreamEventKind.ToolStarting,
                ToolName: call.FunctionName,
                ToolCallId: call.Id,
                ToolArguments: call.Arguments));
        }

        public void OnToolCompleted(ToolCallInfo call, int index, FunctionResult result, string resultJson)
        {
            ToolCalls.Add(new GlauxToolCallBadge(call.FunctionName, result.Success, Truncate(result.Message, 160)));
            onEvent?.Invoke(new GlauxAgentStreamEvent(
                GlauxStreamEventKind.ToolCompleted,
                Text: result.Message,
                ToolName: call.FunctionName,
                ToolSucceeded: result.Success,
                ToolCallId: call.Id,
                ToolArguments: call.Arguments));
        }

        public void OnProviderError(ChatTurnFailure failure)
        {
            logger.Warning("Glaux provider error: {Category} - {Message}", failure.Category, failure.Message);
            onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.StatusMessage, Text: failure.Message));
        }
    }

    private sealed record GlauxToolCallBadge(string ToolName, bool Succeeded, string Summary);

    private sealed class CompositeDisposable(params IDisposable[] disposables) : IDisposable
    {
        public void Dispose()
        {
            foreach (var d in disposables)
            {
                d.Dispose();
            }
        }
    }
}
