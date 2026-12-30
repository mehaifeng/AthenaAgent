using System;
using System.Text.Json.Serialization;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Athena.UI.Models;

/// <summary>
/// 单个工具调用项（属于某个 <see cref="ChatMessageSegment"/> 的工具调用组）。
/// 持有函数名、可读摘要、整形参数、结果预览与执行状态，并支持单行展开详情。
/// </summary>
public partial class ToolCallEntry : ObservableObject
{
    /// <summary>工具调用 ID，用于把工具结果回填到对应项</summary>
    [ObservableProperty]
    private string? _toolCallId;

    /// <summary>工具函数名（如 web_search）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconKey))]
    private string _name = string.Empty;

    /// <summary>人类可读的一行摘要</summary>
    [ObservableProperty]
    private string _summary = string.Empty;

    /// <summary>整形后的调用参数（JSON）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArguments))]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    [NotifyPropertyChangedFor(nameof(ExpandedDetails))]
    [NotifyPropertyChangedFor(nameof(BelowRowContent))]
    private string _arguments = string.Empty;

    /// <summary>工具结果预览</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    [NotifyPropertyChangedFor(nameof(ExpandedDetails))]
    [NotifyPropertyChangedFor(nameof(BelowRowContent))]
    private string _result = string.Empty;

    /// <summary>执行状态</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    [NotifyPropertyChangedFor(nameof(IsSuccess))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(StatusIconKey))]
    [NotifyPropertyChangedFor(nameof(ShowLiveTail))]
    [NotifyPropertyChangedFor(nameof(BelowRowContent))]
    private ToolCallStatus _status = ToolCallStatus.Running;

    // ─── 纯内存实时过程状态（绝不落盘，严格遵守 Rule-2 归档白名单） ───

    private Action<string>? _pinToMonitorAction;

    [JsonIgnore]
    public DateTimeOffset? StartedAtUtc { get; set; }

