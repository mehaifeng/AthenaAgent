using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;

namespace Athena.UI.Services;

/// <summary>
/// 零外部依赖的轻量 .gitignore / .ignore 匹配器与路径级通配（glob）工具。
/// 设计原则：
/// - 遵循标准 .gitignore 语义（注释、目录斜杠、前导锚定、**、*、?、否定 ! 规则）；
/// - 显式目标目录自动豁免：当调用方显式把搜索根指进某个被父级 .gitignore 忽略的目录时，
///   该目录自身与同级父规则不再阻断检索，保证 100% 无损召回；
/// - 全部正则带 200ms 超时兜底，绝不因异常规则卡死遍历线程。
/// </summary>
internal sealed class GitIgnoreMatcher
{
    internal readonly record struct Rule(
        string BaseDirWithSep,
        bool DirectoryOnly,
        bool Negated,
        bool MatchRelativePath,
        Regex Pattern);

    private readonly string _rootPath;
    private readonly bool _ignoreCase;
    private readonly List<Rule> _ancestorRules = new();
    private readonly Dictionary<string, List<Rule>> _dirRuleCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<Rule>> _effectiveDirRulesCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private GitIgnoreMatcher(string rootPath, bool ignoreCase)
    {
        _rootPath = EnsureNoTrailingSep(Path.GetFullPath(rootPath));
        _ignoreCase = ignoreCase;
        LoadAncestorRules();
    }

    public static GitIgnoreMatcher Create(string rootPath, bool ignoreCase)
        => new(rootPath, ignoreCase);

    /// <summary>获取对目录 <paramref name="dirPath"/> 直接子项生效的完整规则链（按目录缓存，避免按文件重复组装目录链）。</summary>
    public IReadOnlyList<Rule> GetEffectiveRulesForDirectory(string dirPath)
    {
        var normalizedDir = EnsureNoTrailingSep(dirPath);
        if (_effectiveDirRulesCache.TryGetValue(normalizedDir, out var cached))
            return cached;

        var chain = BuildDirectoryChain(_rootPath, normalizedDir);
        List<Rule>? combined = null;

        if (_ancestorRules.Count > 0)
        {
            combined = new List<Rule>(_ancestorRules.Count + 8);
            combined.AddRange(_ancestorRules);
        }

        for (var d = 0; d < chain.Count; d++)
        {
            var rules = GetOrLoadDirectoryRules(chain[d]);
            if (rules.Count == 0) continue;
            combined ??= new List<Rule>(rules.Count);
            combined.AddRange(rules);
        }

        IReadOnlyList<Rule> effective = combined is { Count: > 0 } ? combined : Array.Empty<Rule>();
        _effectiveDirRulesCache[normalizedDir] = effective;
        return effective;
    }

