using System;
using Athena.UI.Models;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Athena.UI.ViewModels;

/// <summary>
/// 模式选择门廊（Peripatos × Ergasterion）视图模型。
/// 负责门廊悬停态、跟随主应用/系统主题的配图与主题色同步、常驻入口触发的反向主题薄雾入场、可取消返回及模式确认派发。
/// </summary>
public partial class ModePortalViewModel : ViewModelBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeripatosHovered))]
    [NotifyPropertyChangedFor(nameof(IsErgasterionHovered))]
    [NotifyPropertyChangedFor(nameof(PeripatosTextOpacity))]
    [NotifyPropertyChangedFor(nameof(ErgasterionTextOpacity))]
    [NotifyPropertyChangedFor(nameof(PeripatosDescOpacity))]
    [NotifyPropertyChangedFor(nameof(ErgasterionDescOpacity))]
    private AppMode? _hoveredMode;

    [ObservableProperty]
    private bool _isLightTheme;

    [ObservableProperty]
    private Color _themeCanvasColor = Color.Parse("#08080A");

    [ObservableProperty]
    private Color _themeSurfaceColor = Color.Parse("#121214");

    [ObservableProperty]
    private Color _themeAccentColor = Color.Parse("#E0E0E0");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverlayChrome))]
    [NotifyPropertyChangedFor(nameof(ShowDismissButton))]
    [NotifyPropertyChangedFor(nameof(ChromeOpacity))]
    private bool _isEntering;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverlayChrome))]
    [NotifyPropertyChangedFor(nameof(ShowDismissButton))]
    [NotifyPropertyChangedFor(nameof(ChromeOpacity))]
    private bool _isTransitioning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDismissButton))]
    private bool _canDismiss;

    /// <summary>标记下一次呈现是否以「主题色薄雾反向浮现」入场（由常驻「选择会话模式」按钮触发）。</summary>
    public bool PendingReverseEntrance { get; private set; }

    /// <summary>常驻入口触发时的归一化起始坐标（例如左侧顶部按钮位置），供主题薄雾自点击处铺开。</summary>
    public Point? EntranceOriginNormalized { get; private set; }

    public bool IsPeripatosHovered => HoveredMode == AppMode.Peripatos;
    public bool IsErgasterionHovered => HoveredMode == AppMode.Ergasterion;
    public bool ShowOverlayChrome => !IsTransitioning && !IsEntering;
    public bool ShowDismissButton => CanDismiss && ShowOverlayChrome;
    public double ChromeOpacity => (IsTransitioning || IsEntering) ? 0.0 : 1.0;

    public double PeripatosTextOpacity => HoveredMode switch
    {
        AppMode.Peripatos => 1.0,
        AppMode.Ergasterion => 0.44,
        _ => 0.80
    };

    public double ErgasterionTextOpacity => HoveredMode switch
    {
        AppMode.Ergasterion => 1.0,
        AppMode.Peripatos => 0.44,
        _ => 0.80
    };

    public double PeripatosDescOpacity => HoveredMode == AppMode.Peripatos ? 0.98 : 0.0;
    public double ErgasterionDescOpacity => HoveredMode == AppMode.Ergasterion ? 0.98 : 0.0;

    public event EventHandler<AppMode>? ModeEntering;
    public event EventHandler<AppMode>? ModeEntered;
    public event EventHandler? DismissRequested;

    public void SyncTheme(bool isLight, Color canvasColor, Color surfaceColor, Color accentColor)
    {
        IsLightTheme = isLight;
        ThemeCanvasColor = canvasColor;
        ThemeSurfaceColor = surfaceColor;
        ThemeAccentColor = accentColor;
    }

    public void ResetForPresentation(
        bool canDismiss = false,
        bool playReverseEntrance = false,
        Point? entranceOriginNormalized = null)
    {
        CanDismiss = canDismiss;
        PendingReverseEntrance = playReverseEntrance;
        EntranceOriginNormalized = entranceOriginNormalized;
        // 先置入场态再清退出态，避免 ChromeOpacity 在重置瞬间出现 0 -> 1 -> 0 抖动
        IsEntering = playReverseEntrance;
        IsTransitioning = false;
        HoveredMode = null;
    }

    public (bool PlayReverseEntrance, Point? Origin) ConsumeEntranceRequest()
    {
        var req = (PendingReverseEntrance, EntranceOriginNormalized);
        PendingReverseEntrance = false;
        EntranceOriginNormalized = null;
        return req;
    }

    public void NotifyEntranceChromeReady()
    {
        IsEntering = false;
    }

    public void NotifyTransitionStarted(AppMode mode)
    {
        IsEntering = false;
        IsTransitioning = true;
        HoveredMode = mode;
        ModeEntering?.Invoke(this, mode);
    }

    public void NotifyTransitionCompleted(AppMode mode)
    {
        ModeEntered?.Invoke(this, mode);
    }

    public void NotifyDismissStarted()
    {
        IsEntering = false;
        IsTransitioning = true;
    }

    public void NotifyDismissCompleted()
    {
        // 先通知关闭门廊隐藏覆盖层，再清理状态，防止隐藏瞬间触发文字层反弹显现
        DismissRequested?.Invoke(this, EventArgs.Empty);
        IsTransitioning = false;
        IsEntering = false;
    }

    [RelayCommand]
    private void Dismiss()
    {
        if (!CanDismiss || IsTransitioning) return;
        NotifyDismissCompleted();
    }
}
