using System;
using System.Linq;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using Serilog;

namespace Athena.UI.Services.Functions;

/// <summary>
/// ask_user 工具实现：在交互式主对话中暂停工具循环，弹出结构化澄清卡片收集用户决策，
/// 等待期间释放模型并发槽位，拿到答案或跳过结果后作为标准 tool_result 交回模型续跑。
/// </summary>
public sealed class ClarificationFunctions
{
    public const string ToolName = "ask_user";

    public const string Description =
        "Pauses execution to ask the user 1–4 structured multiple-choice clarification questions in a native interactive card when the request is ambiguous or hits a high-impact design fork. " +
        "Investigate facts with tools (files, codebase, memory) FIRST — never ask anything you can verify yourself. " +
        "Put your recommended choice first with recommended=true. " +
        "Do NOT include an 'Other' or 'Custom input' option: the UI automatically appends free-text input to every question. " +
        "Do NOT use this for trivial yes/no confirmations, casual chat, or tool-execution permission (the approval gate handles security approvals). " +
        "Only available in interactive user conversations; unavailable in sub-agents, scheduled tasks, or background routines.";

    private readonly IUserClarificationPrompter? _prompter;
    private readonly IConversationSessionAccessor _sessionAccessor;
    private readonly ConversationExecutionCoordinator _executionCoordinator;
    private readonly ILogger _logger;

    public ClarificationFunctions(
        IUserClarificationPrompter? prompter,
        IConversationSessionAccessor sessionAccessor,
        ConversationExecutionCoordinator executionCoordinator,
        ILogger logger)
    {
        _prompter = prompter;
        _sessionAccessor = sessionAccessor ?? throw new ArgumentNullException(nameof(sessionAccessor));
        _executionCoordinator = executionCoordinator ?? throw new ArgumentNullException(nameof(executionCoordinator));
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<ClarificationFunctions>();
    }

    public async Task<FunctionResult> AskUserAsync(UserClarificationQuestionInput[] questions, string? title = null)
    {
        var execMode = ToolApprovalContext.CurrentMode;
        if (execMode != ToolApprovalContext.ExecutionMode.Interactive)
        {
            _logger.Warning("ask_user rejected outside interactive mode: ExecMode={ExecMode}", execMode);
            return new FunctionResult
            {
                Success = false,
                ErrorCode = "clarification_unavailable",
                Message = $"ask_user is only available in an interactive user conversation (current mode: {execMode}). Make reasonable assumptions, state them briefly, and proceed."
            };
        }

        if (_prompter == null)
        {
            _logger.Warning("ask_user cannot prompt because no IUserClarificationPrompter is registered");
            return new FunctionResult
            {
                Success = false,
                ErrorCode = "clarification_unavailable",
                Message = "Interactive clarification UI is unavailable in this host. State your assumptions briefly and proceed."
            };
        }

        var conversationId = _sessionAccessor.CurrentConversationId;
        if (!UserClarificationNormalizer.TryBuildRequest(questions, title, conversationId, out var request, out var error))
        {
            return FunctionResult.FailureResult(error ?? "Invalid clarification questions.");
        }

        var ct = ToolExecutionContext.CurrentCancellationToken;
        ct.ThrowIfCancellationRequested();

        _logger.Information(
            "ask_user suspending turn for user input: ConversationId={ConversationId}, QuestionCount={Count}",
            conversationId ?? "(none)", request!.Questions.Count);

        var timeline = ExecutionTimelineScope.Current;
        var waitSpan = timeline?.Recorder.Begin(
            ExecutionTimelineLane.System,
            ExecutionTimelineKind.Clarification,
            "ask_user_wait",
            timeline.ParentSpanId) ?? 0;

        UserClarificationResponse response;
        try
        {
            response = await _executionCoordinator.RunWithoutModelSlotAsync(
                conversationId,
                () => _prompter.PromptAsync(request, ct),
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            timeline?.Recorder.End(waitSpan, ExecutionTimelineState.Cancelled);
            _logger.Information("ask_user cancelled while waiting for user: ConversationId={ConversationId}", conversationId ?? "(none)");
            throw;
        }
        catch (Exception ex)
        {
            timeline?.Recorder.End(waitSpan, ExecutionTimelineState.Failed);
            _logger.Error(ex, "ask_user failed while prompting user");
            return FunctionResult.FailureResult($"Clarification prompt failed: {ex.Message}");
        }

        if (response.Outcome == UserClarificationOutcome.Cancelled)
        {
            timeline?.Recorder.End(waitSpan, ExecutionTimelineState.Cancelled);
            ct.ThrowIfCancellationRequested();
            return new FunctionResult
            {
                Success = false,
                ErrorCode = "clarification_cancelled",
                Message = "Clarification was cancelled before the user responded."
            };
        }

        timeline?.Recorder.End(waitSpan, ExecutionTimelineState.Succeeded);

        if (response.Outcome == UserClarificationOutcome.Skipped)
        {
            _logger.Information("ask_user skipped by user: ConversationId={ConversationId}", conversationId ?? "(none)");
            return FunctionResult.SuccessResult(
                UserClarificationNormalizer.FormatSkippedMessage(response.Note),
                new
                {
                    status = "skipped",
                    note = string.IsNullOrWhiteSpace(response.Note) ? null : response.Note.Trim()
                });
        }

        _logger.Information(
            "ask_user answered by user: ConversationId={ConversationId}, Answers={Count}",
            conversationId ?? "(none)", response.Answers.Count);

        return FunctionResult.SuccessResult(
            UserClarificationNormalizer.FormatAnsweredMessage(response),
            new
            {
                status = "answered",
                answers = response.Answers.Select(answer => new
                {
                    index = answer.QuestionIndex + 1,
                    header = answer.Header,
                    question = answer.Question,
                    selected = answer.SelectedOptions,
                    customText = string.IsNullOrWhiteSpace(answer.CustomText) ? null : answer.CustomText.Trim()
                }).ToArray()
            });
    }
}
