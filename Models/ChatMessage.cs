using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Serialization;

namespace Athena.UI.Models;

/// <summary>
/// 聊天消息模型
/// </summary>
public partial class ChatMessage : ObservableObject
{
    /// <summary>
    /// 消息稳定标识（持久化），用于 fork 锚点等跨会话引用
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public ObservableCollection<ChatAttachment> Attachments { get; set; } = new();

    private ObservableCollection<ChatMessageSegment> _segments = new();

    /// <summary>
    /// 过程段投影（见 <see cref="ProcessRun"/>）：正文/生成图段原样，连续的思考段与工具组归入一个过程段。
    /// 懒建——从没渲染过的消息（隐藏的工具轮、tool 角色）不付这笔账。不落盘。
    /// </summary>
    private ObservableCollection<object>? _displaySegments;

    public ChatMessage()
    {
        _segments.CollectionChanged += OnSegmentsCollectionChanged;
    }

    public ObservableCollection<ChatMessageSegment> Segments
    {
        get => _segments;
        set
        {
            if (ReferenceEquals(_segments, value))
            {
                return;
            }

            _segments.CollectionChanged -= OnSegmentsCollectionChanged;
            _segments = value ?? new ObservableCollection<ChatMessageSegment>();
            _segments.CollectionChanged += OnSegmentsCollectionChanged;
            if (_displaySegments != null)
            {
                RebuildDisplaySegments();
            }
        }
    }

