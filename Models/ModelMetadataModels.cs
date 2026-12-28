using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Athena.UI.Models;

public enum CapabilitySupport
{
    Unknown,
    Supported,
    Unsupported
}

public sealed record CatalogModelCapabilities(
    bool? Tools = null,
    bool? Reasoning = null,
    bool? StructuredOutput = null,
    bool? Responses = null,
    bool? Temperature = null);

public sealed record CatalogModelReasoning(
    IReadOnlyList<string>? SupportedEfforts = null,
    string? DefaultEffort = null,
    bool? Mandatory = null,
    bool? SupportsToggle = null,
    int? BudgetTokensMin = null,
    int? BudgetTokensMax = null);

public sealed record CatalogProviderVariant(
    long? ContextLength = null,
    long? MaxOutputTokens = null,
    CatalogModelReasoning? Reasoning = null,
    CatalogModelCapabilities? Capabilities = null);

public sealed record CatalogModelMetadata(
    string Id,
    string Name,
    string? Family,
    IReadOnlyList<string> Aliases,
    long? ContextLength,
    long? MaxOutputTokens,
    IReadOnlyList<string> InputModalities,
    IReadOnlyList<string> OutputModalities,
    CatalogModelCapabilities Capabilities,
    CatalogModelReasoning? Reasoning = null,
    string? Status = null,
    string? ReleaseDate = null,
    IReadOnlyDictionary<string, CatalogProviderVariant>? ProviderVariants = null)
{
    [JsonIgnore]
    public bool IsDeprecated => string.Equals(Status, "deprecated", StringComparison.OrdinalIgnoreCase);
}

public sealed record ModelCatalogSnapshot(
    int SchemaVersion,
    string CatalogVersion,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<string> Sources,
    string ContentHash,
    IReadOnlyList<CatalogModelMetadata> Models)
{
    public const int CurrentSchemaVersion = 2;

    /// <summary>稳定修订标识，供执行策略缓存键与诊断使用。</summary>
    [JsonIgnore]
    public string CatalogRevision => string.IsNullOrWhiteSpace(ContentHash) ? CatalogVersion : ContentHash;

    public static ModelCatalogSnapshot Empty { get; } = new(
        CurrentSchemaVersion,
        "empty",
        DateTimeOffset.MinValue,
        [],
        string.Empty,
        []);
}

public sealed record ExternalModelIdentity(
    string ProviderId,
    string? ProviderPreset,
    string? BaseUrlHost,
    string ExternalModelId,
    string? DisplayName = null);

public enum ModelMatchStatus
{
    Matched,
    Ambiguous,
    Unmatched,
    PinnedModelMissing,
    CustomOnly
}

public sealed record ModelMatchCandidate(
    string CatalogModelId,
    int Score,
    string Rule,
    IReadOnlyList<string> Conflicts);

public sealed record ModelMatchResult(
    ModelMatchStatus Status,
    string? SelectedCatalogModelId,
    string? WinningLayer,
    int? Score,
    int? RunnerUpScore,
    int? Margin,
    bool IsUniqueAtWinningLayer,
    IReadOnlyList<ModelMatchCandidate> Candidates,
    IReadOnlyList<string> HardConflicts,
    string CatalogRevision,
    bool IsDeprecated);

public enum MetadataValueSource
{
    UserOverride,
    ProviderReported,
    PinnedCatalog,
    AutomaticCatalog,
    ApplicationDefault
}

public sealed record ResolvedMetadataValue<T>(T Value, MetadataValueSource Source);

public sealed record ResolvedModelMetadata(
    string ProviderId,
    string ExternalModelId,
    ModelMatchResult Match,
    ResolvedMetadataValue<long> ContextWindowTokens,
    ResolvedMetadataValue<long?> MaxCompletionTokens,
    ResolvedMetadataValue<CapabilitySupport> SupportsTools,
    ResolvedMetadataValue<CapabilitySupport> SupportsReasoning,
    ResolvedMetadataValue<CapabilitySupport> SupportsStructuredOutput,
    IReadOnlySet<string> InputModalities,
    IReadOnlySet<string> OutputModalities,
    IReadOnlyList<string> Warnings,
    string? TokenizerHint = null,
    ResolvedMetadataValue<CapabilitySupport>? SupportsResponses = null,
    ResolvedMetadataValue<ReasoningEffort>? ReasoningEffort = null,
    ModelReasoningEfforts? ReasoningEfforts = null,
    ResolvedMetadataValue<CapabilitySupport>? SupportsTemperature = null);

/// <summary>
/// 内置模型目录声明的推理控制能力（离散 <c>effort</c> 档位、默认档位、是否强制、开关与预算区间）。
/// 输入框推理强度选择器仅在 <see cref="Supported"/> 非空时出现。
/// </summary>
public sealed record ModelReasoningEfforts(
    string CatalogModelId,
    IReadOnlyList<ReasoningEffort> Supported,
    ReasoningEffort? Default,
    bool Mandatory = false,
    bool SupportsToggle = false,
    int? BudgetTokensMin = null,
    int? BudgetTokensMax = null)
{
    public bool HasSelectableEfforts => Supported.Count > 0;
}
