using System;
using Athena.UI.Models.Composer;

namespace Athena.UI.Services.Composer;

/// <summary>
/// 纯词法触发词扫描器（无 UI 依赖）：根据文本与光标位置识别当前激活的
/// <c>/</c>、<c>$</c>、<c>@</c> 触发段以及带二级补全参数的命令上下文。
/// </summary>
public static class ComposerTriggerScanner
{
    private static readonly string[] ArgumentCompletableCommands =
    [
        "model", "effort", "approval", "permissions", "inspector", "context"
    ];

    /// <summary>
    /// 扫描光标前最近的触发段。返回 null 表示当前光标不处于任何快捷补全上下文中。
    /// </summary>
    public static ComposerTriggerMatch? Scan(string? text, int caretIndex)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var caret = Math.Clamp(caretIndex, 0, text.Length);
        if (caret == 0) return null;

        // 1) 行首二级参数补全：例如 "/model claude"、"/effort h"、"/approval st"、"/inspector raw"
        var argMatch = TryScanLeadingArgumentContext(text, caret);
        if (argMatch is not null) return argMatch;

        // 2) 从光标向左找当前 token 的起点（遇到空白即停）
        var tokenStart = caret;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]))
        {
            tokenStart--;
        }

        if (tokenStart >= caret) return null;

        var sigil = text[tokenStart];
        var query = text.Substring(tokenStart + 1, caret - tokenStart - 1);

        switch (sigil)
        {
            case '/':
                // 避免路径 (/usr/local/bin) 或双斜杠注释 (// foo) 误触发：
                // 只要命令查询段里再次出现 '/'，即判定为普通路径或注释而非命令。
                if (query.Contains('/')) return null;
                // 斜杠命令名只接受命令/技能/MCP 命名空间字符
                if (!IsValidSlashQuery(query)) return null;
                return new ComposerTriggerMatch(
                    ComposerTriggerKind.Slash,
                    query,
                    tokenStart,
                    caret - tokenStart);

            case '$':
                // $ 仅用于 Agent Skills 显式触发，禁止含空白/路径符
                if (!IsValidSkillQuery(query)) return null;
                return new ComposerTriggerMatch(
                    ComposerTriggerKind.Dollar,
                    query,
                    tokenStart,
                    caret - tokenStart);

            case '@':
                // tokenStart 之前已确保是开头或空白，天然排除了 name@domain.com
                return new ComposerTriggerMatch(
                    ComposerTriggerKind.At,
                    query,
                    tokenStart,
                    caret - tokenStart);

            default:
                return null;
        }
    }

    private static ComposerTriggerMatch? TryScanLeadingArgumentContext(string text, int caret)
    {
        // 只对单行开头（允许前导空格，但不跨换行）的指定命令开启二级参数补全
        var leading = 0;
        while (leading < caret && text[leading] is ' ' or '\t') leading++;
        if (leading >= caret || text[leading] != '/') return null;

        var cmdEnd = leading + 1;
        while (cmdEnd < caret && !char.IsWhiteSpace(text[cmdEnd])) cmdEnd++;
        if (cmdEnd >= caret) return null; // 光标仍在命令名段，交给常规 '/' 扫描

        // 之间不能跨换行
        for (var i = leading; i < caret; i++)
        {
            if (text[i] is '\r' or '\n') return null;
        }

        var cmdName = text.Substring(leading + 1, cmdEnd - leading - 1);
        var canonical = NormalizeArgumentCommand(cmdName);
        if (canonical is null) return null;

        var argStart = cmdEnd;
        while (argStart < caret && text[argStart] is ' ' or '\t') argStart++;
        var argQuery = text.Substring(argStart, caret - argStart);

        return new ComposerTriggerMatch(
            ComposerTriggerKind.Slash,
            argQuery,
            argStart,
            caret - argStart,
            ArgumentCommandId: canonical);
    }

    private static string? NormalizeArgumentCommand(string name)
    {
        foreach (var candidate in ArgumentCompletableCommands)
        {
            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return candidate switch
                {
                    "permissions" => "approval",
                    "context" => "inspector",
                    _ => candidate
                };
            }
        }
        return null;
    }

    private static bool IsValidSlashQuery(string query)
    {
        foreach (var ch in query)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or ':' or '.') continue;
            return false;
        }
        return true;
    }

    private static bool IsValidSkillQuery(string query)
    {
        foreach (var ch in query)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.') continue;
            return false;
        }
        return true;
    }
}
