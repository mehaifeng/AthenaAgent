using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Skills;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Skills;

/// <summary>
/// ClawHub 市场业务编排层：浏览、搜索、详情预览（无安装前扫描）、安全下载安装、更新检查，
/// 并在新 Skill 安装或本地导入落盘后触发后台快速模型兼容性与可用性检查。
/// </summary>
public sealed class SkillMarketplaceService : ISkillMarketplaceService
{
    private readonly IClawHubClient _client;
    private readonly ISkillCatalogService _catalog;
    private readonly SkillMarketplaceStateStore _store;
    private readonly SkillDirectoryInspector _inspector;
    private readonly ISkillUsabilityService? _usabilityService;
    private readonly ILogger _logger;

    public SkillMarketplaceService(
        IClawHubClient client,
        ISkillCatalogService catalog,
        SkillMarketplaceStateStore store,
        SkillDirectoryInspector inspector,
        ILogger logger,
        ISkillUsabilityService? usabilityService = null)
    {
        _client = client;
        _catalog = catalog;
        _store = store;
        _inspector = inspector;
        _usabilityService = usabilityService;
        _logger = logger.ForContext<SkillMarketplaceService>();
    }

    public event EventHandler<SkillDescriptor>? SkillInstalled;

    public Task<ClawHubPageResult> BrowseAsync(
        ClawHubSortOrder sort = ClawHubSortOrder.Downloads,
        string? category = null,
        string? cursor = null,
        int limit = 20,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
        => _client.BrowseSkillsAsync(sort, category, cursor, limit, forceRefresh, cancellationToken);

    public Task<ClawHubPageResult> SearchAsync(
        string query,
        string? category = null,
        int limit = 30,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
        => _client.SearchSkillsAsync(query, category, limit, forceRefresh, cancellationToken);

    public Task<ClawHubSkillDetail> GetDetailAsync(
        string slug,
        string? ownerHandle = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
        => _client.GetSkillDetailAsync(slug, ownerHandle, forceRefresh, cancellationToken);

    public async Task<SkillMarketInstallResult> InstallFromClawHubAsync(
        ClawHubSkillSummary summary,
        SkillSourceScope targetScope = SkillSourceScope.Application,
        string? workspaceDirectory = null,
        bool overwriteExisting = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (summary.IsMalwareBlocked)
        {
            return new SkillMarketInstallResult(
                false,
                "This Skill has been blocked by ClawHub moderation and cannot be installed.",
                ErrorCode: "PLATFORM_BLOCKED");
        }

        // 先检查是否已同源安装（决定是否需要确认覆盖）
        var existingSameSource = _store.FindInstallByCanonicalId(summary.CanonicalId, targetScope);
        if (existingSameSource != null && !overwriteExisting && Directory.Exists(PathFromStableKey(existingSameSource.StableKey)))
        {
            return new SkillMarketInstallResult(
                false,
                $"'{summary.EffectiveTitle}' is already installed in this scope.",
                SkillInstallConflictKind.AlreadyExistsSameSource,
                InstallRecord: existingSameSource,
                ErrorCode: "ALREADY_INSTALLED");
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "AthenaSkillMarket", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempZip = Path.Combine(tempDir, $"{SanitizeFileName(summary.Slug)}.zip");

        try
        {
            await _client.DownloadSkillArchiveAsync(
                summary.Slug,
                string.IsNullOrWhiteSpace(summary.OwnerHandle) ? null : summary.OwnerHandle,
                string.IsNullOrWhiteSpace(summary.LatestVersion) ? null : summary.LatestVersion,
                tempZip,
                cancellationToken).ConfigureAwait(false);

            var importResult = await _catalog.ImportToScopeAsync(
                tempZip,
                isArchive: true,
                scope: targetScope,
                workspaceDirectory: workspaceDirectory,
                overwriteExisting: overwriteExisting).ConfigureAwait(false);

            if (!importResult.IsValid || importResult.InstalledSkill == null)
            {
                return new SkillMarketInstallResult(
                    false,
                    importResult.Message,
                    importResult.ConflictKind,
                    ErrorCode: importResult.ConflictKind != SkillInstallConflictKind.None ? "CONFLICT" : "IMPORT_INVALID");
            }

            var installed = importResult.InstalledSkill;
            var contentHash = _inspector.ComputeContentHash(installed.RootDirectory);
            var record = new SkillInstallRecord
            {
                StableKey = installed.StableKey,
                FolderName = Path.GetFileName(installed.RootDirectory),
                SkillName = installed.Name,
                Scope = installed.SourceScope,
                Provider = "clawhub",
                CanonicalId = summary.CanonicalId,
                OwnerHandle = summary.OwnerHandle,
                Slug = summary.Slug,
                DisplayName = summary.EffectiveTitle,
                IconHint = summary.Icon,
                Categories = summary.Categories.ToList(),
                InstalledVersion = summary.LatestVersion,
                LatestKnownVersion = summary.LatestVersion,
                ContentSha256 = contentHash,
                InstalledAtUtc = DateTimeOffset.UtcNow
            };
            _store.UpsertInstallRecord(record);

            _logger.Information(
                "Installed ClawHub Skill {CanonicalId} v{Version} to {Scope} ({Path})",
                summary.CanonicalId, summary.LatestVersion, installed.SourceScope, installed.RootDirectory);

            NotifySkillInstalled(installed);
            // 仅在安装完成后触发后台快速模型检索兼容性与可用性（无安装前触发）
            _usabilityService?.TriggerBackgroundAnalysis(installed, forceRecheck: true);

            return new SkillMarketInstallResult(
                true,
                importResult.Message,
                SkillInstallConflictKind.None,
                installed,
                record);
        }
        catch (ClawHubApiException ex)
        {
            _logger.Warning(ex, "ClawHub download failed for {CanonicalId} ({Code})", summary.CanonicalId, ex.ErrorCode);
            return new SkillMarketInstallResult(false, ex.Message, ErrorCode: ex.ErrorCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Unexpected failure installing ClawHub Skill {CanonicalId}", summary.CanonicalId);
            return new SkillMarketInstallResult(false, ex.Message, ErrorCode: "INSTALL_FAILED");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不影响安装结果
            }
        }
    }

    public async Task<IReadOnlyList<SkillInstallRecord>> CheckUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var updated = new List<SkillInstallRecord>();
        foreach (var record in _store.GetAllInstallRecords())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(record.Provider, "clawhub", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(record.Slug))
            {
                continue;
            }

            try
            {
                var detail = await _client.GetSkillDetailAsync(
                    record.Slug,
                    string.IsNullOrWhiteSpace(record.OwnerHandle) ? null : record.OwnerHandle,
                    forceRefresh: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var latest = detail.Summary.LatestVersion;
                if (!string.IsNullOrWhiteSpace(latest))
                {
                    record.LatestKnownVersion = latest;
                    _store.UpsertInstallRecord(record);
                    if (record.HasAvailableUpdate)
                        updated.Add(record);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Failed to check ClawHub update for {CanonicalId}", record.CanonicalId);
            }
        }
        return updated;
    }

    public SkillInstallRecord? GetInstallRecord(string stableKey) => _store.GetInstallRecord(stableKey);

    public SkillInstallRecord? FindInstallByCanonicalId(string canonicalId, SkillSourceScope? scope = null)
        => _store.FindInstallByCanonicalId(canonicalId, scope);

    public IReadOnlyList<SkillInstallRecord> GetAllInstallRecords() => _store.GetAllInstallRecords();

    public void NotifyLocalSkillInstalled(SkillDescriptor skill)
    {
        if (skill == null || string.IsNullOrWhiteSpace(skill.StableKey)) return;
        NotifySkillInstalled(skill);
        // 本地导入的新增 Skill 同样仅在导入完成后触发快速模型可用性检查
        _usabilityService?.TriggerBackgroundAnalysis(skill, forceRecheck: true);
    }

    public void NotifySkillRemoved(string stableKey)
    {
        _store.RemoveInstallRecord(stableKey);
        _usabilityService?.RemoveReport(stableKey);
    }

    private void NotifySkillInstalled(SkillDescriptor skill)
    {
        try { SkillInstalled?.Invoke(this, skill); }
        catch (Exception ex) { _logger.Debug(ex, "SkillInstalled subscriber threw for {Skill}", skill.Name); }
    }

    private static string PathFromStableKey(string stableKey)
    {
        var colon = stableKey.IndexOf(':');
        return colon >= 0 && colon + 1 < stableKey.Length ? stableKey[(colon + 1)..] : string.Empty;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (name ?? "skill").ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        }
        return new string(chars);
    }
}
