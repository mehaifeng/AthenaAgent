using System;
using Athena.UI.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Athena.UI.Views;

/// <summary>
/// 主窗体左下角 Glaux「C·角」入口容器：
/// - 承载纯展示的 <see cref="GlauxCornerEdgeControl"/> 与滑出 56×56 不透明圆形按钮；
/// - 按钮滑出时律动条平滑淡出，除按钮热区外全程点击穿透，绝不遮挡侧栏底部按钮。
/// </summary>
public partial class GlauxCornerEntryView : UserControl
{
    private readonly GlauxCornerEdgeControl? _edge;
    private readonly Button? _peekButton;
    private readonly GlauxAvatarControl? _peekOwl;
    private readonly Border? _unreadDot;
    private DispatcherTimer? _hideTimer;
    private bool _isNearCorner;

    public GlauxCornerEntryView()
    {
        InitializeComponent();
        _edge = this.FindControl<GlauxCornerEdgeControl>("CornerEdge");
        _peekButton = this.FindControl<Button>("PeekButton");
        _peekOwl = this.FindControl<GlauxAvatarControl>("PeekOwl");
        _unreadDot = this.FindControl<Border>("UnreadDot");
    }

    public void SyncThemeColors(bool isLight, Color surface, Color raised, Color text, Color accent)
    {
        if (_edge != null)
        {
            _edge.IsLightTheme = isLight;
            _edge.ThemeAccentColor = accent;
            _edge.ThemeTextColor = text;
        }
        _peekOwl?.SyncThemeColors(isLight, surface, raised, text, accent);
        if (_unreadDot != null)
        {
            var (_, _, alertAccent, _, _) = GlauxCornerEdgeControl.ResolveRibbonColors(accent, text, isLight);
            _unreadDot.Background = new SolidColorBrush(alertAccent);
        }
    }

    /// <summary>由主窗口在全局指针移动时驱动悬停接近判定与猫头鹰目光跟随。</summary>
    public void UpdateWindowPointer(Visual windowVisual, Point windowPoint, double windowHeight, bool suppressHover)
    {
        if (suppressHover)
        {
            SetNearImmediate(false);
            return;
        }

        var near = GlauxCornerEdgeControl.IsPointInTriggerZone(windowPoint, windowHeight);
        SetNear(near);

        if (_isNearCorner)
        {
            _peekOwl?.UpdatePointerFromWindow(windowVisual, windowPoint);
        }
    }

    public void ClearWindowPointer()
    {
        SetNear(false);
        _peekOwl?.ClearPointerTracking();
    }

    internal void SetNearImmediate(bool near)
    {
        StopHideTimer();
        _isNearCorner = near;
        if (_edge != null) _edge.IsCornerHovered = near;
        _peekButton?.Classes.Set("shown", near);
    }

    private void SetNear(bool near)
    {
        if (near)
        {
            StopHideTimer();
            if (!_isNearCorner)
            {
                _isNearCorner = true;
                if (_edge != null) _edge.IsCornerHovered = true;
                _peekButton?.Classes.Set("shown", true);
            }
        }
        else if (_isNearCorner && _hideTimer == null)
        {
            _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
            _hideTimer.Tick += (_, _) =>
            {
                StopHideTimer();
                _isNearCorner = false;
                if (_edge != null) _edge.IsCornerHovered = false;
                _peekButton?.Classes.Set("shown", false);
            };
            _hideTimer.Start();
        }
    }

    private void StopHideTimer()
    {
        _hideTimer?.Stop();
        _hideTimer = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopHideTimer();
    }
}
