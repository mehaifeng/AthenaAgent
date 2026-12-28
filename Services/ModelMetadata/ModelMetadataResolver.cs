using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.ModelMetadata;

public sealed class ModelMetadataResolver(ModelIdentityMatcher matcher) : IModelMetadataResolver
{
    public const long UnknownContextWindowTokens = 1_000_000;
    public const long UnknownCompressionThresholdTokens = 160_000;

    public ResolvedModelMetadata Resolve(
        OpenAiProviderConfiguration provider,
        ProviderModelDescriptor model,
        ProviderModelMetadataProfile? profile,
        ModelCatalogSnapshot snapshot) => ResolveCore(provider, model, profile, snapshot, includeSuggestions: true);

    public ResolvedModelMetadata ResolveForCapabilities(
        OpenAiProviderConfiguration provider,
        ProviderModelDescriptor model,
        ProviderModelMetadataProfile? profile,
        ModelCatalogSnapshot snapshot) =>
        ResolveCore(provider, model, profile, snapshot, includeSuggestions: false);

    private ResolvedModelMetadata ResolveCore(
        OpenAiProviderConfiguration provider,
        ProviderModelDescriptor model,
        ProviderModelMetadataProfile? profile,
        ModelCatalogSnapshot snapshot,
        bool includeSuggestions)
    {
        var host = Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : null;
        var identity = new ExternalModelIdentity(provider.Id, provider.ProviderPreset, host, model.Id, model.DisplayName);
        var match = matcher.Match(identity, snapshot, profile, includeSuggestions);
        var matched = match.SelectedCatalogModelId == null
            ? null
            : snapshot.Models.FirstOrDefault(candidate => string.Equals(candidate.Id, match.SelectedCatalogModelId, StringComparison.Ordinal));
        var automatic = profile?.BindingMode != ModelMetadataBindingMode.PinnedCatalog;
        var catalogSource = automatic ? MetadataValueSource.AutomaticCatalog : MetadataValueSource.PinnedCatalog;
        var warnings = new List<string>();

        var isOpenRouter = IsOpenRouterProvider(provider);
        CatalogProviderVariant? variant = null;
        if (matched?.ProviderVariants != null && isOpenRouter)
        {
            matched.ProviderVariants.TryGetValue("openrouter", out variant);
        }

        // 供应商在 /v1/models 里自报的元数据来自实际承接请求的那一家，优先级高于内置目录、低于用户覆盖。
        var reported = model.Reported;

        long? referencedContext = null;
        if (matched != null)
        {
            referencedContext = variant?.ContextLength ?? matched.ContextLength;
            if (referencedContext is < 1024) referencedContext = null;
        }

        var reportedContext = reported?.ContextLength is >= 1024 and var selfReported ? selfReported : (long?)null;

        ResolvedMetadataValue<long> context;
        if (profile?.Overrides.ContextWindowTokens is >= 1024 and var overriddenContext)
            context = new ResolvedMetadataValue<long>(overriddenContext, MetadataValueSource.UserOverride);
        else if (reportedContext.HasValue)
            context = new ResolvedMetadataValue<long>(reportedContext.Value, MetadataValueSource.ProviderReported);
        else if (referencedContext.HasValue)
            context = new ResolvedMetadataValue<long>(referencedContext.Value, catalogSource);
        else
        {
            context = new ResolvedMetadataValue<long>(UnknownContextWindowTokens, MetadataValueSource.ApplicationDefault);
            warnings.Add(ModelWarnings.UnknownModelAssumption);
            if (matched != null) warnings.Add(ModelWarnings.CatalogFieldMissing);
        }

        // 输出上限保守边界（方案 A）：
        // 仅对确认的原厂直连端点或 OpenRouter 端点（按其 variant）采信内置目录的 MaxOutputTokens；
        // 第三方中转/聚合端点仍仅采信 UserOverride 或 ProviderReported，避免因后端上限低于原厂导致间歇性 400。
        long? referencedMax = null;
        if (matched != null)
        {
            if (isOpenRouter)
            {
                referencedMax = variant?.MaxOutputTokens ?? matched.MaxOutputTokens;
            }
            else if (ModelIdentityMatcher.IsOfficialVendorEndpoint(provider.BaseUrl, matched))
            {
                referencedMax = matched.MaxOutputTokens;
            }
        }
        if (referencedMax <= 0 || referencedMax > context.Value) referencedMax = null;
        long? reportedMax = reported?.MaxCompletionTokens;
        if (reportedMax <= 0 || reportedMax > context.Value) reportedMax = null;

        ResolvedMetadataValue<long?> maxCompletion;
        if (profile?.Overrides.MaxCompletionTokens is > 0 and var maxOverride)
            maxCompletion = new ResolvedMetadataValue<long?>(Math.Min(maxOverride, context.Value), MetadataValueSource.UserOverride);
        else if (reportedMax.HasValue)
            maxCompletion = new ResolvedMetadataValue<long?>(reportedMax, MetadataValueSource.ProviderReported);
        else
            maxCompletion = new ResolvedMetadataValue<long?>(referencedMax, referencedMax.HasValue ? catalogSource : MetadataValueSource.ApplicationDefault);

        var effectiveCapabilities = MergeCapabilities(matched?.Capabilities, variant?.Capabilities);
        var tools = ResolveCapability(profile?.Overrides.SupportsTools, effectiveCapabilities?.Tools, matched != null, catalogSource);
        var reasoning = ResolveCapability(profile?.Overrides.SupportsReasoning, effectiveCapabilities?.Reasoning, matched != null, catalogSource);
        var structured = ResolveCapability(profile?.Overrides.SupportsStructuredOutput, effectiveCapabilities?.StructuredOutput, matched != null, catalogSource);
        var responses = ResolveResponsesCapability(profile?.Overrides.SupportsResponses, reported, effectiveCapabilities?.Responses, matched != null, catalogSource);
        var temperature = ResolveCapability(null, effectiveCapabilities?.Temperature, matched != null, catalogSource);

        var inputs = profile?.Overrides.InputModalities is { Count: > 0 } overriddenInputs
            ? overriddenInputs.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : ToSet(reported?.InputModalities)
              ?? ToSet(matched?.InputModalities)
              ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputs = profile?.Overrides.OutputModalities is { Count: > 0 } overriddenOutputs
            ? overriddenOutputs.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : ToSet(reported?.OutputModalities)
              ?? ToSet(matched?.OutputModalities)
              ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (match.Status == ModelMatchStatus.PinnedModelMissing) warnings.Add(ModelWarnings.PinnedCatalogModelMissing);
        var effortOverride = profile?.Overrides.ReasoningEffort ?? ReasoningEffort.Auto;
        ResolvedMetadataValue<ReasoningEffort>? effort = effortOverride != ReasoningEffort.Auto
            ? new ResolvedMetadataValue<ReasoningEffort>(effortOverride, MetadataValueSource.UserOverride)
            : null;
        var reasoningEfforts = ReadReasoningEfforts(matched, variant);
        var tokenizerHint = matched?.Family;

        return new ResolvedModelMetadata(
            provider.Id,
            model.Id,
            match,
            context,
            maxCompletion,
            tools,
            reasoning,
            structured,
            inputs,
            outputs,
            warnings,
            tokenizerHint,
            responses,
            effort,
            reasoningEfforts,
            temperature);
    }

