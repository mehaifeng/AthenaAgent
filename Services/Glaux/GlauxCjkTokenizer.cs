using System.Collections.Generic;
using System.Text;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// 面向 SQLite FTS5 的中英文混合分词器：
/// - 连续中文区间输出重叠二元词（bigram）及单字兜底，解决 FTS5 默认 unicode61 把整句中文当单个词的问题；
/// - 英文与数字按连续字母数字小写切分；
/// - 索引侧与查询侧共享同一切分逻辑，保证 BM25 精确匹配与词频评分。
/// </summary>
public static class GlauxCjkTokenizer
{
    public static string TokenizeForFts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var tokens = ExtractTokens(text);
        return tokens.Count == 0 ? string.Empty : string.Join(' ', tokens);
    }

    public static IReadOnlyList<string> ExtractQueryTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var raw = ExtractTokens(query);
        var unique = new List<string>(raw.Count);
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var t in raw)
        {
            if (seen.Add(t)) unique.Add(t);
            if (unique.Count >= 24) break;
        }
        return unique;
    }

    /// <summary>将切分后的词项组装为安全的 FTS5 MATCH 表达式（使用双引号转义，避免特殊符号触发语法异常）。</summary>
    public static string BuildSafeFtsMatchQuery(string? query)
    {
        var terms = ExtractQueryTerms(query);
        if (terms.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (var i = 0; i < terms.Count; i++)
        {
            if (i > 0) sb.Append(" OR ");
            sb.Append('"').Append(terms[i].Replace("\"", string.Empty)).Append('"');
        }
        return sb.ToString();
    }

    private static List<string> ExtractTokens(string text)
    {
        var tokens = new List<string>();
        var asciiBuf = new StringBuilder();
        var cjkBuf = new StringBuilder();

        void FlushAscii()
        {
            if (asciiBuf.Length == 0) return;
            tokens.Add(asciiBuf.ToString());
            asciiBuf.Clear();
        }

        void FlushCjk()
        {
            if (cjkBuf.Length == 0) return;
            var run = cjkBuf.ToString();
            cjkBuf.Clear();
            if (run.Length == 1)
            {
                tokens.Add(run);
                return;
            }
            for (var i = 0; i < run.Length - 1; i++)
            {
                tokens.Add(run.Substring(i, 2));
            }
        }

        foreach (var ch in text)
        {
            if (IsCjk(ch))
            {
                FlushAscii();
                cjkBuf.Append(ch);
            }
            else if (char.IsAsciiLetterOrDigit(ch))
            {
                FlushCjk();
                asciiBuf.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                FlushAscii();
                FlushCjk();
            }
        }
        FlushAscii();
        FlushCjk();
        return tokens;
    }

    private static bool IsCjk(char ch)
        => (ch >= '\u4E00' && ch <= '\u9FFF')
           || (ch >= '\u3400' && ch <= '\u4DBF')
           || (ch >= '\uF900' && ch <= '\uFAFF');
}
