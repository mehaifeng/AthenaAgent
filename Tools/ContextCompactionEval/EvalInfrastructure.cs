using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.ModelMetadata;
using Serilog;
using System.Text;
using System.Text.Json;

namespace ContextCompactionEval;

public sealed record EvalFinding(
    string Id,
    string Severity, // P0, P1, P2, Info
    string Track,    // Strategy, VisualUX, Consistency
    string Scenario,
    string Title,
    string UserImpactPlain,
    string Evidence,
    string CodeLocation,
    string SuggestedFix);

public sealed record ScenarioResult(
    string Id,
    string Track,
    string Title,
    string Status, // PASS, WARN, FAIL
    long ElapsedMs,
    string Summary,
    Dictionary<string, object?> Metrics,
    List<string> Checks,
    List<string> Observations);

public sealed class SecretRedactor
{
    private readonly List<string> _secrets = [];

    public void RegisterFromConfig(AppConfig config)
    {
        foreach (var p in config.AiModels.Providers)
            Register(p.ApiKey);
        Register(config.DocumentParserToken);
        // Walk serialized config JSON to catch every nested apiKey/secret/token field automatically.
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(config));
        WalkForSecrets(doc.RootElement);
    }

    private void WalkForSecrets(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    var name = prop.Name.ToLowerInvariant();
                    if (prop.Value.ValueKind == JsonValueKind.String
                        && (name.Contains("apikey") || name.Contains("secret") || (name.EndsWith("token") && !name.Contains("tokens"))))
                    {
                        Register(prop.Value.GetString());
                    }
                    else
                    {
                        WalkForSecrets(prop.Value);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    WalkForSecrets(item);
                break;
        }
    }

    public void Register(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return;
        var trimmed = secret.Trim();
        if (trimmed.Length < 6) return;
        if (!_secrets.Contains(trimmed, StringComparer.Ordinal))
            _secrets.Add(trimmed);
    }

    public string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var result = text;
        foreach (var s in _secrets)
            result = result.Replace(s, "<REDACTED_SECRET>", StringComparison.Ordinal);
        return result;
    }

    public bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return _secrets.Any(s => text.Contains(s, StringComparison.Ordinal));
    }
}

public sealed class IsolatedPlatformPathService : IPlatformPathService, IDisposable
{
    private readonly string _root;

    public IsolatedPlatformPathService(string? copyMetadataFromAppData = null)
    {
        _root = Path.Combine(Path.GetTempPath(), $"athena-compaction-eval-{Guid.NewGuid():N}", "AthenaData");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(GetModelMetadataDirectory());
        Directory.CreateDirectory(GetLogDirectory());
        Directory.CreateDirectory(GetKnowledgeBaseDirectory());
        Directory.CreateDirectory(GetHistoryDirectory());
        Directory.CreateDirectory(GetPendingArchiveDirectory());
        Directory.CreateDirectory(GetAttachmentDirectory());
        Directory.CreateDirectory(GetImageGenerationSessionDirectory());
        Directory.CreateDirectory(GetWorkspacesDirectory());

        if (!string.IsNullOrWhiteSpace(copyMetadataFromAppData))
        {
            var srcOpenRouter = Path.Combine(copyMetadataFromAppData, "ModelMetadata", "OpenRouter");
            if (Directory.Exists(srcOpenRouter))
            {
                var dstOpenRouter = Path.Combine(GetModelMetadataDirectory(), "OpenRouter");
                CopyDirectory(srcOpenRouter, dstOpenRouter);
            }
        }
    }

    public string GetAppDataDirectory() => _root;
    public string GetConfigFilePath() => Path.Combine(_root, "config.json");
    public string GetLogDirectory() => Path.Combine(_root, "Logs");
    public string GetKnowledgeBaseDirectory() => Path.Combine(_root, "KnowledgeBase");
    public string GetHistoryDirectory() => Path.Combine(_root, "History");
    public string GetPendingArchiveDirectory() => Path.Combine(_root, "PendingArchives");
    public string GetAttachmentDirectory() => Path.Combine(_root, "Attachments");
    public string GetImageGenerationSessionDirectory() => Path.Combine(_root, "ImageGenerationSessions");
    public string GetCronTasksFilePath() => Path.Combine(_root, "cron_tasks.json");
    public string GetLegacyScheduledTasksFilePath() => Path.Combine(_root, "scheduled_tasks.json");
    public string GetVectorStoreFilePath() => Path.Combine(_root, "vectors.db");
    public string GetWorkspacesDirectory() => Path.Combine(_root, "Workspaces");
    public string GetModelMetadataDirectory() => Path.Combine(_root, "ModelMetadata");
    public string GetLegacyTokenCalibrationFilePath() => Path.Combine(GetModelMetadataDirectory(), "token-calibration.json");
    public string GetRequestFingerprintKeyPath() => Path.Combine(GetModelMetadataDirectory(), "token-calibration.key");
    public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(GetWorkspacesDirectory(), workspaceId);

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    public void Dispose()
    {
        try
        {
            var parent = Path.GetDirectoryName(_root);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                Directory.Delete(parent, recursive: true);
        }
        catch
        {
            // Temp cleanup failure does not invalidate test results.
        }
    }
}

public sealed class InMemoryConfigService : IConfigService
{
    private AppConfig _config;

    public InMemoryConfigService(AppConfig config, string? fakeConfigPath = null)
    {
        _config = config;
        ConfigFilePath = fakeConfigPath ?? string.Empty;
    }

