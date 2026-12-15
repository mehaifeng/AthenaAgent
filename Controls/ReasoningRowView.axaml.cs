using System;
using System.ComponentModel;
using Athena.UI.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Athena.UI.Controls;

/// <summary>
/// 一轮思考的过程行：灯泡 + 「思考过程」，点击展开该轮的推理文本。
/// DataContext 为 <see cref="Models.ChatMessageSegment"/>（Kind = Reasoning）。
/// 流式输出期间正文位于带 <c>MaxHeight</c> 的滚动视口中，未超限时自然长高，
/// 超限后锁定高度并在内部持续追加与自动贴底；用户向上滚动回看前文时暂停自动贴底，
/// 滚回底部后自动恢复；本轮思考结束后解除高度限制，展开即展示完整内容。
/// </summary>
public partial class ReasoningRowView : UserControl
{
    /// <summary>流式追加期间思考正文的视口最大高度（像素），与 App.axaml 样式保持一致。</summary>
    public const double StreamingViewportMaxHeight = 180;

    /// <summary>判定视口已回到最底部的容差（像素）。</summary>
    private const double BottomSnapTolerance = 4.0;

    private ChatMessageSegment? _segment;
    private ScrollViewer? _scrollViewer;
    private bool _isUserScrolledUp;
    private bool _isScrollBarDragging;
    private bool _isAutoScrolling;
    private bool _scrollToBottomQueued;

    public ReasoningRowView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>
    /// 流式视口当前是否能在该滚轮方向上继续滚动。
    /// 供外层聊天列表在 Tunnel 阶段判断：若滚轮会被思考框内部消费，
    /// 外层聊天列表不要误把自身切入用户手动滚动状态。
    /// </summary>
    internal bool CanConsumeWheelDelta(double deltaY)
    {
        if (_segment?.IsAppending != true || _scrollViewer == null || deltaY == 0)
        {
            return false;
        }

        var maxOffset = GetMaxVerticalOffset(_scrollViewer);
        if (maxOffset <= 0.5)
        {
            return false;
        }

        // Avalonia 中 Delta.Y > 0 为向上滚（Offset.Y 减小），Delta.Y < 0 为向下滚（Offset.Y 增大）。
        return deltaY > 0
            ? _scrollViewer.Offset.Y > 0.5
            : _scrollViewer.Offset.Y < maxOffset - 0.5;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachSegment(DataContext as ChatMessageSegment);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachSegment();
        DetachScrollViewer();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        AttachSegment(DataContext as ChatMessageSegment);
    }

    private void AttachSegment(ChatMessageSegment? next)
    {
        if (ReferenceEquals(_segment, next))
        {
            return;
        }

        DetachSegment();
        _segment = next;
        _isUserScrolledUp = false;
        _isScrollBarDragging = false;
        _scrollToBottomQueued = false;

        if (_segment != null)
        {
            _segment.PropertyChanged += OnSegmentPropertyChanged;
        }

        if (_scrollViewer != null)
        {
            if (_segment?.IsAppending == true)
            {
                QueueScrollToBottom();
            }
            else
            {
                ResetScrollOffset(_scrollViewer);
            }
        }
    }

    private void DetachSegment()
    {
        if (_segment == null)
        {
            return;
        }

        _segment.PropertyChanged -= OnSegmentPropertyChanged;
        _segment = null;
    }

