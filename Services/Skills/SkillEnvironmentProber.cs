using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Skills;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;

namespace Athena.UI.Services.Skills;

/// <summary>
/// 严格只读的本机环境探测后端抽象（支持在单元测试中完全 Mock）。
/// 红线：环境变量只返回是否存在，绝不读取或透出明文值；文件仅判定存在性。
/// </summary>
public interface ISkillEnvironmentProbeBackend
{
    string CurrentOs { get; } // "windows" | "macos" | "linux"
    string? FindExecutableOnPath(string binaryName);
    bool IsEnvironmentVariableSet(string variableName);
    bool UserHomeFileExists(string relativePath);
    Task<(int ExitCode, string Output)> RunWhitelistedProbeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken);
    (bool Configured, bool Enabled, bool Connected) CheckMcpServerStatus(string serverName);
}

public sealed class LocalSkillEnvironmentProbeBackend : ISkillEnvironmentProbeBackend
{
    private readonly ICliService? _cliService;
    private readonly IConfigService? _configService;
    private readonly IMcpToolHost? _mcpToolHost;

    public LocalSkillEnvironmentProbeBackend(
        ICliService? cliService = null,
        IConfigService? configService = null,
        IMcpToolHost? mcpToolHost = null)
    {
        _cliService = cliService;
        _configService = configService;
        _mcpToolHost = mcpToolHost;
    }

    public string CurrentOs => OperatingSystem.IsWindows()
        ? "windows"
        : OperatingSystem.IsMacOS() ? "macos" : "linux";

    public string? FindExecutableOnPath(string binaryName)
    {
        if (string.IsNullOrWhiteSpace(binaryName)) return null;
        var clean = binaryName.Trim();
        if (clean.IndexOfAny(['/', '\\', ':', '\0']) >= 0) return null;

        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var searchDirs = pathValue
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (OperatingSystem.IsMacOS())
        {
            foreach (var extra in new[] { "/opt/homebrew/bin", "/usr/local/bin" })
            {
                if (!searchDirs.Contains(extra, StringComparer.OrdinalIgnoreCase))
                    searchDirs.Add(extra);
            }
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();

        foreach (var dir in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var direct = Path.Combine(dir, clean);
                if (File.Exists(direct)) return direct;

                if (OperatingSystem.IsWindows() && !Path.HasExtension(clean))
                {
                    foreach (var ext in extensions)
                    {
                        var candidate = Path.Combine(dir, clean + ext);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
            catch
            {
                // 忽略无效或无权限的 PATH 项
            }
        }

        return null;
    }

    public bool IsEnvironmentVariableSet(string variableName)
    {
        if (string.IsNullOrWhiteSpace(variableName)) return false;
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variableName.Trim()));
    }

    public bool UserHomeFileExists(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) return false;
            var full = Path.GetFullPath(Path.Combine(home, relativePath));
            var rootPrefix = Path.GetFullPath(home).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (!full.StartsWith(rootPrefix, comparison)) return false;
            return File.Exists(full);
        }
        catch
        {
            return false;
        }
    }

    public async Task<(int ExitCode, string Output)> RunWhitelistedProbeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        if (_cliService == null) return (-1, string.Empty);
        try
        {
            var result = await _cliService.ExecuteAsync(
                executablePath,
                arguments,
                workingDirectory: null,
                environmentVariables: null,
                waitForExit: true,
                timeoutSeconds: 2,
                ct: cancellationToken).ConfigureAwait(false);
            var text = string.IsNullOrWhiteSpace(result.StandardOutput) ? result.StandardError : result.StandardOutput;
            return (result.ExitCode, text ?? string.Empty);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }

    public (bool Configured, bool Enabled, bool Connected) CheckMcpServerStatus(string serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName)) return (false, false, false);
        var target = serverName.Trim();

        var configured = false;
        var enabled = false;
        var config = _configService?.Load();
        if (config?.McpServers != null)
        {
            var server = config.McpServers.FirstOrDefault(s =>
                string.Equals(s.Name, target, StringComparison.OrdinalIgnoreCase)
                || s.Name.Contains(target, StringComparison.OrdinalIgnoreCase));
            if (server != null)
            {
                configured = true;
                enabled = server.Enabled;
            }
        }

        var connected = false;
        if (_mcpToolHost != null)
        {
            var tools = _mcpToolHost.ListTools();
            connected = tools.Any(t =>
                string.Equals(t.Server, target, StringComparison.OrdinalIgnoreCase)
                || t.Server.Contains(target, StringComparison.OrdinalIgnoreCase));
            if (connected)
            {
                configured = true;
                enabled = true;
            }
        }

        return (configured, enabled, connected);
    }
}