    public string ConfigFilePath { get; }
    public event EventHandler<AppConfig>? ConfigChanged;

    public AppConfig Load() => _config;
    public Task<AppConfig> LoadAsync() => Task.FromResult(_config);

    public Task SaveAsync(AppConfig config)
    {
        _config = config;
        ConfigChanged?.Invoke(this, config);
        return Task.CompletedTask;
    }
}

public sealed class StaticPromptService : IPromptService
{
    public event EventHandler<PromptType>? PromptUpdated { add { } remove { } }
    public string GetPrompt(PromptType type) => PromptTemplates.GetPrompt(type);
    public string GetProactiveMessagePrompt(string intent, DateTime currentTime)
        => PromptTemplates.GetProactiveMessagePrompt(intent, currentTime);
    public Task ReloadAsync() => Task.CompletedTask;
}

public static class EvalConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static AppConfig LoadReadOnly(string configPath)
    {
        var raw = File.ReadAllText(configPath, Encoding.UTF8);
        var cfg = JsonSerializer.Deserialize<AppConfig>(raw, JsonOptions)
                  ?? throw new InvalidOperationException($"Failed to deserialize AppConfig from {configPath}");
        return cfg;
    }

    public static AppConfig CloneWith(AppConfig source, Action<AppConfig>? mutate = null)
    {
        var raw = JsonSerializer.Serialize(source, JsonOptions);
        var clone = JsonSerializer.Deserialize<AppConfig>(raw, JsonOptions)
                    ?? throw new InvalidOperationException("Failed to clone AppConfig.");
        mutate?.Invoke(clone);
        return clone;
    }

    public static (
        ContextPolicyProvider PolicyProvider,
        OpenRouterModelMetadataCatalog Catalog,
        ModelMetadataResolver MetadataResolver,
        ModelContextPolicyResolver PolicyResolver,
        OpenAiModelRuntimeFactory RuntimeFactory,
        TokenFingerprintService FingerprintService,
        ContextRequestPreparer RequestPreparer) BuildProductionContextStack(
            IConfigService configService,
            IPlatformPathService paths)
    {
        var matcher = new ModelIdentityMatcher();
        var metadataResolver = new ModelMetadataResolver(matcher);
        var policyResolver = new ModelContextPolicyResolver();
        var metadataStore = new OpenRouterModelMetadataStore(paths, Log.Logger);
#pragma warning disable CA2000 // HttpClient lifetime is owned by OpenRouterModelMetadataCatalog for the duration of the eval run.
        var catalog = new OpenRouterModelMetadataCatalog(
            new HttpClient { Timeout = TimeSpan.FromSeconds(15) },
            metadataStore,
            OpenRouterSeedCatalog.Load(),
            Log.Logger);
#pragma warning restore CA2000
        var policyProvider = new ContextPolicyProvider(configService, catalog, metadataResolver, policyResolver);
        var runtimeFactory = new OpenAiModelRuntimeFactory(configService);
        var fingerprintService = new TokenFingerprintService(paths);
        var requestPreparer = new ContextRequestPreparer(fingerprintService);
        return (policyProvider, catalog, metadataResolver, policyResolver, runtimeFactory, fingerprintService, requestPreparer);
    }
}

public sealed record CompressionCallMetric(
    int CallIndex,
    int SystemPromptChars,
    int UserPromptChars,
    int MaxOutputTokens,
    long ElapsedMs,
    int OutputChars,
    long InputTokens,
    long CachedInputTokens,
    long OutputTokens,
    long TotalTokens,
    string? Error);

/// <summary>
/// 包装真实生产 <see cref="OpenAiCompressionTextGenerator"/>，精确采集每一次压缩模型调用的耗时、Token、入参/出参长度与异常，不改任何请求行为。
/// </summary>
public sealed class InstrumentedCompressionTextGenerator(OpenAiCompressionTextGenerator inner) : ICompressionTextGenerator
{
    private int _callCounter;
    public List<CompressionCallMetric> Calls { get; } = [];
    public List<string> RawOutputs { get; } = [];

    public string ModelFingerprint => inner.ModelFingerprint;
    public TokenUsageSnapshot? LastUsage => inner.LastUsage;

    public async Task<string?> GenerateAsync(
        string systemPrompt,
        string userPrompt,
        int maxOutputTokens,
        CancellationToken cancellationToken = default)
    {
        var idx = Interlocked.Increment(ref _callCounter);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var output = await inner.GenerateAsync(systemPrompt, userPrompt, maxOutputTokens, cancellationToken);
            sw.Stop();
            var u = inner.LastUsage;
            Calls.Add(new CompressionCallMetric(
                idx,
                systemPrompt.Length,
                userPrompt.Length,
                maxOutputTokens,
                sw.ElapsedMilliseconds,
                output?.Length ?? 0,
                u?.InputTokens ?? 0,
                u?.CachedInputTokens ?? 0,
                u?.OutputTokens ?? 0,
                u?.TotalTokens ?? 0,
                null));
            RawOutputs.Add(output ?? string.Empty);
            return output;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var u = inner.LastUsage;
            Calls.Add(new CompressionCallMetric(
                idx,
                systemPrompt.Length,
                userPrompt.Length,
                maxOutputTokens,
                sw.ElapsedMilliseconds,
                0,
                u?.InputTokens ?? 0,
                u?.CachedInputTokens ?? 0,
                u?.OutputTokens ?? 0,
                u?.TotalTokens ?? 0,
                $"{ex.GetType().Name}: {ex.Message}"));
            throw;
        }
    }
}
