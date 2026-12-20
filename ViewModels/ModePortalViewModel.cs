using System;
using Athena.UI.Models;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Athena.UI.ViewModels;

/// <summary>
/// 三模式手风琴选择门廊（Peripatos × Ergasterion × Polis）视图模型。
/// 负责三栏悬停态、跟随主应用/系统主题的配图与主题色同步、游戏模型就绪提示、反向主题薄雾入场与模式确认派发。
/// </summary>
public partial class ModePortalViewModel : ViewModelBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPeripatosHovered))]
    [NotifyPropertyChangedFor(nameof(IsErgasterionHovered))]
    [NotifyPropertyChangedFor(nameof(IsPolisHovered))]
    [NotifyPropertyChangedFor(nameof(PeripatosTextOpacity))]
    [NotifyPropertyChangedFor(nameof(ErgasterionTextOpacity))]
    [NotifyPropertyChangedFor(nameof(PolisTextOpacity))]
    [NotifyPropertyChangedFor(nameof(PeripatosDescOpacity))]
    [NotifyPropertyChangedFor(nameof(ErgasterionDescOpacity))]
    [NotifyPropertyChangedFor(nameof(PolisDescOpacity))]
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

    /// <summary>游戏模式所需的活跃 AI 模型是否已配置就绪（未就绪时在 Polis 栏位展示温和提示，进入后落到游戏内模型设置门禁）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPolisSetupHint))]
    private bool _isPolisModelReady;

    public bool PendingReverseEntrance { get; private set; }
    public Point? EntranceOriginNormalized { get; private set; }

    public bool IsPeripatosHovered => HoveredMode == AppMode.Peripatos;
    public bool IsErgasterionHovered => HoveredMode == AppMode.Ergasterion;
    public bool IsPolisHovered => HoveredMode == AppMode.Polis;
    public bool ShowOverlayChrome => !IsTransitioning && !IsEntering;
    public bool ShowDismissButton => CanDismiss && ShowOverlayChrome;
    public bool ShowPolisSetupHint => !IsPolisModelReady;
    public double ChromeOpacity => (IsTransitioning || IsEntering) ? 0.0 : 1.0;

    public double PeripatosTextOpacity => HoveredMode switch
    {
        AppMode.Peripatos => 1.0,
        null => 0.80,
        _ => 0.42
    };

    public double ErgasterionTextOpacity => HoveredMode switch
    {
        AppMode.Ergasterion => 1.0,
        null => 0.80,
        _ => 0.42
    };

    public double PolisTextOpacity => HoveredMode switch
    {
        AppMode.Polis => 1.0,
        null => 0.80,
        _ => 0.42
    };

    public double PeripatosDescOpacity => HoveredMode == AppMode.Peripatos ? 0.98 : 0.0;
    public double ErgasterionDescOpacity => HoveredMode == AppMode.Ergasterion ? 0.98 : 0.0;
    public double PolisDescOpacity => HoveredMode == AppMode.Polis ? 0.98 : 0.0;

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

    public void NotifyEntranceChromeReady() => IsEntering = false;

    public void NotifyTransitionStarted(AppMode mode)
    {
        IsEntering = false;
        IsTransitioning = true;
        HoveredMode = mode;
        ModeEntering?.Invoke(this, mode);
    }

    public void NotifyTransitionCompleted(AppMode mode) => ModeEntered?.Invoke(this, mode);

    public void NotifyDismissStarted()
    {
        IsEntering = false;
        IsTransitioning = true;
    }

    public void NotifyDismissCompleted()
    {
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
