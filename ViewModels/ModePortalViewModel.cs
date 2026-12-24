using System;
using Athena.UI.Models;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Athena.UI.ViewModels;

/// <summary>
/// 模式选择门廊视图模型：
/// 默认呈现双模式门廊（Peripatos × Ergasterion）；
/// 仅当 <c>config.json</c> 显式开启 <c>gameModeEnabled: true</c> 时，扩展为三模式手风琴门廊（加入 Polis）。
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

    /// <summary>是否在门廊中显示游戏模式（仅由 config.json 的 gameModeEnabled 控制，默认隐藏）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPolisSetupHint))]
    [NotifyPropertyChangedFor(nameof(ErgasterionHorizontalAlignment))]
    [NotifyPropertyChangedFor(nameof(ErgasterionTextAlignment))]
    [NotifyPropertyChangedFor(nameof(PeripatosColumnMargin))]
    [NotifyPropertyChangedFor(nameof(ErgasterionColumnMargin))]
    [NotifyPropertyChangedFor(nameof(PortalKickerFontSize))]
    [NotifyPropertyChangedFor(nameof(PortalTitleFontSize))]
    [NotifyPropertyChangedFor(nameof(PortalSubtitleFontSize))]
    [NotifyPropertyChangedFor(nameof(PortalDescFontSize))]
    [NotifyPropertyChangedFor(nameof(PortalRuleWidth))]
    private bool _isGameModeEnabled;

    partial void OnIsGameModeEnabledChanged(bool value)
    {
        if (!value && HoveredMode == AppMode.Polis)
            HoveredMode = null;
    }

    /// <summary>游戏模式所需的活跃 AI 模型是否已配置就绪（未就绪时在 Polis 栏位展示温和提示，进入后落到游戏内模型设置门禁）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPolisSetupHint))]
    private bool _isPolisModelReady;

    public bool PendingReverseEntrance { get; private set; }
    public Point? EntranceOriginNormalized { get; private set; }

    public bool IsPeripatosHovered => HoveredMode == AppMode.Peripatos;
    public bool IsErgasterionHovered => HoveredMode == AppMode.Ergasterion;
    public bool IsPolisHovered => IsGameModeEnabled && HoveredMode == AppMode.Polis;
    public bool ShowOverlayChrome => !IsTransitioning && !IsEntering;
    public bool ShowDismissButton => CanDismiss && ShowOverlayChrome;
    public bool ShowPolisSetupHint => IsGameModeEnabled && !IsPolisModelReady;
    public double ChromeOpacity => (IsTransitioning || IsEntering) ? 0.0 : 1.0;

    public HorizontalAlignment ErgasterionHorizontalAlignment =>
        IsGameModeEnabled ? HorizontalAlignment.Center : HorizontalAlignment.Right;
    public TextAlignment ErgasterionTextAlignment =>
        IsGameModeEnabled ? TextAlignment.Center : TextAlignment.Right;
    public Thickness PeripatosColumnMargin =>
        IsGameModeEnabled ? new Thickness(36, 0, 28, 54) : new Thickness(56, 0, 64, 60);
    public Thickness ErgasterionColumnMargin =>
        IsGameModeEnabled ? new Thickness(24, 0, 24, 54) : new Thickness(64, 0, 56, 60);
    public double PortalKickerFontSize => IsGameModeEnabled ? 11.5 : 12.5;
    public double PortalTitleFontSize => IsGameModeEnabled ? 34.0 : 41.0;
    public double PortalSubtitleFontSize => IsGameModeEnabled ? 15.5 : 17.0;
    public double PortalDescFontSize => IsGameModeEnabled ? 13.0 : 13.5;
    public double PortalRuleWidth => IsGameModeEnabled ? 56.0 : 68.0;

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