    /// <summary>使用已缓存的父目录规则快速判断直接子项是否被忽略（无规则时 O(1) 零分配返回 false）。</summary>
    public bool IsEntryIgnored(IReadOnlyList<Rule> effectiveRules, string fullPath, bool isDirectory)
    {
        if (effectiveRules.Count == 0) return false;
        var normalized = EnsureNoTrailingSep(fullPath);
        if (string.Equals(normalized, _rootPath, _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;

        var ignored = false;
        for (var i = 0; i < effectiveRules.Count; i++)
        {
            var r = effectiveRules[i];
            if (MatchesRule(r, normalized, isDirectory))
                ignored = !r.Negated;
        }
        return ignored;
    }

    /// <summary>判断 <paramref name="fullPath"/>（必须是 <c>rootPath</c> 的后代）是否被任意生效的 .gitignore/.ignore 规则忽略。</summary>
    public bool IsIgnored(string fullPath, bool isDirectory)
    {
        var normalized = EnsureNoTrailingSep(fullPath);
        if (string.Equals(normalized, _rootPath, _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;

        var parentDir = Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(parentDir))
            return false;

        var effective = GetEffectiveRulesForDirectory(parentDir);
        return IsEntryIgnored(effective, normalized, isDirectory);
    }

    private void LoadAncestorRules()
    {
        // 从 rootPath 的父级一路向上直到发现 .git 目录（或最多 12 层），收集祖先 .gitignore。
        var ancestors = new List<string>();
        var cursor = Path.GetDirectoryName(_rootPath);
        var hops = 0;
        while (!string.IsNullOrEmpty(cursor) && hops < 12)
        {
            var norm = EnsureNoTrailingSep(cursor);
            ancestors.Add(norm);
            if (Directory.Exists(Path.Combine(norm, ".git")) || File.Exists(Path.Combine(norm, ".git")))
                break;
            var next = Path.GetDirectoryName(norm);
            if (string.IsNullOrEmpty(next) || string.Equals(next, norm, StringComparison.Ordinal))
                break;
            cursor = next;
            hops++;
        }

        ancestors.Reverse();

        // 若调用方显式把 rootPath 指进了一个已被祖先规则忽略的目录（例如显式搜 Tools/AgentBench/jobs），
        // 豁免这些导致 rootPath 本身被忽略的祖先规则，让显式目标内的检索完整召回。
        var rawRules = new List<Rule>();
        foreach (var dir in ancestors)
        {
            rawRules.AddRange(LoadIgnoreFilesInDirectory(dir));
        }

        var rootIgnoredByAncestors = false;
        foreach (var r in rawRules)
        {
            if (MatchesPathOrAnyParent(r, _rootPath, isDirectory: true))
                rootIgnoredByAncestors = !r.Negated;
        }

        if (!rootIgnoredByAncestors)
        {
            _ancestorRules.AddRange(rawRules);
        }
    }

    private List<string> BuildDirectoryChain(string fromDir, string toDir)
    {
        var chain = new List<string>(4);
        var cmp = _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var current = EnsureNoTrailingSep(toDir);
        while (!string.IsNullOrEmpty(current))
        {
            chain.Add(current);
            if (string.Equals(current, fromDir, cmp))
                break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, cmp))
                break;
            current = EnsureNoTrailingSep(parent);
        }

        // 如果 toDir 不在 fromDir 下，清空避免误用
        if (chain.Count == 0 || !string.Equals(chain[^1], fromDir, cmp))
        {
            chain.Clear();
            return chain;
        }

        chain.Reverse();
        return chain;
    }

    private List<Rule> GetOrLoadDirectoryRules(string dirPath)
    {
        if (_dirRuleCache.TryGetValue(dirPath, out var cached))
            return cached;

        var loaded = LoadIgnoreFilesInDirectory(dirPath);
        _dirRuleCache[dirPath] = loaded;
        return loaded;
    }

    private List<Rule> LoadIgnoreFilesInDirectory(string dirPath)
    {
        var list = new List<Rule>();
        foreach (var fileName in new[] { ".gitignore", ".ignore" })
        {
            var filePath = Path.Combine(dirPath, fileName);
            if (!File.Exists(filePath)) continue;
            try
            {
                // 保护：单份 .gitignore 不超过 256 KiB
                var info = new FileInfo(filePath);
                if (info.Length <= 0 || info.Length > 256 * 1024) continue;
                var lines = File.ReadAllLines(filePath);
                var baseWithSep = EnsureTrailingSep(dirPath);
                foreach (var raw in lines)
                {
                    if (TryParseRule(baseWithSep, raw, _ignoreCase, out var rule))
                        list.Add(rule);
                }
            }
            catch
            {
                // 不可读的 .gitignore 不中断搜索
            }
        }
        return list;
    }

    private static bool TryParseRule(string baseDirWithSep, string rawLine, bool ignoreCase, out Rule rule)
    {
        rule = default;
        if (string.IsNullOrWhiteSpace(rawLine)) return false;

        var line = rawLine.TrimEnd('\r', '\n');
        // 去掉非转义尾部空格
        var end = line.Length;
        while (end > 0 && line[end - 1] == ' ' && (end < 2 || line[end - 2] != '\\'))
            end--;
        line = line[..end];
        if (line.Length == 0 || line[0] == '#') return false;

        var negated = false;
        if (line[0] == '!')
        {
            negated = true;
            line = line[1..];
        }
        else if (line.StartsWith("\\#", StringComparison.Ordinal) || line.StartsWith("\\!", StringComparison.Ordinal))
        {
            line = line[1..];
        }

        if (line.Length == 0) return false;

        var dirOnly = line.EndsWith('/');
        if (dirOnly)
            line = line.TrimEnd('/');
        if (line.Length == 0) return false;

        var anchored = line.StartsWith('/');
        if (anchored)
            line = line.TrimStart('/');
        if (line.Length == 0) return false;

        var hasSlash = anchored || line.Contains('/');
        var regexPattern = hasSlash
            ? "^" + GlobToRegexBody(line) + "$"
            : "^" + GlobToRegexBody(line) + "$";

        var options = RegexOptions.Compiled | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        try
        {
            var regex = new Regex(regexPattern, options, RegexTimeout);
            rule = new Rule(baseDirWithSep, dirOnly, negated, hasSlash, regex);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool MatchesPathOrAnyParent(Rule rule, string fullPath, bool isDirectory)
    {
        var cmp = _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var baseNoSep = EnsureNoTrailingSep(rule.BaseDirWithSep);
        var current = EnsureNoTrailingSep(fullPath);
        var curIsDir = isDirectory;
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, baseNoSep, cmp))
        {
            if (MatchesRule(rule, current, curIsDir))
                return true;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, cmp))
                break;
            current = EnsureNoTrailingSep(parent);
            curIsDir = true;
        }
        return false;
    }

    private bool MatchesRule(Rule rule, string fullPath, bool isDirectory)
    {
        if (rule.DirectoryOnly && !isDirectory)
            return false;

        var cmp = _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(rule.BaseDirWithSep, cmp))
            return false;

        var rel = fullPath[rule.BaseDirWithSep.Length..].Replace('\\', '/');
        if (rel.Length == 0)
            return false;

        try
        {
            if (rule.MatchRelativePath)
                return rule.Pattern.IsMatch(rel);

            var slashIdx = rel.LastIndexOf('/');
            var name = slashIdx >= 0 ? rel[(slashIdx + 1)..] : rel;
            return rule.Pattern.IsMatch(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    internal static string GlobToRegexBody(string glob)
    {
        var sb = new StringBuilder(glob.Length * 2);
        var i = 0;
        while (i < glob.Length)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i += 2;
                    if (i < glob.Length && glob[i] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i++;
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                    i++;
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
                i++;
            }
            else if (c == '[')
            {
                var close = glob.IndexOf(']', i + 1);
                if (close > i + 1)
                {
                    var cls = glob[(i + 1)..close];
                    if (cls.StartsWith('!')) cls = "^" + cls[1..];
                    sb.Append('[').Append(cls).Append(']');
                    i = close + 1;
                }
                else
                {
                    sb.Append(@"\[");
                    i++;
                }
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
                i++;
            }
        }
        return sb.ToString();
    }

    private static string EnsureNoTrailingSep(string p)
        => p.Length > 1 ? p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : p;

    private static string EnsureTrailingSep(string p)
        => p.EndsWith(Path.DirectorySeparatorChar) ? p : p + Path.DirectorySeparatorChar;
}

