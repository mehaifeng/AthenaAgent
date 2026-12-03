using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Athena.UI.ViewModels;

/// <summary>
/// 全局结构化澄清队列（停靠在输入框上方）。
/// 镜像 <see cref="ApprovalQueueViewModel"/> 的线程与通知范式：仅展示当前会话的待答卡片，
/// 其余会话通过侧栏标识与非对话页顶部胶囊引导切回，后台通过 Critical 系统通知召回用户。
/// </summary>
public sealed class ClarificationQueueViewModel : ViewModelBase, IUserClarificationPrompter
{
    private const string ClarificationNotificationKey = "athena.user-clarification";

    private readonly IConversationSessionAccessor? _sessionAccessor;
    private readonly ILocalizationService? _localization;
    private readonly ISystemNotificationService? _notifications;
    private readonly IAppForegroundProbe? _foregroundProbe;
    private readonly ILogger _logger;
    private string? _displayedConversationId;
    private bool _notificationPosted;
    private Task _notificationUpdate = Task.CompletedTask;

    public ClarificationQueueViewModel(
        IConversationSessionAccessor? sessionAccessor,
        ILogger logger,
        ILocalizationService? localization = null,
        ISystemNotificationService? notifications = null,
        IAppForegroundProbe? foregroundProbe = null)
    {
        _sessionAccessor = sessionAccessor;
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<ClarificationQueueViewModel>();
        _localization = localization;
        _notifications = notifications;
        _foregroundProbe = foregroundProbe;
        if (_localization != null)
        {
            _localization.LanguageChanged += OnLanguageChanged;
        }
    }

    public ObservableCollection<ClarificationSessionViewModel> Pending { get; } = new();

    public bool HasPending => Pending.Count > 0;

    public ClarificationSessionViewModel? ActiveSession =>
        string.IsNullOrEmpty(_displayedConversationId)
            ? null
            : Pending.FirstOrDefault(item => string.Equals(item.ConversationId, _displayedConversationId, StringComparison.Ordinal));

    public bool HasVisiblePending => ActiveSession != null;

    internal void ShowConversation(string? conversationId)
    {
        if (string.Equals(_displayedConversationId, conversationId, StringComparison.Ordinal)) return;
        _displayedConversationId = conversationId;
        RefreshVisibleSession();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var item in Pending)
        {
            item.RefreshLocalizedText();
        }
    }

    private string L(string key, string fallback)
        => _localization?.GetString(key, fallback) ?? fallback;

    public async Task<UserClarificationResponse> PromptAsync(
        UserClarificationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var conversationId = !string.IsNullOrWhiteSpace(request.ConversationId)
            ? request.ConversationId
            : _sessionAccessor?.CurrentConversationId ?? string.Empty;

        var session = new ClarificationSessionViewModel(
            request,
            conversationId,
            L,
            (entry, response) => Complete(entry, response, cancellationToken));

        using var cancellation = cancellationToken.Register(() =>
            Dispatcher.UIThread.Post(() =>
                Complete(session, new UserClarificationResponse(UserClarificationOutcome.Cancelled, []), cancellationToken)));

        Dispatcher.UIThread.Post(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Complete(session, new UserClarificationResponse(UserClarificationOutcome.Cancelled, []), cancellationToken);
                return;
            }
            Pending.Add(session);
            OnPendingChanged();
            _logger.Information(
                "Clarification queue received request; conversation={ConversationId}, questions={Questions}, pending={Count}",
                conversationId, request.Questions.Count, Pending.Count);
        });

        return await session.Completion.Task.ConfigureAwait(false);
    }

    private void Complete(
        ClarificationSessionViewModel session,
        UserClarificationResponse response,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            if (!session.Completion.TrySetCanceled(cancellationToken)) return;
        }
        else
        {
            if (!session.Completion.TrySetResult(response)) return;
            _logger.Information(
                "Clarification queue completed: ConversationId={ConversationId}, Outcome={Outcome}",
                session.ConversationId, response.Outcome);
        }

        if (Pending.Remove(session))
        {
            OnPendingChanged();
        }
    }

    private void OnPendingChanged()
    {
        OnPropertyChanged(nameof(HasPending));
        RefreshVisibleSession();
        if (HasPending && _foregroundProbe?.IsForeground != true)
        {
            PostClarificationNotification();
        }
        else
        {
            WithdrawClarificationNotification();
        }
    }

    private void RefreshVisibleSession()
    {
        OnPropertyChanged(nameof(ActiveSession));
        OnPropertyChanged(nameof(HasVisiblePending));
    }

    private void PostClarificationNotification()
    {
        if (_notifications == null || Pending.Count == 0) return;

        var pendingCount = Pending.Count;
        var headline = Pending[0].NotificationSummary;
        var body = pendingCount > 1
            ? string.Format(
                CultureInfo.CurrentCulture,
                L("Notification.Clarification.BodyMultiple", "{0} (and {1} more waiting)"),
                headline,
                pendingCount - 1)
            : headline;

        var request = new SystemNotificationRequest
        {
            Title = L("Notification.Clarification.Title", "Athena has a question for you"),
            Body = body,
            Urgency = SystemNotificationUrgency.Critical,
            Key = ClarificationNotificationKey
        };

        _notificationPosted = true;
        _notificationUpdate = SafeNotifyAsync(_notificationUpdate, request);
    }

    internal void WithdrawClarificationNotification()
    {
        if (_notifications == null || !_notificationPosted) return;
        _notificationPosted = false;
        _notificationUpdate = SafeWithdrawAsync(_notificationUpdate);
    }

    private async Task SafeNotifyAsync(Task previous, SystemNotificationRequest request)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _notifications!.ShowAsync(request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Clarification notification failed");
        }
    }

    private async Task SafeWithdrawAsync(Task previous)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _notifications!.WithdrawAsync(ClarificationNotificationKey).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Clarification notification could not be withdrawn");
        }
    }
}

