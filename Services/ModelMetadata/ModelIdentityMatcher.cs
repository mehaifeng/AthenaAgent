using Athena.UI.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

namespace Athena.UI.Services.ModelMetadata;

/// <summary>纯本地、确定性的外来模型身份匹配器。</summary>
public sealed class ModelIdentityMatcher
{
    public const int MatcherRulesVersion = 4;

    private static readonly Dictionary<string, string> AuthorAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["openai"] = "openai",
        ["anthropic"] = "anthropic",
        ["google"] = "google",
        ["gemini"] = "google",
        ["deepseek"] = "deepseek",
        ["deepseek-ai"] = "deepseek",
        ["qwen"] = "qwen",
        ["alibaba"] = "qwen",
        ["alibaba-cn"] = "qwen",
        ["dashscope"] = "qwen",
        ["z-ai"] = "z-ai",
        ["zhipu"] = "z-ai",
        ["zhipuai"] = "z-ai",
        ["zai"] = "z-ai",
        ["minimax"] = "minimax",
        ["minimax-cn"] = "minimax",
        ["moonshot"] = "moonshotai",
        ["moonshotai"] = "moonshotai",
        ["moonshotai-cn"] = "moonshotai",
        ["kimi"] = "moonshotai",
        ["x-ai"] = "x-ai",
        ["xai"] = "x-ai",
        ["mistral"] = "mistralai",
        ["mistralai"] = "mistralai",
        ["cohere"] = "cohere",
        ["meta"] = "meta-llama",
        ["meta-llama"] = "meta-llama",
        ["nvidia"] = "nvidia",
        ["xiaomi"] = "xiaomi",
        ["stepfun"] = "stepfun",
        ["stepfun-ai"] = "stepfun",
        ["volcengine"] = "bytedance-seed",
        ["bytedance"] = "bytedance-seed",
        ["bytedance-seed"] = "bytedance-seed"
    };

    private static readonly Dictionary<string, string> PresetAuthors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OpenAI"] = "openai",
        ["Anthropic"] = "anthropic",
        ["Google"] = "google",
        ["Gemini"] = "google",
        ["DeepSeek"] = "deepseek",
        ["Alibaba"] = "qwen",
        ["DashScope"] = "qwen",
        ["Qwen"] = "qwen",
        ["Zhipu"] = "z-ai",
        ["ZhipuAI"] = "z-ai",
        ["Zai"] = "z-ai",
        ["Minimax"] = "minimax",
        ["Moonshot"] = "moonshotai",
        ["MoonshotAI"] = "moonshotai",
        ["Kimi"] = "moonshotai",
        ["xAI"] = "x-ai",
        ["Mistral"] = "mistralai",
        ["Cohere"] = "cohere",
        ["Xiaomi"] = "xiaomi",
        ["StepFun"] = "stepfun",
        ["Volcengine"] = "bytedance-seed"
    };

    private static readonly Dictionary<string, string> HostAuthors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["api.openai.com"] = "openai",
        ["api.anthropic.com"] = "anthropic",
        ["generativelanguage.googleapis.com"] = "google",
        ["api.deepseek.com"] = "deepseek",
        ["dashscope.aliyuncs.com"] = "qwen",
        ["dashscope-intl.aliyuncs.com"] = "qwen",
        ["open.bigmodel.cn"] = "z-ai",
        ["api.z.ai"] = "z-ai",
        ["api.minimaxi.com"] = "minimax",
        ["api.minimax.io"] = "minimax",
        ["api.minimax.chat"] = "minimax",
        ["api.minimax.cn"] = "minimax",
        ["api.moonshot.cn"] = "moonshotai",
        ["api.moonshot.ai"] = "moonshotai",
        ["api.x.ai"] = "x-ai",
        ["api.mistral.ai"] = "mistralai",
        ["api.cohere.com"] = "cohere",
        ["api.cohere.ai"] = "cohere",
        ["api.xiaomimimo.com"] = "xiaomi",
        ["api.stepfun.com"] = "stepfun",
        ["ark.cn-beijing.volces.com"] = "bytedance-seed"
    };

    private static readonly string[] ConflictFeatures =
    [
        "mini", "pro", "max", "flash", "lite", "coder", "vision", "reasoner",
        "preview", "latest", "free", "thinking", "online", "awq", "gguf", "int4"
    ];

    // Serving-tier suffixes that change latency rather than model identity/capability.
    // Keep this list deliberately narrow; architectural variants remain hard evidence.
    private static readonly string[] DeliveryOnlySuffixes = ["highspeed"];
    private readonly ConditionalWeakTable<ModelCatalogSnapshot, CatalogReferences> _catalogReferences = new();

    public static string CanonicalizeAuthor(string author)
    {
        var trimmed = author.Trim();
        return AuthorAliases.TryGetValue(trimmed, out var canonical)
            ? canonical
            : trimmed.ToLowerInvariant();
    }

    /// <summary>
    /// 判定某供应商 BaseUrl 是否为该目录模型的确认原厂直连端点（不含任何聚合或中转商）。
    /// </summary>
    public static bool IsOfficialVendorEndpoint(string? baseUrl, CatalogModelMetadata model)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            || !HostAuthors.TryGetValue(uri.Host, out var hostAuthor))
        {
            return false;
        }

        if (!TrySplitQualified(model.Id, out var modelAuthor, out _))
        {
            return false;
        }

        return string.Equals(CanonicalizeAuthor(hostAuthor), CanonicalizeAuthor(modelAuthor), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CatalogReferences
    {
        internal readonly Dictionary<string, List<int>> Keys = new(StringComparer.OrdinalIgnoreCase);

        public CatalogReferences(ModelCatalogSnapshot snapshot)
        {
            for (var i = 0; i < snapshot.Models.Count; i++)
            {
                var model = snapshot.Models[i];
                Add(model.Id, i);
                if (TrySplitQualified(model.Id, out var author, out var slug))
                {
                    Add(slug, i);
                    Add($"{CanonicalizeAuthor(author)}/{slug}", i);
                }

                if (model.Aliases is { Count: > 0 })
                {
                    foreach (var alias in model.Aliases)
                    {
                        Add(alias, i);
                        if (TrySplitQualified(alias, out var aliasAuthor, out var aliasSlug))
                        {
                            Add(aliasSlug, i);
                            Add($"{CanonicalizeAuthor(aliasAuthor)}/{aliasSlug}", i);
                        }
                    }
                }
            }
        }

        private void Add(string? key, int index)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            AddKey(key, index);
            AddKey(Normalize(key), index);
        }

        private void AddKey(string key, int index)
        {
            if (!Keys.TryGetValue(key, out var list)) Keys.Add(key, list = []);
            if (list.Count == 0 || list[^1] != index) list.Add(index);
        }
    }

    private CatalogModelMetadata[] PossibleMatches(ExternalModelIdentity identity, string external, ModelCatalogSnapshot snapshot)
    {
        var keys = _catalogReferences.GetValue(snapshot, static s => new CatalogReferences(s)).Keys;
        var indices = new SortedSet<int>();
        void Find(string key)
        {
            if (keys.TryGetValue(key, out var found)) indices.UnionWith(found);
        }

        var unwrapped = UnwrapProtocolPrefix(external);
        var normalized = Normalize(unwrapped);
        Find(external);
        Find(unwrapped);
        Find(normalized);
        foreach (var suffix in EnumerateQualifiedIdentitySuffixes(external))
        {
            Find(suffix);
            Find(Normalize(suffix));
            if (TrySplitQualified(suffix, out var suffixAuthor, out var suffixSlug))
            {
                Find(Normalize($"{CanonicalizeAuthor(suffixAuthor)}/{suffixSlug}"));
            }
        }

        if (TryGetStrongAuthor(identity, out var author))
        {
            Find(Normalize($"{author}/{unwrapped}"));
        }

        foreach (var suffix in DeliveryOnlySuffixes)
        {
            if (normalized.EndsWith("-" + suffix, StringComparison.Ordinal))
            {
                Find(normalized[..^(suffix.Length + 1)]);
            }
        }

        return indices.Select(index => snapshot.Models[index]).ToArray();
    }

    public ModelMatchResult Match(
        ExternalModelIdentity identity,
        ModelCatalogSnapshot snapshot,
        ProviderModelMetadataProfile? profile = null,
        bool includeSuggestions = true)
    {
        if (profile?.BindingMode == ModelMetadataBindingMode.CustomOnly)
            return Result(ModelMatchStatus.CustomOnly, snapshot);

        if (profile?.BindingMode == ModelMetadataBindingMode.PinnedCatalog)
        {
            var pinnedId = profile.PinnedCatalogModelId;
            var pinned = string.IsNullOrWhiteSpace(pinnedId)
                ? null
                : snapshot.Models.FirstOrDefault(model =>
                    string.Equals(model.Id, pinnedId, StringComparison.Ordinal)
                    || model.Aliases.Any(alias => string.Equals(alias, pinnedId, StringComparison.Ordinal)));
            return pinned == null
                ? Result(ModelMatchStatus.PinnedModelMissing, snapshot)
                : Matched(pinned, "M0", 100, snapshot);
        }

        var external = identity.ExternalModelId.Trim();
        if (external.Length == 0) return Result(ModelMatchStatus.Unmatched, snapshot);

        var possible = PossibleMatches(identity, external, snapshot);
        var layers = new (string Name, int Score, Func<CatalogModelMetadata, bool> Predicate)[]
        {
            ("M1", 99, model => string.Equals(external, model.Id, StringComparison.Ordinal)),
            ("M2", 98, model => MatchesExactQualifiedAlias(external, model)),
            ("M3", 97, model => MatchesProtocolUnwrapped(external, model)),
            ("M4", 96, model => MatchesExplicitAuthorAndSlug(external, model)),
            ("M4N", 95, model => MatchesNormalizedQualifiedReference(external, model)),
            ("M5", 94, model => MatchesStrongHintsPrimarySlug(identity, external, model)),
            ("M5A", 93, model => MatchesStrongHintsAlias(identity, external, model)),
            ("M6", 92, model => MatchesSafeNormalized(identity, external, model)),
            ("M7", 91, model => MatchesUniqueBareSlugAlias(external, model)),
            ("M8", 90, model => MatchesUniqueDeliveryAlias(external, model))
        };

        foreach (var layer in layers)
        {
            var allMatches = possible.Where(layer.Predicate).ToList();
            if (allMatches.Count == 0) continue;

            // 优先在未弃用的活跃模型里决断；仅当该层没有活跃匹配时才退回到已弃用模型
            // （保证仍在服役的老模型如 gpt-4o / gpt-4.1 仍可命中并附带弃用提示）。
            var activeMatches = allMatches.Where(model => !model.IsDeprecated).ToList();
            var candidatesAtLayer = activeMatches.Count > 0 ? activeMatches : allMatches;

            if (candidatesAtLayer.Count == 1)
                return Matched(candidatesAtLayer[0], layer.Name, layer.Score, snapshot);

            return new ModelMatchResult(
                ModelMatchStatus.Ambiguous, null, layer.Name, layer.Score, null, null, false,
                candidatesAtLayer.Select(model => new ModelMatchCandidate(model.Id, layer.Score, layer.Name, [])).ToList(),
                [], snapshot.CatalogRevision, false);
        }

        // Fuzzy suggestions can never supply capabilities. The picker only needs automatic matches.
        if (!includeSuggestions) return Result(ModelMatchStatus.Unmatched, snapshot);

        var candidates = new List<ModelMatchCandidate>();
        var allConflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in snapshot.Models.Where(model => !model.IsDeprecated))
        {
            var conflicts = FindHardConflicts(external, model);
            foreach (var conflict in conflicts) allConflicts.Add(conflict);
            if (conflicts.Count > 0) continue;
            var similarity = Similarity(external, model.Id);
            if (similarity < 0.60) continue;
            var score = (int)Math.Round(75 + 14 * (similarity - 0.60) / 0.40, MidpointRounding.AwayFromZero);
            candidates.Add(new ModelMatchCandidate(model.Id, Math.Clamp(score, 75, 89), $"Fuzzy-v{MatcherRulesVersion}", []));
        }

        candidates = candidates.OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.CatalogModelId, StringComparer.Ordinal)
            .Take(8).ToList();
        return new ModelMatchResult(
            candidates.Count > 1 && candidates[0].Score - candidates[1].Score < 8
                ? ModelMatchStatus.Ambiguous
                : ModelMatchStatus.Unmatched,
            null, null, candidates.FirstOrDefault()?.Score,
            candidates.Skip(1).FirstOrDefault()?.Score,
            candidates.Count > 1 ? candidates[0].Score - candidates[1].Score : null,
            false, candidates, allConflicts.ToList(), snapshot.CatalogRevision, false);
    }

    private static ModelMatchResult Matched(CatalogModelMetadata model, string layer, int score, ModelCatalogSnapshot snapshot) =>
        new(ModelMatchStatus.Matched, model.Id, layer, score, null, null, true,
            [new ModelMatchCandidate(model.Id, score, layer, [])], [], snapshot.CatalogRevision, model.IsDeprecated);

    private static ModelMatchResult Result(ModelMatchStatus status, ModelCatalogSnapshot snapshot) =>
        new(status, null, null, null, null, null, false, [], [], snapshot.CatalogRevision, false);

    private static bool MatchesExactQualifiedAlias(string external, CatalogModelMetadata model)
    {
        if (!external.Contains('/')) return false;
        if (!HasRouteVariant(external) && HasRouteVariant(model.Id)) return false;
        return model.Aliases.Any(alias => alias.Contains('/') && string.Equals(external, alias, StringComparison.Ordinal));
    }

    private static bool MatchesProtocolUnwrapped(string external, CatalogModelMetadata model)
    {
        if (!external.StartsWith("models/", StringComparison.Ordinal)) return false;
        var value = external["models/".Length..];
        return string.Equals(value, model.Id, StringComparison.Ordinal)
            || model.Aliases.Any(alias => string.Equals(value, alias, StringComparison.Ordinal));
    }

    private static bool MatchesExplicitAuthorAndSlug(string external, CatalogModelMetadata model)
    {
        if (!TrySplitQualified(external, out var author, out var slug)) return false;
        var canonicalAuthor = CanonicalizeAuthor(author);
        if (TrySplitQualified(model.Id, out var modelAuthor, out var modelSlug)
            && string.Equals(canonicalAuthor, CanonicalizeAuthor(modelAuthor), StringComparison.OrdinalIgnoreCase)
            && string.Equals(slug, modelSlug, StringComparison.Ordinal))
        {
            return true;
        }

        if (!HasRouteVariant(external) && HasRouteVariant(model.Id)) return false;
        return model.Aliases.Any(alias =>
            TrySplitQualified(alias, out var aliasAuthor, out var aliasSlug)
            && string.Equals(canonicalAuthor, CanonicalizeAuthor(aliasAuthor), StringComparison.OrdinalIgnoreCase)
            && string.Equals(slug, aliasSlug, StringComparison.Ordinal));
    }

    private static bool MatchesNormalizedQualifiedReference(string external, CatalogModelMetadata model)
    {
        if (MatchesQualifiedReference(external, model.Id)) return true;
        if (!HasRouteVariant(external) && HasRouteVariant(model.Id)) return false;
        foreach (var alias in model.Aliases)
        {
            if (alias.Contains('/') && MatchesQualifiedReference(external, alias))
                return true;
        }
        return false;
    }

    private static bool MatchesQualifiedReference(string external, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || !TrySplitQualified(reference, out var refAuthor, out var refSlug))
            return false;
        if (!HasRouteVariant(external) && HasRouteVariant(reference))
            return false;

        var canonicalRef = Normalize($"{CanonicalizeAuthor(refAuthor)}/{refSlug}");
        foreach (var candidate in EnumerateQualifiedIdentitySuffixes(external))
        {
            if (TrySplitQualified(candidate, out var candAuthor, out var candSlug))
            {
                var canonicalCand = Normalize($"{CanonicalizeAuthor(candAuthor)}/{candSlug}");
                if (string.Equals(canonicalCand, canonicalRef, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static IEnumerable<string> EnumerateQualifiedIdentitySuffixes(string external)
    {
        var segments = UnwrapProtocolPrefix(external)
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index <= segments.Length - 2; index++)
        {
            yield return string.Join('/', segments[index..]);
        }
    }

    private static bool HasRouteVariant(string value)
    {
        var leaf = Slug(UnwrapProtocolPrefix(value));
        return leaf.Contains(':');
    }

    private static bool MatchesStrongHintsPrimarySlug(ExternalModelIdentity identity, string external, CatalogModelMetadata model)
    {
        if (!TryGetStrongAuthor(identity, out var author)
            || !TrySplitQualified(model.Id, out var modelAuthor, out var modelSlug))
            return false;
        if (!string.Equals(CanonicalizeAuthor(author), CanonicalizeAuthor(modelAuthor), StringComparison.OrdinalIgnoreCase))
            return false;

        var unwrapped = UnwrapProtocolPrefix(external);
        return string.Equals(unwrapped, modelSlug, StringComparison.Ordinal);
    }

    private static bool MatchesStrongHintsAlias(ExternalModelIdentity identity, string external, CatalogModelMetadata model)
    {
        if (!TryGetStrongAuthor(identity, out var author)
            || !TrySplitQualified(model.Id, out var modelAuthor, out _))
            return false;
        if (!string.Equals(CanonicalizeAuthor(author), CanonicalizeAuthor(modelAuthor), StringComparison.OrdinalIgnoreCase))
            return false;

        var unwrapped = UnwrapProtocolPrefix(external);
        return model.Aliases.Any(alias =>
            !alias.Contains('/') && string.Equals(unwrapped, alias, StringComparison.Ordinal));
    }

    private static bool MatchesSafeNormalized(ExternalModelIdentity identity, string external, CatalogModelMetadata model)
    {
        if (!TryGetStrongAuthor(identity, out var author)
            || !TrySplitQualified(model.Id, out var modelAuthor, out var modelSlug))
            return false;
        if (!string.Equals(CanonicalizeAuthor(author), CanonicalizeAuthor(modelAuthor), StringComparison.OrdinalIgnoreCase))
            return false;

        var normalizedExternal = Normalize(UnwrapProtocolPrefix(external));
        if (string.Equals(normalizedExternal, Normalize(modelSlug), StringComparison.Ordinal)) return true;
        return model.Aliases.Any(alias =>
        {
            var leaf = alias.Contains('/') ? Slug(alias) : alias;
            return string.Equals(normalizedExternal, Normalize(leaf), StringComparison.Ordinal);
        });
    }

    private static bool MatchesUniqueBareSlugAlias(string external, CatalogModelMetadata model)
    {
        var unwrapped = UnwrapProtocolPrefix(external);
        if (unwrapped.Contains('/')) return false;
        var normalizedExternal = Normalize(unwrapped);

        if (TrySplitQualified(model.Id, out _, out var modelSlug)
            && string.Equals(normalizedExternal, Normalize(modelSlug), StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var alias in model.Aliases)
        {
            if (HasRouteVariant(alias) && !HasRouteVariant(unwrapped)) continue;
            var leaf = alias.Contains('/') ? Slug(alias) : alias;
            if (string.Equals(normalizedExternal, Normalize(leaf), StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool MatchesUniqueDeliveryAlias(string external, CatalogModelMetadata model)
    {
        var unwrapped = UnwrapProtocolPrefix(external);
        if (unwrapped.Contains('/')) return false;

        var normalized = Normalize(unwrapped);
        foreach (var suffix in DeliveryOnlySuffixes)
        {
            var marker = $"-{suffix}";
            if (!normalized.EndsWith(marker, StringComparison.Ordinal)) continue;
            var stripped = normalized[..^marker.Length];
            if (TrySplitQualified(model.Id, out _, out var modelSlug)
                && string.Equals(stripped, Normalize(modelSlug), StringComparison.Ordinal))
                return true;
            if (model.Aliases.Any(alias =>
                !HasRouteVariant(alias)
                && string.Equals(stripped, Normalize(alias.Contains('/') ? Slug(alias) : alias), StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static bool TryGetStrongAuthor(ExternalModelIdentity identity, out string author)
    {
        var preset = identity.ProviderPreset != null && PresetAuthors.TryGetValue(identity.ProviderPreset.Trim(), out var p) ? p : null;
        var host = identity.BaseUrlHost != null && HostAuthors.TryGetValue(identity.BaseUrlHost.Trim(), out var h) ? h : null;
        if (preset != null && host != null
            && string.Equals(CanonicalizeAuthor(preset), CanonicalizeAuthor(host), StringComparison.OrdinalIgnoreCase))
        {
            author = CanonicalizeAuthor(preset);
            return true;
        }
        author = string.Empty;
        return false;
    }

    private static List<string> FindHardConflicts(string external, CatalogModelMetadata model)
    {
        var conflicts = new List<string>();
        if (TrySplitQualified(external, out var externalAuthor, out _)
            && TrySplitQualified(model.Id, out var modelAuthor, out _))
        {
            if (!string.Equals(CanonicalizeAuthor(externalAuthor), CanonicalizeAuthor(modelAuthor), StringComparison.OrdinalIgnoreCase))
                conflicts.Add("author");
        }
        var a = FeatureSet(external);
        var b = FeatureSet(model.Id);
        foreach (var feature in ConflictFeatures)
        {
            if (a.Contains(feature) != b.Contains(feature) && (a.Contains(feature) || b.Contains(feature)))
                conflicts.Add(feature);
        }
        foreach (var scale in new[] { "7b", "32b", "72b" })
        {
            if (a.Contains(scale) != b.Contains(scale) && (a.Contains(scale) || b.Contains(scale)))
                conflicts.Add("scale");
        }
        return conflicts.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string UnwrapProtocolPrefix(string value) =>
        value.StartsWith("models/", StringComparison.Ordinal) ? value["models/".Length..] : value;

    private static double Similarity(string external, string candidate)
    {
        var a = Slug(external);
        var b = Slug(candidate);
        var aTokens = TokenSet(a);
        var bTokens = TokenSet(b);
        var common = aTokens.Count(bTokens.Contains);
        var union = aTokens.Count + bTokens.Count - common;
        var jaccard = union == 0 ? 0 : (double)common / union;
        var feature = union == 0 ? 0.5 : jaccard;
        if (0.45 * jaccard + 0.35 + 0.20 * feature < 0.60) return 0;
        var edit = 1.0 - (double)Levenshtein(a, b) / Math.Max(1, Math.Max(a.Length, b.Length));
        return 0.45 * jaccard + 0.35 * edit + 0.20 * feature;
    }

    private static bool TrySplitQualified(string value, out string author, out string slug)
    {
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1)
        {
            author = slug = string.Empty;
            return false;
        }
        author = value[..slash];
        slug = value[(slash + 1)..];
        return true;
    }

    private static string Normalize(string value)
    {
        var normalized = value.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(normalized.Length);
        var separator = false;
        foreach (var c in normalized)
        {
            if (char.IsLetterOrDigit(c) || c is ':' or '/')
            {
                builder.Append(c);
                separator = false;
            }
            else if (!separator)
            {
                builder.Append('-');
                separator = true;
            }
        }
        return builder.ToString().Trim('-');
    }

    private static string Slug(string value) => value.Contains('/') ? value[(value.LastIndexOf('/') + 1)..] : value;
    private static HashSet<string> TokenSet(string value) => Normalize(value).Split(['-', '/', ':'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    private static HashSet<string> FeatureSet(string value) => TokenSet(value);

    private static int Levenshtein(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var current = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
