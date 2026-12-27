using System;
using System.Globalization;
using System.Linq;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;

namespace Athena.UI.ViewModels;

/// <summary>
/// 更新弹窗、应用内提示卡片与「关于与更新」页面共用的文案格式化辅助。
/// </summary>
internal static class UpdateDisplayFormatter
{
    public static string FormatPublishedAt(UpdateCheckResult result, ILocalizationService? localizationService)
    {
        return result.PublishedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
               ?? GetString(localizationService, "About.Update.UnknownDate", "Unknown");
    }

    public static string FormatDownloadSizeSummary(UpdateCheckResult result, ILocalizationService? localizationService)
    {
        if (result.DownloadBytes is not > 0)
        {
            return string.Empty;
        }

        var sizeText = FormatMegabytes(result.DownloadBytes.Value);
        if (result.IsFileDeltaUpdate && result.IsIncrementalUpdate)
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                GetString(localizationService, "About.Update.Available.SizeDelta", "Download size: {0} (incremental update)"),
                sizeText);
        }

        return result.IsIncrementalUpdate
            ? string.Format(
                CultureInfo.CurrentCulture,
                GetString(localizationService, "About.Update.Available.SizeIncremental", "Download size: {0} (incremental update, BrowserRuntime unchanged)"),
                sizeText)
            : string.Format(
                CultureInfo.CurrentCulture,
                GetString(localizationService, "About.Update.Available.SizeFull", "Download size: {0}"),
                sizeText);
    }

    public static string FormatProgressStatus(UpdateProgressInfo progress, ILocalizationService? localizationService)
    {
        return progress.Stage switch
        {
            UpdateProgressStage.Preparing => GetString(localizationService, "About.Update.Progress.Preparing", "Preparing update..."),
            UpdateProgressStage.DownloadingManifest => GetString(localizationService, "About.Update.Progress.Manifest", "Downloading update metadata..."),
            UpdateProgressStage.DownloadingPackage => FormatDownloadStatus(progress, localizationService),
            UpdateProgressStage.VerifyingPackage => GetString(localizationService, "About.Update.Progress.Verifying", "Verifying package..."),
            UpdateProgressStage.ExtractingPackage => GetString(localizationService, "About.Update.Progress.Extracting", "Extracting update package..."),
            UpdateProgressStage.LaunchingUpdater => GetString(localizationService, "About.Update.Progress.Launching", "Launching updater..."),
            _ => string.Empty
        };
    }

    public static string BuildReleaseNotesPreview(string releaseNotes, ILocalizationService? localizationService)
    {
        if (string.IsNullOrWhiteSpace(releaseNotes))
        {
            return GetString(localizationService, "Update.Dialog.NoReleaseNotes", "No release notes.");
        }

        var lines = releaseNotes
            .Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Take(30)
            .ToArray();
        var preview = string.Join(Environment.NewLine, lines);
        return preview.Length <= 3000 ? preview : $"{preview[..3000]}...";
    }

    public static string FormatMegabytes(long bytes)
    {
        var mb = bytes / (1024d * 1024d);
        return mb >= 10d
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB", mb)
            : string.Format(CultureInfo.InvariantCulture, "{0:0.00} MB", mb);
    }

    private static string FormatDownloadStatus(UpdateProgressInfo progress, ILocalizationService? localizationService)
    {
        if (progress.Progress.HasValue && progress.BytesReceived.HasValue && progress.TotalBytes is > 0)
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                GetString(localizationService, "About.Update.Progress.Downloading.WithBytes", "Downloading update… {0:0}% ({1} / {2})"),
                progress.Progress.Value * 100d,
                FormatMegabytes(progress.BytesReceived.Value),
                FormatMegabytes(progress.TotalBytes.Value));
        }

        if (progress.Progress.HasValue)
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                GetString(localizationService, "About.Update.Progress.Downloading.WithPercent", "Downloading update package... {0:0}%"),
                progress.Progress.Value * 100d);
        }

        return GetString(localizationService, "About.Update.Progress.Downloading", "Downloading update package...");
    }

    private static string GetString(ILocalizationService? localizationService, string key, string fallback)
    {
        return localizationService?.GetString(key, fallback) ?? fallback;
    }
}
