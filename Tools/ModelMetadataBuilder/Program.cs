using Athena.ModelMetadataBuilder.Pipeline;
using Athena.ModelMetadataBuilder.Sources;
using Athena.UI.Models;
using Athena.UI.Services.ModelMetadata;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.ModelMetadataBuilder;

internal static class Program
{
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions OverridesJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static async Task<int> Main(string[] args)
    {
        try
        {
            var options = ParseArgs(args);
            if (options.ShowHelp)
            {
                PrintHelp();
                return 0;
            }

            if (options.CheckOnly)
            {
                return RunCheck(options.OutputPath);
            }

            var modelsDevCache = options.CacheDir != null ? Path.Combine(options.CacheDir, "models-dev.json") : null;
            var openRouterCache = options.CacheDir != null ? Path.Combine(options.CacheDir, "openrouter-models.json") : null;

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var modelsDevDoc = await UpstreamSourceFetcher.FetchJsonAsync(
                UpstreamSourceFetcher.ModelsDevUrl, modelsDevCache, options.RefreshCache, cts.Token);

            JsonDocument? openRouterDoc = null;
            if (!options.NoOpenRouter)
            {
                openRouterDoc = await UpstreamSourceFetcher.FetchJsonAsync(
                    UpstreamSourceFetcher.OpenRouterSupplementUrl, openRouterCache, options.RefreshCache, cts.Token);
            }

            CatalogOverridesFile? overrides = null;
            if (File.Exists(options.OverridesPath))
            {
                var overridesText = await File.ReadAllTextAsync(options.OverridesPath, cts.Token);
                overrides = JsonSerializer.Deserialize<CatalogOverridesFile>(overridesText, OverridesJsonOptions);
            }

            var catalogVersion = options.CatalogVersion ?? DateTime.UtcNow.ToString("yyyy.MM.dd");
            var buildResult = CatalogBuilderPipeline.Build(
                modelsDevDoc.RootElement,
                openRouterDoc?.RootElement,
                overrides,
                catalogVersion,
                DateTimeOffset.UtcNow);
            openRouterDoc?.Dispose();

            RunMatcherSmokeChecks(buildResult.Snapshot);

            ModelCatalogSnapshot? previous = null;
            if (File.Exists(options.OutputPath))
            {
                try { previous = BundledModelMetadataCatalog.LoadFromFile(options.OutputPath); }
                catch { previous = null; }
            }

            var json = JsonSerializer.Serialize(buildResult.Snapshot, OutputJsonOptions);
            var fullOutput = Path.GetFullPath(options.OutputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
            var tempFile = fullOutput + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(tempFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cts.Token);
            File.Move(tempFile, fullOutput, overwrite: true);

            // 立即回读校验
            var verified = BundledModelMetadataCatalog.LoadFromFile(fullOutput);

            PrintBuildReport(verified, buildResult.Stats, previous, fullOutput, json.Length);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    private static int RunCheck(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            Console.Error.WriteLine($"[ERROR] Catalog file not found: {fullPath}");
            return 1;
        }

        var snapshot = BundledModelMetadataCatalog.LoadFromFile(fullPath);
        RunMatcherSmokeChecks(snapshot);
        Console.WriteLine($"[OK] Catalog verified: version={snapshot.CatalogVersion}, models={snapshot.Models.Count}, hash={snapshot.ContentHash[..12]}...");
        return 0;
    }

    private static void RunMatcherSmokeChecks(ModelCatalogSnapshot snapshot)
    {
        var matcher = new ModelIdentityMatcher();
        var probes = new (string Preset, string Host, string ExternalId, string ExpectedPrefix)[]
        {
            ("OpenAI", "api.openai.com", "gpt-4o", "openai/gpt-4o"),
            ("Anthropic", "api.anthropic.com", "claude-opus-5", "anthropic/claude-opus-5"),
            ("Google", "generativelanguage.googleapis.com", "gemini-2.5-pro", "google/gemini-2.5-pro"),
            ("DeepSeek", "api.deepseek.com", "deepseek-v4-pro", "deepseek/deepseek-v4-pro"),
            ("Zhipu", "open.bigmodel.cn", "glm-5.1", "z-ai/glm-5.1"),
            ("OpenRouter", "openrouter.ai", "anthropic/claude-opus-5", "anthropic/claude-opus-5"),
            ("OrcaRouter", "api.orcarouter.ai", "deepseek/deepseek-v4-pro", "deepseek/deepseek-v4-pro")
        };

        var matchedCount = 0;
        foreach (var (preset, host, externalId, expected) in probes)
        {
            var result = matcher.Match(new ExternalModelIdentity("smoke", preset, host, externalId), snapshot);
            if (result.Status == ModelMatchStatus.Matched && string.Equals(result.SelectedCatalogModelId, expected, StringComparison.OrdinalIgnoreCase))
            {
                matchedCount++;
            }
            else
            {
                Console.WriteLine($"[smoke-warn] {preset}/{externalId} -> status={result.Status}, matched={result.SelectedCatalogModelId ?? "null"} (expected {expected})");
            }
        }
        Console.WriteLine($"[smoke] Matcher probes passed: {matchedCount}/{probes.Length}");
        if (matchedCount < 5)
            throw new InvalidOperationException($"Matcher smoke check regression: only {matchedCount}/{probes.Length} core probes matched.");
    }

    private static void PrintBuildReport(
        ModelCatalogSnapshot current,
        CatalogBuildStats stats,
        ModelCatalogSnapshot? previous,
        string outputPath,
        int jsonBytes)
    {
        Console.WriteLine();
        Console.WriteLine("=== Model Metadata Catalog Build Report ===");
        Console.WriteLine($"Output         : {outputPath} ({jsonBytes / 1024.0:F1} KB)");
        Console.WriteLine($"Version / Hash : {current.CatalogVersion} / {current.ContentHash[..12]}");
        Console.WriteLine($"Sources        : {string.Join(", ", current.Sources)}");
        Console.WriteLine($"Raw -> Final   : {stats.RawModelsDevEntries:N0} models.dev entries -> {stats.FinalModelCount:N0} canonical models");
        Console.WriteLine($"OpenRouter     : matched {stats.OpenRouterMatchedCount:N0}, endpoint variants {stats.OpenRouterVariantsAdded:N0}");
        Console.WriteLine($"Overrides      : patched {stats.OverridesPatchedCount}, added {stats.OverridesAddedCount}, excluded {stats.OverridesExcludedCount}");

        var withEffort = current.Models.Count(m => m.Reasoning?.SupportedEfforts is { Count: > 0 });
        var withToggle = current.Models.Count(m => m.Reasoning?.SupportsToggle == true);
        var withResponses = current.Models.Count(m => m.Capabilities.Responses == true);
        Console.WriteLine($"Coverage       : efforts={withEffort}, toggle={withToggle}, responses={withResponses}");

        if (previous != null)
        {
            var prevMap = previous.Models.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            var currMap = current.Models.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            var added = currMap.Keys.Except(prevMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k).ToList();
            var removed = prevMap.Keys.Except(currMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k).ToList();
            var changed = currMap.Keys.Intersect(prevMap.Keys, StringComparer.OrdinalIgnoreCase)
                .Count(k => JsonSerializer.Serialize(currMap[k], OutputJsonOptions) != JsonSerializer.Serialize(prevMap[k], OutputJsonOptions));

            Console.WriteLine($"Diff vs prev   : +{added.Count} added, -{removed.Count} removed, ~{changed} modified (prev={previous.CatalogVersion})");
            if (added.Count > 0)
                Console.WriteLine($"  Added sample : {string.Join(", ", added.Take(10))}{(added.Count > 10 ? " ..." : "")}");
            if (removed.Count > 0)
                Console.WriteLine($"  Removed sample: {string.Join(", ", removed.Take(10))}{(removed.Count > 10 ? " ..." : "")}");
        }
    }

    private sealed record CliOptions(
        string OutputPath,
        string OverridesPath,
        string? CacheDir,
        bool RefreshCache,
        bool NoOpenRouter,
        string? CatalogVersion,
        bool CheckOnly,
        bool ShowHelp);

    private static CliOptions ParseArgs(string[] args)
    {
        var output = "Assets/ModelMetadata/model-catalog.json";
        var overrides = "Tools/ModelMetadataBuilder/overrides.json";
        string? cacheDir = null;
        var refreshCache = false;
        var noOpenRouter = false;
        string? catalogVersion = null;
        var checkOnly = false;
        var showHelp = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--output" when i + 1 < args.Length:
                    output = args[++i];
                    break;
                case "--overrides" when i + 1 < args.Length:
                    overrides = args[++i];
                    break;
                case "--cache-dir" when i + 1 < args.Length:
                    cacheDir = args[++i];
                    break;
                case "--refresh-cache":
                    refreshCache = true;
                    break;
                case "--no-openrouter":
                    noOpenRouter = true;
                    break;
                case "--catalog-version" when i + 1 < args.Length:
                    catalogVersion = args[++i];
                    break;
                case "--check":
                    checkOnly = true;
                    break;
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }

        return new CliOptions(output, overrides, cacheDir, refreshCache, noOpenRouter, catalogVersion, checkOnly, showHelp);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Athena ModelMetadataBuilder — generate bundled Assets/ModelMetadata/model-catalog.json

            Usage:
              dotnet run --project Tools/ModelMetadataBuilder -- [options]

            Options:
              --output <path>           Output catalog path (default: Assets/ModelMetadata/model-catalog.json)
              --overrides <path>        Local overrides JSON path (default: Tools/ModelMetadataBuilder/overrides.json)
              --cache-dir <dir>         Optional directory to cache fetched upstream JSON
              --refresh-cache           Ignore existing cache files and re-fetch upstream JSON
              --no-openrouter           Skip OpenRouter supplement source (build solely from models.dev + overrides)
              --catalog-version <ver>   Catalog version string (default: UTC yyyy.MM.dd)
              --check                   Validate an existing catalog file without fetching or writing
              -h, --help                Show help
            """);
    }
}
