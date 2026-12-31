using Athena.UI.Models;
using Athena.UI.Services.AgentLoop;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
// OpenAI SDK Experimental 面（OPENAI001）：本文件直接使用 Responses 类型。
#pragma warning disable OPENAI001

namespace Athena.UI.Services.SubAgents;

/// <summary>
/// 隔离的子代理执行器：复用统一 <see cref="AgentLoopEngine"/>（双协议流式、Responses 降级、
/// 瞬时断流重试、重复失败熔断、单轮只读工具并发与 Layer-1 旧工具结果清理）。
/// 每个子代理拥有独立上下文，仅返回最终摘要；写工具经外部传入的跨代理写闸串行互斥。
/// </summary>
public sealed class SubAgentRunner
{
    private static readonly AgentLoopPolicy RunnerPolicy = new()
    {
        MaxIterations = null, // 子代理工具轮数不设上限；靠任务完成、取消或超时终止。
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
        SwallowToolExceptions = false,
        ReportContentlessInterruption = false,
        EmitFinalReasoningMessage = false
    };

    private readonly IConfigService _configService;
    private readonly IFunctionRegistry _functionRegistry;
    private readonly ILogger _logger;
    private readonly AgentLoopEngine _loopEngine;
    private readonly IAgentShellSessionService? _shellSessions;

    public SubAgentRunner(
        IConfigService configService,
        IFunctionRegistry functionRegistry,
        ILogger logger,
        AgentLoopEngine? loopEngine = null,
        IAgentShellSessionService? shellSessions = null)
    {
        _configService = configService;
        _functionRegistry = functionRegistry;
        _logger = logger.ForContext<SubAgentRunner>();
        _loopEngine = loopEngine ?? new AgentLoopEngine();
        _shellSessions = shellSessions;
    }

    public async Task<SubAgentResult> RunAsync(
        SubAgentTaskInput task,
        ISubAgentProgress vm,
        Func<string, SemaphoreSlim?> gateFor,
        Action<Action> uiPost,
        CancellationToken cancellationToken)
    {
        var preset = SubAgentTypes.Resolve(task.AgentType);
        var config = _configService.Load();
        // Default sub-agent reasoning effort to the preset override (e.g. Low for fast read-only explorer) or Auto unless explicitly overridden on the SubAgent role; auxiliary role sends no temperature.
        var resolvedSubAgent = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.SubAgent);
        var effective = config.AiModels.SubAgent.ReasoningEffort.HasValue
            ? resolvedSubAgent
            : resolvedSubAgent with { Effort = preset.DefaultEffortOverride ?? ReasoningEffort.Auto };
        var providerId = config.AiModels.SubAgent.ProviderId ?? "subagent";

        _logger.Information(
            "SubAgentRunner starting: Title={Title}, AgentType={AgentType}, Model={Model}",
            task.Title, task.AgentType, effective.Model);

        if (string.IsNullOrWhiteSpace(effective.ApiKey) || string.IsNullOrWhiteSpace(effective.Model))
        {
            _logger.Warning("SubAgentRunner model not configured: Title={Title}", task.Title);
            return Fail(vm, uiPost, task, "Sub-agent model is not configured (missing API key or model).");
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
            _logger.Error(ex, "SubAgentRunner client initialization failed: Title={Title}", task.Title);
            return Fail(vm, uiPost, task, $"Failed to initialize sub-agent client: {ex.Message}");
        }

        var tools = _functionRegistry.GetToolDefinitions(preset.AllowedTools).OfType<ChatTool>().ToList();
        var runtime = AgentLoopEngine.BuildAuxiliaryRuntimeSnapshot(
            providerId,
            effective,
            chatClient,
            responsesClient,
            tools,
            preset.SystemPrompt,
            config.Timeout,
            config.ContextPolicy);
        try
        {
            var resolvedIr = OpenAiModelRuntimeFactory.Resolve(config, AiModelRole.ImageRecognition);
            resolvedIr.ValidateChatRole(AiModelRole.ImageRecognition);
            runtime = runtime with { ImageRecognitionModel = resolvedIr };
        }
        catch
        {
            // 未配置独立图像识别模型时保持为 null。
        }
        OpenAiModelRuntimeFactory.ApplyChatReasoningEffort(runtime.ChatOptions, effective.Effort);

        var subContext = new ConversationContext();
        subContext.AddUserMessage(task.Instruction, isUserAuthored: false);
        var messages = AgentLoopEngine.RebuildSimpleMessages(preset.SystemPrompt, subContext, runtime.Transport!);