    private void OnSegmentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_segment == null || e.PropertyName != nameof(ChatMessageSegment.IsAppending))
        {
            return;
        }

        _isUserScrolledUp = false;
        _isScrollBarDragging = false;

        if (_scrollViewer == null)
        {
            return;
        }

        if (_segment.IsAppending)
        {
            QueueScrollToBottom();
        }
        else
        {
            ResetScrollOffset(_scrollViewer);
        }
    }

    private void OnReasoningScrollAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer || ReferenceEquals(_scrollViewer, scrollViewer))
        {
            return;
        }

        DetachScrollViewer();
        _scrollViewer = scrollViewer;
        _isUserScrolledUp = false;
        _isScrollBarDragging = false;
        _scrollToBottomQueued = false;

        scrollViewer.AddHandler(
            PointerWheelChangedEvent,
            OnReasoningScrollPointerWheelChanged,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        scrollViewer.AddHandler(
            PointerPressedEvent,
            OnReasoningScrollPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        scrollViewer.AddHandler(
            PointerReleasedEvent,
            OnReasoningScrollPointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        scrollViewer.AddHandler(
            PointerCaptureLostEvent,
            OnReasoningScrollPointerCaptureLost,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
            handledEventsToo: true);

        if (_segment?.IsAppending == true)
        {
            QueueScrollToBottom();
        }
        else
        {
            ResetScrollOffset(scrollViewer);
        }
    }

    private void OnReasoningScrollDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (ReferenceEquals(sender, _scrollViewer))
        {
            DetachScrollViewer();
        }
    }

    private void DetachScrollViewer()
    {
        if (_scrollViewer == null)
        {
            return;
        }

        _scrollViewer.RemoveHandler(PointerWheelChangedEvent, OnReasoningScrollPointerWheelChanged);
        _scrollViewer.RemoveHandler(PointerPressedEvent, OnReasoningScrollPointerPressed);
        _scrollViewer.RemoveHandler(PointerReleasedEvent, OnReasoningScrollPointerReleased);
        _scrollViewer.RemoveHandler(PointerCaptureLostEvent, OnReasoningScrollPointerCaptureLost);
        _scrollViewer = null;
        _isUserScrolledUp = false;
        _isScrollBarDragging = false;
        _scrollToBottomQueued = false;
    }

    private void OnReasoningScrollPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_segment?.IsAppending != true)
        {
            return;
        }

        if (e.Source is Visual source && source.FindAncestorOfType<ScrollBar>(includeSelf: true) != null)
        {
            _isScrollBarDragging = true;
        }
    }

    private void OnReasoningScrollPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isScrollBarDragging)
        {
            return;
        }

        _isScrollBarDragging = false;
        CheckIfAtBottomAndResume();
    }

    private void OnReasoningScrollPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isScrollBarDragging)
        {
            return;
        }

        _isScrollBarDragging = false;
        CheckIfAtBottomAndResume();
    }

    private void OnReasoningScrollPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_segment?.IsAppending != true || _scrollViewer == null || e.Delta.Y == 0)
        {
            return;
        }

        var maxOffset = GetMaxVerticalOffset(_scrollViewer);
        if (maxOffset <= 0.5)
        {
            return;
        }

        if (e.Delta.Y > 0 && _scrollViewer.Offset.Y > 0.5)
        {
            // 用户在思考框内向上滚回看前文：立刻暂停自动贴底，避免同帧新 chunk 把视口拉回底部。
            _isUserScrolledUp = true;
        }
        else if (e.Delta.Y < 0)
        {
            if (_scrollViewer.Offset.Y >= maxOffset - BottomSnapTolerance)
            {
                _isUserScrolledUp = false;
                SnapToBottomImmediate(_scrollViewer);
            }
            else
            {
                Dispatcher.UIThread.Post(CheckIfAtBottomAndResume, DispatcherPriority.Background);
            }
        }
    }

    private void OnReasoningScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_scrollViewer == null || !ReferenceEquals(e.Source, _scrollViewer))
        {
            return;
        }

        if (_segment?.IsAppending != true || _isAutoScrolling)
        {
            return;
        }

        var maxOffset = GetMaxVerticalOffset(_scrollViewer);
        if (maxOffset <= 0.5)
        {
            _isUserScrolledUp = false;
            return;
        }

        if (_isScrollBarDragging)
        {
            if (_scrollViewer.Offset.Y < maxOffset - BottomSnapTolerance)
            {
                _isUserScrolledUp = true;
            }
            return;
        }

        // 检测用户主动向上滚动（滚轮、触控板、拖动滑块或键盘）；排除内容变短导致系统钳制 Offset 的情况。
        if (e.OffsetDelta.Y < -0.5 && e.ExtentDelta.Y >= -0.5)
        {
            _isUserScrolledUp = true;
            return;
        }

        if (_isUserScrolledUp)
        {
            // 用户向下滚回底部（含同帧恰有新 chunk 增高 Extent 的情况）→ 恢复自动贴底。
            var priorMaxOffset = maxOffset - Math.Max(0, e.ExtentDelta.Y);
            if (e.OffsetDelta.Y > 0.5 && _scrollViewer.Offset.Y >= priorMaxOffset - BottomSnapTolerance)
            {
                _isUserScrolledUp = false;
                SnapToBottomImmediate(_scrollViewer);
            }
            return;
        }

        // 自动贴底态：内容增长或刚展开时把视口对齐到最新底部。
        if (_scrollViewer.Offset.Y < maxOffset - 0.5)
        {
            SnapToBottomImmediate(_scrollViewer);
        }
    }

    private void CheckIfAtBottomAndResume()
    {
        if (_scrollViewer == null || _segment?.IsAppending != true)
        {
            return;
        }

        var maxOffset = GetMaxVerticalOffset(_scrollViewer);
        if (maxOffset <= 0.5 || _scrollViewer.Offset.Y >= maxOffset - BottomSnapTolerance)
        {
            _isUserScrolledUp = false;
            SnapToBottomImmediate(_scrollViewer);
        }
    }

    private void QueueScrollToBottom()
    {
        var scrollViewer = _scrollViewer;
        if (scrollViewer == null || _scrollToBottomQueued)
        {
            return;
        }

        _scrollToBottomQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollToBottomQueued = false;
            if (_isUserScrolledUp || _isScrollBarDragging || _segment?.IsAppending != true
                || !ReferenceEquals(scrollViewer, _scrollViewer))
            {
                return;
            }

            SnapToBottomImmediate(scrollViewer);
        }, DispatcherPriority.Loaded);
    }

    private void SnapToBottomImmediate(ScrollViewer scrollViewer)
    {
        var maxOffset = GetMaxVerticalOffset(scrollViewer);
        if (maxOffset <= 0 || Math.Abs(maxOffset - scrollViewer.Offset.Y) <= 0.5)
        {
            return;
        }

        _isAutoScrolling = true;
        try
        {
            scrollViewer.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(scrollViewer.Offset.X, maxOffset));
        }
        finally
        {
            _isAutoScrolling = false;
        }
    }

    private void ResetScrollOffset(ScrollViewer scrollViewer)
    {
        if (scrollViewer.Offset == default)
        {
            return;
        }

        _isAutoScrolling = true;
        try
        {
            scrollViewer.SetCurrentValue(ScrollViewer.OffsetProperty, default);
        }
        finally
        {
            _isAutoScrolling = false;
        }
    }

    private static double GetMaxVerticalOffset(ScrollViewer scrollViewer) =>
        Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
}
