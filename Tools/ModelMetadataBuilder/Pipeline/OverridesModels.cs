using Athena.UI.Models;
using System.Collections.Generic;

namespace Athena.ModelMetadataBuilder.Pipeline;

public sealed class CatalogOverridesFile
{
    public int SchemaVersion { get; set; } = 1;
    public List<string> Exclude { get; set; } = [];
    public Dictionary<string, CatalogModelPatch> Patches { get; set; } = new();
    public List<CatalogModelOverrideAdd> Add { get; set; } = [];
}

public sealed class CatalogModelPatch
{
    public string? Note { get; set; }
    public string? VerifiedAt { get; set; }
    public string? Name { get; set; }
    public string? Family { get; set; }
    public List<string>? AddAliases { get; set; }
    public long? ContextLength { get; set; }
    public long? MaxOutputTokens { get; set; }
    public List<string>? InputModalities { get; set; }
    public List<string>? OutputModalities { get; set; }
    public CatalogModelCapabilities? Capabilities { get; set; }
    public CatalogModelReasoning? Reasoning { get; set; }
    public string? Status { get; set; }
    public string? ReleaseDate { get; set; }
    public Dictionary<string, CatalogProviderVariant>? ProviderVariants { get; set; }
}

public sealed class CatalogModelOverrideAdd
{
    public string? Note { get; set; }
    public string? VerifiedAt { get; set; }
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Family { get; set; }
    public List<string>? Aliases { get; set; }
    public long? ContextLength { get; set; }
    public long? MaxOutputTokens { get; set; }
    public List<string>? InputModalities { get; set; }
    public List<string>? OutputModalities { get; set; }
    public CatalogModelCapabilities? Capabilities { get; set; }
    public CatalogModelReasoning? Reasoning { get; set; }
    public string? Status { get; set; }
    public string? ReleaseDate { get; set; }
    public Dictionary<string, CatalogProviderVariant>? ProviderVariants { get; set; }
}