        uiPost(() =>
        {
            vm.State = SubAgentState.Running;
            vm.RequestZone(SubAgentZone.Meditation);
            vm.CurrentAction = "thinking…";
        });

        // 捕获调用点的用户授权任务与工作区目录，确保子代理每步工具调用都在 NonInteractive 作用域内执行且不丢来源。
        var parentDelegatedTask = ToolApprovalContext.CurrentDelegatedTask;
        var parentWorkspaceDir = ToolApprovalContext.CurrentWorkspaceDirectory;
        var parentReadOnlyTurn = ToolApprovalContext.CurrentIsReadOnlyTurn;
        var ephemeralShellScope = $"subagent:{Guid.NewGuid():N}";

        var observer = new SubAgentLoopObserver(task.Title, vm, uiPost, _logger);
        var softBudgetTracker = preset.SoftBudgetRounds.HasValue || preset.SoftBudgetToolCalls.HasValue
            ? new SoftExplorationBudgetTracker(preset.SoftBudgetRounds, preset.SoftBudgetToolCalls)
            : null;
        var loopRequest = new AgentLoopRequest
        {
            Runtime = runtime,
            Messages = messages,
            Context = subContext,
            FunctionRegistry = _functionRegistry,
            Policy = RunnerPolicy,
            GetRetryOptions = () => _configService.Load().ProviderRetry,
            GetApprovalMode = () => _configService.Load().ToolApprovalMode,
            GetSensitiveLocations = () => SensitiveLocations.From(_configService.Load().FileSystemPolicy, _configService.ConfigFilePath),
            GetMaxParallelToolCalls = () => Math.Max(1, _configService.Load().MaxParallelToolCalls),
            RebuildMessages = () => AgentLoopEngine.RebuildSimpleMessages(preset.SystemPrompt, subContext, runtime.Transport!),
            GetToolGate = gateFor,
            EnterToolScope = scopeReq =>
            {
                var cancelScope = ToolExecutionContext.Enter(scopeReq.CancellationToken);
                var shellScope = ToolExecutionContext.EnterShellScope(ephemeralShellScope);
                var approvalScope = ToolApprovalContext.EnterNonInteractive(
                    task.Instruction,
                    parentDelegatedTask,
                    parentWorkspaceDir,
                    parentReadOnlyTurn);
                return new ActionScope(() =>
                {
                    approvalScope.Dispose();
                    shellScope.Dispose();
                    cancelScope.Dispose();
                });
            },
            BuildSoftBudgetReminder = softBudgetTracker is null ? null : softBudgetTracker.MaybeBuildReminder,
            InitialDelegatedTask = parentDelegatedTask
        };

        // 外层也显式进入 NonInteractive，覆盖来自主对话（dispatch_subagents 调用点）的交互式环境。
        using var outerApprovalScope = ToolApprovalContext.EnterNonInteractive(task.Instruction);
        _logger.Debug("SubAgentRunner entered NonInteractive approval scope: Title={Title}", task.Title);

