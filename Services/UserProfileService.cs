using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services;

/// <summary>
/// 个人画像单文件服务实现：维护 <c>AthenaData/KnowledgeBase/UserProfile.md</c>。
/// 与工作区知识文件采用相同的安全截断、压缩护栏与原子写盘范式。
/// </summary>
public sealed class UserProfileService : IUserProfileService
{
    public const string ProfileFileName = "UserProfile.md";

    private const string DefaultTemplate = """
        # User Profile (Living Persona & Preferences)

        <!-- Maintained collaboratively by the user and AthenaAgent (Peripatos reflection & live learning). Edit freely. -->

        ## Personality & Communication Style

        ## Working Habits & Decision Principles

        ## Preferences, Domains & Tooling

        ## Ongoing Goals & Long-Term Context
        """;

    private readonly IPlatformPathService _paths;
    private readonly IConfigService _configService;
    private readonly IWorkspaceKnowledgeCompressor? _compressor;
    private readonly ILogger _logger;

    public string ProfileFilePath { get; }

    public UserProfileService(
        IPlatformPathService paths,
        IConfigService configService,
        ILogger logger,
        IWorkspaceKnowledgeCompressor? compressor = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _compressor = compressor;
        _logger = logger.ForContext<UserProfileService>();
        var kbRoot = _paths.GetKnowledgeBaseDirectory();
        Directory.CreateDirectory(kbRoot);
        ProfileFilePath = Path.GetFullPath(Path.Combine(kbRoot, ProfileFileName));
    }

    public void EnsureProfileFileExists()
    {
        try
        {
            if (File.Exists(ProfileFilePath)) return;
            var dir = Path.GetDirectoryName(ProfileFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ProfileFilePath, DefaultTemplate + Environment.NewLine, new UTF8Encoding(false));
            _logger.Information("Initialized default UserProfile.md at {Path}", ProfileFilePath);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to initialize UserProfile.md at {Path}", ProfileFilePath);
        }
    }

    public string? BuildUserProfileContext(int charBudget)
    {
        try
        {
            if (charBudget <= 0) return null;
            EnsureProfileFileExists();
            if (!File.Exists(ProfileFilePath)) return null;

            var content = File.ReadAllText(ProfileFilePath, Encoding.UTF8).Trim();
            if (string.IsNullOrWhiteSpace(content) || !HasSubstantiveContent(content)) return null;
            if (content.Length <= charBudget) return content;
            return TruncateToCharBudget(content, charBudget);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to read UserProfile.md");
            return null;
        }
    }

    private static bool HasSubstantiveContent(string markdown)
    {
        var inComment = false;
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (inComment)
            {
                if (line.Contains("-->", StringComparison.Ordinal)) inComment = false;
                continue;
            }
            if (line.StartsWith("<!--", StringComparison.Ordinal))
            {
                if (!line.Contains("-->", StringComparison.Ordinal)) inComment = true;
                continue;
            }
            if (line.StartsWith('#')) continue;
            return true;
        }
        return false;
    }

    public string ComputeContentHash(string? content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }

    public bool IsUserProfileFile(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            var normalized = Path.GetFullPath(fullPath);
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return string.Equals(normalized, ProfileFilePath, comparison);
        }
        catch
        {
            return false;
        }
    }

    public async Task EnforceBudgetAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        if (_compressor == null || !IsUserProfileFile(fullPath) || !File.Exists(fullPath)) return;

        var budget = Math.Clamp(_configService.Load().UserProfileCharBudget, 0, AppConfig.MaxUserProfileCharBudget);
        if (budget <= 0) return;

        string content;
        try
        {
            content = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to read UserProfile.md for budget check");
            return;
        }

        if (content.Length <= budget) return;

        var compressed = await _compressor.CompressAsync(content, budget, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(compressed))
        {
            _logger.Warning("UserProfile.md exceeds budget ({Chars}/{Budget}) but compression failed; keeping original file",
                content.Length, budget);
            return;
        }

        var bounded = TruncateToCharBudget(compressed, budget);
        var temp = Path.Combine(Path.GetDirectoryName(fullPath)!, $".{ProfileFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, bounded, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            File.Move(temp, fullPath, overwrite: true);
            _logger.Information("UserProfile.md compressed atomically ({Before} -> {After} chars, budget {Budget})",
                content.Length, bounded.Length, budget);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to atomically write compressed UserProfile.md");
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore */ }
        }
    }

    private static string TruncateToCharBudget(string content, int charBudget)
    {
        if (charBudget <= 0) return string.Empty;
        if (content.Length <= charBudget) return content;
        var cut = charBudget;
        if (char.IsHighSurrogate(content[cut - 1])) cut--;
        return content[..cut].TrimEnd();
    }
}
