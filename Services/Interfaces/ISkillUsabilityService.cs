using System;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Skills;

namespace Athena.UI.Services.Interfaces;

public interface ISkillUsabilityService
{
    SkillUsabilityReport? GetCachedReport(string stableKey);

    bool IsChecking(string stableKey);

    Task<SkillUsabilityReport> AnalyzeInstalledSkillAsync(
        SkillDescriptor skill,
        bool forceRecheck = false,
        CancellationToken cancellationToken = default);

    void TriggerBackgroundAnalysis(SkillDescriptor skill, bool forceRecheck = false);

    Task<SkillUsabilityReport?> GetLiveReportForActivationAsync(
        SkillDescriptor skill,
        CancellationToken cancellationToken = default);

    Task<SkillUsabilityReport?> SetRequirementConfirmedAsync(
        string stableKey,
        string itemKey,
        bool confirmed,
        CancellationToken cancellationToken = default);

    Task<SkillUsabilityReport?> ConfirmAllPendingAsync(
        string stableKey,
        CancellationToken cancellationToken = default);

    void RemoveReport(string stableKey);

    event EventHandler<SkillUsabilityReportUpdatedEventArgs>? ReportUpdated;
}

public sealed class SkillUsabilityReportUpdatedEventArgs : EventArgs
{
    public SkillUsabilityReportUpdatedEventArgs(string stableKey, SkillUsabilityReport report)
    {
        StableKey = stableKey;
        Report = report;
    }

    public string StableKey { get; }
    public SkillUsabilityReport Report { get; }
}
