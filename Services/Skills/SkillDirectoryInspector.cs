using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Athena.UI.Models.Skills;

namespace Athena.UI.Services.Skills;

/// <summary>
/// 有界只读 Skill 目录摘要与指纹提取器：仅用于安装后喂给快速模型检查兼容性与可用性，绝不执行目录内任何代码。
/// </summary>
public sealed class SkillDirectoryInspector
{
    private const int MaxFileListEntries = 200;
    private const int MaxSkillMdChars = 28_000;
    private const int MaxManifestFileChars = 6_000;
    private const int MaxAuxiliaryFileChars = 3_000;
    private const int MaxTotalDigestChars = 46_000;
    private const long MaxHashTotalBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> PriorityManifestNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json",
        "requirements.txt",
        "pyproject.toml",
        "cargo.toml",
        "go.mod",
        "dockerfile",
        ".env.example",
        ".env.sample",
        "_meta.json",
        "composer.json",
        "gemfile",
        "makefile",
        "setup.py",
        "setup.cfg"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".py", ".js", ".mjs", ".cjs", ".ts", ".sh", ".bash", ".zsh", ".ps1", ".cmd", ".bat",
        ".rb", ".go", ".cs", ".rs", ".php", ".pl", ".env"
    };

    private static readonly string[] SignalKeywords =
    [
        "env", "token", "api_key", "apikey", "secret", "auth", "login", "oauth", "cookie",
        "credential", "password", "webhook", "requires", "install", "brew", "pip", "npm",
        "npx", "python", "node", "docker", "osascript", "powershell", "mcp", "chmod", "PATH"
    ];

    public string ComputeContentHash(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            return string.Empty;

        var fullRoot = Path.GetFullPath(rootDirectory);
        if (IsReparsePoint(fullRoot)) return string.Empty;

        var files = EnumerateSafeFiles(fullRoot)
            .OrderBy(path => Path.GetRelativePath(fullRoot, path).Replace('\\', '/'), StringComparer.Ordinal)
            .ToList();

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long hashedBytes = 0;
        var buffer = new byte[8192];

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            var info = new FileInfo(file);
            var header = Encoding.UTF8.GetBytes($"{rel}\0{info.Length}\0");
            sha.AppendData(header);

            if (hashedBytes + info.Length > MaxHashTotalBytes) continue;
            try
            {
                using var stream = File.OpenRead(file);
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.AppendData(buffer, 0, read);
                    hashedBytes += read;
                    if (hashedBytes > MaxHashTotalBytes) break;
                }
            }
            catch
            {
                // 跳过瞬时不可读文件，保持指纹计算不崩。
            }
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public string BuildDirectoryDigest(SkillDescriptor skill)
    {
        var fullRoot = Path.GetFullPath(skill.RootDirectory);
        if (!Directory.Exists(fullRoot) || IsReparsePoint(fullRoot))
            return $"Skill '{skill.Name}' directory is not accessible.";

        var files = EnumerateSafeFiles(fullRoot)
            .Select(path => new FileEntry(path, Path.GetRelativePath(fullRoot, path).Replace('\\', '/'), SafeLength(path)))
            .OrderBy(entry => entry.RelativePath, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder(8192);
        sb.AppendLine($"Skill Name: {skill.Name}");
        sb.AppendLine($"Folder Name: {Path.GetFileName(fullRoot)}");
        sb.AppendLine($"Total Files: {files.Count}");
        sb.AppendLine();
        sb.AppendLine("## File Inventory");
        foreach (var entry in files.Take(MaxFileListEntries))
        {
            sb.Append("- ").Append(entry.RelativePath).Append(" (").Append(entry.Bytes).AppendLine(" bytes)");
        }
        if (files.Count > MaxFileListEntries)
            sb.AppendLine($"... ({files.Count - MaxFileListEntries} more files omitted)");

        // 1. SKILL.md 全文（优先保留）
        var skillMd = files.FirstOrDefault(f => string.Equals(f.RelativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase));
        if (skillMd != null)
        {
            AppendFileSection(sb, skillMd, MaxSkillMdChars, extractRelevantLinesOnly: false);
        }

        // 2. 依赖/环境清单文件
        foreach (var manifest in files.Where(f => IsPriorityManifest(f.RelativePath)))
        {
            if (sb.Length >= MaxTotalDigestChars) break;
            AppendFileSection(sb, manifest, MaxManifestFileChars, extractRelevantLinesOnly: false);
        }

        // 3. 脚本与参考文件摘录（优先 scripts/ 与包含环境/依赖线索的文本文件）
        var secondary = files
            .Where(f => !string.Equals(f.RelativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase)
                        && !IsPriorityManifest(f.RelativePath)
                        && IsInspectableTextFile(f.RelativePath))
            .OrderByDescending(f => f.RelativePath.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => IsScriptExtension(f.RelativePath))
            .ThenBy(f => f.RelativePath, StringComparer.Ordinal);

        foreach (var entry in secondary)
        {
            if (sb.Length >= MaxTotalDigestChars - 500) break;
            var remaining = Math.Min(MaxAuxiliaryFileChars, MaxTotalDigestChars - sb.Length - 200);
            if (remaining < 200) break;
            AppendFileSection(sb, entry, remaining, extractRelevantLinesOnly: entry.Bytes > remaining);
        }

        if (sb.Length > MaxTotalDigestChars)
        {
            sb.Length = MaxTotalDigestChars;
            sb.AppendLine("\n... [digest truncated]");
        }

        return sb.ToString();
    }

    private static void AppendFileSection(StringBuilder sb, FileEntry entry, int charBudget, bool extractRelevantLinesOnly)
    {
        if (entry.Bytes > 512 * 1024) return;
        string content;
        try
        {
            content = File.ReadAllText(entry.FullPath, Encoding.UTF8);
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(content)) return;
        if (content.Contains('\0')) return; // 二进制文件跳过

        sb.AppendLine();
        sb.Append("## File: ").AppendLine(entry.RelativePath);

        if (!extractRelevantLinesOnly || content.Length <= charBudget)
        {
            if (content.Length <= charBudget)
            {
                sb.AppendLine(content.TrimEnd());
            }
            else
            {
                sb.AppendLine(content[..charBudget].TrimEnd());
                sb.AppendLine("... [truncated]");
            }
            return;
        }

        // 大脚本保留文件头（shebang/import）+ 含环境/依赖关键字的片段
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var excerpt = new StringBuilder(charBudget);
        var headCount = Math.Min(35, lines.Length);
        for (var i = 0; i < headCount && excerpt.Length < charBudget / 2; i++)
        {
            excerpt.AppendLine(lines[i]);
        }

        var matchedAny = false;
        for (var i = headCount; i < lines.Length && excerpt.Length < charBudget - 80; i++)
        {
            var line = lines[i];
            if (ContainsSignalKeyword(line))
            {
                if (!matchedAny)
                {
                    excerpt.AppendLine("... [relevant dependency/env lines]");
                    matchedAny = true;
                }
                excerpt.Append($"L{i + 1}: ").AppendLine(line.Length > 200 ? line[..200] + "…" : line);
            }
        }

        sb.AppendLine(excerpt.ToString().TrimEnd());
    }

    private static bool ContainsSignalKeyword(string line)
    {
        foreach (var kw in SignalKeywords)
        {
            if (line.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsPriorityManifest(string relativePath)
    {
        var fileName = Path.GetFileName(relativePath);
        return PriorityManifestNames.Contains(fileName);
    }

    private static bool IsInspectableTextFile(string relativePath)
    {
        var ext = Path.GetExtension(relativePath);
        return TextExtensions.Contains(ext);
    }

    private static bool IsScriptExtension(string relativePath)
    {
        var ext = Path.GetExtension(relativePath);
        return ext.Equals(".py", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".sh", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mjs", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateSafeFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (IsReparsePoint(entry)) continue;
                if (Directory.Exists(entry))
                {
                    var name = Path.GetFileName(entry);
                    if (string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "__pycache__", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, ".venv", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    stack.Push(entry);
                }
                else if (File.Exists(entry))
                {
                    yield return entry;
                }
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private sealed record FileEntry(string FullPath, string RelativePath, long Bytes);
}