/// <summary>支持简单文件名通配（*.cs）与路径级 glob（**/*Glaux*.cs、Services/**/*.cs）的统一过滤匹配器。</summary>
internal static class PathGlobMatcher
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    public sealed record CompiledPattern(string Raw, bool IsPathGlob, Regex? PathRegex);

    public static List<CompiledPattern> CompileCommaSeparated(string? patternSpec, bool ignoreCase)
    {
        var list = new List<CompiledPattern>();
        if (string.IsNullOrWhiteSpace(patternSpec)) return list;

        var parts = patternSpec.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in parts)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw == "*") continue;
            var normalized = raw.Replace('\\', '/').TrimStart('/');
            if (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];
            var isPath = normalized.Contains('/') || normalized.Contains("**", StringComparison.Ordinal);
            if (!isPath)
            {
                list.Add(new CompiledPattern(normalized, IsPathGlob: false, PathRegex: null));
                continue;
            }

            var body = GitIgnoreMatcher.GlobToRegexBody(normalized);
            var options = RegexOptions.Compiled | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
            list.Add(new CompiledPattern(normalized, IsPathGlob: true, PathRegex: new Regex("^" + body + "$", options, RegexTimeout)));
        }
        return list;
    }

    public static bool MatchesAny(
        IReadOnlyList<CompiledPattern> patterns,
        string relativePathForwardSlash,
        string fileName,
        bool ignoreCase)
    {
        if (patterns.Count == 0) return true;
        for (var i = 0; i < patterns.Count; i++)
        {
            var p = patterns[i];
            if (!p.IsPathGlob)
            {
                if (FileSystemName.MatchesSimpleExpression(p.Raw, fileName, ignoreCase))
                    return true;
            }
            else if (p.PathRegex != null)
            {
                try
                {
                    if (p.PathRegex.IsMatch(relativePathForwardSlash))
                        return true;
                }
                catch (RegexMatchTimeoutException)
                {
                    // Treat pathological pattern timeout as non-match.
                }
            }
        }
        return false;
    }
}