    internal static ModelReasoningEfforts? ReadReasoningEfforts(
        CatalogModelMetadata? matched,
        CatalogProviderVariant? variant = null)
    {
        if (matched == null) return null;
        var baseReasoning = matched.Reasoning;
        var variantReasoning = variant?.Reasoning;
        if (baseReasoning == null && variantReasoning == null) return null;

        var rawEfforts = variantReasoning?.SupportedEfforts ?? baseReasoning?.SupportedEfforts;
        var supported = new HashSet<ReasoningEffort>();
        if (rawEfforts != null)
        {
            foreach (var item in rawEfforts)
            {
                if (ParseEffort(item) is { } effort)
                    supported.Add(effort);
            }
        }

        var defaultEffortText = variantReasoning?.DefaultEffort ?? baseReasoning?.DefaultEffort;
        var defaultEffort = ParseEffort(defaultEffortText);
        if (defaultEffort.HasValue && supported.Count > 0 && !supported.Contains(defaultEffort.Value))
        {
            defaultEffort = null;
        }

        var mandatory = variantReasoning?.Mandatory ?? baseReasoning?.Mandatory ?? false;
        var supportsToggle = variantReasoning?.SupportsToggle ?? baseReasoning?.SupportsToggle ?? false;
        var budgetMin = variantReasoning?.BudgetTokensMin ?? baseReasoning?.BudgetTokensMin;
        var budgetMax = variantReasoning?.BudgetTokensMax ?? baseReasoning?.BudgetTokensMax;

        if (supported.Count == 0 && !supportsToggle && !budgetMin.HasValue && !budgetMax.HasValue)
            return null;

        return new ModelReasoningEfforts(
            matched.Id,
            supported.OrderByDescending(effort => effort).ToList(),
            defaultEffort,
            mandatory,
            supportsToggle,
            budgetMin,
            budgetMax);
    }

