using System;
using Athena.UI.Models;
using Avalonia.Media;

namespace Athena.UI.Services;

/// <summary>
/// 启动模式门廊触发判定：仅当配置中尚未手动选择过模式（<see cref="AppConfig.ModePortalCompleted"/> 为 false）时触发一次；
/// 首次引导未完成前不抢占 <c>OnboardingWindow</c>，引导交接进入主窗口后自动呈现。
/// </summary>
public static class ModePortalGate
{
    public const string ForcePortalEnvVar = "ATHENA_FORCE_MODE_PORTAL";

    public static bool IsForceOverrideEnabled()
    {
        var raw = Environment.GetEnvironmentVariable(ForcePortalEnvVar);
        return string.Equals(raw, "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldShowPortal(AppConfig? config, bool? forceOverride = null)
    {
        if (forceOverride ?? IsForceOverrideEnabled())
            return true;
        if (config == null)
            return false;
        if (!config.OnboardingCompleted)
            return false;
        return !config.ModePortalCompleted;
    }

    /// <summary>
    /// 解析门廊应呈现浅色还是深色配图：
    /// 已有持久化配置时严格跟随主应用当前主题；尚无配置时自动跟随操作系统主题。
    /// </summary>
    public static bool ResolvePortalIsLightTheme(AppConfig? config, bool hasPersistedConfig, bool systemPrefersLight)
    {
        if (hasPersistedConfig && !string.IsNullOrWhiteSpace(config?.Theme))
        {
            return string.Equals(config.Theme.Trim(), "Light", StringComparison.OrdinalIgnoreCase);
        }

        return systemPrefersLight;
    }

    /// <summary>
    /// 解析门廊当前应衔接的主窗口主题色（深浅模式 + 当前配色方案的 Canvas / Surface / Accent）。
    /// 用于在点击选择模式后，将画作缓慢自然地汇入目标主窗口的主题色调。
    /// </summary>
    public static (bool IsLight, Color Canvas, Color Surface, Color Accent) ResolvePortalTheme(
        AppConfig? config,
        bool hasPersistedConfig,
        bool systemPrefersLight,
        string? fallbackColorScheme = null)
    {
        var isLight = ResolvePortalIsLightTheme(config, hasPersistedConfig, systemPrefersLight);
        var schemeName = hasPersistedConfig && !string.IsNullOrWhiteSpace(config?.ColorScheme)
            ? config.ColorScheme
            : fallbackColorScheme;
        var scheme = AppPalettes.Get(schemeName);
        var palette = isLight ? scheme.Light : scheme.Dark;
        return (isLight, Color.Parse(palette.Canvas), Color.Parse(palette.Surface), Color.Parse(palette.Accent));
    }
}
