using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Composer;
using Athena.UI.Models.Mcp;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Mcp;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Athena.UI.ViewModels;

/// <summary>MCP Prompt 参数表单中的单个可编辑字段。</summary>
public sealed partial class McpPromptArgumentFieldViewModel : ObservableObject
{
    public McpPromptArgumentFieldViewModel(McpPromptArgumentDescriptor descriptor)
    {
        Name = descriptor.Name;
        DisplayName = string.IsNullOrWhiteSpace(descriptor.Title) ? descriptor.Name : descriptor.Title;
        Description = descriptor.Description ?? string.Empty;
        IsRequired = descriptor.Required;
    }

    public string Name { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public bool IsRequired { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    [ObservableProperty]
    private string _value = string.Empty;
}

/// <summary>确认一条补全建议后的回写指令与立即动作。</summary>
public sealed record ComposerSuggestionAcceptOutcome(
    bool Handled,
    string? UpdatedText = null,
    int UpdatedCaretIndex = 0,
    bool RequeryAfterApply = false,
    ComposerLocalAction? ImmediateLocalAction = null);

/// <summary>
/// 会话输入区命令与引用编排器子 ViewModel：
/// 管理补全浮层、待发送模式/技能/引用芯片条、MCP Prompt 参数微表单与轻量反馈提示，
/// 将输入交互复杂度从 <see cref="MainConversationViewModel"/> 中完整拆离。
/// </summary>
public sealed partial class ComposerCommandViewModel : ObservableObject, IDisposable
{
    private const int MaxPendingChips = 12;
    private static readonly TimeSpan AtQueryDebounce = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan InfoFeedbackDuration = TimeSpan.FromMilliseconds(3500);

    private readonly IComposerSuggestionService? _suggestionService;
    private readonly IMcpPromptHost? _mcpPrompts;
    private readonly Func<string, string, string> _getString;
    private readonly Func<string, int, ComposerQueryContext> _buildQueryContext;
    private readonly Func<ComposerLocalAction, Task> _executeImmediateLocalAction;
    private readonly Action<string, int, bool> _applyTextEdit;
    private readonly ILogger _logger = Log.ForContext<ComposerCommandViewModel>();

    private ComposerTriggerMatch? _activeTrigger;
    private string _lastInputText = string.Empty;
    private CancellationTokenSource? _queryCts;
    private DispatcherTimer? _feedbackTimer;
    private McpPromptDescriptor? _pendingPromptDescriptor;
    private bool _disposed;

    public ComposerCommandViewModel(
        IComposerSuggestionService? suggestionService,
        IMcpPromptHost? mcpPrompts,
        Func<string, string, string> getString,
        Func<string, int, ComposerQueryContext> buildQueryContext,
        Func<ComposerLocalAction, Task> executeImmediateLocalAction,
        Action<string, int, bool> applyTextEdit)
    {
        _suggestionService = suggestionService;
        _mcpPrompts = mcpPrompts;
        _getString = getString;
        _buildQueryContext = buildQueryContext;
        _executeImmediateLocalAction = executeImmediateLocalAction;
        _applyTextEdit = applyTextEdit;
        PendingChips.CollectionChanged += OnPendingChipsChanged;
    }

    public ObservableCollection<ComposerSuggestionItem> Suggestions { get; } = new();
    public ObservableCollection<ComposerChipItem> PendingChips { get; } = new();
    public ObservableCollection<McpPromptArgumentFieldViewModel> PromptFormFields { get; } = new();

    public event EventHandler? ChipsChanged;

    [ObservableProperty]
    private bool _isPopupOpen;

    [ObservableProperty]
    private string _popupHeaderText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSuggestion))]
    private int _selectedIndex = -1;

    [ObservableProperty]
    private bool _isLoadingSuggestions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEmptySuggestionsHint))]
    private string _emptySuggestionsHint = string.Empty;

    public bool HasEmptySuggestionsHint => !string.IsNullOrEmpty(EmptySuggestionsHint) && Suggestions.Count == 0 && !IsLoadingSuggestions;

    public ComposerSuggestionItem? SelectedSuggestion =>
        SelectedIndex >= 0 && SelectedIndex < Suggestions.Count ? Suggestions[SelectedIndex] : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveModeChip))]
    [NotifyPropertyChangedFor(nameof(HasAnyChips))]
    private ComposerChipItem? _activeModeChip;

    public bool HasActiveModeChip => ActiveModeChip is not null;
    public bool HasPendingChips => PendingChips.Count > 0;
    public bool HasAnyChips => HasActiveModeChip || HasPendingChips;

    [ObservableProperty]
    private bool _isPromptFormOpen;

    [ObservableProperty]
    private string _promptFormTitle = string.Empty;

    [ObservableProperty]
    private string _promptFormDescription = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPromptFormError))]
    private string _promptFormError = string.Empty;

    public bool HasPromptFormError => !string.IsNullOrEmpty(PromptFormError);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCommandFeedback))]
    private string _commandFeedbackMessage = string.Empty;

    [ObservableProperty]
    private bool _commandFeedbackIsError;

    public bool HasCommandFeedback => !string.IsNullOrEmpty(CommandFeedbackMessage);

    public bool HasPendingMcpPrompt => PendingChips.Any(c => c.Kind == ComposerChipKind.McpPrompt);

    public bool IsReviewModeActive =>
        string.Equals(ActiveModeChip?.TargetKey, ComposerBuiltInCommands.ReviewId, StringComparison.OrdinalIgnoreCase);

    /// <summary>输入框文本或光标变化时调用（调用方已跳过 IME 组合态）。</summary>
    public void UpdateFromInput(string? text, int caretIndex)
    {
        if (_disposed || _suggestionService is null) return;
        _lastInputText = text ?? string.Empty;

        var trigger = ComposerTriggerScanner.Scan(_lastInputText, caretIndex);
        if (trigger is null)
        {
            DismissPopup();
            return;
        }

        _activeTrigger = trigger;
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _queryCts = cts;

        var queryContext = _buildQueryContext(_lastInputText, caretIndex);
        var delay = trigger.Kind == ComposerTriggerKind.At ? AtQueryDebounce : TimeSpan.Zero;
        _ = RunQueryAsync(queryContext, delay, cts);
    }

    private async Task RunQueryAsync(ComposerQueryContext queryContext, TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                IsLoadingSuggestions = true;
                await Task.Delay(delay, cts.Token);
            }

            var result = await _suggestionService!.QueryAsync(queryContext, cts.Token);
            if (cts.IsCancellationRequested || _disposed) return;

            void Apply()
            {
                if (cts.IsCancellationRequested || _disposed) return;
                _activeTrigger = result.Trigger;
                IsLoadingSuggestions = false;
                if (result.Trigger is null)
                {
                    DismissPopup();
                    return;
                }

                PopupHeaderText = result.HeaderText;
                Suggestions.Clear();
                foreach (var item in result.Items) Suggestions.Add(item);

                if (Suggestions.Count == 0)
                {
                    SelectedIndex = -1;
                    EmptySuggestionsHint = result.Trigger.Kind switch
                    {
                        ComposerTriggerKind.At => _getString("Composer.Popup.Empty.At", "未找到匹配的文件、知识库条目或 MCP 资源"),
                        ComposerTriggerKind.Dollar => _getString("Composer.Popup.Empty.Dollar", "未找到匹配的 Agent Skill"),
                        _ => _getString("Composer.Popup.Empty.Slash", "未找到匹配的命令、技能或 MCP 模板")
                    };
                }
                else
                {
                    EmptySuggestionsHint = string.Empty;
                    var firstEnabled = -1;
                    for (var i = 0; i < Suggestions.Count; i++)
                    {
                        if (!Suggestions[i].IsDisabled) { firstEnabled = i; break; }
                    }
                    SelectedIndex = firstEnabled >= 0 ? firstEnabled : 0;
                }

                OnPropertyChanged(nameof(HasEmptySuggestionsHint));
                IsPopupOpen = true;
            }

            if (Dispatcher.UIThread.CheckAccess()) Apply();
            else Dispatcher.UIThread.Post(Apply);
        }
        catch (OperationCanceledException)
        {
            // 防抖或新输入取消，静默忽略。
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Composer suggestion query failed");
            if (Dispatcher.UIThread.CheckAccess()) IsLoadingSuggestions = false;
            else Dispatcher.UIThread.Post(() => { if (!_disposed) IsLoadingSuggestions = false; });
        }
    }

    public void MoveSelection(int delta)
    {
        if (!IsPopupOpen || Suggestions.Count == 0) return;
        var next = SelectedIndex < 0 ? 0 : (SelectedIndex + delta + Suggestions.Count) % Suggestions.Count;
        SelectedIndex = next;
    }

    public void DismissPopup()
    {
        _queryCts?.Cancel();
        _activeTrigger = null;
        IsLoadingSuggestions = false;
        IsPopupOpen = false;
        SelectedIndex = -1;
        EmptySuggestionsHint = string.Empty;
        Suggestions.Clear();
        OnPropertyChanged(nameof(HasEmptySuggestionsHint));
    }

    /// <summary>供输入栏底部 `/` 快捷按钮调用，方便鼠标用户发现并打开命令菜单。</summary>
    [RelayCommand]
    private void OpenSlashMenu()
    {
        if (IsPopupOpen && _activeTrigger?.Kind == ComposerTriggerKind.Slash && string.IsNullOrEmpty(_activeTrigger.ArgumentCommandId))
        {
            DismissPopup();
            return;
        }

        if (string.IsNullOrEmpty(_lastInputText))
        {
            _applyTextEdit("/", 1, true);
        }
        else if (_lastInputText.EndsWith('/'))
        {
            UpdateFromInput(_lastInputText, _lastInputText.Length);
        }
        else
        {
            var sep = char.IsWhiteSpace(_lastInputText[^1]) ? "/" : " /";
            var updated = _lastInputText + sep;
            _applyTextEdit(updated, updated.Length, true);
        }
    }

    [RelayCommand]
    private async Task SelectSuggestionAsync(ComposerSuggestionItem? item)
    {
        if (item is null) return;
        var idx = Suggestions.IndexOf(item);
        if (idx >= 0) SelectedIndex = idx;
        await AcceptSelectedSuggestionAsync();
    }

    /// <summary>接受当前高亮建议（键盘 Tab/Enter 或鼠标点选统一走此路径）。</summary>
    public async Task<bool> AcceptSelectedSuggestionAsync()
    {
        if (!IsPopupOpen || _activeTrigger is null) return false;
        var item = SelectedSuggestion;
        if (item is null)
        {
            DismissPopup();
            return true;
        }

        if (item.IsDisabled)
        {
            ShowFeedback(item.DisabledReason ?? item.Description, isError: true);
            return true;
        }

        var outcome = BuildAcceptOutcome(item, _lastInputText, _activeTrigger);
        DismissPopup();

        if (outcome.UpdatedText is not null)
        {
            _applyTextEdit(outcome.UpdatedText, outcome.UpdatedCaretIndex, outcome.RequeryAfterApply);
        }

        if (outcome.ImmediateLocalAction is not null)
        {
            await _executeImmediateLocalAction(outcome.ImmediateLocalAction);
        }

        return outcome.Handled;
    }

    private ComposerSuggestionAcceptOutcome BuildAcceptOutcome(
        ComposerSuggestionItem item, string currentText, ComposerTriggerMatch trigger)
    {
        switch (item.Category)
        {
            case ComposerSuggestionCategory.Mode:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                ActiveModeChip = new ComposerChipItem(
                    Id: $"mode:{item.TargetKey}",
                    Kind: ComposerChipKind.TurnMode,
                    Label: item.PrimaryText,
                    Detail: item.Description,
                    IconKey: item.IconKey,
                    TargetKey: item.TargetKey ?? item.PrimaryText.TrimStart('/'));
                NotifyChipsChanged();
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            case ComposerSuggestionCategory.Command:
            {
                var cmdId = item.TargetKey ?? string.Empty;
                // 无参会话级命令点选即执行（当输入框里没有额外正文时）
                if (cmdId is ComposerBuiltInCommands.NewId or ComposerBuiltInCommands.ForkId)
                {
                    var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                    var actionKind = cmdId == ComposerBuiltInCommands.NewId
                        ? ComposerLocalActionKind.NewConversation
                        : ComposerLocalActionKind.ForkConversation;
                    return new ComposerSuggestionAcceptOutcome(
                        true, cleaned, caret,
                        ImmediateLocalAction: new ComposerLocalAction(actionKind));
                }

                // 带二级参数补全的命令：回填 "/<cmd> " 并立即重新触发参数补全列表
                var needsSecondLevel = cmdId is ComposerBuiltInCommands.ModelId
                    or ComposerBuiltInCommands.EffortId
                    or ComposerBuiltInCommands.ApprovalId
                    or ComposerBuiltInCommands.InspectorId;
                var replacement = (item.InsertText ?? item.PrimaryText);
                if (needsSecondLevel && !replacement.EndsWith(' ')) replacement += " ";
                var (updated, caretAfter) = ReplaceTriggerSpan(currentText, trigger, replacement);
                return new ComposerSuggestionAcceptOutcome(true, updated, caretAfter, RequeryAfterApply: needsSecondLevel);
            }

            case ComposerSuggestionCategory.ModelOption:
                return new ComposerSuggestionAcceptOutcome(
                    true, string.Empty, 0,
                    ImmediateLocalAction: new ComposerLocalAction(
                        ComposerLocalActionKind.SwitchModel,
                        Argument: item.TargetKey,
                        SecondaryArgument: item.ExtraPayload));

            case ComposerSuggestionCategory.EffortOption:
                return new ComposerSuggestionAcceptOutcome(
                    true, string.Empty, 0,
                    ImmediateLocalAction: new ComposerLocalAction(
                        ComposerLocalActionKind.SetReasoningEffort,
                        Argument: item.TargetKey));

            case ComposerSuggestionCategory.ApprovalOption:
                return new ComposerSuggestionAcceptOutcome(
                    true, string.Empty, 0,
                    ImmediateLocalAction: new ComposerLocalAction(
                        ComposerLocalActionKind.SetApprovalMode,
                        Argument: item.TargetKey));

            case ComposerSuggestionCategory.InspectorTabOption:
                return new ComposerSuggestionAcceptOutcome(
                    true, string.Empty, 0,
                    ImmediateLocalAction: new ComposerLocalAction(
                        ComposerLocalActionKind.OpenInspector,
                        Argument: item.TargetKey switch
                        {
                            "summary" => "1",
                            "compact" => "2",
                            "raw" => "3",
                            _ => "0"
                        }));

            case ComposerSuggestionCategory.Skill:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                var skillName = item.TargetKey ?? item.PrimaryText.TrimStart('/', '$');
                var skillCount = PendingChips.Count(c => c.Kind == ComposerChipKind.Skill);
                if (PendingChips.All(c => !(c.Kind == ComposerChipKind.Skill && string.Equals(c.TargetKey, skillName, StringComparison.OrdinalIgnoreCase))))
                {
                    if (skillCount >= ComposerTurnResolver.MaxExplicitSkillsPerTurn)
                    {
                        ShowFeedback(string.Format(
                            _getString("Composer.Error.MaxSkills", "单回合最多同时指定 {0} 个技能。"),
                            ComposerTurnResolver.MaxExplicitSkillsPerTurn), isError: true);
                    }
                    else
                    {
                        AddPendingChip(new ComposerChipItem(
                            Id: $"skill:{skillName}",
                            Kind: ComposerChipKind.Skill,
                            Label: "$" + skillName,
                            Detail: item.Description,
                            IconKey: "AthenaIconSkills",
                            TargetKey: skillName));
                    }
                }
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            case ComposerSuggestionCategory.McpPrompt:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                var server = item.TargetKey ?? string.Empty;
                var promptName = item.ExtraPayload ?? string.Empty;
                var descriptor = _mcpPrompts?.FindPrompt(server, promptName);
                if (descriptor is null)
                {
                    ShowFeedback(_getString("Composer.Error.McpPromptNotFound", "该 MCP 提示词模板已不可用。"), isError: true);
                    return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
                }

                if (descriptor.Arguments.Count > 0)
                {
                    OpenPromptForm(descriptor);
                }
                else
                {
                    AddPendingChip(new ComposerChipItem(
                        Id: $"mcp-prompt:{descriptor.Server}:{descriptor.Name}",
                        Kind: ComposerChipKind.McpPrompt,
                        Label: $"/{descriptor.CommandKey}",
                        Detail: string.IsNullOrWhiteSpace(descriptor.Description) ? descriptor.Server : descriptor.Description,
                        IconKey: "AthenaIconMcpPrompt",
                        TargetKey: $"{descriptor.Server}\u001f{descriptor.Name}"));
                }
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            case ComposerSuggestionCategory.WorkspaceFile:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                var rel = item.ExtraPayload ?? item.Description;
                AddPendingChip(new ComposerChipItem(
                    Id: item.Id,
                    Kind: ComposerChipKind.WorkspaceFile,
                    Label: "@" + rel,
                    Detail: rel,
                    IconKey: "AthenaIconOpenFile",
                    TargetKey: item.TargetKey ?? rel));
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            case ComposerSuggestionCategory.WorkspaceFolder:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                var rel = item.ExtraPayload ?? item.Description;
                AddPendingChip(new ComposerChipItem(
                    Id: item.Id,
                    Kind: ComposerChipKind.WorkspaceFolder,
                    Label: "@" + rel + "/",
                    Detail: rel,
                    IconKey: "AthenaIconWorkspace",
                    TargetKey: item.TargetKey ?? rel));
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            case ComposerSuggestionCategory.GitDiff:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                AddPendingChip(new ComposerChipItem(
                    Id: "at:diff",
                    Kind: ComposerChipKind.GitDiff,
                    Label: "@diff",
                    Detail: item.Description,
                    IconKey: "AthenaIconGitDiff",
                    TargetKey: "diff"));
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            case ComposerSuggestionCategory.KnowledgeBase:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                var rel = item.ExtraPayload ?? item.Description;
                AddPendingChip(new ComposerChipItem(
                    Id: item.Id,
                    Kind: ComposerChipKind.KnowledgeBase,
                    Label: "@kb:" + rel,
                    Detail: rel,
                    IconKey: "AthenaIconKnowledgeBase",
                    TargetKey: item.TargetKey ?? rel));
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            case ComposerSuggestionCategory.McpResource:
            {
                var (cleaned, caret) = RemoveTriggerSpan(currentText, trigger);
                var server = item.TargetKey ?? string.Empty;
                var uri = item.ExtraPayload ?? string.Empty;
                AddPendingChip(new ComposerChipItem(
                    Id: item.Id,
                    Kind: ComposerChipKind.McpResource,
                    Label: item.PrimaryText,
                    Detail: uri,
                    IconKey: "AthenaIconMcpResource",
                    TargetKey: $"{server}\u001f{uri}"));
                return new ComposerSuggestionAcceptOutcome(true, cleaned, caret);
            }

            default:
                return new ComposerSuggestionAcceptOutcome(false);
        }
    }

    private void AddPendingChip(ComposerChipItem chip)
    {
        if (PendingChips.Any(existing => string.Equals(existing.Id, chip.Id, StringComparison.OrdinalIgnoreCase)))
        {
            // 若已存在同 ID（如更新参数后的 MCP Prompt），替换而非重复添加
            for (var i = 0; i < PendingChips.Count; i++)
            {
                if (string.Equals(PendingChips[i].Id, chip.Id, StringComparison.OrdinalIgnoreCase))
                {
                    PendingChips[i] = chip;
                    NotifyChipsChanged();
                    return;
                }
            }
        }

        if (PendingChips.Count >= MaxPendingChips)
        {
            ShowFeedback(string.Format(
                _getString("Composer.Error.MaxChips", "单回合最多挂载 {0} 个引用/技能芯片。"),
                MaxPendingChips), isError: true);
            return;
        }

        PendingChips.Add(chip);
    }

    private void OpenPromptForm(McpPromptDescriptor descriptor)
    {
        _pendingPromptDescriptor = descriptor;
        PromptFormTitle = $"/{descriptor.CommandKey}";
        PromptFormDescription = descriptor.Description;
        PromptFormError = string.Empty;
        PromptFormFields.Clear();
        foreach (var arg in descriptor.Arguments)
        {
            PromptFormFields.Add(new McpPromptArgumentFieldViewModel(arg));
        }
        IsPromptFormOpen = true;
    }

    [RelayCommand]
    private void ConfirmPromptForm()
    {
        if (_pendingPromptDescriptor is null)
        {
            CancelPromptForm();
            return;
        }

        var missing = PromptFormFields
            .Where(f => f.IsRequired && string.IsNullOrWhiteSpace(f.Value))
            .Select(f => f.DisplayName)
            .ToArray();
        if (missing.Length > 0)
        {
            PromptFormError = string.Format(
                _getString("Composer.McpForm.RequiredMissing", "请填写必填参数：{0}"),
                string.Join("、", missing));
            return;
        }

        var args = PromptFormFields
            .Where(f => !string.IsNullOrWhiteSpace(f.Value))
            .ToDictionary(f => f.Name, f => f.Value.Trim(), StringComparer.Ordinal);
        var argSummary = args.Count == 0
            ? _pendingPromptDescriptor.Server
            : string.Join(", ", args.Select(p => $"{p.Key}={p.Value}"));

        AddPendingChip(new ComposerChipItem(
            Id: $"mcp-prompt:{_pendingPromptDescriptor.Server}:{_pendingPromptDescriptor.Name}",
            Kind: ComposerChipKind.McpPrompt,
            Label: $"/{_pendingPromptDescriptor.CommandKey}",
            Detail: argSummary,
            IconKey: "AthenaIconMcpPrompt",
            TargetKey: $"{_pendingPromptDescriptor.Server}\u001f{_pendingPromptDescriptor.Name}",
            Arguments: args));

        CancelPromptForm();
    }

    [RelayCommand]
    private void CancelPromptForm()
    {
        _pendingPromptDescriptor = null;
        PromptFormFields.Clear();
        PromptFormError = string.Empty;
        IsPromptFormOpen = false;
    }

    [RelayCommand]
    private void ClearActiveModeChip()
    {
        if (ActiveModeChip is null) return;
        ActiveModeChip = null;
        NotifyChipsChanged();
    }

    [RelayCommand]
    private void RemovePendingChip(ComposerChipItem? chip)
    {
        if (chip is null) return;
        PendingChips.Remove(chip);
    }

    /// <summary>输入框行首空退格时快捷移除最后一枚已挂芯片。</summary>
    public bool TryRemoveLastChipOnBackspace()
    {
        if (PendingChips.Count > 0)
        {
            PendingChips.RemoveAt(PendingChips.Count - 1);
            return true;
        }
        if (ActiveModeChip is not null)
        {
            ActiveModeChip = null;
            NotifyChipsChanged();
            return true;
        }
        return false;
    }

    /// <summary>成功提交发送后清理本回合芯片与浮层。</summary>
    public void ClearPendingTurnState()
    {
        DismissPopup();
        CancelPromptForm();
        ActiveModeChip = null;
        PendingChips.Clear();
        ClearFeedback();
        NotifyChipsChanged();
    }

    /// <summary>从待发队列撤回编辑时，无损恢复该条消息挂载的模式芯片与引用/技能芯片。</summary>
    public void RestorePendingTurnState(ComposerChipItem? modeChip, IReadOnlyList<ComposerChipItem>? pendingChips)
    {
        DismissPopup();
        CancelPromptForm();
        ActiveModeChip = modeChip;
        PendingChips.Clear();
        if (pendingChips is not null)
        {
            foreach (var chip in pendingChips)
            {
                PendingChips.Add(chip);
            }
        }
        NotifyChipsChanged();
    }

    public void ShowFeedback(string message, bool isError)
    {
        if (_disposed) return;
        _feedbackTimer?.Stop();
        CommandFeedbackIsError = isError;
        CommandFeedbackMessage = message;
        if (!isError && !string.IsNullOrWhiteSpace(message))
        {
            _feedbackTimer ??= new DispatcherTimer(InfoFeedbackDuration, DispatcherPriority.Background, (_, _) => ClearFeedback());
            _feedbackTimer.Stop();
            _feedbackTimer.Start();
        }
    }

    [RelayCommand]
    public void ClearFeedback()
    {
        _feedbackTimer?.Stop();
        CommandFeedbackMessage = string.Empty;
        CommandFeedbackIsError = false;
    }

    private void OnPendingChipsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPendingChips));
        OnPropertyChanged(nameof(HasAnyChips));
        OnPropertyChanged(nameof(HasPendingMcpPrompt));
        NotifyChipsChanged();
    }

    private void NotifyChipsChanged()
    {
        OnPropertyChanged(nameof(IsReviewModeActive));
        ChipsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static (string Text, int CaretIndex) RemoveTriggerSpan(string text, ComposerTriggerMatch trigger)
    {
        var start = Math.Clamp(trigger.StartIndex, 0, text.Length);
        var end = Math.Clamp(trigger.StartIndex + trigger.Length, start, text.Length);
        // 顺带吃掉紧随其后的单个多余空格，避免连续留双空格
        if (end < text.Length && text[end] == ' ' && (start == 0 || text[start - 1] == ' '))
        {
            end++;
        }
        var updated = text.Remove(start, end - start);
        return (updated, start);
    }

    private static (string Text, int CaretIndex) ReplaceTriggerSpan(string text, ComposerTriggerMatch trigger, string replacement)
    {
        var start = Math.Clamp(trigger.StartIndex, 0, text.Length);
        var length = Math.Clamp(trigger.Length, 0, text.Length - start);
        var updated = text.Remove(start, length).Insert(start, replacement);
        return (updated, start + replacement.Length);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _queryCts = null;
        _feedbackTimer?.Stop();
        _feedbackTimer = null;
        PendingChips.CollectionChanged -= OnPendingChipsChanged;
    }
}

/// <summary>补全选中后通知视图更新文本框光标位置并保持输入焦点。</summary>
public sealed class ComposerTextEditRequestedEventArgs(int caretIndex, bool requeryAfterApply) : EventArgs
{
    public int CaretIndex { get; } = caretIndex;
    public bool RequeryAfterApply { get; } = requeryAfterApply;
}
