using Athena.UI.Models;
using Athena.UI.Models.SideChat;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SideChat;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using LiveMarkdown.Avalonia;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.ViewModels;

/// <summary>
/// 右侧统一工作台「侧边询问（Side Chat）」ViewModel：
/// 纯内存按主会话 ID 维护轻量连续多轮问答状态（绝不落库、不进左侧会话列表、不污染主对话上下文），
/// 首轮提问锚定主对话协议合法快照并附着只读探索指令以最大化命中主对话 Prompt Cache。
/// </summary>
public sealed partial class SideChatViewModel : ViewModelBase, IDisposable
{
    private const int MaxRetainedSessions = 16;
    private const string ReasoningRoundSeparator = "\n\n---\n\n";

    private readonly IChatService? _chatService;
    private readonly IConfigService? _configService;
    private readonly ILocalizationService? _localization;
    private readonly Func<MainConversationViewModel?> _getActiveConversation;
    private readonly Func<string, Task>? _copyToClipboardAsync;
    private readonly ILogger _logger;

    private readonly Dictionary<string, SideChatSessionState> _sessions = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lruOrder = new();
    private MainConversationViewModel? _attachedConversation;
    private SideChatSessionState _activeSession;
    private bool _disposed;

    public SideChatViewModel(
        IChatService? chatService,
        IConfigService? configService,
        ILocalizationService? localization,
        Func<MainConversationViewModel?> getActiveConversation,
        ILogger? logger = null,
        Func<string, Task>? copyToClipboardAsync = null)
    {
        _chatService = chatService;
        _configService = configService;
        _localization = localization;
        _getActiveConversation = getActiveConversation ?? throw new ArgumentNullException(nameof(getActiveConversation));
        _copyToClipboardAsync = copyToClipboardAsync;
        _logger = (logger ?? Log.Logger).ForContext<SideChatViewModel>();

        _activeSession = CreateSessionState("(default)");
        if (_localization != null)
            _localization.LanguageChanged += OnLanguageChanged;
    }

    public event EventHandler? StateChanged;
    public event EventHandler? FocusInputRequested;
    public event EventHandler? ScrollToBottomRequested;

    public ObservableCollection<ChatMessage> Messages => _activeSession.Messages;