/// <summary>
/// 根据快速模型提取出的结构化需求，在本机执行严格只读探针并计算可用性总状态。
/// </summary>
public sealed partial class SkillEnvironmentProber
{
    private static readonly HashSet<string> VersionProbeWhitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        "python", "python3", "node", "npm", "npx", "pnpm", "yarn", "bun", "deno",
        "git", "gh", "docker", "ffmpeg", "ffprobe", "pandoc", "uv", "dotnet",
        "go", "cargo", "rustc", "jq", "curl", "rg", "ruby", "java",
        "kubectl", "terraform", "aws", "gcloud", "az", "pwsh", "bash",
        "libreoffice", "soffice", "gs", "tesseract", "magick"
    };

    private readonly ISkillEnvironmentProbeBackend _backend;

    public SkillEnvironmentProber(ISkillEnvironmentProbeBackend backend)
    {
        _backend = backend;
    }

    public async Task<SkillUsabilityReport> ProbeAsync(
        SkillUsabilityReport report,
        CancellationToken cancellationToken = default)
    {
        var result = report.Clone();

        // 1. OS 兼容性
        if (result.SupportedOs.Count == 0)
        {
            result.CurrentOsCompatible = true;
        }
        else
        {
            var normalized = result.SupportedOs
                .Select(NormalizeOsName)
                .Where(os => !string.IsNullOrEmpty(os))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            result.SupportedOs = normalized;
            result.CurrentOsCompatible = normalized.Count == 0
                || normalized.Contains(_backend.CurrentOs, StringComparer.OrdinalIgnoreCase);
        }

        var confirmedSet = new HashSet<string>(result.ConfirmedItemKeys ?? new(), StringComparer.OrdinalIgnoreCase);

        // 2. 软件 / CLI 依赖探测
        foreach (var dep in result.SoftwareDependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ProbeSoftwareAsync(dep, cancellationToken).ConfigureAwait(false);
            dep.UserConfirmed = false;
            if (dep.Status == SkillRequirementStatus.NeedsConfirmation
                && confirmedSet.Contains(SkillUsabilityReport.MakeSoftwareKey(dep.Name)))
            {
                dep.UserConfirmed = true;
                dep.Status = SkillRequirementStatus.Satisfied;
            }
        }

        // 3. 环境变量与登录凭证探测（严格只检存在性，绝不读/显明文）
        foreach (var cred in result.Credentials)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ProbeCredentialAsync(cred, cancellationToken).ConfigureAwait(false);
            cred.UserConfirmed = false;
            if (cred.Status == SkillRequirementStatus.NeedsConfirmation
                && confirmedSet.Contains(SkillUsabilityReport.MakeCredentialKey(cred.Name)))
            {
                cred.UserConfirmed = true;
                cred.Status = SkillRequirementStatus.Satisfied;
            }
        }

        // 4. Athena 能力 / MCP 探测
        foreach (var cap in result.Capabilities)
        {
            ProbeCapability(cap);
            cap.UserConfirmed = false;
            if (cap.Status == SkillRequirementStatus.NeedsConfirmation
                && confirmedSet.Contains(SkillUsabilityReport.MakeCapabilityKey(cap.Name)))
            {
                cap.UserConfirmed = true;
                cap.Status = SkillRequirementStatus.Satisfied;
            }
        }

        result.OverallStatus = ComputeOverallStatus(result);
        return result;
    }

    private async Task ProbeSoftwareAsync(SkillSoftwareRequirement dep, CancellationToken ct)
    {
        dep.DetectedPath = null;
        dep.DetectedVersion = null;

        if (dep.BinaryNames.Count == 0)
        {
            dep.Status = SkillRequirementStatus.NeedsConfirmation;
            return;
        }

        string? foundBinary = null;
        string? foundPath = null;
        foreach (var bin in dep.BinaryNames)
        {
            if (string.IsNullOrWhiteSpace(bin)) continue;
            var path = _backend.FindExecutableOnPath(bin);
            if (!string.IsNullOrEmpty(path))
            {
                foundBinary = bin.Trim();
                foundPath = path;
                break;
            }
        }

        if (foundPath == null || foundBinary == null)
        {
            dep.Status = SkillRequirementStatus.Missing;
            return;
        }

        dep.DetectedPath = foundPath;

        if (!string.IsNullOrWhiteSpace(dep.MinVersion) && VersionProbeWhitelist.Contains(foundBinary))
        {
            var versionArgs = GetVersionArguments(foundBinary);
            var (exitCode, output) = await _backend.RunWhitelistedProbeAsync(foundPath, versionArgs, ct).ConfigureAwait(false);
            if (exitCode == 0 && TryExtractVersion(output, out var detected))
            {
                dep.DetectedVersion = detected;
                if (CompareVersion(detected, dep.MinVersion) < 0)
                {
                    dep.Status = SkillRequirementStatus.Missing;
                    return;
                }
            }
        }

        dep.Status = SkillRequirementStatus.Satisfied;
    }

    private async Task ProbeCredentialAsync(SkillCredentialRequirement cred, CancellationToken ct)
    {
        // 先查显式环境变量（任一配置即视为环境变量满足）
        if (cred.EnvVars.Count > 0)
        {
            foreach (var envVar in cred.EnvVars)
            {
                if (_backend.IsEnvironmentVariableSet(envVar))
                {
                    cred.Status = SkillRequirementStatus.Satisfied;
                    return;
                }
            }
        }

        // 再查白名单只读 CLI 登录态
        var cli = cred.CliTool?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(cli))
        {
            if (cli == "gh")
            {
                var ghPath = _backend.FindExecutableOnPath("gh");
                if (string.IsNullOrEmpty(ghPath))
                {
                    cred.Status = SkillRequirementStatus.Missing;
                    return;
                }
                var (exitCode, _) = await _backend.RunWhitelistedProbeAsync(ghPath, ["auth", "status"], ct).ConfigureAwait(false);
                cred.Status = exitCode == 0 ? SkillRequirementStatus.Satisfied : SkillRequirementStatus.Missing;
                return;
            }
            if (cli == "aws")
            {
                var hasAws = _backend.IsEnvironmentVariableSet("AWS_ACCESS_KEY_ID")
                    || _backend.IsEnvironmentVariableSet("AWS_PROFILE")
                    || _backend.UserHomeFileExists(Path.Combine(".aws", "credentials"));
                cred.Status = hasAws ? SkillRequirementStatus.Satisfied : SkillRequirementStatus.Missing;
                return;
            }
            if (cli == "gcloud")
            {
                var hasGcloud = _backend.IsEnvironmentVariableSet("CLOUDSDK_AUTH_ACCESS_TOKEN")
                    || _backend.UserHomeFileExists(Path.Combine(".config", "gcloud", "credentials.db"));
                cred.Status = hasGcloud ? SkillRequirementStatus.Satisfied : SkillRequirementStatus.Missing;
                return;
            }
        }

        // 明确列出环境变量但全部未配置 → Missing；其余账号/浏览器登录/未具名 API Key → 诚实标为 NeedsConfirmation
        if (cred.EnvVars.Count > 0)
        {
            cred.Status = SkillRequirementStatus.Missing;
        }
        else
        {
            cred.Status = SkillRequirementStatus.NeedsConfirmation;
        }
    }

    private void ProbeCapability(SkillCapabilityRequirement cap)
    {
        var kind = (cap.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (kind == "mcp_server")
        {
            var (_, _, connected) = _backend.CheckMcpServerStatus(cap.Name);
            cap.Status = connected ? SkillRequirementStatus.Satisfied : SkillRequirementStatus.Missing;
            return;
        }

        if (kind == "external_client_specific")
        {
            cap.Status = cap.Required ? SkillRequirementStatus.Unsupported : SkillRequirementStatus.NeedsConfirmation;
            return;
        }

        if (kind == "builtin_tool")
        {
            cap.Status = SkillRequirementStatus.Satisfied;
            return;
        }

        cap.Status = SkillRequirementStatus.NeedsConfirmation;
    }

    public static SkillUsabilityStatus ComputeOverallStatus(SkillUsabilityReport report)
    {
        if (report.OverallStatus == SkillUsabilityStatus.CheckFailed && !string.IsNullOrWhiteSpace(report.ErrorMessage))
            return SkillUsabilityStatus.CheckFailed;

        if (!report.CurrentOsCompatible
            || report.Capabilities.Any(c => c.Required && c.Status == SkillRequirementStatus.Unsupported))
        {
            return SkillUsabilityStatus.Incompatible;
        }

        var hasRequiredMissing =
            report.SoftwareDependencies.Any(s => s.Required && s.Status == SkillRequirementStatus.Missing)
            || report.Credentials.Any(c => c.Required && c.Status == SkillRequirementStatus.Missing)
            || report.Capabilities.Any(c => c.Required && c.Status == SkillRequirementStatus.Missing);

        if (hasRequiredMissing)
            return SkillUsabilityStatus.MissingRequirements;

        var hasNeedsConfirmation =
            report.SoftwareDependencies.Any(s => s.Status is SkillRequirementStatus.NeedsConfirmation or SkillRequirementStatus.Missing)
            || report.Credentials.Any(c => c.Status is SkillRequirementStatus.NeedsConfirmation or SkillRequirementStatus.Missing)
            || report.Capabilities.Any(c => c.Status is SkillRequirementStatus.NeedsConfirmation or SkillRequirementStatus.Missing or SkillRequirementStatus.Unsupported);

        return hasNeedsConfirmation ? SkillUsabilityStatus.NeedsConfirmation : SkillUsabilityStatus.Ready;
    }

    private static string NormalizeOsName(string value)
    {
        var lower = (value ?? string.Empty).Trim().ToLowerInvariant();
        return lower switch
        {
            "win" or "win32" or "windows" => "windows",
            "mac" or "macos" or "osx" or "darwin" => "macos",
            "linux" or "ubuntu" or "debian" or "fedora" => "linux",
            _ => string.Empty
        };
    }

    private static IReadOnlyList<string> GetVersionArguments(string binary)
        => binary.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase)
           || binary.Equals("ffprobe", StringComparison.OrdinalIgnoreCase)
           || binary.Equals("java", StringComparison.OrdinalIgnoreCase)
            ? ["-version"]
            : binary.Equals("go", StringComparison.OrdinalIgnoreCase)
                ? ["version"]
                : ["--version"];

    internal static bool TryExtractVersion(string output, out string version)
    {
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(output)) return false;
        var match = SemverRegex().Match(output);
        if (!match.Success) return false;
        version = match.Value;
        return true;
    }

    internal static int CompareVersion(string left, string right)
    {
        var l = ParseVersionParts(left);
        var r = ParseVersionParts(right);
        var max = Math.Max(l.Length, r.Length);
        for (var i = 0; i < max; i++)
        {
            var lv = i < l.Length ? l[i] : 0;
            var rv = i < r.Length ? r[i] : 0;
            if (lv != rv) return lv.CompareTo(rv);
        }
        return 0;
    }

    private static int[] ParseVersionParts(string version)
    {
        var match = SemverRegex().Match(version ?? string.Empty);
        if (!match.Success) return [0];
        return match.Value
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .ToArray();
    }

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+)?")]
    private static partial Regex SemverRegex();
}