    [JsonIgnore]
    public DateTimeOffset? LastOutputAtUtc { get; set; }

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(CanPinToMonitor))]
    private string? _liveRunId;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(ShowElapsed))]
    private string _elapsedText = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HasLiveTailText))]
    [NotifyPropertyChangedFor(nameof(ShowLiveTail))]
    [NotifyPropertyChangedFor(nameof(BelowRowContent))]
    private string _liveTailText = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HasSilenceHint))]
    [NotifyPropertyChangedFor(nameof(ShowLiveTail))]
    [NotifyPropertyChangedFor(nameof(BelowRowContent))]
    private string _silenceHintText = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isMonitorPinned;

    [JsonIgnore]
    public bool CanPinToMonitor => !string.IsNullOrWhiteSpace(LiveRunId) && _pinToMonitorAction != null;

    [JsonIgnore]
    public bool ShowElapsed => !string.IsNullOrEmpty(ElapsedText);

    [JsonIgnore]
    public bool HasLiveTailText => !string.IsNullOrEmpty(LiveTailText);

    [JsonIgnore]
    public bool HasSilenceHint => !string.IsNullOrEmpty(SilenceHintText);

    [JsonIgnore]
    public bool ShowLiveTail => IsRunning && (HasLiveTailText || HasSilenceHint);

    /// <summary>
    /// 行下区懒加载投影（实时输出尾或展开详情）：两项均关闭时返回 null，保持收起行最小视觉树预算。
    /// </summary>
    [JsonIgnore]
    public ToolCallEntry? BelowRowContent => ShowLiveTail || ExpandedDetails != null ? this : null;

    public void AttachLiveMonitorHandler(string runId, Action<string>? pinToMonitorAction)
    {
        _pinToMonitorAction = pinToMonitorAction;
        LiveRunId = runId;
        OnPropertyChanged(nameof(CanPinToMonitor));
    }

    [RelayCommand]
    [property: JsonIgnore]
    private void PinToMonitor()
    {
        if (!string.IsNullOrWhiteSpace(LiveRunId))
            _pinToMonitorAction?.Invoke(LiveRunId);
    }

    /// <summary>单行是否展开（显示参数与结果）。展开态是当下的浏览状态，不进归档。</summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(ChevronIconKey))]
    [NotifyPropertyChangedFor(nameof(ExpandedDetails))]
    [NotifyPropertyChangedFor(nameof(BelowRowContent))]
    private bool _isExpanded;

    /// <summary>
    /// 用户是否亲手点过这一行。过程段的滑动窗口不会把这样的行挤出视野：
    /// 用户正在读的详情不能因为又来了一个工具调用就从眼前消失。不参与持久化。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    private bool _userToggled;

    // 见 ChatMessageSegment：生成的 ICommand 属性不挡住就会进归档。
    [RelayCommand]
    [property: JsonIgnore]
    private void ToggleExpanded()
    {
        UserToggled = true;
        IsExpanded = !IsExpanded;
    }

    [JsonIgnore]
    public bool IsRunning => Status == ToolCallStatus.Running;

    [JsonIgnore]
    public bool IsSuccess => Status == ToolCallStatus.Success;

    [JsonIgnore]
    public bool IsFailed => Status == ToolCallStatus.Failed;

    [JsonIgnore]
    public bool HasArguments => !string.IsNullOrWhiteSpace(Arguments);

    [JsonIgnore]
    public bool HasResult => !string.IsNullOrWhiteSpace(Result);

    /// <summary>没有参数也没有结果时不给展开箭头：点开一片空白只会让人以为坏了。</summary>
    [JsonIgnore]
    public bool HasDetails => HasArguments || HasResult || _programCalls?.Count > 0;

    private ObservableCollection<ToolCallEntry>? _programCalls;

    /// <summary>Transient PTC children. The archive keeps only the outer result's immutable traceRef.</summary>
    [JsonIgnore]
    public ObservableCollection<ToolCallEntry>? ProgramCalls => _programCalls;

    [JsonIgnore]
    public string? ProgramRunId { get; private set; }

    internal long ProgramSequence { get; set; }

    internal ObservableCollection<ToolCallEntry> EnsureProgramCalls(string runId)
    {
        if (ProgramRunId != runId)
        {
            ProgramRunId = runId;
            ProgramSequence = 0;
            _programCalls = new ObservableCollection<ToolCallEntry>();
            OnPropertyChanged(nameof(ProgramCalls));
            OnPropertyChanged(nameof(ProgramRunId));
        }
        return _programCalls!;
    }

    internal void NotifyProgramCallsChanged()
    {
        OnPropertyChanged(nameof(HasDetails));
        OnPropertyChanged(nameof(ExpandedDetails));
        OnPropertyChanged(nameof(BelowRowContent));
    }

    /// <summary>
    /// 状态图标用一个 PathIcon 按 key 切换，而不是三个图标各自 IsVisible。
    /// 一条重对话里工具行数以百计，每行省两个图标就是省几百个控件。
    /// </summary>
    [JsonIgnore]
    public string StatusIconKey => Status switch
    {
        ToolCallStatus.Success => "AthenaIconSuccess",
        ToolCallStatus.Failed => "AthenaIconFailure",
        _ => "AthenaIconLoading"
    };

    /// <summary>折叠指示同理：换几何而不是换元素（PathIcon 的旋转在本项目不生效）。</summary>
    [JsonIgnore]
    public string ChevronIconKey => IsExpanded ? "AthenaIconChevronDown" : "AthenaIconChevronRight";

    /// <summary>
    /// 收起态返回 null，让 ContentControl 根本不实例化参数/结果子树。
    /// 收起的行是绝大多数，这是气泡里最大的一块无谓开销。
    /// 无详情时也返回 null：否则点一下没有参数也没有结果的行，会展开出一条空的竖线。
    /// </summary>
    [JsonIgnore]
    public ToolCallEntry? ExpandedDetails => IsExpanded && HasDetails ? this : null;

    /// <summary>工具类别图标在图标契约（Styles/AppIcons.axaml）里的资源 key</summary>
    [JsonIgnore]
    public string IconKey => ToolCallDisplay.IconKey(Name);
}
