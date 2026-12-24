using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.Functions;

/// <summary>
/// 未知工具调用名的确定性近似纠错：仅在当前回合允许且启用的工具名集合内做编辑距离与词元重叠匹配，
/// 用于模型拼写幻觉（如 execute_command → execute_terminal_command）时给出精准纠偏提示而不泄露禁用工具。
/// </summary>
public static class ToolNameSuggestion
{
    public static string? FindClosest(string requested, IEnumerable<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(requested)) return null;
        var req = requested.Trim().ToLowerInvariant();
        var reqTokens = req.Split('_', StringSplitOptions.RemoveEmptyEntries);
        string? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var cand = candidate.Trim().ToLowerInvariant();
            if (cand == req) return candidate;

            var dist = ComputeLevenshtein(req, cand);
            var maxLen = Math.Max(req.Length, cand.Length);
            var candTokens = cand.Split('_', StringSplitOptions.RemoveEmptyEntries);
            var sharedTokens = reqTokens.Intersect(candTokens, StringComparer.Ordinal).Count();
            var unionTokens = Math.Max(1, reqTokens.Union(candTokens, StringComparer.Ordinal).Count());
            var jaccard = (double)sharedTokens / unionTokens;
            var isSubstring = cand.Contains(req, StringComparison.Ordinal) || req.Contains(cand, StringComparison.Ordinal);

            var closeByEdit = dist <= Math.Max(2, maxLen / 3);
            var closeByTokens = sharedTokens >= 1 && (jaccard >= 0.33 || isSubstring) && dist <= (maxLen * 2 + 2) / 3;
            if (!closeByEdit && !closeByTokens) continue;

            var similarity = 1.0 - (double)dist / maxLen;
            var score = similarity * 0.60 + jaccard * 0.40 + (isSubstring ? 0.15 : 0.0);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best;
    }

    private static int ComputeLevenshtein(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }
}
