using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Skills;

namespace Athena.UI.Services.Interfaces;

public interface ISkillMarketplaceService
{
    Task<ClawHubPageResult> BrowseAsync(
        ClawHubSortOrder sort = ClawHubSortOrder.Downloads,
        string? category = null,
        string? cursor = null,
        int limit = 20,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task<ClawHubPageResult> SearchAsync(
        string query,
        string? category = null,
        int limit = 30,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task<ClawHubSkillDetail> GetDetailAsync(
        string slug,
        string? ownerHandle = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task<SkillMarketInstallResult> InstallFromClawHubAsync(
        ClawHubSkillSummary summary,
        SkillSourceScope targetScope = SkillSourceScope.Application,
        string? workspaceDirectory = null,
        bool overwriteExisting = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SkillInstallRecord>> CheckUpdatesAsync(CancellationToken cancellationToken = default);

    SkillInstallRecord? GetInstallRecord(string stableKey);

    SkillInstallRecord? FindInstallByCanonicalId(string canonicalId, SkillSourceScope? scope = null);

    IReadOnlyList<SkillInstallRecord> GetAllInstallRecords();

    void NotifyLocalSkillInstalled(SkillDescriptor skill);

    void NotifySkillRemoved(string stableKey);

    event EventHandler<SkillDescriptor>? SkillInstalled;
}
