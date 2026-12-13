using System;
using Athena.UI.Models;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Athena.UI.ViewModels;

/// <summary>
/// 启动模式选择门廊（Peripatos × Ergasterion）视图模型。
/// 仅负责门廊悬停态、跟随主应用/系统主题的配图与主题色同步、以及模式确认派发，不提供独立主题开关，不直接操作归档存储。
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
    [NotifyPropertyChangedFor(nameof(ChromeOpacity))]
    private bool _isTransitioning;

    public bool IsPeripatosHovered => HoveredMode == AppMode.Peripatos;
    public bool IsErgasterionHovered => HoveredMode == AppMode.Ergasterion;
    public bool ShowOverlayChrome => !IsTransitioning;
    public double ChromeOpacity => IsTransitioning ? 0.0 : 1.0;

    public double PeripatosTextOpacity => HoveredMode switch
    {
        AppMode.Peripatos => 1.0,
        AppMode.Ergasterion => 0.30,
        _ => 0.60
    };

    public double ErgasterionTextOpacity => HoveredMode switch
    {
        AppMode.Ergasterion => 1.0,
        AppMode.Peripatos => 0.30,
        _ => 0.60
    };

    public double PeripatosDescOpacity => HoveredMode == AppMode.Peripatos ? 0.92 : 0.0;
    public double ErgasterionDescOpacity => HoveredMode == AppMode.Ergasterion ? 0.92 : 0.0;

    public event EventHandler<AppMode>? ModeEntering;
    public event EventHandler<AppMode>? ModeEntered;

    public void SyncTheme(bool isLight, Color canvasColor, Color surfaceColor, Color accentColor)
    {
        IsLightTheme = isLight;
        ThemeCanvasColor = canvasColor;
        ThemeSurfaceColor = surfaceColor;
        ThemeAccentColor = accentColor;
    }

    public void ResetForPresentation()
    {
        IsTransitioning = false;
        HoveredMode = null;
    }

    public void NotifyTransitionStarted(AppMode mode)
    {
        IsTransitioning = true;
        HoveredMode = mode;
        ModeEntering?.Invoke(this, mode);
    }

    public void NotifyTransitionCompleted(AppMode mode)
    {
        ModeEntered?.Invoke(this, mode);
    }
}
