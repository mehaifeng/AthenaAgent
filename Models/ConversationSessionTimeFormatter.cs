using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Athena.UI.Models;

/// <summary>
/// 左侧会话栏时间与绑定目录/工作区展示格式化器。
/// </summary>
public static class ConversationSessionTimeFormatter
{
    public const string EmptyBoundDirectoryText = "NULL";

    /// <summary>
    /// 格式化最近更新时间距当前的时间间隔：不足 1 分钟（含时钟回拨）返回 "now"，
    /// 最小单位 m（分钟），最大单位 d（天），例如 now、5m、3h、10h、1d、123d。
    /// </summary>
    public static string FormatRelativeTime(DateTime updatedAt, DateTime? now = null)
    {
        var reference = NormalizeToLocal(now ?? DateTime.Now);
        var localUpdatedAt = NormalizeToLocal(updatedAt);
        var elapsed = reference - localUpdatedAt;

        if (elapsed < TimeSpan.FromMinutes(1))
            return "now";
        if (elapsed < TimeSpan.FromHours(1))
            return $"{(int)elapsed.TotalMinutes}m";
        if (elapsed < TimeSpan.FromDays(1))
            return $"{(int)elapsed.TotalHours}h";
        return $"{(int)elapsed.TotalDays}d";
    }

    /// <summary>格式化悬停卡片上的最近更新时间（年月日时分，yyyy-MM-dd HH:mm）。</summary>
    public static string FormatUpdatedAt(DateTime updatedAt)
        => NormalizeToLocal(updatedAt).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// 格式化会话悬停卡片上的绑定目录/工作区文本；无绑定工作区且无挂载目录时返回 "NULL"。
    /// </summary>
    public static string FormatBoundDirectory(WorkspaceProfile? workspace, IEnumerable<string>? mountedDirectoryPaths)
    {
        if (workspace != null)
        {
            var name = workspace.Name?.Trim();
            var path = workspace.DirectoryPath?.Trim();
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(path))
            {
                return string.Equals(name, path, StringComparison.OrdinalIgnoreCase)
                    ? path
                    : $"{name} · {path}";
            }

            if (!string.IsNullOrEmpty(path))
                return path;
            if (!string.IsNullOrEmpty(name))
                return name;
        }

        if (mountedDirectoryPaths != null)
        {
            var directories = mountedDirectoryPaths
                .Select(path => path?.Trim())
                .Where(path => !string.IsNullOrEmpty(path))
                .Cast<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (directories.Count > 0)
                return string.Join("\n", directories);
        }

        return EmptyBoundDirectoryText;
    }

    private static DateTime NormalizeToLocal(DateTime timestamp) => timestamp.Kind switch
    {
        DateTimeKind.Local => timestamp,
        DateTimeKind.Utc => timestamp.ToLocalTime(),
        _ => DateTime.SpecifyKind(timestamp, DateTimeKind.Local)
    };
}
