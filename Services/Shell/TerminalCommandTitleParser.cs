using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Athena.UI.Services.Shell;

/// <summary>
/// 从原始 Shell 命令行提取适合右侧只读终端监视器标签页与后台任务栏显示的简洁名称
/// （优先运行中的脚本名，其次“程序 + 有效子命令”），确定性、无副作用、零外部依赖。
/// </summary>
public static class TerminalCommandTitleParser
{
    private const int DefaultMaxLength = 28;

    private static readonly HashSet<string> PrefixWrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "env", "time", "sudo", "nohup", "setsid", "nice", "ionice", "stdbuf", "command", "builtin", "exec", "caffeinate"
    };

    private static readonly HashSet<string> PrefixWrappersTakingOneArg = new(StringComparer.OrdinalIgnoreCase)
    {
        "timeout", "gtimeout"
    };

    private static readonly HashSet<string> ScriptInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "zsh", "dash", "fish", "ksh",
        "python", "python3", "python3.11", "python3.12", "python3.13", "py",
        "node", "deno", "bun", "tsx", "ts-node",
        "pwsh", "powershell", "ruby", "perl", "php", "lua", "Rscript"
    };

    private static readonly HashSet<string> MultiSubcommandClis = new(StringComparer.OrdinalIgnoreCase)
    {
        "dotnet", "git", "gh", "npm", "pnpm", "yarn", "npx", "bunx",
        "cargo", "go", "docker", "podman", "kubectl", "helm",
        "uv", "pip", "pip3", "poetry", "conda", "brew", "apt", "apt-get", "dnf",
        "systemctl", "journalctl", "winget", "az", "gcloud", "aws", "terraform", "make", "cmake"
    };

    private static readonly HashSet<string> DoubleSubcommandVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "run", "compose", "pr", "issue", "release", "workflow", "tool", "workload", "nuget", "sln", "package"
    };

    private static readonly HashSet<string> SetupCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "cd", "pushd", "popd", "export", "set", "unset", "umask", "mkdir", "sleep", "echo", "printf", "true", "pwd"
    };

    private static readonly HashSet<string> TrailingFilterCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "tail", "head", "tee", "cat", "grep", "egrep", "fgrep", "rg", "awk", "sed", "cut", "sort", "uniq", "wc", "tr", "jq", "less", "more"
    };

    private static readonly string[] ScriptExtensions =
    [
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".bat", ".cmd",
        ".py", ".js", ".mjs", ".cjs", ".ts", ".mts", ".rb", ".pl", ".php", ".lua", ".sql"
    ];

    /// <summary>提取简洁的脚本名或命令名。</summary>
    public static string ExtractTitle(string? rawCommand, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return "terminal";

        var normalized = CollapseLines(rawCommand);
        var segments = SplitTopLevelSegments(normalized);

        string? fallbackTitle = null;
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i].Trim();
            if (seg.Length == 0) continue;

            // 跳过独立的循环/分支头尾（如多行或分号切出的 `for i in ...`、`while true`、`done`、`fi`、`esac`）。
            var effective = UnwrapLoopBodyIfPresent(seg);
            if (IsControlHeaderOnly(effective))
                continue;

            var pipelineStages = SplitTopLevelPipes(effective);
            var primaryStage = ChoosePrimaryPipelineStage(pipelineStages);
            if (string.IsNullOrWhiteSpace(primaryStage))
                continue;

            var tokens = TokenizeShell(primaryStage);
            var title = ExtractFromTokens(tokens, out var isSetupOnly);
            if (string.IsNullOrWhiteSpace(title) && TryUnwrapAssignmentCommandSubstitution(primaryStage, out var substCmd))
            {
                var substPrimary = ChoosePrimaryPipelineStage(SplitTopLevelPipes(substCmd));
                if (!string.IsNullOrWhiteSpace(substPrimary))
                    title = ExtractFromTokens(TokenizeShell(substPrimary), out isSetupOnly);
            }
            if (string.IsNullOrWhiteSpace(title))
                continue;

            fallbackTitle ??= title;
            if (!isSetupOnly)
                return Clamp(title, maxLength);
        }

        return Clamp(fallbackTitle ?? "terminal", maxLength);
    }

    private static string? ExtractFromTokens(List<string> tokens, out bool isSetupOnly)
    {
        isSetupOnly = false;
        var idx = SkipEnvAndWrappers(tokens);
        if (idx >= tokens.Count)
            return null;

        var rawCmd = Unquote(tokens[idx]);
        if (string.IsNullOrWhiteSpace(rawCmd))
            return null;

        var exeName = ExtractFileName(rawCmd);
        if (string.IsNullOrWhiteSpace(exeName))
            return null;

        if (SetupCommands.Contains(exeName))
        {
            isSetupOnly = true;
            return exeName;
        }

        // 1) 直接执行脚本文件（如 ./release.sh、Scripts/build.py）
        if (LooksLikeScriptPath(rawCmd))
            return exeName;

        // 2) 通过解释器运行脚本（如 bash Scripts/build.sh、python3 -u eval.py）
        if (ScriptInterpreters.Contains(exeName))
        {
            var script = FindInterpreterScriptArg(tokens, idx + 1);
            if (!string.IsNullOrWhiteSpace(script))
                return script;

            // 解释器 -m module（如 python3 -m pytest）
            var module = FindPythonModuleArg(tokens, idx + 1);
            if (!string.IsNullOrWhiteSpace(module))
                return $"{exeName} -m {module}";

            return exeName;
        }

        // 3) dotnet <foo.dll> 直接运行托管程序集（如 dotnet Athena.UI.HeadlessTests.dll）
        if (exeName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var dllArg = FindDllArg(tokens, idx + 1);
            if (!string.IsNullOrWhiteSpace(dllArg))
                return Path.GetFileNameWithoutExtension(dllArg);
        }

        // 4) 多子命令 CLI（dotnet build、gh run view、npm run dev、git push 等）
        if (MultiSubcommandClis.Contains(exeName))
        {
            var sub1 = FindNextNonFlagWord(tokens, idx + 1, out var sub1Index);
            if (!string.IsNullOrWhiteSpace(sub1))
            {
                if (DoubleSubcommandVerbs.Contains(sub1))
                {
                    var sub2 = FindNextNonFlagWord(tokens, sub1Index + 1, out _);
                    if (!string.IsNullOrWhiteSpace(sub2) && !LooksLikePathOrNumber(sub2))
                        return $"{exeName} {sub1} {sub2}";
                }
                return $"{exeName} {sub1}";
            }
        }

        return exeName;
    }

    private static int SkipEnvAndWrappers(List<string> tokens)
    {
        var i = 0;
        while (i < tokens.Count)
        {
            var t = Unquote(tokens[i]);
            if (string.IsNullOrEmpty(t))
            {
                i++;
                continue;
            }

            // 跳过变量赋值前缀（如 TZ=UTC、ATHENA_HEADLESS_ONLY=glaux）
            if (IsEnvAssignment(t))
            {
                i++;
                continue;
            }

            // 跳过纯壳控制词（if/then/do/else/fi/done/{/(）
            if (t is "if" or "then" or "else" or "elif" or "fi" or "do" or "done" or "{" or "}" or "(" or ")" or "!")
            {
                i++;
                continue;
            }

            var baseName = ExtractFileName(t);
            if (PrefixWrappersTakingOneArg.Contains(baseName))
            {
                i++;
                while (i < tokens.Count && Unquote(tokens[i]).StartsWith('-'))
                    i++;
                if (i < tokens.Count) i++; // 跳过 duration 参数
                continue;
            }

            if (PrefixWrappers.Contains(baseName))
            {
                i++;
                while (i < tokens.Count)
                {
                    var next = Unquote(tokens[i]);
                    if (next.StartsWith('-') || IsEnvAssignment(next))
                    {
                        i++;
                        continue;
                    }
                    break;
                }
                continue;
            }

            break;
        }
        return i;
    }

    private static string? FindInterpreterScriptArg(List<string> tokens, int start)
    {
        for (var i = start; i < tokens.Count; i++)
        {
            var tok = Unquote(tokens[i]);
            if (string.IsNullOrEmpty(tok)) continue;
            if (tok is "-c" or "-e" or "-m" or "-Command" or "-EncodedCommand")
                return null;
            if (tok.StartsWith('-'))
                continue;
            if (LooksLikeScriptPath(tok) || tok.Contains('/') || tok.Contains('\\'))
                return ExtractFileName(tok);
            return null;
        }
        return null;
    }

    private static string? FindPythonModuleArg(List<string> tokens, int start)
    {
        for (var i = start; i < tokens.Count - 1; i++)
        {
            var tok = Unquote(tokens[i]);
            if (tok == "-m")
            {
                var mod = Unquote(tokens[i + 1]);
                if (!string.IsNullOrWhiteSpace(mod) && !mod.StartsWith('-'))
                    return mod;
            }
        }
        return null;
    }

    private static string? FindDllArg(List<string> tokens, int start)
    {
        for (var i = start; i < tokens.Count; i++)
        {
            var tok = Unquote(tokens[i]);
            if (tok.StartsWith('-')) continue;
            if (tok.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return ExtractFileName(tok);
            return null;
        }
        return null;
    }

    private static string? FindNextNonFlagWord(List<string> tokens, int start, out int foundIndex)
    {
        foundIndex = -1;
        for (var i = start; i < tokens.Count; i++)
        {
            var tok = Unquote(tokens[i]);
            if (string.IsNullOrWhiteSpace(tok)) continue;
            if (tok == "--") break;
            if (tok.StartsWith('-'))
            {
                // 跳过带值的短选项，例如 -p Foo / -c Release / --project Bar
                if ((tok is "-c" or "-f" or "-r" or "-o" or "-p" or "-C" or "--project" or "--configuration" or "--limit" or "--branch" or "--workflow")
                    && i + 1 < tokens.Count)
                {
                    i++;
                }
                continue;
            }
            if (tok.Contains('=')) continue;
            if (LooksLikeRedirection(tok)) continue;
            foundIndex = i;
            return tok;
        }
        return null;
    }

    private static string ChoosePrimaryPipelineStage(List<string> stages)
    {
        if (stages.Count == 0) return string.Empty;
        if (stages.Count == 1) return stages[0];

        // 优先取首个非尾部过滤器的阶段（如 `dotnet build ... | tail -25` → `dotnet build ...`）。
        foreach (var stage in stages)
        {
            var toks = TokenizeShell(stage);
            var idx = SkipEnvAndWrappers(toks);
            if (idx >= toks.Count) continue;
            var name = ExtractFileName(Unquote(toks[idx]));
            if (!TrailingFilterCommands.Contains(name))
                return stage;
        }
        return stages[0];
    }

    private static string UnwrapLoopBodyIfPresent(string segment)
    {
        var trimmed = segment.TrimStart();
        if (!trimmed.StartsWith("for ", StringComparison.Ordinal)
            && !trimmed.StartsWith("while ", StringComparison.Ordinal)
            && !trimmed.StartsWith("until ", StringComparison.Ordinal))
        {
            return segment;
        }

        var doIdx = trimmed.IndexOf("; do ", StringComparison.Ordinal);
        if (doIdx < 0) doIdx = trimmed.IndexOf(" do ", StringComparison.Ordinal);
        if (doIdx < 0) return segment;

        var body = trimmed[(doIdx + 4)..];
        var innerSegments = SplitTopLevelSegments(body);
        foreach (var inner in innerSegments)
        {
            var t = inner.Trim();
            if (t.Length == 0 || t.StartsWith("case ", StringComparison.Ordinal) || t is "done" or "esac")
                continue;
            // 识别 `s=$(gh run view ...)` 里的命令替换
            var substStart = t.IndexOf("$(", StringComparison.Ordinal);
            if (substStart >= 0)
            {
                var substEnd = FindMatchingParen(t, substStart + 1);
                if (substEnd > substStart + 2)
                {
                    var innerSubst = t[(substStart + 2)..substEnd].Trim();
                    var substToks = TokenizeShell(innerSubst);
                    var sIdx = SkipEnvAndWrappers(substToks);
                    if (sIdx < substToks.Count && !SetupCommands.Contains(ExtractFileName(Unquote(substToks[sIdx]))))
                        return innerSubst;
                }
            }
            var toks = TokenizeShell(t);
            var idx = SkipEnvAndWrappers(toks);
            if (idx < toks.Count && !SetupCommands.Contains(ExtractFileName(Unquote(toks[idx]))))
                return t;
        }
        return segment;
    }

    private static bool IsControlHeaderOnly(string segment)
    {
        var t = segment.Trim();
        return t.StartsWith("for ", StringComparison.Ordinal)
               || t.StartsWith("while ", StringComparison.Ordinal)
               || t.StartsWith("until ", StringComparison.Ordinal)
               || t.StartsWith("case ", StringComparison.Ordinal)
               || t is "do" or "done" or "then" or "else" or "fi" or "esac" or "{" or "}";
    }

    private static bool TryUnwrapAssignmentCommandSubstitution(string segment, out string innerCommand)
    {
        innerCommand = string.Empty;
        var substStart = segment.IndexOf("$(", StringComparison.Ordinal);
        if (substStart < 0) return false;
        var substEnd = FindMatchingParen(segment, substStart + 1);
        if (substEnd <= substStart + 2) return false;
        innerCommand = segment[(substStart + 2)..substEnd].Trim();
        return innerCommand.Length > 0;
    }

    private static int FindMatchingParen(string text, int openParenIndex)
    {
        var depth = 0;
        for (var i = openParenIndex; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static string CollapseLines(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (sb.Length > 0) sb.Append("; ");
            sb.Append(line);
        }
        return sb.ToString();
    }

    private static List<string> SplitTopLevelSegments(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var parenDepth = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '\\' && !inSingle && i + 1 < input.Length)
            {
                current.Append(ch).Append(input[++i]);
                continue;
            }
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; current.Append(ch); continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; current.Append(ch); continue; }
            if (!inSingle && !inDouble)
            {
                if (ch == '(') { parenDepth++; current.Append(ch); continue; }
                if (ch == ')' && parenDepth > 0) { parenDepth--; current.Append(ch); continue; }
                if (parenDepth == 0)
                {
                    if (ch == ';')
                    {
                        Flush(result, current);
                        continue;
                    }
                    if ((ch == '&' || ch == '|') && i + 1 < input.Length && input[i + 1] == ch)
                    {
                        Flush(result, current);
                        i++;
                        continue;
                    }
                }
            }
            current.Append(ch);
        }
        Flush(result, current);
        return result;
    }

    private static List<string> SplitTopLevelPipes(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var parenDepth = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '\\' && !inSingle && i + 1 < input.Length)
            {
                current.Append(ch).Append(input[++i]);
                continue;
            }
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; current.Append(ch); continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; current.Append(ch); continue; }
            if (!inSingle && !inDouble)
            {
                if (ch == '(') { parenDepth++; current.Append(ch); continue; }
                if (ch == ')' && parenDepth > 0) { parenDepth--; current.Append(ch); continue; }
                if (parenDepth == 0 && ch == '|' && (i + 1 >= input.Length || input[i + 1] != '|'))
                {
                    Flush(result, current);
                    continue;
                }
            }
            current.Append(ch);
        }
        Flush(result, current);
        return result;
    }

    private static List<string> TokenizeShell(string input)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var parenDepth = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '\\' && !inSingle && i + 1 < input.Length)
            {
                cur.Append(input[++i]);
                continue;
            }
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; cur.Append(ch); continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; cur.Append(ch); continue; }
            if (!inSingle && !inDouble)
            {
                if (ch == '(') { parenDepth++; cur.Append(ch); continue; }
                if (ch == ')' && parenDepth > 0) { parenDepth--; cur.Append(ch); continue; }
                if (parenDepth == 0 && char.IsWhiteSpace(ch))
                {
                    Flush(tokens, cur);
                    continue;
                }
            }
            cur.Append(ch);
        }
        Flush(tokens, cur);
        return tokens;
    }

    private static void Flush(List<string> list, StringBuilder sb)
    {
        if (sb.Length == 0) return;
        var s = sb.ToString().Trim();
        sb.Clear();
        if (s.Length > 0) list.Add(s);
    }

    private static string Unquote(string token)
    {
        if (token.Length >= 2 && ((token[0] == '\'' && token[^1] == '\'') || (token[0] == '"' && token[^1] == '"')))
            return token[1..^1];
        return token;
    }

    private static bool IsEnvAssignment(string token)
    {
        var eq = token.IndexOf('=');
        if (eq <= 0) return false;
        if (!char.IsLetter(token[0]) && token[0] != '_') return false;
        for (var i = 1; i < eq; i++)
        {
            if (!char.IsLetterOrDigit(token[i]) && token[i] != '_')
                return false;
        }
        return true;
    }

    private static bool LooksLikeScriptPath(string token)
    {
        foreach (var ext in ScriptExtensions)
        {
            if (token.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool LooksLikePathOrNumber(string token)
    {
        if (token.Contains('/') || token.Contains('\\') || token.Contains('.')) return true;
        return token.All(char.IsDigit);
    }

    private static bool LooksLikeRedirection(string token)
        => token.Contains('>') || token.Contains('<');

    private static string ExtractFileName(string pathOrCmd)
    {
        var trimmed = pathOrCmd.TrimEnd('/', '\\');
        var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        return slash >= 0 && slash + 1 < trimmed.Length ? trimmed[(slash + 1)..] : trimmed;
    }

    private static string Clamp(string value, int maxLength)
    {
        var clean = value.Trim();
        if (maxLength <= 3 || clean.Length <= maxLength) return clean;
        return clean[..(maxLength - 1)].TrimEnd() + "…";
    }
}