        try
        {
            var outcome = await _loopEngine.RunAsync(loopRequest, observer, cancellationToken).ConfigureAwait(false);
            if (!outcome.Succeeded)
            {
                var err = outcome.Failure?.Message ?? "Model call failed.";
                _logger.Error("SubAgentRunner failed: Title={Title}, Error={Error}", task.Title, err);
                return Fail(vm, uiPost, task, $"Model call failed: {err}");
            }

            _logger.Information(
                "SubAgentRunner completed: Title={Title}, Iterations={Iterations}, Length={Length}",
                task.Title, outcome.IterationsExecuted, outcome.FinalText.Length);
            return Succeed(vm, uiPost, task, outcome.FinalText);
        }
        catch (OperationCanceledException)
        {
            var timedOut = !vm.WasCancelledByUser
                && vm.TimeoutAt != default
                && DateTime.UtcNow >= vm.TimeoutAt;
            var summary = BuildInterruptedSummary(timedOut, subContext, observer.RoundsStarted, observer.GetCurrentRoundText());
            _logger.Information(
                "SubAgentRunner terminated: Title={Title}, Reason={Reason}, TimeoutAt={TimeoutAt:o}, PartialChars={Chars}",
                task.Title, timedOut ? "Timeout" : "Cancelled", vm.TimeoutAt, summary.Length);
            uiPost(() =>
            {
                vm.State = timedOut ? SubAgentState.Error : SubAgentState.Cancelled;
                vm.CurrentAction = timedOut ? "timeout" : "cancelled";
                vm.ErrorMessage = timedOut ? "Sub-agent execution timed out." : string.Empty;
                vm.ResultSummary = summary;
            });
            return new SubAgentResult
            {
                Title = task.Title,
                AgentType = task.AgentType,
                Success = false,
                Summary = summary
            };
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "SubAgentRunner exception: Title={Title}", task.Title);
            return Fail(vm, uiPost, task, ex.Message);
        }
        finally
        {
            if (_shellSessions != null)
            {
                try
                {
                    await _shellSessions.DisposeScopeAsync(ephemeralShellScope).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to dispose ephemeral sub-agent PTY scope {Scope}", ephemeralShellScope);
                }
            }
        }
    }

    private sealed class SubAgentLoopObserver(
        string title,
        ISubAgentProgress vm,
        Action<Action> uiPost,
        ILogger logger) : IAgentLoopObserver
    {
        private const int MaxBufferedDraftChars = 2000;
        private readonly object _draftLock = new();
        private readonly StringBuilder _currentRoundText = new();
        private int _roundsStarted;

        public int RoundsStarted => Volatile.Read(ref _roundsStarted);

        public string GetCurrentRoundText()
        {
            lock (_draftLock)
            {
                return _currentRoundText.ToString().Trim();
            }
        }

        public ValueTask OnTextDeltaAsync(string text, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(text))
            {
                lock (_draftLock)
                {
                    if (_currentRoundText.Length < MaxBufferedDraftChars)
                    {
                        var remaining = MaxBufferedDraftChars - _currentRoundText.Length;
                        _currentRoundText.Append(text.Length <= remaining ? text : text[..remaining]);
                    }
                }
            }
            return ValueTask.CompletedTask;
        }

        public void OnRoundStarting(int iteration)
        {
            Interlocked.Increment(ref _roundsStarted);
            lock (_draftLock)
            {
                _currentRoundText.Clear();
            }
            logger.Debug("SubAgentRunner thinking iteration: Title={Title}, Iteration={Iteration}", title, iteration - 1);
            uiPost(() =>
            {
                vm.RequestZone(SubAgentZone.Meditation);
                vm.CurrentAction = "thinking…";
            });
        }

        public void OnToolStarting(ToolCallInfo call, int index)
        {
            var zone = SubAgentZones.ForTool(call.FunctionName);
            logger.Debug("SubAgentRunner tool call: Title={Title}, Tool={Tool}, Zone={Zone}", title, call.FunctionName, zone);
            uiPost(() =>
            {
                vm.Step += 1;
                vm.RequestZone(zone);
                vm.CurrentAction = SummarizeToolCall(call.FunctionName, call.Arguments);
            });
        }

        public void OnToolCompleted(ToolCallInfo call, int index, FunctionResult result, string resultJson)
        {
            logger.Debug("SubAgentRunner tool result: Title={Title}, Tool={Tool}, Preview={Preview}",
                title, call.FunctionName, Preview(resultJson));
            uiPost(() => vm.Log.Add(new SubAgentLogEntry
            {
                Kind = "tool",
                Text = $"{call.FunctionName} → {Preview(resultJson)}"
            }));
        }
    }

    internal static string BuildInterruptedSummary(
        bool timedOut,
        ConversationContext subContext,
        int roundsStarted,
        string? inFlightText)
    {
        const int maxToolSteps = 10;
        const int maxToolExcerptChars = 320;
        const int maxDraftChars = 1500;
        const int maxTotalChars = 4000;

        var prefix = timedOut ? "Timed out." : "Cancelled.";
        var callLookup = new Dictionary<string, (string Name, string ArgsSummary)>(StringComparer.Ordinal);
        var toolRecords = new List<(string Name, string ArgsSummary, bool Success, string Excerpt)>();
        string? lastAssistantText = null;

        foreach (var msg in subContext.Messages)
        {
            if (msg.Role == "assistant")
            {
                if (!string.IsNullOrWhiteSpace(msg.Content))
                {
                    lastAssistantText = msg.Content.Trim();
                }

                if (!string.IsNullOrWhiteSpace(msg.ToolCallsJson))
                {
                    try
                    {
                        var calls = JsonSerializer.Deserialize<List<ToolCallInfo>>(msg.ToolCallsJson);
                        if (calls != null)
                        {
                            foreach (var call in calls)
                            {
                                if (!string.IsNullOrWhiteSpace(call.Id))
                                {
                                    callLookup[call.Id] = (call.FunctionName, SummarizeToolCall(call.FunctionName, call.Arguments));
                                }
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed historical tool call JSON when extracting best-effort progress.
                    }
                }
            }
            else if (msg.Role == "tool")
            {
                var name = "tool";
                var argsSummary = "tool";
                if (!string.IsNullOrWhiteSpace(msg.ToolCallId)
                    && callLookup.TryGetValue(msg.ToolCallId, out var meta))
                {
                    name = meta.Name;
                    argsSummary = meta.ArgsSummary;
                }
                var (success, preview) = ToolCallDisplay.ParseResult(name, msg.Content);
                var compactPreview = CompactInline(preview, maxToolExcerptChars);
                toolRecords.Add((name, argsSummary, success, compactPreview));
            }
        }

        var partialDraft = !string.IsNullOrWhiteSpace(inFlightText) ? inFlightText.Trim() : lastAssistantText;
        if (toolRecords.Count == 0 && string.IsNullOrWhiteSpace(partialDraft))
        {
            return prefix;
        }

        var sb = new StringBuilder();
        var effectiveRounds = Math.Max(roundsStarted, toolRecords.Count > 0 ? 1 : 0);
        var reasonPhrase = timedOut ? "timing out" : "stopping";
        sb.Append(prefix)
          .Append($" Partial progress gathered before {reasonPhrase} ({effectiveRounds} round(s), {toolRecords.Count} tool call(s)):");

        if (toolRecords.Count > 0)
        {
            sb.Append("\nRecent tool results:");
            var startIdx = Math.Max(0, toolRecords.Count - maxToolSteps);
            if (startIdx > 0)
            {
                sb.Append($"\n(… {startIdx} earlier tool call(s) omitted)");
            }

            for (var i = startIdx; i < toolRecords.Count; i++)
            {
                var item = toolRecords[i];
                var statusTag = item.Success ? "OK" : "PARTIAL/FAILED";
                sb.Append("\n- [").Append(statusTag).Append("] ").Append(item.ArgsSummary);
                if (!string.IsNullOrEmpty(item.Excerpt))
                {
                    sb.Append(" => ").Append(item.Excerpt);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(partialDraft))
        {
            var clippedDraft = partialDraft.Length <= maxDraftChars
                ? partialDraft
                : partialDraft[..maxDraftChars] + "…";
            sb.Append("\nPartial assistant output:\n").Append(clippedDraft);
        }

        var combined = sb.ToString();
        return combined.Length <= maxTotalChars ? combined : combined[..maxTotalChars] + "…";
    }

    private static string CompactInline(string text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= maxChars ? singleLine : singleLine[..maxChars] + "…";
    }

    private sealed class ActionScope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    private static SubAgentResult Succeed(
        ISubAgentProgress vm, Action<Action> uiPost, SubAgentTaskInput task, string summary)
    {
        var text = string.IsNullOrWhiteSpace(summary) ? "(no output)" : summary.Trim();
        uiPost(() =>
        {
            vm.State = SubAgentState.Done;
            vm.RequestZone(SubAgentZone.Perch);
            vm.CurrentAction = "done";
            vm.ResultSummary = text;
            vm.Log.Add(new SubAgentLogEntry { Kind = "assistant", Text = text });
        });

        return new SubAgentResult
        {
            Title = task.Title,
            AgentType = task.AgentType,
            Success = true,
            Summary = text
        };
    }

    private static SubAgentResult Fail(ISubAgentProgress vm, Action<Action> uiPost, SubAgentTaskInput task, string error)
    {
        uiPost(() =>
        {
            vm.State = SubAgentState.Error;
            vm.CurrentAction = "error";
            vm.ErrorMessage = error;
        });

        return new SubAgentResult
        {
            Title = task.Title,
            AgentType = task.AgentType,
            Success = false,
            Summary = "Error: " + error
        };
    }

    // 工具调用摘要恒为单行、截断（与主界面工具卡摘要风格一致）。
    private static string SummarizeToolCall(string name, string argsJson)
    {
        var compact = argsJson.Replace("\n", " ").Replace("\r", " ").Trim();
        if (compact.Length > 80)
        {
            compact = compact[..80] + "…";
        }
        return $"{name} {compact}";
    }

    private static string Preview(string text) => text.Length > 200 ? text[..200] + "…" : text;
}
