using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Athena.UI.Controls;

public enum SidebarToggleSide
{
    Left,
    Right
}

/// <summary>
/// 精确还原 Libadwaita 16×16 符号侧栏 SVG（含 2px 圆角外框、1px 分割线与 0.22 透明度侧栏填充）。
/// 展开态显示侧栏半透明色块，收起态仅保留空心轮廓（对应原 SVG 的 outline / empty 双态语义）。
/// </summary>
public partial class SidebarToggleIcon : UserControl
{
    private static readonly Geometry LeftFillGeometry = Geometry.Parse(
        "M 6.5 2 L 6.5 14 L 3 14 C 1.89543 14, 1 13.1046, 1 12 L 1 4 C 1 2.89543, 1.89543 2, 3 2 Z");
    private static readonly Geometry LeftDividerGeometry = Geometry.Parse("M 6.5 2 L 6.5 14");

    private static readonly Geometry RightFillGeometry = Geometry.Parse(
        "M 9.5 2 L 9.5 14 L 13 14 C 14.1046 14, 15 13.1046, 15 12 L 15 4 C 15 2.89543, 14.1046 2, 13 2 Z");
    private static readonly Geometry RightDividerGeometry = Geometry.Parse("M 9.5 2 L 9.5 14");

    public static readonly StyledProperty<SidebarToggleSide> SideProperty =
        AvaloniaProperty.Register<SidebarToggleIcon, SidebarToggleSide>(nameof(Side), SidebarToggleSide.Left);

    public static readonly StyledProperty<bool> IsPanelOpenProperty =
        AvaloniaProperty.Register<SidebarToggleIcon, bool>(nameof(IsPanelOpen), true);

    public SidebarToggleIcon()
    {
        InitializeComponent();
        ApplyVisualState();
    }

    public SidebarToggleSide Side
    {
        get => GetValue(SideProperty);
        set => SetValue(SideProperty, value);
    }

    public bool IsPanelOpen
    {
        get => GetValue(IsPanelOpenProperty);
        set => SetValue(IsPanelOpenProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SideProperty || change.Property == IsPanelOpenProperty)
            ApplyVisualState();
    }

    private void ApplyVisualState()
    {
        if (PanelFillPath == null || DividerPath == null) return;
        var isRight = Side == SidebarToggleSide.Right;
        PanelFillPath.Data = isRight ? RightFillGeometry : LeftFillGeometry;
        DividerPath.Data = isRight ? RightDividerGeometry : LeftDividerGeometry;
        PanelFillPath.Opacity = IsPanelOpen ? 0.22 : 0.0;
    }
}