    /// <summary>
    /// 消息角色: user, assistant, system
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    [NotifyPropertyChangedFor(nameof(IsUser))]
    [NotifyPropertyChangedFor(nameof(DisplayRoleKind))]
    [NotifyPropertyChangedFor(nameof(IsVisibleToUser))]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(HasExecutionTimelineAction))]
    [NotifyPropertyChangedFor(nameof(ShowBubbleActions))]
    [NotifyPropertyChangedFor(nameof(ExecutionTimelineButtonContent))]
    [NotifyPropertyChangedFor(nameof(ShouldShowLegacyMarkdown))]
    [NotifyPropertyChangedFor(nameof(LegacyMarkdownContent))]
    private string _role = string.Empty;

    /// <summary>
    /// 消息内容
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    [NotifyPropertyChangedFor(nameof(IsContentVisible))]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(ShouldShowLegacyMarkdown))]
    [NotifyPropertyChangedFor(nameof(LegacyMarkdownContent))]
    [NotifyPropertyChangedFor(nameof(CanGenerateAudio))]
    private string _content = string.Empty;

    /// <summary>
    /// 时间戳
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimestampText))]
    private DateTime _timestamp = DateTime.Now;

    /// <summary>
    /// 本轮总用时（毫秒）：从气泡出现到本轮终结，成功/停止/报错都盖章。
    /// 由单调时钟测得，而不是两个 DateTime 相减——改系统时钟或跨 DST 会算出负数。
    /// null = 这条消息没有计时（用户消息、隐藏的工具轮，以及本功能之前的历史归档）。
    /// 空值不落盘：一份 794 条消息的归档不该为此多出 794 行 null。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [NotifyPropertyChangedFor(nameof(HasDuration))]
    private long? _durationMs;

    /// <summary>该助手消息实际使用的供应商/模型快照；后续配置变化不回写历史。</summary>
    public string? ProviderId { get; set; }

    public string? ModelId { get; set; }

    /// <summary>
    /// 是否为心跳消息（AI 主动发起）
    /// </summary>
    [ObservableProperty]
    private bool _isHeartbeat;

    /// <summary>
    /// 是否由 Glaux 作为发送方发出（纯 UI 投影，持久化真源为会话级 <see cref="GlauxConversationMetadata.DispatchedMessageIds"/>，不触碰 Rule-2 白名单）。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(DisplayRoleKind))]
    private bool _isGlauxSender;

    /// <summary>
    /// 是否正在加载中
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(ShowThinkingIndicator))]
    [NotifyPropertyChangedFor(nameof(CanGenerateAudio))]
    [NotifyPropertyChangedFor(nameof(ShowBubbleActions))]
    [NotifyPropertyChangedFor(nameof(CanShowProcessRunsToggle))]
    private bool _isLoading;

    /// <summary>
    /// Whether the model is streaming text for a file-write tool call.
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(ShowDefaultThinkingText))]
    [NotifyPropertyChangedFor(nameof(ShowComposingFileText))]
    private bool _isComposingFileText;

    /// <summary>
    /// 该气泡是否处于"回复进行中"。贯穿整个流式回复生命周期，与 IsLoading/内容解耦，
    /// 保证空气泡在 loading→内容 的切换缝隙里也不会塌缩消失。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(CanGenerateAudio))]
    private bool _isStreaming;

    // 只有最后一个过程段可能「进行中」：它之后一旦出现正文段就已经结束了。
    partial void OnIsStreamingChanged(bool value)
    {
        if (_displaySegments is { Count: > 0 } display && display[^1] is ProcessRun run)
        {
            run.IsOpen = value;
        }
    }

    /// <summary>
    /// 工具调用 ID (仅用于 tool 角色消息)
    /// </summary>
    [ObservableProperty]
    private string? _toolCallId;

    /// <summary>
    /// 工具调用详情 (JSON 格式，用于 assistant 角色消息)
    /// </summary>
    [ObservableProperty]
    private string? _toolCallsJson;

    /// <summary>
    /// DeepSeek thinking 模式等模型要求回放的推理内容。跨轮累计，是发给模型的权威副本；
    /// 界面上的分段展示由 <see cref="ChatMessageSegmentKind.Reasoning"/> 段承载。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReasoningContent))]
    private string? _reasoningContent;

    /// <summary>该助手消息是否带有可回放的推理文本。</summary>
    [JsonIgnore]
    public bool HasReasoningContent => !string.IsNullOrWhiteSpace(ReasoningContent);

    [ObservableProperty]
    private string? _outputAudioReferenceId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAudioError))]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    private string _audioErrorMessage = string.Empty;

    /// <summary>
    /// 是否正在后台生成语音。与回复生命周期(IsSending)解耦：文本回复结束后
    /// 语音异步生成时为 true，仅驱动本气泡的"生成语音中"提示，不影响任何命令可用性。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(CanGenerateAudio))]
    private bool _isGeneratingAudio;

    /// <summary>
    /// 语音功能是否开启（由 VM 依据 Config.ChatAudioEnabled 回填）。
    /// 仅决定「生成语音」按钮是否出现，不影响任何已有音频的播放。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(CanGenerateAudio))]
    private bool _audioFeatureEnabled;

    /// <summary>
    /// 是否已参与压缩（归档进摘要）
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisibleToUser))]
    [NotifyPropertyChangedFor(nameof(CanShowRewind))]
    private bool _isCompressed;

    /// <summary>
    /// 是否是压缩边界——这条消息之后，模型看到的就是摘要而不是原文了。
    /// 只标最后一条已归档消息：用户需要知道的是边界，不是逐条角标。
    /// 纯 UI 派生态，由 VM 统一重算，不参与持久化（CloneMessage 不复制它）。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isCompressionBoundary;

    /// <summary>
    /// 上下文维护（自动压缩）的进行中提示。与 <see cref="ToolExecutionSummary"/> 共用气泡里
    /// 同一行位置，但必须是独立字段：压缩发生在工具轮之间，挤占同一个属性会让
    /// 「xxx 调用完毕，持续思考中…」被覆盖后再也回不来。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HasContextMaintenanceStatus))]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(ShowThinkingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowDefaultThinkingText))]
    [NotifyPropertyChangedFor(nameof(ShowComposingFileText))]
    private string _contextMaintenanceStatus = string.Empty;

    [JsonIgnore]
    public bool HasContextMaintenanceStatus => !string.IsNullOrEmpty(ContextMaintenanceStatus);

    /// <summary>
    /// 是否允许回滚/fork（仅 user 消息，发送/压缩期间由 VM 统一关闭）
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(CanShowRewind))]
    private bool _canRewind;

    /// <summary>
    /// 是否显示回滚/fork 按钮（允许操作且未压缩）
    /// </summary>
    [JsonIgnore]
    public bool CanShowRewind => CanRewind && !IsCompressed;

    /// <summary>
    /// 是否真正有可见内容需要展示
    /// </summary>
    [JsonIgnore]
    public bool IsContentVisible => !string.IsNullOrWhiteSpace(Content);

    [JsonIgnore]
    public bool HasAttachments => Attachments.Count > 0;

    [JsonIgnore]
    public bool HasSegments => Segments.Count > 0;

    [JsonIgnore]
    public bool UsesSegmentLayout => HasSegments;

    [JsonIgnore]
    public bool HasImageSegments => Segments.Any(segment => segment.IsGeneratedImage);

    /// <summary>
    /// 无 Segment 布局时，user / assistant 消息统一使用 Markdown 渲染
    /// </summary>
    [JsonIgnore]
    public bool ShouldShowLegacyMarkdown => !UsesSegmentLayout && IsContentVisible;

    /// <summary>非空时才实例化 legacy Markdown 模板。</summary>
    [JsonIgnore]
    public ChatMessage? LegacyMarkdownContent => ShouldShowLegacyMarkdown ? this : null;

    /// <summary>Segment 布局未启用时不创建无效子项。渲染的是过程段投影，不是原始段列表。</summary>
    [JsonIgnore]
    public IEnumerable<object>? SegmentContent => UsesSegmentLayout ? DisplaySegments : null;

    [JsonIgnore]
    public ObservableCollection<object> DisplaySegments
    {
        get
        {
            if (_displaySegments == null)
            {
                _displaySegments = new ObservableCollection<object>();
                foreach (var segment in _segments)
                {
                    AppendDisplaySegment(segment);
                }

                CloseProcessRunsExceptLive();
            }

            return _displaySegments;
        }
    }

    [JsonIgnore]
    public IEnumerable<ProcessRun> ProcessRuns => DisplaySegments.OfType<ProcessRun>();

    /// <summary>气泡级「展开全部过程」只在有东西可折时出现。</summary>
    [JsonIgnore]
    public bool HasFoldableProcessRuns => ProcessRuns.Any(run => run.IsFoldable);

    [JsonIgnore]
    public bool CanShowProcessRunsToggle => !IsLoading && HasFoldableProcessRuns;

    [JsonIgnore]
    public bool AreProcessRunsExpanded => ProcessRuns.Where(run => run.IsFoldable || run.IsExpanded).Any()
        && ProcessRuns.Where(run => run.IsFoldable || run.IsExpanded).All(run => run.IsExpanded);

    [JsonIgnore]
    public string ProcessRunsToggleIconKey => AreProcessRunsExpanded ? "AthenaIconChevronUp" : "AthenaIconChevronDown";

    // 生成的 ICommand 属性不挡住就会进归档（见 ChatMessageSegment）。
    [RelayCommand]
    [property: JsonIgnore]
    private void ToggleProcessRuns()
    {
        var expand = !AreProcessRunsExpanded;
        foreach (var run in ProcessRuns.Where(run => run.IsFoldable || run.IsExpanded).ToList())
        {
            run.SetExpanded(expand);
        }
    }

    private void OnSegmentsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_displaySegments == null)
        {
            return;
        }

        // 流式期间段只会追加在末尾：增量接进投影，已渲染的正文段一个都不重建。
        // 其余变化（归档迁移的 Insert(0)、整体替换）罕见，整体重建即可。
        if (e.Action == NotifyCollectionChangedAction.Add
            && e.NewItems != null
            && e.NewStartingIndex == _segments.Count - e.NewItems.Count)
        {
            foreach (ChatMessageSegment segment in e.NewItems)
            {
                AppendDisplaySegment(segment);
            }

            RaiseProcessRunsChanged();
            return;
        }

        RebuildDisplaySegments();
    }

    private void RebuildDisplaySegments()
    {
        var display = _displaySegments!;
        foreach (var run in display.OfType<ProcessRun>())
        {
            run.PropertyChanged -= OnProcessRunPropertyChanged;
            run.Detach();
        }

        display.Clear();
        foreach (var segment in _segments)
        {
            AppendDisplaySegment(segment);
        }

        CloseProcessRunsExceptLive();
        RaiseProcessRunsChanged();
    }

    private void AppendDisplaySegment(ChatMessageSegment segment)
    {
        var display = _displaySegments!;
        var lastRun = display.Count > 0 ? display[^1] as ProcessRun : null;

        if (segment.IsReasoning || segment.IsToolCallGroup)
        {
            if (lastRun == null)
            {
                lastRun = new ProcessRun { IsOpen = IsStreaming };
                lastRun.PropertyChanged += OnProcessRunPropertyChanged;
                display.Add(lastRun);
            }

            lastRun.Add(segment);
            return;
        }

        // 正文（或生成图）落地：它前面那个过程段到此结束。
        if (lastRun != null)
        {
            lastRun.IsOpen = false;
        }

        display.Add(segment);
    }

    private void CloseProcessRunsExceptLive()
    {
        var display = _displaySegments!;
        for (var index = 0; index < display.Count; index++)
        {
            if (display[index] is ProcessRun run)
            {
                run.IsOpen = IsStreaming && index == display.Count - 1;
            }
        }
    }

    private void OnProcessRunPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProcessRun.IsFoldable) or nameof(ProcessRun.IsExpanded))
        {
            RaiseProcessRunsChanged();
        }
    }

    private void RaiseProcessRunsChanged()
    {
        OnPropertyChanged(nameof(HasFoldableProcessRuns));
        OnPropertyChanged(nameof(CanShowProcessRunsToggle));
        OnPropertyChanged(nameof(AreProcessRunsExpanded));
        OnPropertyChanged(nameof(ProcessRunsToggleIconKey));
    }

    [JsonIgnore]
    public IEnumerable<ChatAttachment> AttachmentPanelItems =>
        UsesSegmentLayout
            ? Attachments.Where(attachment => !attachment.IsImage)
            : Attachments;

    [JsonIgnore]
    public bool ShouldShowAttachmentPanel => AttachmentPanelItems.Any();

    /// <summary>
    /// 是否强制隐藏（用于隐藏带有工具调用的中间助手消息）
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(HasExecutionTimelineAction))]
    [NotifyPropertyChangedFor(nameof(ShowBubbleActions))]
    [NotifyPropertyChangedFor(nameof(ExecutionTimelineButtonContent))]
    private bool _isHidden;

    /// <summary>Runtime setting projection; never part of the conversation archive.</summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HasExecutionTimelineAction))]
    [NotifyPropertyChangedFor(nameof(ShowBubbleActions))]
    [NotifyPropertyChangedFor(nameof(ExecutionTimelineButtonContent))]
    private bool _executionAnalysisEnabled;

    [JsonIgnore]
    public bool HasExecutionTimelineAction => ExecutionAnalysisEnabled && Role == "assistant" && !IsHidden;

    /// <summary>No button subtree is realized for disabled analysis or non-assistant messages.</summary>
    [JsonIgnore]
    public ChatMessage? ExecutionTimelineButtonContent => HasExecutionTimelineAction ? this : null;

    // During a live reply only the timeline button is available. Other actions keep their old guards.
    [JsonIgnore]
    public bool ShowBubbleActions => !IsLoading || HasExecutionTimelineAction;

    /// <summary>
    /// 整体气泡是否可见（有内容、有工具执行提示，或正在加载）
    /// 注意：Role 为 tool 或 system 时强制不可见
    /// </summary>
    [JsonIgnore]
    public bool IsBubbleVisible => !IsHidden && Role != "system" && Role != "tool" && (IsContentVisible || HasSegments || HasAttachments || HasToolExecutionSummary || HasContextMaintenanceStatus || HasAudioError || IsLoading || IsStreaming || IsGeneratingAudio);

    /// <summary>
    /// 工具执行摘要提示
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HasToolExecutionSummary))]
    [NotifyPropertyChangedFor(nameof(IsBubbleVisible))]
    [NotifyPropertyChangedFor(nameof(ShowThinkingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowDefaultThinkingText))]
    [NotifyPropertyChangedFor(nameof(ShowComposingFileText))]
    private string _toolExecutionSummary = string.Empty;

    /// <summary>
    /// 工具名称（仅用于 UI 状态传递）
    /// </summary>
    [ObservableProperty]
    private string _toolName = string.Empty;

    [JsonIgnore]
    public bool HasToolExecutionSummary => !string.IsNullOrEmpty(ToolExecutionSummary);

    /// <summary>
    /// 是否展示"思考中"回纹加载指示。动画样式类必须绑定此属性挂/摘，
    /// 不能只靠 IsVisible 隐藏：Avalonia 对不可见元素的关键帧动画仍会持续
    /// 驱动合成器逐帧渲染（AvaloniaUI/Avalonia#17139）。
    /// </summary>
    [JsonIgnore]
    public bool ShowThinkingIndicator => IsLoading && !HasToolExecutionSummary && !HasContextMaintenanceStatus;

    [JsonIgnore]
    public bool ShowDefaultThinkingText => !HasToolExecutionSummary && !HasContextMaintenanceStatus && !IsComposingFileText;

    [JsonIgnore]
    public bool ShowComposingFileText => !HasToolExecutionSummary && !HasContextMaintenanceStatus && IsComposingFileText;

    [JsonIgnore]
    public bool HasAudioError => !string.IsNullOrWhiteSpace(AudioErrorMessage);

    /// <summary>该消息是否已带有语音附件。</summary>
    [JsonIgnore]
    public bool HasAudioAttachment => Attachments.Any(a => a.IsAudio);

    /// <summary>
    /// 是否显示「生成语音」按钮：语音功能已开启、是有正文的助手消息、
    /// 尚无语音附件、且当前既未在生成语音、也不在流式回复中。
    /// 覆盖两类场景：语音生成被新消息挤掉后的手动补生成，以及历史消息补生成。
    /// </summary>
    [JsonIgnore]
    public bool CanGenerateAudio =>
        AudioFeatureEnabled
        && Role == "assistant"
        && !string.IsNullOrWhiteSpace(Content)
        && !HasAudioAttachment
        && !IsGeneratingAudio
        && !IsLoading
        && !IsStreaming;

    /// <summary>
    /// 是否可以复制该消息
    /// </summary>
    [JsonIgnore]
    public bool CanCopy => true;

    /// <summary>
    /// 显示文本；Segment 布局启用时 legacy renderer 不可见，返回空避免其做无效 Markdown 解析。
    /// </summary>
    [JsonIgnore]
    public string DisplayText => UsesSegmentLayout ? string.Empty : Content;

    /// <summary>
    /// 时间戳显示格式
    /// </summary>
    [JsonIgnore]
    public string TimestampText => Timestamp.ToString("[HH:mm:ss]");

    /// <summary>
    /// 是否有可展示的总用时。0 毫秒不展示：那不是「很快」，那是根本没量到。
    /// </summary>
    [JsonIgnore]
    public bool HasDuration => DurationMs is > 0;

    /// <summary>
    /// 角色显示图标
    /// </summary>
    [JsonIgnore]
    public string RoleIcon => Role switch
    {
        "user" => ">",
        "assistant" => "<",
        "system" => "*",
        "error" => "!",
        _ => "-"
    };

    /// <summary>
    /// 是否为用户消息
    /// </summary>
    [JsonIgnore]
    public bool IsUser => Role == "user";

    /// <summary>
    /// 气泡角色标题标识（"glaux" / "user" / "assistant"）。
    /// </summary>
    [JsonIgnore]
    public string DisplayRoleKind => IsGlauxSender ? "glaux" : (IsUser ? "user" : "assistant");

    /// <summary>
    /// 是否在 UI 中可见（system 和 tool 消息只对 LLM 可见，不对用户显示）
    /// </summary>
    [JsonIgnore]
    public bool IsVisibleToUser => Role != "system" && Role != "tool";

    public void NotifyAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(AttachmentPanelItems));
        OnPropertyChanged(nameof(ShouldShowAttachmentPanel));
        OnPropertyChanged(nameof(IsBubbleVisible));
        OnPropertyChanged(nameof(HasAudioAttachment));
        OnPropertyChanged(nameof(CanGenerateAudio));
    }

    public void NotifySegmentsChanged()
    {
        OnPropertyChanged(nameof(HasSegments));
        OnPropertyChanged(nameof(UsesSegmentLayout));
        OnPropertyChanged(nameof(DisplayText)); // DisplayText 随布局切换取值
        OnPropertyChanged(nameof(HasImageSegments));
        OnPropertyChanged(nameof(ShouldShowLegacyMarkdown));
        OnPropertyChanged(nameof(LegacyMarkdownContent));
        OnPropertyChanged(nameof(SegmentContent));
        OnPropertyChanged(nameof(AttachmentPanelItems));
        OnPropertyChanged(nameof(ShouldShowAttachmentPanel));
        OnPropertyChanged(nameof(IsBubbleVisible));
    }

    public void ResolveSegmentAttachments()
    {
        foreach (var segment in Segments.Where(segment => segment.IsGeneratedImage))
        {
            segment.Attachment = Attachments.FirstOrDefault(attachment =>
                string.Equals(attachment.Id, segment.AttachmentId, StringComparison.Ordinal));
        }
    }
}
