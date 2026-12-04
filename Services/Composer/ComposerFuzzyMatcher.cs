using System;

namespace Athena.UI.Services.Composer;

/// <summary>
/// 轻量确定性模糊匹配打分器：精确相等 &gt; 前缀 &gt; 路径/词边界 &gt; 子串 &gt; 顺序子序列。
/// 返回 -1 表示未命中；分数越高排越前。
/// </summary>
public static class ComposerFuzzyMatcher
{
    public static int Score(string query, string primary, string? secondary = null, string? description = null, string[]? aliases = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return 100;
        var q = query.Trim();
        var best = ScoreField(q, primary, baseBoost: 400);

        if (aliases is not null)
        {
            foreach (var alias in aliases)
            {
                best = Math.Max(best, ScoreField(q, alias, baseBoost: 360));
            }
        }

        if (!string.IsNullOrEmpty(secondary))
        {
            best = Math.Max(best, ScoreField(q, secondary, baseBoost: 240));
        }

        if (!string.IsNullOrEmpty(description))
        {
            best = Math.Max(best, ScoreField(q, description, baseBoost: 120));
        }

        return best;
    }

    private static int ScoreField(string query, string candidate, int baseBoost)
    {
        if (string.IsNullOrEmpty(candidate)) return -1;

        if (string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase))
            return baseBoost + 500;

        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return baseBoost + 400 - Math.Min(candidate.Length - query.Length, 80);

        // 文件名/斜杠或冒号后的末段前缀优先（例如搜索 "Main" 优先命中 "Views/MainWindow.axaml"）
        var lastSep = candidate.LastIndexOfAny(['/', '\\', ':']);
        if (lastSep >= 0 && lastSep + 1 < candidate.Length)
        {
            var leaf = candidate.AsSpan(lastSep + 1);
            if (leaf.Equals(query.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return baseBoost + 460;
            if (leaf.StartsWith(query.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return baseBoost + 380 - Math.Min(leaf.Length - query.Length, 80);
        }

        var idx = candidate.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var boundaryBonus = idx == 0 || IsBoundary(candidate[idx - 1]) ? 60 : 0;
            return baseBoost + 260 + boundaryBonus - Math.Min(idx, 120);
        }

        // 顺序子序列匹配（长度较短的查询词支持如 "mcv" -> "MainConversationView"）
        var qi = 0;
        var consecutive = 0;
        var boundaryHits = 0;
        for (var ci = 0; ci < candidate.Length && qi < query.Length; ci++)
        {
            if (char.ToLowerInvariant(candidate[ci]) == char.ToLowerInvariant(query[qi]))
            {
                if (ci == 0 || IsBoundary(candidate[ci - 1]) || char.IsUpper(candidate[ci]))
                    boundaryHits++;
                consecutive++;
                qi++;
            }
            else
            {
                consecutive = 0;
            }
        }

        if (qi < query.Length) return -1;
        return baseBoost + 80 + boundaryHits * 25 + consecutive * 8 - Math.Min(candidate.Length, 100);
    }

    private static bool IsBoundary(char ch) => ch is '/' or '\\' or '-' or '_' or '.' or ':' or ' ';
}
