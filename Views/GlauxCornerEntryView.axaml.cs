using System;
using Athena.UI.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Athena.UI.Views;

/// <summary>
/// 主窗体左下角 Glaux「C·角」入口容器：
/// - 承载纯展示的 <see cref="GlauxCornerEdgeControl"/> 与滑出按钮；
/// - 除滑出的 44×44 圆形按钮外全程点击穿透，绝不遮挡侧栏底部按钮。
/// </summary>
public partial class GlauxCornerEntryView : UserControl
{
    private readonly GlauxCornerEdgeControl? _edge;
    private readonly Button? _peekButton;
    private readonly GlauxAvatarControl? _peekOwl;
    private DispatcherTimer? _hideTimer;
    private bool _isNearCorner;

    public GlauxCornerEntryView()
    {
        InitializeComponent();
        _edge = this.FindControl<GlauxCornerEdgeControl>("CornerEdge");
        _peekButton = this.FindControl<Button>("PeekButton");
        _peekOwl = this.FindControl<GlauxAvatarControl>("PeekOwl");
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