public sealed partial class ClarificationSessionViewModel : ViewModelBase
{
    private readonly Func<string, string, string> _localize;
    private readonly Action<ClarificationSessionViewModel, UserClarificationResponse> _complete;

    public ClarificationSessionViewModel(
        UserClarificationRequest request,
        string conversationId,
        Func<string, string, string> localize,
        Action<ClarificationSessionViewModel, UserClarificationResponse> complete)
    {
        Request = request;
        ConversationId = conversationId;
        _localize = localize;
        _complete = complete;

        var questions = new List<ClarificationQuestionViewModel>(request.Questions.Count);
        for (int i = 0; i < request.Questions.Count; i++)
        {
            questions.Add(new ClarificationQuestionViewModel(
                request.Questions[i],
                SelectStep,
                OnQuestionStateChanged,
                OnSingleSelectOptionChosen,
                () => CustomInputFocusRequested?.Invoke(this, EventArgs.Empty)));
        }
        Questions = questions;
        UpdateCurrentStepFlags();
    }

    public UserClarificationRequest Request { get; }
    public string ConversationId { get; }
    public IReadOnlyList<ClarificationQuestionViewModel> Questions { get; }

    public TaskCompletionSource<UserClarificationResponse> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event EventHandler? CustomInputFocusRequested;