    internal static ReasoningEffort? ParseEffort(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "none" => ReasoningEffort.None,
        "minimal" => ReasoningEffort.Minimal,
        "low" => ReasoningEffort.Low,
        "medium" => ReasoningEffort.Medium,
        "high" => ReasoningEffort.High,
        "xhigh" => ReasoningEffort.XHigh,
        "max" => ReasoningEffort.Max,
        _ => null
    };

    private static CatalogModelCapabilities? MergeCapabilities(
        CatalogModelCapabilities? baseCap,
        CatalogModelCapabilities? variantCap)
    {
        if (variantCap == null) return baseCap;
        if (baseCap == null) return variantCap;
        return new CatalogModelCapabilities(
            Tools: variantCap.Tools ?? baseCap.Tools,
            Reasoning: variantCap.Reasoning ?? baseCap.Reasoning,
            StructuredOutput: variantCap.StructuredOutput ?? baseCap.StructuredOutput,
            Responses: variantCap.Responses ?? baseCap.Responses,
            Temperature: variantCap.Temperature ?? baseCap.Temperature);
    }

    private static ResolvedMetadataValue<CapabilitySupport> ResolveResponsesCapability(
        bool? userOverride,
        ProviderReportedModelMetadata? reported,
        bool? catalogValue,
        bool hasCatalogMatch,
        MetadataValueSource catalogSource)
    {
        if (userOverride.HasValue)
            return new ResolvedMetadataValue<CapabilitySupport>(userOverride.Value ? CapabilitySupport.Supported : CapabilitySupport.Unsupported, MetadataValueSource.UserOverride);

        if (reported?.SupportedEndpointTypes is { Count: > 0 } endpoints
            && endpoints.Any(endpoint => string.Equals(endpoint, ResponsesEndpointType, StringComparison.OrdinalIgnoreCase)))
        {
            return new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, MetadataValueSource.ProviderReported);
        }

        // 只在目录明确声明支持（true）时返回 Supported，避免缺省 false 误挡回落。
        if (!hasCatalogMatch)
            return new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault);

        return new ResolvedMetadataValue<CapabilitySupport>(
            catalogValue == true ? CapabilitySupport.Supported : CapabilitySupport.Unknown,
            catalogSource);
    }

    private const string ResponsesEndpointType = "openai-response";

    private static HashSet<string>? ToSet(IReadOnlyCollection<string>? values)
        => values is { Count: > 0 } ? values.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;

    private static ResolvedMetadataValue<CapabilitySupport> ResolveCapability(
        bool? userOverride,
        bool? catalogValue,
        bool hasCatalogMatch,
        MetadataValueSource catalogSource)
    {
        if (userOverride.HasValue)
            return new ResolvedMetadataValue<CapabilitySupport>(userOverride.Value ? CapabilitySupport.Supported : CapabilitySupport.Unsupported, MetadataValueSource.UserOverride);
        if (!hasCatalogMatch)
            return new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, MetadataValueSource.ApplicationDefault);

        return catalogValue switch
        {
            true => new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Supported, catalogSource),
            false => new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unsupported, catalogSource),
            null => new ResolvedMetadataValue<CapabilitySupport>(CapabilitySupport.Unknown, catalogSource)
        };
    }

    private static bool IsOpenRouterProvider(OpenAiProviderConfiguration provider) =>
        Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase));
}