    public string InputText
    {
        get => _activeSession.DraftInput;
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(_activeSession.DraftInput, normalized, StringComparison.Ordinal)) return;
            _activeSession.DraftInput = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSend));
            SendCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsSending => _activeSession.IsSending;
    public int MessageCount => _activeSession.Messages.Count;
    public bool HasMessages => _activeSession.Messages.Count > 0;
    public bool IsMainSnapshotStale => _activeSession.IsMainSnapshotStale;
    public string StatusNotice => _activeSession.StatusNotice;
    public bool HasStatusNotice => !string.IsNullOrWhiteSpace(_activeSession.StatusNotice);
    public bool CanSend => !_activeSession.IsSending && !string.IsNullOrWhiteSpace(_activeSession.DraftInput);
    public bool CanReset => _activeSession.IsSending
                            || _activeSession.Messages.Count > 0
                            || _activeSession.BaseSnapshot != null
                            || !string.IsNullOrWhiteSpace(_activeSession.StatusNotice);

    /// <summary>供测试与诊断检查当前会话锚定的基底快照。</summary>
    internal SideChatBaseSnapshot? ActiveBaseSnapshot => _activeSession.BaseSnapshot;

    public void AttachConversation(MainConversationViewModel? conversation)
    {
        if (_disposed) return;

        _attachedConversation = conversation;
        var key = ResolveConversationKey(conversation);
        var target = GetOrCreateSession(key);
        if (!ReferenceEquals(_activeSession, target))
        {
            _activeSession = target;
            NotifyActiveSessionSwitched();
        }

        UpdateMainSnapshotStaleness(_activeSession, conversation);
    }

    public void NotifyMainConversationChanged()
    {
        if (_disposed) return;
        var conversation = _attachedConversation ?? _getActiveConversation();
        if (conversation == null) return;
        var key = ResolveConversationKey(conversation);
        if (_sessions.TryGetValue(key, out var session))
        {
            UpdateMainSnapshotStaleness(session, conversation);
        }
    }

    public void RequestInputFocus()
    {
        if (!_disposed)
            FocusInputRequested?.Invoke(this, EventArgs.Empty);
    }

    public void OnTabClosed()
    {
        if (_disposed) return;
        // 关闭标签时若仍在流式生成，安全取消以避免隐藏状态下持续消耗 token；空闲态保留内存记录方便重开继续追问。
        if (_activeSession.IsSending)
        {
            StopSession(_activeSession);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    public async Task SendAsync()
    {
        if (_disposed) return;
        var session = _activeSession;
        if (session.IsSending) return;

        var question = session.DraftInput.Trim();
        if (string.IsNullOrEmpty(question)) return;

        var conversation = _attachedConversation ?? _getActiveConversation();
        if (_chatService == null)
        {
            _logger.Warning("SideChatViewModel.SendAsync invoked without an IChatService");
            SetSessionNotice(session, L("RightPane.SideChat.ServiceUnavailable", "Chat service is unavailable."));
            return;
        }

        session.DraftInput = string.Empty;
        session.StatusNotice = string.Empty;
        NotifyIfActive(session, nameof(InputText), nameof(CanSend), nameof(StatusNotice), nameof(HasStatusNotice));
        SendCommand.NotifyCanExecuteChanged();

        var isFirstSideTurn = session.BaseSnapshot == null || session.WorkingContext == null;
        if (isFirstSideTurn)
        {
            var baseSnapshot = conversation != null
                ? conversation.CaptureSideChatSnapshot()
                : SideChatSnapshotBuilder.BuildProtocolSafeSnapshot(new SideChatSnapshotSource(
                    ConversationId: session.ConversationId,
                    Revision: 0,
                    Summary: null,
                    WorkspaceId: null,
                    WorkspaceDirectoryPath: null,
                    WorkspaceKnowledgeFilePath: null,
                    WorkspaceKnowledgeState: null,
                    ScheduledInstruction: null,
                    ClearedToolResultIds: Array.Empty<string>(),
                    TurnWireAppendices: new Dictionary<string, string>(StringComparer.Ordinal),
                    Messages: Array.Empty<SideChatSnapshotMessage>()));
            session.BaseSnapshot = baseSnapshot;
            session.WorkingContext = baseSnapshot.Context.Clone();
            session.IsMainSnapshotStale = false;
            NotifyIfActive(session, nameof(IsMainSnapshotStale));
        }
        else
        {
            // 若上一轮侧聊中途取消导致末尾工具未闭合，发送前先规整工作上下文。
            SideChatSnapshotBuilder.TrimContextToLastValidProtocolBoundary(session.WorkingContext!);
        }

        var workingContext = session.WorkingContext!;
        var now = DateTime.Now;
        var userMsg = new ChatMessage
        {
            Role = "user",
            Content = question,
            Timestamp = now
        };
        if (isFirstSideTurn)
        {
            workingContext.TurnWireAppendices[userMsg.Id] = TurnWireAppendixBuilder.BuildSideChatDirective();
        }
        workingContext.AddUserMessage(question, now, id: userMsg.Id, isUserAuthored: true);

        session.Messages.Add(userMsg);
        var modelSettings = _configService?.Load().AiModels.MainConversation;
        var assistantMsg = new ChatMessage
        {
            Role = "assistant",
            Content = string.Empty,
            Timestamp = DateTime.Now,
            ProviderId = modelSettings?.ProviderId,
            ModelId = modelSettings?.Model,
            IsLoading = true,
            IsStreaming = true
        };
        session.Messages.Add(assistantMsg);

        session.ActiveCts?.Dispose();
        var cts = new CancellationTokenSource();
        session.ActiveCts = cts;
        var generation = ++session.RunGeneration;
        session.IsSending = true;
        NotifySessionStructureChanged(session);
        RequestScrollIfActive(session);

        var turnState = new TurnRenderState();
        var cancellationToken = cts.Token;

        try
        {
            await foreach (var delta in _chatService.StreamSideChatAsync(
                question,
                workingContext,
                cancellationToken: cancellationToken,
                onMessageAdded: msg => RunOnUi(() => HandleIntermediateMessage(session, generation, assistantMsg, turnState, msg)),
                onToolCallArgumentsStreaming: _ => RunOnUi(() => HandleToolArgumentsStreaming(session, generation, turnState)),
                onReasoningDelta: rDelta => RunOnUi(() => HandleReasoningDelta(session, generation, assistantMsg, turnState, rDelta)),
                onProviderError: failure => RunOnUi(() => HandleProviderError(session, generation, failure)),
                onProviderRetry: notice => RunOnUi(() => HandleProviderRetry(session, generation, notice)),
                addToContext: false))
            {
                if (_disposed || session.RunGeneration != generation) break;
                if (string.IsNullOrEmpty(delta)) continue;

                RunOnUi(() => AppendAssistantTextDelta(session, generation, assistantMsg, turnState, delta));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.Debug("SideChat stream cancelled by user for conversation {ConversationId}", session.ConversationId);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "SideChat stream failed for conversation {ConversationId}", session.ConversationId);
            RunOnUi(() =>
            {
                if (_disposed || session.RunGeneration != generation) return;
                var errorText = $"[错误] {ex.Message}";
                AppendAssistantTextDelta(session, generation, assistantMsg, turnState, errorText);
                SetSessionNotice(session, ex.Message);
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                if (_disposed || session.RunGeneration != generation) return;

                turnState.ActiveReasoning = EndReasoningRound(turnState.ActiveReasoning);
                CollapseStreamingReasoning(assistantMsg);
                assistantMsg.IsLoading = false;
                assistantMsg.IsStreaming = false;

                // 若被用户立刻取消且气泡无任何内容/过程段，移除空气泡，避免留下空白占位。
                if (string.IsNullOrWhiteSpace(assistantMsg.Content)
                    && !assistantMsg.HasSegments
                    && string.IsNullOrWhiteSpace(assistantMsg.ReasoningContent))
                {
                    session.Messages.Remove(assistantMsg);
                }

                if (cancellationToken.IsCancellationRequested && session.WorkingContext != null)
                {
                    SideChatSnapshotBuilder.TrimContextToLastValidProtocolBoundary(session.WorkingContext);
                }

                if (ReferenceEquals(session.ActiveCts, cts))
                {
                    session.ActiveCts = null;
                }
                cts.Dispose();
                session.IsSending = false;
                NotifySessionStructureChanged(session);
                UpdateMainSnapshotStaleness(session, _attachedConversation ?? _getActiveConversation());
            });
        }
    }

    [RelayCommand]
    public void Stop()
    {
        if (_disposed) return;
        StopSession(_activeSession);
    }

    [RelayCommand(CanExecute = nameof(CanReset))]
    public void ResetAndSync()
    {
        if (_disposed) return;
        var session = _activeSession;
        session.RunGeneration++;
        CancelSessionCts(session);
        session.IsSending = false;
        session.Messages.Clear();
        session.BaseSnapshot = null;
        session.WorkingContext = null;
        session.IsMainSnapshotStale = false;
        session.StatusNotice = string.Empty;
        NotifySessionStructureChanged(session);
        NotifyIfActive(session, nameof(IsMainSnapshotStale), nameof(StatusNotice), nameof(HasStatusNotice));
        FocusInputRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task CopyMessageAsync(ChatMessage? message)
    {
        var text = ExtractMessageText(message);
        if (string.IsNullOrWhiteSpace(text)) return;

        if (_copyToClipboardAsync != null)
        {
            await _copyToClipboardAsync(text);
            return;
        }

        if (App.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && TopLevel.GetTopLevel(desktop.MainWindow)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    [RelayCommand]
    private void InsertToMainInput(ChatMessage? message)
    {
        var text = ExtractMessageText(message);
        if (string.IsNullOrWhiteSpace(text)) return;

        var conversation = _attachedConversation ?? _getActiveConversation();
        conversation?.InsertTextFromSideChat(text);
    }

    [RelayCommand]
    private async Task OpenMarkdownLinkAsync(LinkClickedEventArgs? args)
    {
        var conversation = _attachedConversation ?? _getActiveConversation();
        if (conversation == null || args == null) return;
        await conversation.OpenMarkdownLinkCommand.ExecuteAsync(args);
    }

    /// <summary>提取可复制/带入主输入框的完整正文（合并多工具轮的 Markdown 段落，跳过工具卡片与思考）。</summary>
    internal static string ExtractMessageText(ChatMessage? message)
    {
        if (message == null) return string.Empty;
        if (message.Segments.Count > 0)
        {
            var parts = message.Segments
                .Where(s => s.IsMarkdown && !string.IsNullOrWhiteSpace(s.Text))
                .Select(s => s.Text.Trim())
                .ToList();
            if (parts.Count > 0)
            {
                return string.Join("\n\n", parts);
            }
        }
        return message.Content?.Trim() ?? string.Empty;
    }

    private void HandleIntermediateMessage(
        SideChatSessionState session,
        int generation,
        ChatMessage assistantMsg,
        TurnRenderState turnState,
        ChatMessage msg)
    {
        if (_disposed || session.RunGeneration != generation) return;

        if (msg.Role == "assistant" && !string.IsNullOrEmpty(msg.ToolCallsJson))
        {
            CommitActiveBubbleRound(assistantMsg, turnState);
            turnState.ActiveReasoning = EndReasoningRound(turnState.ActiveReasoning);
            AddToolCallEntries(assistantMsg, msg.ToolCallsJson);
            assistantMsg.IsLoading = false;
            RequestScrollIfActive(session);
        }
        else if (msg.Role == "assistant" && !string.IsNullOrEmpty(msg.ReasoningContent))
        {
            if (turnState.ActiveReasoning != null)
            {
                turnState.ActiveReasoning = EndReasoningRound(turnState.ActiveReasoning);
            }
            else
            {
                AppendReasoningSegment(assistantMsg, turnState, msg.ReasoningContent, expanded: false);
                assistantMsg.ReasoningContent = string.IsNullOrEmpty(assistantMsg.ReasoningContent)
                    ? msg.ReasoningContent
                    : assistantMsg.ReasoningContent + ReasoningRoundSeparator + msg.ReasoningContent;
            }
        }
        else if (msg.Role == "tool")
        {
            CompleteToolCallEntry(assistantMsg, msg.ToolCallId, msg.ToolName, msg.Content);
            assistantMsg.IsLoading = true;
            RequestScrollIfActive(session);
        }
    }

    private void HandleToolArgumentsStreaming(
        SideChatSessionState session,
        int generation,
        TurnRenderState turnState)
    {
        if (_disposed || session.RunGeneration != generation) return;
        if (turnState.ActiveReasoning != null)
        {
            FinishReasoningStreaming(turnState.ActiveReasoning);
        }
    }

    private void HandleReasoningDelta(
        SideChatSessionState session,
        int generation,
        ChatMessage assistantMsg,
        TurnRenderState turnState,
        string delta)
    {
        if (_disposed || session.RunGeneration != generation || string.IsNullOrEmpty(delta)) return;

        if (turnState.ActiveReasoning == null || turnState.ReasoningSealedByText)
        {
            turnState.ActiveReasoning = EndReasoningRound(turnState.ActiveReasoning);
            if (!string.IsNullOrEmpty(assistantMsg.ReasoningContent))
            {
                assistantMsg.ReasoningContent += ReasoningRoundSeparator;
            }

            turnState.ActiveReasoning = AppendReasoningSegment(
                assistantMsg,
                turnState,
                string.Empty,
                expanded: _configService?.Load().AutoExpandReasoning ?? false,
                appending: true);
            turnState.ReasoningSealedByText = false;
        }

        turnState.ActiveReasoning.IsAppending = true;
        turnState.ActiveReasoning.Text += delta;
        assistantMsg.ReasoningContent += delta;
        assistantMsg.IsLoading = false;
        RequestScrollIfActive(session);
    }

    private void AppendAssistantTextDelta(
        SideChatSessionState session,
        int generation,
        ChatMessage assistantMsg,
        TurnRenderState turnState,
        string delta)
    {
        if (_disposed || session.RunGeneration != generation) return;

        if (!string.IsNullOrWhiteSpace(session.StatusNotice))
        {
            session.StatusNotice = string.Empty;
            NotifyIfActive(session, nameof(StatusNotice), nameof(HasStatusNotice));
        }

        if (turnState.ActiveReasoning != null)
        {
            FinishReasoningStreaming(turnState.ActiveReasoning);
            turnState.ReasoningSealedByText = true;
        }

        assistantMsg.IsLoading = false;
        assistantMsg.Content += delta;
        AppendAssistantMarkdownSegment(assistantMsg, turnState, delta);
        RequestScrollIfActive(session);
    }

    private void HandleProviderError(SideChatSessionState session, int generation, ChatTurnFailure failure)
    {
        if (_disposed || session.RunGeneration != generation) return;
        SetSessionNotice(session, failure.Message);
    }

    private void HandleProviderRetry(SideChatSessionState session, int generation, ProviderRetryNotice notice)
    {
        if (_disposed || session.RunGeneration != generation) return;
        var text = string.Format(
            L("RightPane.SideChat.Retrying", "Stream interrupted; retrying ({0}/{1})…"),
            notice.Attempt,
            notice.MaxAttempts);
        SetSessionNotice(session, text);
    }

    private void EnsureSegmentLayout(ChatMessage message, TurnRenderState turnState)
    {
        if (message.Segments.Count > 0) return;
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            message.Segments.Add(new ChatMessageSegment
            {
                Kind = ChatMessageSegmentKind.Markdown,
                Text = message.Content
            });
            turnState.ActiveTextMaterialized = true;
        }
        message.NotifySegmentsChanged();
    }

    private void AppendAssistantMarkdownSegment(ChatMessage message, TurnRenderState turnState, string contentDelta)
    {
        if (message.Segments.Count == 0) return;

        turnState.ActiveTextMaterialized = true;
        if (turnState.ForceNewAssistantTextSegment)
        {
            turnState.ForceNewAssistantTextSegment = false;
            message.Segments.Add(new ChatMessageSegment
            {
                Kind = ChatMessageSegmentKind.Markdown,
                Text = contentDelta
            });
            message.NotifySegmentsChanged();
            return;
        }

        var lastSegment = message.Segments[^1];
        if (lastSegment.IsMarkdown)
        {
            lastSegment.Text += contentDelta;
            return;
        }

        message.Segments.Add(new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Markdown,
            Text = contentDelta
        });
        message.NotifySegmentsChanged();
    }

    private void AddToolCallEntries(ChatMessage message, string? toolCallsJson)
    {
        if (string.IsNullOrWhiteSpace(toolCallsJson)) return;
        try
        {
            var toolCalls = JsonNode.Parse(toolCallsJson)?.AsArray();
            if (toolCalls == null) return;

            ChatMessageSegment? group = null;
            foreach (var node in toolCalls)
            {
                if (node == null) continue;
                var name = node["FunctionName"]?.ToString() ?? string.Empty;
                var id = node["Id"]?.ToString();
                var arguments = node["Arguments"]?.ToString();

                group ??= AppendToolCallGroup(message);
                group.ToolCalls.Add(new ToolCallEntry
                {
                    ToolCallId = id,
                    Name = name,
                    Summary = ToolCallDisplay.Summarize(name, arguments, _localization),
                    Arguments = ToolCallDisplay.PrettyArguments(arguments),
                    Status = ToolCallStatus.Running
                });
            }

            if (group != null)
                message.NotifySegmentsChanged();
        }
        catch (Exception ex)
        {
            // 工具调用 JSON 异常时记录日志并跳过卡片渲染，不影响文本流
            _logger.Debug(ex, "SideChat failed to parse ToolCallsJson for display");
        }
    }

    private static ChatMessageSegment AppendToolCallGroup(ChatMessage message)
    {
        var group = new ChatMessageSegment { Kind = ChatMessageSegmentKind.ToolCallGroup };
        message.Segments.Add(group);
        return group;
    }

    private ChatMessageSegment AppendReasoningSegment(
        ChatMessage message,
        TurnRenderState turnState,
        string text,
        bool expanded,
        bool appending = false)
    {
        EnsureSegmentLayout(message, turnState);
        var segment = new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Reasoning,
            Text = text,
            IsAppending = appending,
            IsExpanded = expanded
        };
        message.Segments.Add(segment);
        message.NotifySegmentsChanged();
        return segment;
    }

    private static void CompleteToolCallEntry(ChatMessage message, string? toolCallId, string toolName, string? resultJson)
    {
        ToolCallEntry? entry = null;
        foreach (var seg in message.Segments)
        {
            if (!seg.IsToolCallGroup) continue;
            entry = seg.ToolCalls.FirstOrDefault(t =>
                !string.IsNullOrEmpty(t.ToolCallId) && t.ToolCallId == toolCallId);
            if (entry != null) break;
        }

        entry ??= message.Segments
            .Where(s => s.IsToolCallGroup)
            .SelectMany(s => s.ToolCalls)
            .FirstOrDefault(t => t.IsRunning && (string.IsNullOrEmpty(toolName) || t.Name == toolName));

        if (entry == null) return;

        var (success, preview) = ToolCallDisplay.ParseResult(entry.Name, resultJson);
        entry.Status = success ? ToolCallStatus.Success : ToolCallStatus.Failed;
        entry.Result = preview;
    }

    private static void FinishReasoningStreaming(ChatMessageSegment segment)
    {
        if (!segment.UserToggled)
            segment.IsExpanded = false;
        segment.IsAppending = false;
    }

    private static ChatMessageSegment? EndReasoningRound(ChatMessageSegment? segment)
    {
        if (segment == null) return null;
        FinishReasoningStreaming(segment);
        return null;
    }

    private static void CollapseStreamingReasoning(ChatMessage message)
    {
        foreach (var seg in message.Segments)
        {
            if (!seg.IsReasoning) continue;
            FinishReasoningStreaming(seg);
        }
    }

    private static void CommitActiveBubbleRound(ChatMessage bubble, TurnRenderState turnState)
    {
        if (!string.IsNullOrWhiteSpace(bubble.Content) && !turnState.ActiveTextMaterialized)
        {
            bubble.Segments.Add(new ChatMessageSegment
            {
                Kind = ChatMessageSegmentKind.Markdown,
                Text = bubble.Content
            });
        }

        bubble.Content = string.Empty;
        turnState.ActiveTextMaterialized = false;
        turnState.ForceNewAssistantTextSegment = true;
        bubble.NotifySegmentsChanged();
    }

    private void StopSession(SideChatSessionState session)
    {
        CancelSessionCts(session);
    }

    private static void CancelSessionCts(SideChatSessionState session)
    {
        try
        {
            session.ActiveCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已在 finally 中释放，安全忽略。
        }
    }

    private void UpdateMainSnapshotStaleness(SideChatSessionState session, MainConversationViewModel? conversation)
    {
        var stale = false;
        if (session.BaseSnapshot is { } anchor && conversation != null && session.Messages.Count > 0)
        {
            var fp = conversation.GetSideChatProgressFingerprint();
            stale = fp.Revision != anchor.AnchorRevision
                    || fp.CompletedCount != anchor.AnchorCompletedMessageCount
                    || !string.Equals(fp.LastCompletedId, anchor.AnchorLastCompletedMessageId, StringComparison.Ordinal);
        }

        if (session.IsMainSnapshotStale == stale) return;
        session.IsMainSnapshotStale = stale;
        NotifyIfActive(session, nameof(IsMainSnapshotStale));
    }

    private void SetSessionNotice(SideChatSessionState session, string notice)
    {
        if (string.Equals(session.StatusNotice, notice, StringComparison.Ordinal)) return;
        session.StatusNotice = notice;
        NotifyIfActive(session, nameof(StatusNotice), nameof(HasStatusNotice), nameof(CanReset));
        if (ReferenceEquals(_activeSession, session))
            ResetAndSyncCommand.NotifyCanExecuteChanged();
    }

    private SideChatSessionState GetOrCreateSession(string conversationId)
    {
        if (_sessions.TryGetValue(conversationId, out var existing))
        {
            TouchLru(conversationId);
            return existing;
        }

        var created = CreateSessionState(conversationId);
        _sessions[conversationId] = created;
        _lruOrder.AddFirst(conversationId);
        EvictOldestIdleSessions();
        return created;
    }

    private static SideChatSessionState CreateSessionState(string conversationId) => new(conversationId);

    private void TouchLru(string conversationId)
    {
        var node = _lruOrder.Find(conversationId);
        if (node != null)
        {
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);
        }
        else
        {
            _lruOrder.AddFirst(conversationId);
        }
    }

    private void EvictOldestIdleSessions()
    {
        while (_sessions.Count > MaxRetainedSessions)
        {
            var candidate = _lruOrder.Last;
            var evicted = false;
            while (candidate != null)
            {
                var prev = candidate.Previous;
                if (_sessions.TryGetValue(candidate.Value, out var state)
                    && !ReferenceEquals(state, _activeSession)
                    && !state.IsSending)
                {
                    state.ActiveCts?.Dispose();
                    _sessions.Remove(candidate.Value);
                    _lruOrder.Remove(candidate);
                    evicted = true;
                    break;
                }
                candidate = prev;
            }
            if (!evicted) break;
        }
    }

    private static string ResolveConversationKey(MainConversationViewModel? conversation)
        => string.IsNullOrWhiteSpace(conversation?.ConversationId)
            ? "(default)"
            : conversation.ConversationId;

    private void NotifyActiveSessionSwitched()
    {
        OnPropertyChanged(nameof(Messages));
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(IsSending));
        OnPropertyChanged(nameof(MessageCount));
        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(IsMainSnapshotStale));
        OnPropertyChanged(nameof(StatusNotice));
        OnPropertyChanged(nameof(HasStatusNotice));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanReset));
        SendCommand.NotifyCanExecuteChanged();
        ResetAndSyncCommand.NotifyCanExecuteChanged();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifySessionStructureChanged(SideChatSessionState session)
    {
        if (ReferenceEquals(_activeSession, session))
        {
            OnPropertyChanged(nameof(IsSending));
            OnPropertyChanged(nameof(MessageCount));
            OnPropertyChanged(nameof(HasMessages));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanReset));
            SendCommand.NotifyCanExecuteChanged();
            ResetAndSyncCommand.NotifyCanExecuteChanged();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyIfActive(SideChatSessionState session, params string[] propertyNames)
    {
        if (!ReferenceEquals(_activeSession, session)) return;
        foreach (var name in propertyNames)
            OnPropertyChanged(name);
    }

    private void RequestScrollIfActive(SideChatSessionState session)
    {
        if (ReferenceEquals(_activeSession, session))
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            foreach (var session in _sessions.Values)
            {
                foreach (var entry in session.Messages
                             .SelectMany(message => message.Segments)
                             .Where(segment => segment.IsToolCallGroup)
                             .SelectMany(segment => segment.ToolCalls))
                {
                    entry.Summary = ToolCallDisplay.Summarize(entry.Name, entry.Arguments, _localization);
                }
            }
        });
    }

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private string L(string key, string fallback)
        => _localization?.GetString(key, fallback) ?? fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_localization != null)
            _localization.LanguageChanged -= OnLanguageChanged;

        foreach (var session in _sessions.Values)
        {
            CancelSessionCts(session);
            session.ActiveCts?.Dispose();
            session.ActiveCts = null;
        }
        _sessions.Clear();
        _lruOrder.Clear();
    }

    private sealed class SideChatSessionState(string conversationId)
    {
        public string ConversationId { get; } = conversationId;
        public ObservableCollection<ChatMessage> Messages { get; } = new();
        public SideChatBaseSnapshot? BaseSnapshot { get; set; }
        public ConversationContext? WorkingContext { get; set; }
        public CancellationTokenSource? ActiveCts { get; set; }
        public int RunGeneration { get; set; }
        public bool IsSending { get; set; }
        public bool IsMainSnapshotStale { get; set; }
        public string DraftInput { get; set; } = string.Empty;
        public string StatusNotice { get; set; } = string.Empty;
    }

    private sealed class TurnRenderState
    {
        public bool ActiveTextMaterialized { get; set; }
        public bool ForceNewAssistantTextSegment { get; set; }
        public ChatMessageSegment? ActiveReasoning { get; set; }
        public bool ReasoningSealedByText { get; set; }
    }
}