    [ObservableProperty]
    private string? _conversationTitle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentQuestion))]
    [NotifyPropertyChangedFor(nameof(StepProgressText))]
    [NotifyPropertyChangedFor(nameof(CanGoPrevious))]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    [NotifyPropertyChangedFor(nameof(IsLastQuestion))]
    [NotifyPropertyChangedFor(nameof(ShowNextButton))]
    [NotifyCanExecuteChangedFor(nameof(PreviousCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    private int _currentIndex;

    public bool IsMultiQuestion => Questions.Count > 1;
    public ClarificationQuestionViewModel CurrentQuestion => Questions[CurrentIndex];
    public string StepProgressText => $"{CurrentIndex + 1} / {Questions.Count}";
    public bool CanGoPrevious => CurrentIndex > 0;
    public bool CanGoNext => CurrentIndex < Questions.Count - 1;
    public bool IsLastQuestion => CurrentIndex >= Questions.Count - 1;
    public bool ShowNextButton => IsMultiQuestion && !IsLastQuestion;

    public int AnsweredCount => Questions.Count(q => q.IsAnswered);
    public bool CanSubmit => Questions.All(q => q.IsAnswered);

    public string DisplayTitle => !string.IsNullOrWhiteSpace(Request.Title)
        ? Request.Title!
        : _localize("Clarification.Heading", "Clarification needed");

    public string SubmitButtonText => IsMultiQuestion
        ? $"{_localize("Clarification.Button.Submit", "Submit")} ({AnsweredCount}/{Questions.Count})"
        : _localize("Clarification.Button.Submit", "Submit");

    public string NotificationSummary => !string.IsNullOrWhiteSpace(Request.Title)
        ? Request.Title!
        : Questions.Count > 0 ? Questions[0].Question : DisplayTitle;

    partial void OnCurrentIndexChanged(int value) => UpdateCurrentStepFlags();

    private void UpdateCurrentStepFlags()
    {
        for (int i = 0; i < Questions.Count; i++)
        {
            Questions[i].IsCurrent = i == CurrentIndex;
        }
    }

    private void SelectStep(int index)
    {
        if (index < 0 || index >= Questions.Count) return;
        CurrentIndex = index;
    }

    private void OnQuestionStateChanged()
    {
        OnPropertyChanged(nameof(AnsweredCount));
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(SubmitButtonText));
        SubmitCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 多题单选点选预设选项后自动推进至下一未答题；停在最后一题或仅 1 题时保持当前步，由用户确认提交以防误触。
    /// </summary>
    private void OnSingleSelectOptionChosen(ClarificationQuestionViewModel question)
    {
        if (!IsMultiQuestion) return;
        if (question.Index >= Questions.Count - 1) return;

        for (int i = question.Index + 1; i < Questions.Count; i++)
        {
            if (!Questions[i].IsAnswered)
            {
                CurrentIndex = i;
                return;
            }
        }
        for (int i = 0; i < question.Index; i++)
        {
            if (!Questions[i].IsAnswered)
            {
                CurrentIndex = i;
                return;
            }
        }

        if (CurrentIndex < Questions.Count - 1)
        {
            CurrentIndex++;
        }
    }

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(SubmitButtonText));
    }

    public bool TrySelectOptionByShortcut(int oneBasedIndex)
    {
        var question = CurrentQuestion;
        var index = oneBasedIndex - 1;
        if (index < 0 || index >= question.Options.Count) return false;
        question.Options[index].SelectCommand.Execute(null);
        return true;
    }

    public bool TryAdvanceOrSubmit()
    {
        if (CanSubmit && IsLastQuestion)
        {
            Submit();
            return true;
        }
        if (CanGoNext && CurrentQuestion.IsAnswered)
        {
            Next();
            return true;
        }
        if (CanSubmit)
        {
            Submit();
            return true;
        }
        return false;
    }

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous()
    {
        if (CurrentIndex > 0) CurrentIndex--;
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next()
    {
        if (CurrentIndex < Questions.Count - 1) CurrentIndex++;
    }

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private void Submit()
    {
        if (!CanSubmit) return;
        var answers = Questions.Select(q => q.BuildAnswer()).ToArray();
        _complete(this, new UserClarificationResponse(UserClarificationOutcome.Answered, answers));
    }

    [RelayCommand]
    private void Skip()
    {
        _complete(this, new UserClarificationResponse(UserClarificationOutcome.Skipped, []));
    }
}

public sealed partial class ClarificationQuestionViewModel : ViewModelBase
{
    private readonly Action<int> _selectStep;
    private readonly Action _onChanged;
    private readonly Action<ClarificationQuestionViewModel> _onSingleOptionChosen;
    private readonly Action _requestCustomFocus;

    public ClarificationQuestionViewModel(
        UserClarificationQuestion model,
        Action<int> selectStep,
        Action onChanged,
        Action<ClarificationQuestionViewModel> onSingleOptionChosen,
        Action requestCustomFocus)
    {
        Model = model;
        _selectStep = selectStep;
        _onChanged = onChanged;
        _onSingleOptionChosen = onSingleOptionChosen;
        _requestCustomFocus = requestCustomFocus;

        var options = new List<ClarificationOptionViewModel>(model.Options.Count);
        for (int i = 0; i < model.Options.Count; i++)
        {
            options.Add(new ClarificationOptionViewModel(model.Options[i], i + 1, model.AllowMultiple, OnOptionClicked));
        }
        Options = options;
    }

    public UserClarificationQuestion Model { get; }
    public int Index => Model.Index;
    public string StepNumberText => (Model.Index + 1).ToString(CultureInfo.InvariantCulture);
    public string StepLabel => !string.IsNullOrWhiteSpace(Model.Header) ? Model.Header! : $"Q{Model.Index + 1}";
    public string Question => Model.Question;
    public bool AllowMultiple => Model.AllowMultiple;
    public IReadOnlyList<ClarificationOptionViewModel> Options { get; }

    [ObservableProperty]
    private bool _isCurrent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnswered))]
    private bool _isCustomSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnswered))]
    private string _customText = string.Empty;

    public bool IsAnswered => Options.Any(o => o.IsSelected) || !string.IsNullOrWhiteSpace(CustomText);

    partial void OnCustomTextChanged(string value)
    {
        if (!AllowMultiple && !string.IsNullOrWhiteSpace(value) && !IsCustomSelected)
        {
            foreach (var option in Options) option.IsSelected = false;
            IsCustomSelected = true;
        }
        OnPropertyChanged(nameof(IsAnswered));
        _onChanged();
    }

    partial void OnIsCustomSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAnswered));
        _onChanged();
    }

    private void OnOptionClicked(ClarificationOptionViewModel clicked)
    {
        if (AllowMultiple)
        {
            clicked.IsSelected = !clicked.IsSelected;
            OnPropertyChanged(nameof(IsAnswered));
            _onChanged();
            return;
        }

        foreach (var option in Options)
        {
            option.IsSelected = ReferenceEquals(option, clicked);
        }
        IsCustomSelected = false;
        if (!string.IsNullOrEmpty(CustomText))
        {
            CustomText = string.Empty;
        }
        OnPropertyChanged(nameof(IsAnswered));
        _onChanged();
        _onSingleOptionChosen(this);
    }

    [RelayCommand]
    private void SelectThisStep() => _selectStep(Index);

    [RelayCommand]
    private void SelectCustom()
    {
        if (AllowMultiple) return;
        foreach (var option in Options)
        {
            option.IsSelected = false;
        }
        IsCustomSelected = true;
        OnPropertyChanged(nameof(IsAnswered));
        _onChanged();
        _requestCustomFocus();
    }

    public UserClarificationAnswer BuildAnswer()
    {
        var selected = Options
            .Where(o => o.IsSelected)
            .Select(o => o.RawLabel)
            .ToArray();
        var custom = string.IsNullOrWhiteSpace(CustomText) ? null : CustomText.Trim();
        return new UserClarificationAnswer(Model.Index, Model.Header, Model.Question, selected, custom);
    }
}

public sealed partial class ClarificationOptionViewModel : ViewModelBase
{
    private readonly Action<ClarificationOptionViewModel> _onSelect;

    public ClarificationOptionViewModel(
        UserClarificationOption model,
        int number,
        bool allowMultiple,
        Action<ClarificationOptionViewModel> onSelect)
    {
        Model = model;
        NumberLabel = number.ToString(CultureInfo.InvariantCulture);
        AllowMultiple = allowMultiple;
        _onSelect = onSelect;
    }

    public UserClarificationOption Model { get; }
    public string RawLabel => Model.RawLabel;
    public string DisplayLabel => Model.DisplayLabel;
    public string? Description => Model.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Model.Description);
    public bool IsRecommended => Model.IsRecommended;
    public string NumberLabel { get; }
    public bool AllowMultiple { get; }

    [ObservableProperty]
    private bool _isSelected;

    [RelayCommand]
    private void Select() => _onSelect(this);
}
