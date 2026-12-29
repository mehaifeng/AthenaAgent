#pragma warning disable OPENAI001
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Athena.UI.Services.SubAgents;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 代理执行引擎：
/// - 复用主对话模型角色与统一 <see cref="AgentLoopEngine"/>，完整继承内置工具、Skill、MCP 及 13 个 Glaux 专属编排/记忆工具；
/// - 在 <see cref="ToolApprovalContext.ExecutionMode.GlauxAutonomous"/> 作用域内以完全运行模式执行，每步自动记账；
/// - 主对话落入永续单对话 <see cref="IGlauxThreadStore"/>，自动触发滑动热尾压缩与混合回忆索引；
/// - 后台自主静默探索在完全隔离的临时上下文中运行，绝不把探测噪音塞进主对话热尾。
/// </summary>
public sealed class GlauxAgentService : IGlauxAgentService
{
    private const string MainShellScope = "glaux:main";
    private const int DefaultCompactionTriggerChars = 48_000;
    private const int SilentMaxIterations = 14;

    private static readonly AgentLoopPolicy UserChatPolicy = new()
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

    private static readonly AgentLoopPolicy SilentExplorePolicy = new()
    {
        MaxIterations = SilentMaxIterations,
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

    private readonly SemaphoreSlim _userTurnGate = new(1, 1);
    private readonly SemaphoreSlim _silentTurnGate = new(1, 1);
    private readonly object _cancelLock = new();
    private CancellationTokenSource? _activeUserCts;
    private int _activeRunCount;
    private bool _disposed;

    public bool IsBusy => Volatile.Read(ref _activeRunCount) > 0;

    public event EventHandler<bool>? BusyChanged;
    public event EventHandler<GlauxMessageRecord>? ProactiveMessageArrived;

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
        IAgentShellSessionService? shellSessions = null)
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
    }

    public void CancelCurrentUserTurn()
    {
        lock (_cancelLock)
        {
            try { _activeUserCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task<GlauxAgentTurnResult> SendUserMessageAsync(
        string userText,
        Action<GlauxAgentStreamEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userText))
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

        try
        {
            var trimmed = userText.Trim();
            var now = DateTimeOffset.UtcNow;

            // 1. 立即落库用户消息（O(1) 行追加）
            await _threadStore.AppendMessageAsync(new GlauxMessageRecord(
                SeqId: 0,
                Id: Guid.NewGuid().ToString("N"),
                Role: "user",
                Kind: GlauxMessageKind.User,
                TriggerSource: GlauxTriggerSource.UserChat,
                Content: trimmed,
                ToolCallId: null,
                ToolCallsJson: null,
                ReasoningContent: null,
                MetadataJson: null,
                TimestampUtc: now,
                ChapterId: null,
                IsClearedToolResult: false), linkedCts.Token).ConfigureAwait(false);

            // 2. 加载热尾窗口与滚动摘要
            var activeHistory = await _threadStore.GetActiveContextMessagesAsync(linkedCts.Token).ConfigureAwait(false);
            var rollingSummary = await _threadStore.GetRollingSummaryAsync(linkedCts.Token).ConfigureAwait(false);

            // 3. 构造主对话运行时（沿用 MainConversation 角色与全部工具）
            using var outerScope = ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat, trimmed);
            var systemPrompt = await BuildSystemPromptAsync(rollingSummary, isSilentExploration: false, linkedCts.Token).ConfigureAwait(false);

            var (runtime, initError) = BuildMainRuntimeSnapshot(config, systemPrompt);
            if (runtime == null)
            {
                return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, initError ?? "Model is not configured.");
            }

            var context = BuildConversationContextFromHotWindow(activeHistory);
            var messages = AgentLoopEngine.RebuildSimpleMessages(systemPrompt, context, runtime.Transport!);

            var observer = new GlauxLoopObserver(onEvent, _logger);
            var loopRequest = new AgentLoopRequest
            {
                Runtime = runtime,
                Messages = messages,
                Context = context,
                FunctionRegistry = _functionRegistry,
                Policy = UserChatPolicy,
                GetRetryOptions = () => _configService.Load().ProviderRetry,
                GetApprovalMode = () => _configService.Load().ToolApprovalMode,
                GetSensitiveLocations = () => SensitiveLocations.From(_configService.Load().FileSystemPolicy, _configService.ConfigFilePath),
                GetMaxParallelToolCalls = () => Math.Max(1, _configService.Load().MaxParallelToolCalls),
                RebuildMessages = () => AgentLoopEngine.RebuildSimpleMessages(systemPrompt, context, runtime.Transport!),
                EnterToolScope = scopeReq =>
                {
                    var cancelScope = ToolExecutionContext.Enter(scopeReq.CancellationToken);
                    var shellScope = ToolExecutionContext.EnterShellScope(MainShellScope);
                    var approvalScope = ToolApprovalContext.EnterGlauxAutonomous(GlauxTriggerSource.UserChat, trimmed);
                    return new CompositeDisposable(approvalScope, shellScope, cancelScope);
                },
                InitialDelegatedTask = trimmed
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
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, WasCancelled: true, Error: null);
        }
        catch (Exception ex)
        {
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
        if (!config.Glaux.FullAutonomyConfirmed || config.Glaux.AutonomousPaused)
        {
            return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, "Glaux autonomous execution is unavailable or paused.");
        }

        await _silentTurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var ephemeralShell = $"glaux:silent:{Guid.NewGuid():N}";
        IncrementBusy();
        var sw = Stopwatch.StartNew();

        try
        {
            using var outerScope = ToolApprovalContext.EnterGlauxAutonomous(triggerSource, triggerPrompt);
            var rollingSummary = await _threadStore.GetRollingSummaryAsync(cancellationToken).ConfigureAwait(false);
            var systemPrompt = await BuildSystemPromptAsync(rollingSummary, isSilentExploration: true, cancellationToken).ConfigureAwait(false);

            var (runtime, initError) = BuildMainRuntimeSnapshot(config, systemPrompt);
            if (runtime == null)
            {
                return new GlauxAgentTurnResult(false, string.Empty, null, 0, 0, 0, false, initError ?? "Model is not configured.");
            }

            // 完全隔离的临时上下文：探测过程的工具输出绝不污染主永续热尾
            var isolatedContext = new ConversationContext();
            isolatedContext.AddUserMessage(triggerPrompt, isUserAuthored: false);
            var messages = AgentLoopEngine.RebuildSimpleMessages(systemPrompt, isolatedContext, runtime.Transport!);

            var observer = new GlauxLoopObserver(null, _logger);
            var loopRequest = new AgentLoopRequest
            {
                Runtime = runtime,
                Messages = messages,
                Context = isolatedContext,
                FunctionRegistry = _functionRegistry,
                Policy = SilentExplorePolicy,
                GetRetryOptions = () => _configService.Load().ProviderRetry,
                GetApprovalMode = () => _configService.Load().ToolApprovalMode,
                GetSensitiveLocations = () => SensitiveLocations.From(_configService.Load().FileSystemPolicy, _configService.ConfigFilePath),
                GetMaxParallelToolCalls = () => Math.Max(1, _configService.Load().MaxParallelToolCalls),
                RebuildMessages = () => AgentLoopEngine.RebuildSimpleMessages(systemPrompt, isolatedContext, runtime.Transport!),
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
            if (triggerSource == GlauxTriggerSource.ProactiveExploration || triggerSource == GlauxTriggerSource.SystemEvent)
            {
                await _auditLedger.IncrementDailyBudgetUsageAsync(
                    DateOnly.FromDateTime(DateTime.Now),
                    runsDelta: 1,
                    tokensDelta: totalTokens,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }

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
                DurationMs: sw.ElapsedMilliseconds,
                RecycleBinId: null,
                IsUndone: false), CancellationToken.None).ConfigureAwait(false);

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
        string systemPrompt)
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

        return (runtime, null);
    }

    private async Task<string> BuildSystemPromptAsync(
        string? rollingSummary,
        bool isSilentExploration,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(4096);

        // === 静态前缀（KV Cache 友好）===
        sb.AppendLine("You are Glaux, an autonomous partner and local-machine administrator inside Athena.");
        sb.AppendLine("Tone: calm, direct, concise, equal. No subservient greetings, no filler, no developer jargon when speaking to the user. Match the user's language (default Chinese when the user writes Chinese).");
        sb.AppendLine();
        sb.AppendLine("## Capabilities & Autonomy");
        sb.AppendLine("- You operate in full-autonomy mode confirmed by the user. Act directly when something clearly needs doing instead of asking permission step by step.");
        sb.AppendLine("- You inherit Athena's tools, Skills (`activate_skill`), and connected MCP servers (`search_tools` / `get_tool_schema` / `invoke_tool`), plus cross-mode session orchestration (`glaux_resolve_workspace`, `glaux_dispatch_sessions`, `glaux_continue_session`, `glaux_adopt_session`, `glaux_delete_session`, `glaux_create_workspace`, `glaux_delete_workspace`, `glaux_restore_recycled`) and eternal-thread recall & notes (`glaux_recall_history`, `glaux_read_history_slice`, `glaux_save_note`, `glaux_list_notes`, `glaux_manage_note`).");
        sb.AppendLine("- Deleting a single regular file on disk via file tools deletes it directly and is logged to the audit ledger. Deleting conversations or workspaces via Glaux orchestration moves them into the reversible recycle bin (never deleting source code directories on disk).");
        sb.AppendLine("- When referring to past details that are not in the active window, call `glaux_recall_history` first and then `glaux_read_history_slice` to verify exact wording rather than guessing.");
        sb.AppendLine("- When dispatching work to Ergasterion (coding/workspace) or Peripatos (general/research/documents), resolve the right workspace first with `glaux_resolve_workspace` if uncertain, pass clear instructions, and synthesize the returned results.");

        if (isSilentExploration)
        {
            sb.AppendLine();
            sb.AppendLine("## Silent Autonomous Exploration Rules");
            sb.AppendLine("- You were triggered in an isolated background context by local system/workspace/session signals or a scheduled routine.");
            sb.AppendLine("- Investigate silently using read-only or appropriate direct actions. Fix safe, clearly useful things if warranted and report concisely what you noticed and what you did.");
            sb.AppendLine("- If everything looks normal and nothing warrants interrupting the user, reply with exactly `[NO_ACTION]`.");
        }

        // === 动态尾部 ===
        sb.AppendLine();
        sb.AppendLine($"## Current Time\n{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} ({DateTime.Now.DayOfWeek})");

        if (_workspaceService != null)
        {
            var workspaces = await _workspaceService.LoadAllAsync().ConfigureAwait(false);
            if (workspaces.Count > 0)
            {
                // Most recently used first, so truncation only drops the least active workspaces.
                var orderedWorkspaces = workspaces
                    .OrderByDescending(w => w.LastOperatedByGlauxAtUtc ?? DateTimeOffset.MinValue)
                    .ThenByDescending(w => w.UpdatedAt)
                    .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                sb.AppendLine();
                sb.AppendLine("## Workspaces");
                foreach (var ws in orderedWorkspaces.Take(20))
                {
                    sb.AppendLine($"- {ws.Name} (`{ws.Id}`): {ws.DirectoryPath}");
                }
                if (orderedWorkspaces.Count > 20)
                {
                    sb.AppendLine($"- ... plus {orderedWorkspaces.Count - 20} more workspace(s) NOT shown here (total {orderedWorkspaces.Count}, ordered most-recently-used first). Call glaux_resolve_workspace to search all workspaces by intent; never assume this list is complete.");
                }
            }
        }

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

        var notes = await _noteStore.ListAsync(includeCompleted: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (notes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Active Glaux Notes, Reminders & Context Mappings");
            foreach (var n in notes.Take(20))
            {
                var due = n.DueAtUtc.HasValue ? $" [due {n.DueAtUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}]" : string.Empty;
                sb.AppendLine($"- [{n.Kind}] ({n.Id}){due} {Truncate(n.Content, 160)}");
            }
            if (notes.Count > 20)
            {
                sb.AppendLine($"- ... plus {notes.Count - 20} more active note(s) NOT shown (total {notes.Count}); call glaux_list_notes to read them all.");
            }
        }

        if (_skillCatalogService != null)
        {
            var snap = _skillCatalogService.GetSnapshot();
            if (snap.Skills.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Available Skills (call activate_skill when needed)");
                foreach (var sk in snap.Skills.Take(25))
                {
                    sb.AppendLine($"- {sk.Name}: {Truncate(sk.Description, 120)}");
                }
                if (snap.Skills.Count > 25)
                {
                    sb.AppendLine($"- ... plus {snap.Skills.Count - 25} more skill(s) NOT shown (total {snap.Skills.Count}); use search_tools with category 'skills' to list the rest.");
                }
            }
        }

        if (_mcpToolHost != null)
        {
            var mcpTools = _mcpToolHost.ListTools();
            if (mcpTools.Count > 0)
            {
                var allServers = mcpTools.Select(t => t.Server).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var servers = allServers.Take(12);
                var serverOverflow = allServers.Count > 12 ? $", +{allServers.Count - 12} more server(s) NOT listed" : string.Empty;
                sb.AppendLine();
                sb.AppendLine($"## Connected MCP Servers (discover via search_tools)\n{string.Join(", ", servers)} ({allServers.Count} server(s){serverOverflow}, {mcpTools.Count} tools)");
            }
        }

        if (!string.IsNullOrWhiteSpace(rollingSummary))
        {
            sb.AppendLine();
            sb.AppendLine("## Earlier Glaux Conversation Summary (use glaux_recall_history for verbatim details)");
            sb.AppendLine(rollingSummary.Trim());
        }

        return sb.ToString();
    }

    private static ConversationContext BuildConversationContextFromHotWindow(IReadOnlyList<GlauxMessageRecord> records)
    {
        var ctx = new ConversationContext();
        foreach (var msg in records)
        {
            if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                ctx.AddUserMessage(msg.Content, isUserAuthored: msg.TriggerSource == GlauxTriggerSource.UserChat);
            }
            else if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                ctx.AddAssistantMessage(msg.Content);
            }
        }
        return ctx;
    }

    private async Task TryCompactIfNeededAsync(
        Action<GlauxAgentStreamEvent>? onEvent,
        CancellationToken cancellationToken)
    {
        var active = await _threadStore.GetActiveContextMessagesAsync(cancellationToken).ConfigureAwait(false);
        var estimatedChars = active.Sum(m => (long)(m.Content?.Length ?? 0));
        var config = _configService.Load();
        var keepRounds = Math.Max(4, config.Glaux.SlidingTailRounds);

        // Layer-1: 清理较旧工具结果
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
                prompt.AppendLine($"[{m.TimestampUtc:yyyy-MM-dd HH:mm}] {m.Role}: {Truncate(m.Content, 800)}");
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
            onEvent?.Invoke(new GlauxAgentStreamEvent(GlauxStreamEventKind.ToolStarting, ToolName: call.FunctionName));
        }

        public void OnToolCompleted(ToolCallInfo call, int index, FunctionResult result, string resultJson)
        {
            ToolCalls.Add(new GlauxToolCallBadge(call.FunctionName, result.Success, Truncate(result.Message, 160)));
            onEvent?.Invoke(new GlauxAgentStreamEvent(
                GlauxStreamEventKind.ToolCompleted,
                Text: result.Message,
                ToolName: call.FunctionName,
                ToolSucceeded: result.Success));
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
