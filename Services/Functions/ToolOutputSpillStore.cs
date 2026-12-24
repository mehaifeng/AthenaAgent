using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Athena.UI.Services.Functions;

/// <summary>溢写到会话临时目录的完整原始工具输出元信息。</summary>
public readonly record struct SpillFileInfo(string FilePath, long TotalBytes, int TotalLines);

/// <summary>
/// 会话级工具超长输出无损溢写仓库：当终端输出或工具结果超过上下文内联上限时，
/// 先将完整原文写入按进程与会话隔离的临时文件，再把路径与行列统计随截断摘要返回给模型，
/// 使数据科学/日志/查询场景可用 <c>read_system_file</c> 或 <c>search_in_file</c> 零重算切片查阅。
/// </summary>
public static class ToolOutputSpillStore
{
    public const int MaxFilesPerScope = 64;
    public const long MaxBytesPerScope = 64L * 1024 * 1024;
    public const int MaxSingleFileChars = 16 * 1024 * 1024;

    private static readonly object SyncRoot = new();
    private static long _sequence;

    /// <summary>当前进程专属的溢出根目录，进程退出时自动尽力清理。</summary>
    public static string RootDirectory { get; } = Path.GetFullPath(
        Path.Combine(Path.GetTempPath(), $"athena-tool-spill-{Environment.ProcessId}"));

    static ToolOutputSpillStore()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDeleteDirectoryQuietly(RootDirectory);
    }

    /// <summary>将超限原文落盘到指定作用域目录；任何磁盘异常均安全降级返回 null，不中断主工具执行。</summary>
    public static SpillFileInfo? TrySpill(
        string? scopeId,
        string? toolName,
        string? rawContent,
        string? rootOverride = null)
    {
        if (string.IsNullOrEmpty(rawContent)) return null;

        try
        {
            var root = string.IsNullOrWhiteSpace(rootOverride)
                ? RootDirectory
                : Path.GetFullPath(rootOverride);
            var safeScope = SanitizeSegment(scopeId, "default", maxLength: 48);
            var safeTool = SanitizeSegment(toolName, "tool", maxLength: 32);
            var scopeDir = Path.Combine(root, safeScope);
            Directory.CreateDirectory(scopeDir);

            var contentToWrite = rawContent.Length > MaxSingleFileChars
                ? rawContent[..MaxSingleFileChars]
                : rawContent;
            var totalLines = CountLines(contentToWrite);
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contentToWrite);

            var seq = Interlocked.Increment(ref _sequence);
            var targetPath = Path.Combine(scopeDir, $"out-{seq:D4}-{safeTool}.log");
            var tempPath = Path.Combine(scopeDir, $".tmp-{seq:D4}-{Guid.NewGuid():N}");

            lock (SyncRoot)
            {
                EnforceScopeQuotaUnsafe(scopeDir, bytes.Length);
            }

            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);
            return new SpillFileInfo(Path.GetFullPath(targetPath), bytes.Length, totalLines);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>判断给定规范路径是否落在当前进程的溢出根目录内（严格按目录边界判定）。</summary>
    public static bool IsPathInsideSpillRoot(
        string fullPath,
        StringComparison comparison,
        string? rootOverride = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        var root = string.IsNullOrWhiteSpace(rootOverride)
            ? RootDirectory
            : Path.GetFullPath(rootOverride);
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPath = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (normalizedPath.Equals(normalizedRoot, comparison))
            return true;
        if (!normalizedPath.StartsWith(normalizedRoot, comparison))
            return false;
        var next = normalizedPath[normalizedRoot.Length];
        return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
    }

    /// <summary>清理单个会话/作用域的溢出临时目录。</summary>
    public static void CleanupScope(string? scopeId, string? rootOverride = null)
    {
        var root = string.IsNullOrWhiteSpace(rootOverride)
            ? RootDirectory
            : Path.GetFullPath(rootOverride);
        var safeScope = SanitizeSegment(scopeId, "default", maxLength: 48);
        TryDeleteDirectoryQuietly(Path.Combine(root, safeScope));
    }

    private static void EnforceScopeQuotaUnsafe(string scopeDir, long incomingBytes)
    {
        if (!Directory.Exists(scopeDir)) return;
        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(scopeDir)
                .EnumerateFiles("out-*.log")
                .OrderBy(f => f.LastWriteTimeUtc)
                .ThenBy(f => f.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return;
        }

        long totalBytes = files.Sum(f => f.Length);
        int count = files.Count;
        var idx = 0;
        while (idx < files.Count && (count >= MaxFilesPerScope || totalBytes + incomingBytes > MaxBytesPerScope))
        {
            var victim = files[idx++];
            try
            {
                var len = victim.Length;
                victim.Delete();
                totalBytes = Math.Max(0, totalBytes - len);
                count = Math.Max(0, count - 1);
            }
            catch
            {
            }
        }
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') lines++;
        }
        return text[^1] == '\n' ? Math.Max(1, lines - 1) : lines;
    }

    private static string SanitizeSegment(string? raw, string fallback, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= maxLength) break;
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        var cleaned = sb.ToString().Trim('_');
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static void TryDeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}
