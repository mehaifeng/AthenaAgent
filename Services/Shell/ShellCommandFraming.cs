using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Athena.UI.Services.Shell;

/// <summary>持久 PTY 会话支持的 Shell 方言。</summary>
public enum AgentShellDialect
{
    Posix,
    PowerShell
}

/// <summary>
/// 持久 PTY 命令装帧与流式哨兵解析器（纯托管、无 OS 进程依赖，可在 Linux 上同时验证 POSIX 与 PowerShell 语法）。
/// 所有哨兵在写入 PTY 的源命令中均使用拆分字面量拼接，防止 PTY 回显或 Windows ConPTY 初始回显误触发哨兵。
/// </summary>
public static class ShellCommandFraming
{
    private const string ReadyPrefix = "__ATHENA_R_";
    private const string StartPrefix = "__ATHENA_S_";
    private const string EndPrefix = "__ATHENA_E_";
    private const int PosixCanonicalSafeLineBytes = 3072;

    // 仅在哨兵行匹配时剥离 ANSI CSI/OSC 控制序列，避免 ConPTY 光标码或工具残余颜色码干扰哨兵识别。
    private static readonly Regex AnsiEscapeRegex = new(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static string NewNonce() => Guid.NewGuid().ToString("N");

    public static string QuotePosix(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0'))
            throw new ArgumentException("Shell argument cannot contain NUL characters.", nameof(value));
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    public static string QuotePowerShell(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0'))
            throw new ArgumentException("Shell argument cannot contain NUL characters.", nameof(value));
        return "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    /// <summary>构造会话初始化命令：禁用提示符、分页器与回显，并回报初始真实工作目录。</summary>
    public static string BuildInitCommand(AgentShellDialect dialect, string readyNonce)
    {
        ValidateNonce(readyNonce);
        return dialect switch
        {
            AgentShellDialect.Posix =>
                "export TERM=dumb PAGER=cat GIT_PAGER=cat NO_COLOR=1 CLICOLOR=0; " +
                "unset PROMPT_COMMAND; PS1=''; PS2=''; PS3=''; PS4=''; " +
                "unsetopt zle prompt_cr prompt_sp 2>/dev/null || true; " +
                "stty -echo 2>/dev/null || true; " +
                $"printf '\\n%s%s__:%s__\\n' '{ReadyPrefix}' '{readyNonce}' \"$(pwd -P | base64 2>/dev/null | tr -d '\\r\\n')\"\n",

            AgentShellDialect.PowerShell =>
                "$ProgressPreference='SilentlyContinue'; " +
                "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
                "$env:TERM='dumb'; $env:PAGER='cat'; $env:GIT_PAGER='cat'; $env:NO_COLOR='1'; " +
                "function global:prompt { '' }; " +
                "$__athena_p=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((Get-Location).ProviderPath)); " +
                $"Write-Output (\"`n\" + '{ReadyPrefix}' + '{readyNonce}' + '__:' + $__athena_p + '__')\r\n",

            _ => throw new ArgumentOutOfRangeException(nameof(dialect))
        };
    }

    /// <summary>
    /// 构造带 128-bit 随机 nonce 起止哨兵的命令帧。
    /// 在 POSIX 下使用 <c>if ...; then ...; fi</c> 保持当前 shell 作用域（不派生 subshell，
    /// 使 <c>cd</c>/<c>export</c> 持久生效）同时免疫 <c>set -e</c> 意外退出；
    /// 超过 canonical PTY 单行安全阈值时自动折行 heredoc base64 以绕开 Linux MAX_CANON=4096 截断。
    /// </summary>
    public static string BuildFramedCommand(
        AgentShellDialect dialect,
        string nonce,
        string command,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null)
    {
        ValidateNonce(nonce);
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Command is required.", nameof(command));
        if (command.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("Command cannot contain NUL or newline characters.", nameof(command));
        ArgumentNullException.ThrowIfNull(arguments);

        return dialect switch
        {
            AgentShellDialect.Posix => BuildPosixFrame(nonce, command.Trim(), arguments, workingDirectory),
            AgentShellDialect.PowerShell => BuildPowerShellFrame(nonce, command.Trim(), arguments, workingDirectory),
            _ => throw new ArgumentOutOfRangeException(nameof(dialect))
        };
    }

    private static string BuildPosixFrame(
        string nonce,
        string command,
        IReadOnlyList<string> arguments,
        string? workingDirectory)
    {
        var inv = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            inv.Append("cd -- ").Append(QuotePosix(workingDirectory.Trim())).Append(" && ");
        }
        inv.Append(QuotePosix(command));
        foreach (var arg in arguments)
        {
            inv.Append(' ').Append(QuotePosix(arg ?? string.Empty));
        }

        var script =
            $"printf '\\n%s%s__\\n' '{StartPrefix}' '{nonce}'; " +
            $"if {inv}; then __athena_ec=0; else __athena_ec=$?; fi; " +
            $"printf '\\n%s%s__:%d:%s__\\n' '{EndPrefix}' '{nonce}' \"$__athena_ec\" \"$(pwd -P | base64 2>/dev/null | tr -d '\\r\\n')\"\n";

        if (Encoding.UTF8.GetByteCount(script) <= PosixCanonicalSafeLineBytes)
            return script;

        // 超过 Linux PTY 规范模式 4096 字节行上限时，用按 76 列折行的 base64 heredoc 在当前 shell 中执行。
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
        var marker = $"__ATHENA_EOF_{nonce}__";
        var sb = new StringBuilder(b64.Length + 160);
        sb.Append("eval \"$(base64 -d <<'").Append(marker).Append("'\n");
        for (var i = 0; i < b64.Length; i += 76)
        {
            sb.Append(b64, i, Math.Min(76, b64.Length - i)).Append('\n');
        }
        sb.Append(marker).Append('\n').Append(")\"\n");
        return sb.ToString();
    }

    private static string BuildPowerShellFrame(
        string nonce,
        string command,
        IReadOnlyList<string> arguments,
        string? workingDirectory)
    {
        var inv = new StringBuilder();
        inv.Append("& ").Append(QuotePowerShell(command));
        foreach (var arg in arguments)
        {
            inv.Append(' ').Append(QuotePowerShell(arg ?? string.Empty));
        }

        var body = !string.IsNullOrWhiteSpace(workingDirectory)
            ? $"$global:LASTEXITCODE=0; Set-Location -LiteralPath {QuotePowerShell(workingDirectory.Trim())}; if ($?) {{ {inv}; $__athena_ok=$? }} else {{ $__athena_ok=$false }}"
            : $"$global:LASTEXITCODE=0; {inv}; $__athena_ok=$?";

        return
            $"Write-Output (\"`n\" + '{StartPrefix}' + '{nonce}' + '__'); " +
            $"{body}; " +
            "if ($null -ne $global:LASTEXITCODE -and $global:LASTEXITCODE -ne 0) { $__athena_ec=[int]$global:LASTEXITCODE } " +
            "elseif ($__athena_ok) { $__athena_ec=0 } else { $__athena_ec=1 }; " +
            "$__athena_pwd=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((Get-Location).ProviderPath)); " +
            $"Write-Output (\"`n\" + '{EndPrefix}' + '{nonce}' + '__:' + $__athena_ec + ':' + $__athena_pwd + '__')\r\n";
    }

    /// <summary>从初始化缓冲区尝试匹配就绪哨兵行并解码真实 cwd。</summary>
    public static bool TryParseReadySentinel(string normalizedText, string readyNonce, out string? workingDirectory)
    {
        workingDirectory = null;
        if (string.IsNullOrEmpty(normalizedText)) return false;
        var prefix = $"{ReadyPrefix}{readyNonce}__:";
        var lines = normalizedText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        // 最后一行可能尚未收到换行，因此只扫描已完整结束的行（0 .. Length-2）。
        for (var i = 0; i < lines.Length - 1; i++)
        {
            var clean = StripAnsi(lines[i]).Trim();
            if (!clean.StartsWith(prefix, StringComparison.Ordinal) || !clean.EndsWith("__", StringComparison.Ordinal))
                continue;
            var payload = clean[prefix.Length..^2];
            workingDirectory = TryDecodeBase64Utf8(payload);
            return true;
        }
        return false;
    }

    internal static bool TryParseEndSentinelLine(string rawLine, string nonce, out int exitCode, out string? workingDirectory)
    {
        exitCode = 0;
        workingDirectory = null;
        var prefix = $"{EndPrefix}{nonce}__:";
        var clean = StripAnsi(rawLine).Trim();
        if (!clean.StartsWith(prefix, StringComparison.Ordinal) || !clean.EndsWith("__", StringComparison.Ordinal))
            return false;

        var body = clean[prefix.Length..^2];
        var colon = body.IndexOf(':');
        if (colon <= 0) return false;

        var ecText = body[..colon];
        if (!int.TryParse(ecText, NumberStyles.Integer, CultureInfo.InvariantCulture, out exitCode))
            return false;

        workingDirectory = TryDecodeBase64Utf8(body[(colon + 1)..]);
        return true;
    }

    internal static bool IsStartSentinelLine(string rawLine, string nonce)
    {
        var expected = $"{StartPrefix}{nonce}__";
        return string.Equals(StripAnsi(rawLine).Trim(), expected, StringComparison.Ordinal);
    }

    internal static string StripAnsi(string text)
        => text.IndexOf('\x1B') >= 0 ? AnsiEscapeRegex.Replace(text, string.Empty) : text;

    private static string? TryDecodeBase64Utf8(string b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(b64.Trim());
            var decoded = Encoding.UTF8.GetString(bytes).TrimEnd('\r', '\n');
            return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static void ValidateNonce(string nonce)
    {
        if (string.IsNullOrWhiteSpace(nonce) || nonce.Length < 8)
            throw new ArgumentException("Nonce must be at least 8 characters.", nameof(nonce));
        foreach (var ch in nonce)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
                throw new ArgumentException("Nonce must be ASCII alphanumeric.", nameof(nonce));
        }
    }
}

/// <summary>
/// 单条命令帧的流式状态机解析器：
/// - 抗任意分片（含 1 字节分片与跨片 <c>\r\n</c>）；
/// - 免疫命令 stdout 中伪造的不同 nonce 或非独占行哨兵；
/// - 精确剥离起止哨兵与哨兵前 1 个合成换行，不丢失/多加命令自身末尾换行；
/// - 捕获体有界（默认 256 KiB 尾部环形截断），支持增量回调供后台任务流式输出。
/// </summary>
public sealed class ShellFrameParser
{
    public const int DefaultMaxCaptureChars = 256 * 1024;

    private readonly string _nonce;
    private readonly int _maxCaptureChars;
    private readonly StringBuilder _pendingLine = new();
    private readonly StringBuilder _captured = new();
    private Action<string>? _onBodyChunk;
    private bool _started;
    private bool _completed;
    private bool _pendingCr;
    private bool _hasDeferredNewline;

    public ShellFrameParser(string nonce, int maxCaptureChars = DefaultMaxCaptureChars, Action<string>? onBodyChunk = null)
    {
        _nonce = nonce;
        _maxCaptureChars = Math.Max(1024, maxCaptureChars);
        _onBodyChunk = onBodyChunk;
    }

    public bool IsStarted => _started;
    public bool IsCompleted => _completed;
    public int ExitCode { get; private set; }
    public string? WorkingDirectory { get; private set; }
    public bool OutputTruncated { get; private set; }

    /// <summary>在命令中途转入后台托管时挂载增量输出回调。</summary>
    public void AttachBodySink(Action<string>? onBodyChunk) => _onBodyChunk = onBodyChunk;

    /// <summary>喂入已解码的 UTF-8 文本分片；若本分片触发结束哨兵返回 true。</summary>
    public bool Feed(string chunk)
    {
        if (_completed || string.IsNullOrEmpty(chunk)) return _completed;

        for (var i = 0; i < chunk.Length; i++)
        {
            var ch = chunk[i];
            if (_pendingCr)
            {
                _pendingCr = false;
                if (ch == '\n')
                {
                    if (CompleteLine()) return true;
                    continue;
                }
                // 孤立 \r 视为行内覆盖前导字符，直接推进或保留。
                _pendingLine.Append('\r');
            }

            if (ch == '\r')
            {
                _pendingCr = true;
                continue;
            }

            if (ch == '\n')
            {
                if (CompleteLine()) return true;
                continue;
            }

            _pendingLine.Append(ch);
        }

        return _completed;
    }

    /// <summary>返回目前为止捕获的输出（未完成时包含尚无换行的交互式提示行，自动屏蔽哨兵前缀）。</summary>
    public string GetCurrentOutput()
    {
        if (_completed || !_started) return _captured.ToString();

        var partial = _pendingLine.ToString();
        if (partial.Contains($"__ATHENA_E_{_nonce}", StringComparison.Ordinal))
            partial = string.Empty;

        if (!_hasDeferredNewline && partial.Length == 0)
            return _captured.ToString();

        var sb = new StringBuilder(_captured.Length + partial.Length + 1);
        sb.Append(_captured);
        if (_hasDeferredNewline) sb.Append('\n');
        sb.Append(partial);
        return sb.ToString();
    }

    /// <summary>把尚未换行的交互提示行（如 password/y/N prompt）推送给后台任务输出槽。</summary>
    public void FlushPartialLineToSink()
    {
        if (_completed || !_started || _onBodyChunk == null || _pendingLine.Length == 0) return;
        var partial = _pendingLine.ToString();
        if (partial.Contains("__ATHENA_E_", StringComparison.Ordinal)) return;
        if (_hasDeferredNewline)
        {
            AppendBody("\n");
            _hasDeferredNewline = false;
        }
        AppendBody(partial);
        _pendingLine.Clear();
    }

    private bool CompleteLine()
    {
        var line = _pendingLine.ToString();
        _pendingLine.Clear();

        if (!_started)
        {
            if (ShellCommandFraming.IsStartSentinelLine(line, _nonce))
                _started = true;
            return false;
        }

        if (ShellCommandFraming.TryParseEndSentinelLine(line, _nonce, out var ec, out var cwd))
        {
            ExitCode = ec;
            WorkingDirectory = cwd;
            _completed = true;
            _hasDeferredNewline = false; // 丢弃结束哨兵前 1 个合成换行。
            return true;
        }

        if (_hasDeferredNewline)
            AppendBody("\n");
        if (line.Length > 0)
            AppendBody(line);
        _hasDeferredNewline = true;
        return false;
    }

    private void AppendBody(string text)
    {
        if (text.Length == 0) return;
        _captured.Append(text);
        if (_captured.Length > _maxCaptureChars)
        {
            var excess = _captured.Length - _maxCaptureChars;
            _captured.Remove(0, excess);
            OutputTruncated = true;
        }
        _onBodyChunk?.Invoke(text);
    }
}
