using System;
using System.Collections.Generic;

namespace Athena.UI.Models.Skills;

public enum ClawHubSortOrder
{
    Downloads,
    Trending,
    Stars,
    Updated,
    Installs,
    Newest
}

public static class ClawHubSortOrderExtensions
{
    public static string ToApiValue(this ClawHubSortOrder sort) => sort switch
    {
        ClawHubSortOrder.Trending => "trending",
        ClawHubSortOrder.Stars => "stars",
        ClawHubSortOrder.Updated => "updated",
        ClawHubSortOrder.Installs => "installs",
        ClawHubSortOrder.Newest => "newest",
        _ => "downloads"
    };
}

public static class ClawHubCategoryCatalog
{
    public static readonly IReadOnlyList<string> StandardCategories =
    [
        "agents",
        "automation",
        "communication",
        "creative",
        "integrations",
        "knowledge",
        "lifestyle",
        "productivity",
        "research",
        "security",
        "other"
    ];
}

public sealed class ClawHubSkillSummary
{
    public string OwnerHandle { get; init; } = string.Empty;
    public string OwnerDisplayName { get; init; } = string.Empty;
    public bool IsOfficialPublisher { get; init; }
    public string Slug { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string? Icon { get; init; }
    public string LatestVersion { get; init; } = string.Empty;
    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Topics { get; init; } = Array.Empty<string>();
    public long Downloads { get; init; }
    public long Installs { get; init; }
    public long Stars { get; init; }
    public DateTimeOffset? UpdatedAtUtc { get; init; }
    public bool IsMalwareBlocked { get; init; }
    public bool IsSuspicious { get; init; }
    public string WebUrl { get; init; } = string.Empty;

    public string CanonicalId => string.IsNullOrWhiteSpace(OwnerHandle)
        ? $"clawhub:{Slug}"
        : $"clawhub:{OwnerHandle}/{Slug}";

    public string AuthorLabel => !string.IsNullOrWhiteSpace(OwnerHandle)
        ? $"@{OwnerHandle}"
        : OwnerDisplayName;

    public string EffectiveTitle => !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : Slug;
}

public sealed class ClawHubSkillDetail
{
    public ClawHubSkillSummary Summary { get; init; } = new();
    public string SkillMarkdown { get; init; } = string.Empty;
    public string BodyMarkdown { get; init; } = string.Empty;
    public string Changelog { get; init; } = string.Empty;
    public string? License { get; init; }
    public IReadOnlyList<string> DeclaredSetupEnvVars { get; init; } = Array.Empty<string>();
    public string? ModerationVerdict { get; init; }
    public string? ModerationSummary { get; init; }
}

public sealed class ClawHubPageResult
{
    public IReadOnlyList<ClawHubSkillSummary> Items { get; init; } = Array.Empty<ClawHubSkillSummary>();
    public string? NextCursor { get; init; }
    public bool HasMore => !string.IsNullOrWhiteSpace(NextCursor);
}

public sealed class SkillInstallRecord
{
    public string StableKey { get; set; } = string.Empty;
    public string FolderName { get; set; } = string.Empty;
    public string SkillName { get; set; } = string.Empty;
    public SkillSourceScope Scope { get; set; }
    public string Provider { get; set; } = "clawhub";
    public string CanonicalId { get; set; } = string.Empty;
    public string OwnerHandle { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? IconHint { get; set; }
    public List<string> Categories { get; set; } = new();
    public string InstalledVersion { get; set; } = string.Empty;
    public string? LatestKnownVersion { get; set; }
    public string ContentSha256 { get; set; } = string.Empty;
    public DateTimeOffset InstalledAtUtc { get; set; }

    public bool HasAvailableUpdate =>
        !string.IsNullOrWhiteSpace(LatestKnownVersion)
        && !string.IsNullOrWhiteSpace(InstalledVersion)
        && !string.Equals(LatestKnownVersion.Trim(), InstalledVersion.Trim(), StringComparison.OrdinalIgnoreCase);
}

public sealed class SkillMarketplaceStateFile
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, SkillInstallRecord> Installs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SkillUsabilityReport> UsabilityReports { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum SkillInstallConflictKind
{
    None,
    BuiltInSkill,
    AlreadyExistsSameSource,
    AlreadyExistsDifferentSource
}

public sealed record SkillMarketInstallResult(
    bool Success,
    string Message,
    SkillInstallConflictKind ConflictKind = SkillInstallConflictKind.None,
    SkillDescriptor? InstalledSkill = null,
    SkillInstallRecord? InstallRecord = null,
    string? ErrorCode = null);
