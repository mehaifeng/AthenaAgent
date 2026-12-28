using Athena.UI.Models;
using Athena.UI.Services.ModelMetadata;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Athena.ModelMetadataBuilder.Pipeline;

public sealed record CatalogBuildResult(
    ModelCatalogSnapshot Snapshot,
    CatalogBuildStats Stats);

public sealed record CatalogBuildStats(
    int RawModelsDevEntries,
    int CanonicalModelsBeforeOverrides,
    int OpenRouterMatchedCount,
    int OpenRouterVariantsAdded,
    int OverridesPatchedCount,
    int OverridesAddedCount,
    int OverridesExcludedCount,
    int FinalModelCount);

/// <summary>
/// 纯函数模型元数据构建流水线：
/// models.dev（主源）→ 瘦身规范归并 → 可选 OpenRouter 白名单补洞 → 本地 overrides 叠加 → 强校验与内容哈希。
/// </summary>
public static class CatalogBuilderPipeline
{
    private static readonly Dictionary<string, (string Vendor, int Priority)> FirstPartyProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["openai"] = ("openai", 100),
        ["anthropic"] = ("anthropic", 100),
        ["google"] = ("google", 100),
        ["deepseek"] = ("deepseek", 100),
        ["xai"] = ("x-ai", 100),
        ["alibaba"] = ("qwen", 98),
        ["alibaba-cn"] = ("qwen", 96),
        ["zhipuai"] = ("z-ai", 98),
        ["zai"] = ("z-ai", 96),
        ["moonshotai"] = ("moonshotai", 98),
        ["moonshotai-cn"] = ("moonshotai", 96),
        ["minimax"] = ("minimax", 98),
        ["minimax-cn"] = ("minimax", 96),
        ["mistral"] = ("mistralai", 95),
        ["cohere"] = ("cohere", 95),
        ["xiaomi"] = ("xiaomi", 95),
        ["stepfun"] = ("stepfun", 95),
        ["volcengine"] = ("bytedance-seed", 90),
        ["meta"] = ("meta-llama", 90),
        ["nvidia"] = ("nvidia", 85)
    };

    private static readonly string[] IgnoredRouteSuffixes =
    [
        ":free", ":nitro", ":floor", ":online", ":extended", ":tee", ":batch", ":exacto", ":thinking"
    ];

    private static readonly string[] NoisyAliasPrefixes =
    [
        "arn:", "us.", "eu.", "global.", "apac.", "au.", "jp.", "ca.", "sa.", "me.", "af.", "il.", "~"
    ];

    private static readonly HashSet<string> ValidEffortNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "minimal", "low", "medium", "high", "xhigh", "max"
    };

    private static readonly Dictionary<string, int> EffortRank = new(StringComparer.OrdinalIgnoreCase)
    {
        ["none"] = 0,
        ["minimal"] = 1,
        ["low"] = 2,
        ["medium"] = 3,
        ["high"] = 4,
        ["xhigh"] = 5,
        ["max"] = 6
    };

    public static CatalogBuildResult Build(
        JsonElement modelsDevRoot,
        JsonElement? openRouterRoot,
        CatalogOverridesFile? overrides,
        string catalogVersion,
        DateTimeOffset generatedAtUtc)
    {
        if (modelsDevRoot.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("models.dev root payload must be a JSON object.");

        var rawCount = 0;
        var buckets = new Dictionary<string, MutableModelBucket>(StringComparer.OrdinalIgnoreCase);

        foreach (var providerProp in modelsDevRoot.EnumerateObject())
        {
            var providerId = providerProp.Name;
            if (providerProp.Value.ValueKind != JsonValueKind.Object
                || !providerProp.Value.TryGetProperty("models", out var modelsObj)
                || modelsObj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var isFirstParty = FirstPartyProviders.TryGetValue(providerId, out var firstParty);
            var isOpenRouterInModelsDev = string.Equals(providerId, "openrouter", StringComparison.OrdinalIgnoreCase);
            var priority = isFirstParty ? firstParty.Priority : (isOpenRouterInModelsDev ? 40 : 20);

            foreach (var modelProp in modelsObj.EnumerateObject())
            {
                rawCount++;
                var modelObj = modelProp.Value;
                if (modelObj.ValueKind != JsonValueKind.Object) continue;

                var rawModelId = ReadString(modelObj, "id") ?? modelProp.Name;
                if (string.IsNullOrWhiteSpace(rawModelId) || ShouldSkipRawModelId(rawModelId))
                    continue;

                var outputModalities = ReadStringList(modelObj, "modalities", "output");
                var inputModalities = ReadStringList(modelObj, "modalities", "input");
                if (!IsRelevantModel(rawModelId, modelObj, outputModalities))
                    continue;

                var canonicalRaw = ReadString(modelObj, "canonical_model_id");
                var canonicalId = ResolveCanonicalId(providerId, isFirstParty ? firstParty.Vendor : null, rawModelId, canonicalRaw);
                if (string.IsNullOrWhiteSpace(canonicalId))
                    continue;

                if (!buckets.TryGetValue(canonicalId, out var bucket))
                {
                    bucket = new MutableModelBucket(canonicalId);
                    buckets[canonicalId] = bucket;
                }

                var entry = ParseModelsDevEntry(providerId, rawModelId, modelObj, priority, isFirstParty, inputModalities, outputModalities);
                bucket.AddObservation(entry);
                // 仅从权威来源采集别名（canonical_model_id 原始写法、一等原厂、openrouter），
                // 避免 300+ 小众中转商/路由器的私有部署名污染规范匹配。
                if (!string.IsNullOrWhiteSpace(canonicalRaw))
                    bucket.AddAlias(canonicalRaw);
                if (isFirstParty || isOpenRouterInModelsDev)
                    bucket.AddAlias(rawModelId);
            }
        }

        // 构建基础规范模型
        var modelsById = new Dictionary<string, CatalogModelMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var bucket in buckets.Values)
        {
            var built = bucket.Build();
            if (built != null)
            {
                modelsById[built.Id] = built;
            }
        }

        var beforeOverridesCount = modelsById.Count;
        var orMatched = 0;
        var orVariantsAdded = 0;

        // 可选 OpenRouter 辅助源：严格白名单补洞（default_effort / mandatory / responses / aliases / openrouter variant）
        if (openRouterRoot is { ValueKind: JsonValueKind.Object } orObj
            && orObj.TryGetProperty("data", out var orData)
            && orData.ValueKind == JsonValueKind.Array)
        {
            var aliasLookup = BuildLookupIndex(modelsById.Values);
            foreach (var item in orData.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var orId = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(orId) || ShouldSkipRawModelId(orId)) continue;

                var canonicalSlug = ReadString(item, "canonical_slug");
                var hfId = ReadString(item, "hugging_face_id");
                var targetId = FindTargetForOpenRouter(orId, canonicalSlug, hfId, modelsById, aliasLookup);
                if (targetId == null || !modelsById.TryGetValue(targetId, out var existing))
                    continue;

                orMatched++;
                var (updated, addedVariant) = ApplyOpenRouterSupplement(existing, item, orId, canonicalSlug, hfId);
                modelsById[targetId] = updated;
                if (addedVariant) orVariantsAdded++;
            }
        }

        // 叠加本地 overrides.json
        var patchedCount = 0;
        var addedCount = 0;
        var excludedCount = 0;
        if (overrides != null)
        {
            foreach (var excluded in overrides.Exclude ?? [])
            {
                if (!string.IsNullOrWhiteSpace(excluded) && modelsById.Remove(excluded.Trim()))
                    excludedCount++;
            }

            foreach (var (patchId, patch) in overrides.Patches ?? [])
            {
                if (string.IsNullOrWhiteSpace(patchId) || !modelsById.TryGetValue(patchId.Trim(), out var target))
                    continue;
                modelsById[target.Id] = ApplyPatch(target, patch);
                patchedCount++;
            }

            foreach (var addItem in overrides.Add ?? [])
            {
                if (string.IsNullOrWhiteSpace(addItem.Id)) continue;
                var model = ToAddedModel(addItem);
                modelsById[model.Id] = model;
                addedCount++;
            }
        }

        var orderedModels = DeduplicateConflictingAliases(modelsById.Values)
            .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(model => model.Id, StringComparer.Ordinal)
            .ToList();

        var sources = new List<string> { "models.dev" };
        if (openRouterRoot.HasValue) sources.Add("openrouter-supplement");
        if (patchedCount > 0 || addedCount > 0 || excludedCount > 0) sources.Add("local-overrides");

        var contentHash = BundledModelMetadataCatalog.ComputeContentHash(orderedModels);
        var snapshot = new ModelCatalogSnapshot(
            ModelCatalogSnapshot.CurrentSchemaVersion,
            catalogVersion,
            generatedAtUtc,
            sources,
            contentHash,
            orderedModels);

        BundledModelMetadataCatalog.ValidateSnapshot(snapshot);

        var stats = new CatalogBuildStats(
            rawCount,
            beforeOverridesCount,
            orMatched,
            orVariantsAdded,
            patchedCount,
            addedCount,
            excludedCount,
            orderedModels.Count);
        return new CatalogBuildResult(snapshot, stats);
    }

    /// <summary>
    /// 别名防碰撞后处理：
    /// 1) 若某别名等于另一规范模型的 Id 或其规范作者/slug，则剥离该别名（禁止跨模型抢占正主）；
    /// 2) 若某裸 slug 别名等于另一规范模型的裸 slug，则同样剥离，避免触发虚假歧义。
    /// </summary>
    private static List<CatalogModelMetadata> DeduplicateConflictingAliases(IEnumerable<CatalogModelMetadata> models)
    {
        var list = models.ToList();
        var canonicalIds = new HashSet<string>(list.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
        var slugOwners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in list)
        {
            var slash = m.Id.IndexOf('/');
            if (slash > 0 && slash < m.Id.Length - 1)
            {
                var slug = m.Id[(slash + 1)..];
                if (!slugOwners.TryGetValue(slug, out var owners))
                    slugOwners[slug] = owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                owners.Add(m.Id);
            }
        }

        var result = new List<CatalogModelMetadata>(list.Count);
        foreach (var m in list)
        {
            if (m.Aliases.Count == 0)
            {
                result.Add(m);
                continue;
            }

            var cleaned = new List<string>(m.Aliases.Count);
            foreach (var alias in m.Aliases)
            {
                var normAlias = NormalizeCanonicalId(alias);
                // 1) 命中其它规范模型的完整 ID → 剥离
                if ((canonicalIds.Contains(alias) && !string.Equals(alias, m.Id, StringComparison.OrdinalIgnoreCase))
                    || (canonicalIds.Contains(normAlias) && !string.Equals(normAlias, m.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                // 2) 裸别名命中其它规范模型的裸 slug → 剥离
                if (!alias.Contains('/')
                    && slugOwners.TryGetValue(alias, out var owners)
                    && !owners.Contains(m.Id))
                {
                    continue;
                }

                cleaned.Add(alias);
            }

            result.Add(m with { Aliases = cleaned });
        }
        return result;
    }

    private static bool ShouldSkipRawModelId(string rawModelId)
    {
        var trimmed = rawModelId.Trim();
        if (trimmed.StartsWith('~')) return true;
        foreach (var suffix in IgnoredRouteSuffixes)
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsRelevantModel(string rawModelId, JsonElement modelObj, List<string> outputModalities)
    {
        var type = ReadString(modelObj, "type");
        if (string.Equals(type, "embedding", StringComparison.OrdinalIgnoreCase)
            || rawModelId.Contains("embed", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (outputModalities.Count == 0) return true;
        return outputModalities.Any(modality =>
            string.Equals(modality, "text", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modality, "embeddings", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveCanonicalId(string providerId, string? firstPartyVendor, string rawModelId, string? canonicalRaw)
    {
        if (!string.IsNullOrWhiteSpace(canonicalRaw))
        {
            return NormalizeCanonicalId(canonicalRaw);
        }

        if (firstPartyVendor != null)
        {
            if (rawModelId.Contains('/'))
                return NormalizeCanonicalId(rawModelId);
            return $"{firstPartyVendor}/{rawModelId.Trim()}";
        }

        if (string.Equals(providerId, "openrouter", StringComparison.OrdinalIgnoreCase) && rawModelId.Contains('/'))
        {
            return NormalizeCanonicalId(rawModelId);
        }

        return null;
    }

    private static string NormalizeCanonicalId(string raw)
    {
        var trimmed = raw.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash <= 0 || slash == trimmed.Length - 1) return trimmed;
        var vendor = ModelIdentityMatcher.CanonicalizeAuthor(trimmed[..slash]);
        var slug = trimmed[(slash + 1)..].Trim();
        return $"{vendor}/{slug}";
    }

    private static ObservedModelEntry ParseModelsDevEntry(
        string providerId,
        string rawModelId,
        JsonElement obj,
        int priority,
        bool isFirstParty,
        List<string> inputModalities,
        List<string> outputModalities)
    {
        var contextLength = ReadLong(obj, "limit", "context");
        if (contextLength is < 1024) contextLength = null;
        var maxOutput = ReadLong(obj, "limit", "output");
        if (maxOutput is <= 0) maxOutput = null;
        if (contextLength.HasValue && maxOutput.HasValue && maxOutput > contextLength) maxOutput = null;

        var shape = ReadString(obj, "provider", "shape");
        bool? responses = string.Equals(shape, "responses", StringComparison.OrdinalIgnoreCase) ? true : null;

        var capabilities = new CatalogModelCapabilities(
            Tools: ReadBool(obj, "tool_call"),
            Reasoning: ReadBool(obj, "reasoning"),
            StructuredOutput: ReadBool(obj, "structured_output"),
            Responses: responses,
            Temperature: ReadBool(obj, "temperature"));

        var reasoning = ParseModelsDevReasoningOptions(obj);

        return new ObservedModelEntry(
            providerId,
            rawModelId,
            priority,
            isFirstParty,
            ReadString(obj, "name"),
            ReadString(obj, "family"),
            contextLength,
            maxOutput,
            inputModalities,
            outputModalities,
            capabilities,
            reasoning,
            ReadString(obj, "status"),
            ReadString(obj, "release_date"));
    }

    private static CatalogModelReasoning? ParseModelsDevReasoningOptions(JsonElement obj)
    {
        if (!obj.TryGetProperty("reasoning_options", out var options) || options.ValueKind != JsonValueKind.Array)
            return null;

        var efforts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool? supportsToggle = null;
        int? budgetMin = null;
        int? budgetMax = null;

        foreach (var item in options.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = ReadString(item, "type");
            if (string.Equals(type, "effort", StringComparison.OrdinalIgnoreCase)
                && item.TryGetProperty("values", out var values)
                && values.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in values.EnumerateArray())
                {
                    if (v.ValueKind == JsonValueKind.String
                        && v.GetString() is { } s
                        && ValidEffortNames.Contains(s.Trim()))
                    {
                        efforts.Add(s.Trim().ToLowerInvariant());
                    }
                }
            }
            else if (string.Equals(type, "toggle", StringComparison.OrdinalIgnoreCase))
            {
                supportsToggle = true;
            }
            else if (string.Equals(type, "budget_tokens", StringComparison.OrdinalIgnoreCase))
            {
                budgetMin = ReadInt(item, "min") ?? budgetMin;
                budgetMax = ReadInt(item, "max") ?? budgetMax;
            }
        }

        if (efforts.Count == 0 && supportsToggle != true && !budgetMin.HasValue && !budgetMax.HasValue)
            return null;

        var orderedEfforts = efforts.Count > 0
            ? efforts.OrderBy(e => EffortRank.GetValueOrDefault(e, 99)).ToList()
            : null;

        return new CatalogModelReasoning(
            SupportedEfforts: orderedEfforts,
            DefaultEffort: null,
            Mandatory: null,
            SupportsToggle: supportsToggle,
            BudgetTokensMin: budgetMin,
            BudgetTokensMax: budgetMax);
    }

    private static Dictionary<string, string> BuildLookupIndex(IEnumerable<CatalogModelMetadata> models)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models)
        {
            map.TryAdd(model.Id, model.Id);
            map.TryAdd(NormalizeCanonicalId(model.Id), model.Id);
            foreach (var alias in model.Aliases)
            {
                if (alias.Contains('/'))
                {
                    map.TryAdd(alias, model.Id);
                    map.TryAdd(NormalizeCanonicalId(alias), model.Id);
                }
            }
        }
        return map;
    }

    private static string? FindTargetForOpenRouter(
        string orId,
        string? canonicalSlug,
        string? hfId,
        Dictionary<string, CatalogModelMetadata> modelsById,
        Dictionary<string, string> lookup)
    {
        if (modelsById.ContainsKey(orId)) return orId;
        var normOr = NormalizeCanonicalId(orId);
        if (modelsById.ContainsKey(normOr)) return normOr;
        if (lookup.TryGetValue(orId, out var hit) || lookup.TryGetValue(normOr, out hit)) return hit;
        if (!string.IsNullOrWhiteSpace(canonicalSlug))
        {
            var normSlug = NormalizeCanonicalId(canonicalSlug);
            if (lookup.TryGetValue(canonicalSlug, out hit) || lookup.TryGetValue(normSlug, out hit)) return hit;
        }
        if (!string.IsNullOrWhiteSpace(hfId))
        {
            var normHf = NormalizeCanonicalId(hfId);
            if (lookup.TryGetValue(hfId, out hit) || lookup.TryGetValue(normHf, out hit)) return hit;
        }
        return null;
    }

    private static (CatalogModelMetadata Updated, bool AddedVariant) ApplyOpenRouterSupplement(
        CatalogModelMetadata existing,
        JsonElement orItem,
        string orId,
        string? canonicalSlug,
        string? hfId)
    {
        // 1. 补充别名（OpenRouter ID、canonical_slug、hugging_face_id）
        var aliases = new SortedSet<string>(existing.Aliases, StringComparer.OrdinalIgnoreCase);
        TryAddCleanAlias(aliases, existing.Id, orId);
        TryAddCleanAlias(aliases, existing.Id, canonicalSlug);
        TryAddCleanAlias(aliases, existing.Id, hfId);

        // 2. 补充 responses 能力（仅当规范记录尚未明确时）
        var supportedParams = ReadStringList(orItem, "supported_parameters");
        var orSupportsResponses = supportedParams.Contains("responses", StringComparer.OrdinalIgnoreCase);
        var capabilities = existing.Capabilities;
        if (capabilities.Responses == null && orSupportsResponses)
        {
            capabilities = capabilities with { Responses = true };
        }

        // 3. 解析 OpenRouter 的 reasoning 对象与 top_provider 上限
        CatalogModelReasoning? orReasoning = null;
        if (orItem.TryGetProperty("reasoning", out var rObj) && rObj.ValueKind == JsonValueKind.Object)
        {
            var efforts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rObj.TryGetProperty("supported_efforts", out var effArr) && effArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in effArr.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.String
                        && e.GetString() is { } s
                        && ValidEffortNames.Contains(s.Trim()))
                    {
                        efforts.Add(s.Trim().ToLowerInvariant());
                    }
                }
            }

            var defaultEffort = ReadString(rObj, "default_effort")?.Trim().ToLowerInvariant();
            if (defaultEffort != null && !ValidEffortNames.Contains(defaultEffort)) defaultEffort = null;
            var mandatory = ReadBool(rObj, "mandatory");

            if (efforts.Count > 0 || defaultEffort != null || mandatory.HasValue)
            {
                orReasoning = new CatalogModelReasoning(
                    SupportedEfforts: efforts.Count > 0 ? efforts.OrderBy(e => EffortRank.GetValueOrDefault(e, 99)).ToList() : null,
                    DefaultEffort: defaultEffort,
                    Mandatory: mandatory);
            }
        }

        // 白名单补洞到规范层：仅补 defaultEffort / mandatory，绝不覆盖原厂已声明的 supportedEfforts
        var canonicalReasoning = existing.Reasoning;
        if (orReasoning != null)
        {
            if (canonicalReasoning == null && orReasoning.SupportedEfforts is { Count: > 0 })
            {
                // 仅在规范层完全缺失 reasoning_options 且模型支持推理时，才暂不盲补 effort 到非 OpenRouter 端点；
                // 而是放到 openrouter variant，避免非 OpenRouter 端点 400。
            }
            else if (canonicalReasoning != null)
            {
                var nextDefault = canonicalReasoning.DefaultEffort;
                if (nextDefault == null
                    && orReasoning.DefaultEffort != null
                    && canonicalReasoning.SupportedEfforts != null
                    && canonicalReasoning.SupportedEfforts.Contains(orReasoning.DefaultEffort, StringComparer.OrdinalIgnoreCase))
                {
                    nextDefault = orReasoning.DefaultEffort;
                }

                var nextMandatory = canonicalReasoning.Mandatory ?? orReasoning.Mandatory;
                if (nextDefault != canonicalReasoning.DefaultEffort || nextMandatory != canonicalReasoning.Mandatory)
                {
                    canonicalReasoning = canonicalReasoning with
                    {
                        DefaultEffort = nextDefault,
                        Mandatory = nextMandatory
                    };
                }
            }
        }

        // 4. 仅在有真实差异时记录 providerVariants["openrouter"]
        var topContext = ReadLong(orItem, "top_provider", "context_length");
        if (topContext is < 1024) topContext = null;
        var topMaxOut = ReadLong(orItem, "top_provider", "max_completion_tokens");
        if (topMaxOut is <= 0) topMaxOut = null;
        var effectiveOrContext = topContext ?? existing.ContextLength;
        if (effectiveOrContext.HasValue && topMaxOut.HasValue && topMaxOut > effectiveOrContext) topMaxOut = null;

        var existingVariants = existing.ProviderVariants != null
            ? new Dictionary<string, CatalogProviderVariant>(existing.ProviderVariants, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, CatalogProviderVariant>(StringComparer.OrdinalIgnoreCase);

        existingVariants.TryGetValue("openrouter", out var existingOrVariant);
        var variantContext = topContext.HasValue && topContext != existing.ContextLength ? topContext : existingOrVariant?.ContextLength;
        var variantMaxOut = topMaxOut.HasValue && topMaxOut != existing.MaxOutputTokens ? topMaxOut : existingOrVariant?.MaxOutputTokens;
        var variantReasoning = DiffReasoning(canonicalReasoning, orReasoning) ?? existingOrVariant?.Reasoning;

        var addedVariant = false;
        if (variantContext.HasValue || variantMaxOut.HasValue || variantReasoning != null || existingOrVariant?.Capabilities != null)
        {
            existingVariants["openrouter"] = new CatalogProviderVariant(
                ContextLength: variantContext,
                MaxOutputTokens: variantMaxOut,
                Reasoning: variantReasoning,
                Capabilities: existingOrVariant?.Capabilities);
            addedVariant = true;
        }

        var updated = existing with
        {
            Aliases = aliases.Take(16).ToList(),
            Capabilities = capabilities,
            Reasoning = canonicalReasoning,
            ProviderVariants = existingVariants.Count > 0 ? existingVariants : null
        };
        return (updated, addedVariant);
    }

    private static CatalogModelReasoning? DiffReasoning(CatalogModelReasoning? canonical, CatalogModelReasoning? variant)
    {
        if (variant == null) return null;
        var sameEfforts = SequenceEqualIgnoreCase(canonical?.SupportedEfforts, variant.SupportedEfforts);
        var sameDefault = string.Equals(canonical?.DefaultEffort, variant.DefaultEffort, StringComparison.OrdinalIgnoreCase);
        var sameMandatory = canonical?.Mandatory == variant.Mandatory;
        if (sameEfforts && sameDefault && sameMandatory) return null;
        if (variant.SupportedEfforts == null && variant.DefaultEffort == null && !variant.Mandatory.HasValue) return null;

        return new CatalogModelReasoning(
            SupportedEfforts: !sameEfforts ? variant.SupportedEfforts : null,
            DefaultEffort: !sameDefault ? variant.DefaultEffort : null,
            Mandatory: !sameMandatory ? variant.Mandatory : null);
    }

    private static CatalogModelMetadata ApplyPatch(CatalogModelMetadata target, CatalogModelPatch patch)
    {
        var aliases = new SortedSet<string>(target.Aliases, StringComparer.OrdinalIgnoreCase);
        foreach (var a in patch.AddAliases ?? []) TryAddCleanAlias(aliases, target.Id, a);

        var capabilities = patch.Capabilities == null
            ? target.Capabilities
            : new CatalogModelCapabilities(
                Tools: patch.Capabilities.Tools ?? target.Capabilities.Tools,
                Reasoning: patch.Capabilities.Reasoning ?? target.Capabilities.Reasoning,
                StructuredOutput: patch.Capabilities.StructuredOutput ?? target.Capabilities.StructuredOutput,
                Responses: patch.Capabilities.Responses ?? target.Capabilities.Responses,
                Temperature: patch.Capabilities.Temperature ?? target.Capabilities.Temperature);

        var reasoning = patch.Reasoning == null
            ? target.Reasoning
            : new CatalogModelReasoning(
                SupportedEfforts: NormalizeEfforts(patch.Reasoning.SupportedEfforts) ?? target.Reasoning?.SupportedEfforts,
                DefaultEffort: patch.Reasoning.DefaultEffort?.Trim().ToLowerInvariant() ?? target.Reasoning?.DefaultEffort,
                Mandatory: patch.Reasoning.Mandatory ?? target.Reasoning?.Mandatory,
                SupportsToggle: patch.Reasoning.SupportsToggle ?? target.Reasoning?.SupportsToggle,
                BudgetTokensMin: patch.Reasoning.BudgetTokensMin ?? target.Reasoning?.BudgetTokensMin,
                BudgetTokensMax: patch.Reasoning.BudgetTokensMax ?? target.Reasoning?.BudgetTokensMax);

        var variants = target.ProviderVariants != null
            ? new Dictionary<string, CatalogProviderVariant>(target.ProviderVariants, StringComparer.OrdinalIgnoreCase)
            : null;
        if (patch.ProviderVariants is { Count: > 0 })
        {
            variants ??= new Dictionary<string, CatalogProviderVariant>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in patch.ProviderVariants) variants[k.Trim().ToLowerInvariant()] = v;
        }

        return target with
        {
            Name = string.IsNullOrWhiteSpace(patch.Name) ? target.Name : patch.Name.Trim(),
            Family = patch.Family ?? target.Family,
            Aliases = aliases.ToList(),
            ContextLength = patch.ContextLength ?? target.ContextLength,
            MaxOutputTokens = patch.MaxOutputTokens ?? target.MaxOutputTokens,
            InputModalities = patch.InputModalities is { Count: > 0 } ? patch.InputModalities : target.InputModalities,
            OutputModalities = patch.OutputModalities is { Count: > 0 } ? patch.OutputModalities : target.OutputModalities,
            Capabilities = capabilities,
            Reasoning = reasoning,
            Status = patch.Status ?? target.Status,
            ReleaseDate = patch.ReleaseDate ?? target.ReleaseDate,
            ProviderVariants = variants is { Count: > 0 } ? variants : null
        };
    }

    private static CatalogModelMetadata ToAddedModel(CatalogModelOverrideAdd item) => new(
        Id: item.Id.Trim(),
        Name: string.IsNullOrWhiteSpace(item.Name) ? item.Id.Trim() : item.Name.Trim(),
        Family: item.Family,
        Aliases: item.Aliases?.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList() ?? [],
        ContextLength: item.ContextLength,
        MaxOutputTokens: item.MaxOutputTokens,
        InputModalities: item.InputModalities ?? ["text"],
        OutputModalities: item.OutputModalities ?? ["text"],
        Capabilities: item.Capabilities ?? new CatalogModelCapabilities(),
        Reasoning: item.Reasoning != null
            ? item.Reasoning with { SupportedEfforts = NormalizeEfforts(item.Reasoning.SupportedEfforts) }
            : null,
        Status: item.Status ?? "active",
        ReleaseDate: item.ReleaseDate,
        ProviderVariants: item.ProviderVariants is { Count: > 0 } ? item.ProviderVariants : null);

    private static IReadOnlyList<string>? NormalizeEfforts(IReadOnlyList<string>? efforts)
    {
        if (efforts is not { Count: > 0 }) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in efforts)
        {
            if (!string.IsNullOrWhiteSpace(e) && ValidEffortNames.Contains(e.Trim()))
                set.Add(e.Trim().ToLowerInvariant());
        }
        return set.Count > 0 ? set.OrderBy(e => EffortRank.GetValueOrDefault(e, 99)).ToList() : null;
    }

    private static void TryAddCleanAlias(SortedSet<string> aliases, string canonicalId, string? rawAlias)
    {
        if (string.IsNullOrWhiteSpace(rawAlias)) return;
        var trimmed = rawAlias.Trim();
        if (trimmed.Length is 0 or > 96) return;
        if (string.Equals(trimmed, canonicalId, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var prefix in NoisyAliasPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
        }
        if (ShouldSkipRawModelId(trimmed)) return;
        aliases.Add(trimmed);
    }

    private static bool SequenceEqualIgnoreCase(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private sealed record ObservedModelEntry(
        string ProviderId,
        string RawModelId,
        int Priority,
        bool IsFirstParty,
        string? Name,
        string? Family,
        long? ContextLength,
        long? MaxOutputTokens,
        List<string> InputModalities,
        List<string> OutputModalities,
        CatalogModelCapabilities Capabilities,
        CatalogModelReasoning? Reasoning,
        string? Status,
        string? ReleaseDate);

    private sealed class MutableModelBucket(string canonicalId)
    {
        private readonly List<ObservedModelEntry> _entries = [];
        private readonly SortedSet<string> _aliases = new(StringComparer.OrdinalIgnoreCase);

        public void AddObservation(ObservedModelEntry entry) => _entries.Add(entry);
        public void AddAlias(string? alias) => TryAddCleanAlias(_aliases, canonicalId, alias);

        public CatalogModelMetadata? Build()
        {
            if (_entries.Count == 0) return null;
            var ordered = _entries
                .OrderByDescending(e => e.Priority)
                .ThenBy(e => e.ProviderId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var primary = ordered[0];
            var name = ordered.Select(e => e.Name).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? canonicalId;
            var family = ordered.Select(e => e.Family).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            var contextLength = ordered.Select(e => e.ContextLength).FirstOrDefault(v => v.HasValue);
            var maxOutput = ordered.Select(e => e.MaxOutputTokens).FirstOrDefault(v => v.HasValue);
            if (contextLength.HasValue && maxOutput.HasValue && maxOutput > contextLength)
                maxOutput = null;

            var inputModalities = ordered.FirstOrDefault(e => e.InputModalities.Count > 0)?.InputModalities
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            var outputModalities = ordered.FirstOrDefault(e => e.OutputModalities.Count > 0)?.OutputModalities
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

            var capabilities = new CatalogModelCapabilities(
                Tools: ordered.Select(e => e.Capabilities.Tools).FirstOrDefault(v => v.HasValue),
                Reasoning: ordered.Select(e => e.Capabilities.Reasoning).FirstOrDefault(v => v.HasValue),
                StructuredOutput: ordered.Select(e => e.Capabilities.StructuredOutput).FirstOrDefault(v => v.HasValue),
                Responses: ordered.Any(e => e.Capabilities.Responses == true) ? true : null,
                Temperature: ordered.Select(e => e.Capabilities.Temperature).FirstOrDefault(v => v.HasValue));

            var reasoning = ordered.Select(e => e.Reasoning).FirstOrDefault(r => r != null);

            // 状态以最高优先级为准（只要高优先级没标 deprecated，就不被低优先级镜像标成 deprecated）
            var status = primary.Status ?? "active";
            var releaseDate = ordered.Select(e => e.ReleaseDate).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

            // 若 models.dev 中同时存在原厂记录和 openrouter 记录，提取 openrouter 差异为 variant
            Dictionary<string, CatalogProviderVariant>? variants = null;
            var orEntry = ordered.FirstOrDefault(e => string.Equals(e.ProviderId, "openrouter", StringComparison.OrdinalIgnoreCase));
            if (orEntry != null && !ReferenceEquals(orEntry, primary))
            {
                var diffReasoning = DiffReasoning(reasoning, orEntry.Reasoning);
                var diffContext = orEntry.ContextLength.HasValue && orEntry.ContextLength != contextLength ? orEntry.ContextLength : null;
                var diffMaxOut = orEntry.MaxOutputTokens.HasValue && orEntry.MaxOutputTokens != maxOutput ? orEntry.MaxOutputTokens : null;
                if (diffReasoning != null || diffContext.HasValue || diffMaxOut.HasValue)
                {
                    variants = new Dictionary<string, CatalogProviderVariant>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["openrouter"] = new CatalogProviderVariant(diffContext, diffMaxOut, diffReasoning)
                    };
                }
            }

            return new CatalogModelMetadata(
                Id: canonicalId,
                Name: name,
                Family: family,
                Aliases: _aliases.Take(16).ToList(),
                ContextLength: contextLength,
                MaxOutputTokens: maxOutput,
                InputModalities: inputModalities,
                OutputModalities: outputModalities,
                Capabilities: capabilities,
                Reasoning: reasoning,
                Status: status,
                ReleaseDate: releaseDate,
                ProviderVariants: variants);
        }
    }

    private static string? ReadString(JsonElement obj, params string[] path)
    {
        var current = obj;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return null;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString()?.Trim() : null;
    }

    private static bool? ReadBool(JsonElement obj, params string[] path)
    {
        var current = obj;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return null;
        }
        return current.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static long? ReadLong(JsonElement obj, params string[] path)
    {
        var current = obj;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return null;
        }
        return current.ValueKind == JsonValueKind.Number && current.TryGetInt64(out var v) ? v : null;
    }

    private static int? ReadInt(JsonElement obj, params string[] path)
    {
        var current = obj;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return null;
        }
        return current.ValueKind == JsonValueKind.Number && current.TryGetInt32(out var v) ? v : null;
    }

    private static List<string> ReadStringList(JsonElement obj, params string[] path)
    {
        var current = obj;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return [];
        }
        if (current.ValueKind != JsonValueKind.Array) return [];
        var result = new List<string>();
        foreach (var item in current.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                result.Add(text.Trim().ToLowerInvariant());
        }
        return result;
    }
}
