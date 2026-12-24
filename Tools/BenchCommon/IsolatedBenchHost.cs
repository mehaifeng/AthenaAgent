#pragma warning disable OPENAI001
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Avalonia;
using Avalonia.Headless;
using Microsoft.Extensions.DependencyInjection;
using OpenAI.Chat;
using OpenAI.Responses;
using Serilog;

namespace Athena.BenchCommon;

/// <summary>
/// Strictly isolated temporary <see cref="IPlatformPathService"/> backed by disk temp (never touching
/// the user's real <c>AthenaData</c> directory).
/// </summary>
public sealed class IsolatedBenchPathService : IPlatformPathService, IDisposable
{
    private readonly string _outerRoot;
    private readonly string _appDataRoot;

    public string WorkspaceRoot { get; }

    public IsolatedBenchPathService(string prefix, string? copyOpenRouterMetadataFrom = null)
    {
        var baseTmp = BenchCliOptions.GetSafeWorkspaceRoot();
        _outerRoot = Path.GetFullPath(Path.Combine(baseTmp, $"{prefix}-{Guid.NewGuid():N}"));
        _appDataRoot = Path.Combine(_outerRoot, "AthenaData");
        WorkspaceRoot = Path.Combine(_outerRoot, "Workspace");

        // Hard safety guard: never allow a benchmark to point inside the user's real app data or repo bin.
        var realLocalAppData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Athena");
        if (_appDataRoot.StartsWith(realLocalAppData, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to initialize benchmark inside real AthenaData.");

        Directory.CreateDirectory(_appDataRoot);
        Directory.CreateDirectory(WorkspaceRoot);
        Directory.CreateDirectory(GetModelMetadataDirectory());
        Directory.CreateDirectory(GetLogDirectory());
        Directory.CreateDirectory(GetKnowledgeBaseDirectory());
        Directory.CreateDirectory(GetHistoryDirectory());
        Directory.CreateDirectory(GetPendingArchiveDirectory());
        Directory.CreateDirectory(GetAttachmentDirectory());
        Directory.CreateDirectory(GetImageGenerationSessionDirectory());
        Directory.CreateDirectory(GetWorkspacesDirectory());

        if (!string.IsNullOrWhiteSpace(copyOpenRouterMetadataFrom))
        {
            var src = Path.Combine(copyOpenRouterMetadataFrom, "ModelMetadata", "OpenRouter");
            if (Directory.Exists(src))
                CopyDir(src, Path.Combine(GetModelMetadataDirectory(), "OpenRouter"));
        }
    }

    public string GetAppDataDirectory() => _appDataRoot;
    public string GetConfigFilePath() => Path.Combine(_appDataRoot, "config.json");
    public string GetLogDirectory() => Path.Combine(_appDataRoot, "Logs");
    public string GetKnowledgeBaseDirectory() => Path.Combine(_appDataRoot, "KnowledgeBase");
    public string GetHistoryDirectory() => Path.Combine(_appDataRoot, "History");
    public string GetPendingArchiveDirectory() => Path.Combine(_appDataRoot, "PendingArchives");
    public string GetAttachmentDirectory() => Path.Combine(_appDataRoot, "Attachments");
    public string GetImageGenerationSessionDirectory() => Path.Combine(_appDataRoot, "ImageGenerationSessions");
    public string GetCronTasksFilePath() => Path.Combine(_appDataRoot, "cron_tasks.json");
    public string GetLegacyScheduledTasksFilePath() => Path.Combine(_appDataRoot, "scheduled_tasks.json");
    public string GetVectorStoreFilePath() => Path.Combine(_appDataRoot, "vectors.db");
    public string GetWorkspacesDirectory() => Path.Combine(_appDataRoot, "Workspaces");
    public string GetModelMetadataDirectory() => Path.Combine(_appDataRoot, "ModelMetadata");
    public string GetLegacyTokenCalibrationFilePath() => Path.Combine(GetModelMetadataDirectory(), "token-calibration.json");
    public string GetRequestFingerprintKeyPath() => Path.Combine(GetModelMetadataDirectory(), "token-calibration.key");
    public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(GetWorkspacesDirectory(), workspaceId);

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(src))
            CopyDir(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_outerRoot))
                Directory.Delete(_outerRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }
}

public sealed class StaticBenchConfigService : IConfigService
{
    private AppConfig _config;
    public StaticBenchConfigService(AppConfig config, string? fakeConfigPath = null)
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

public sealed class BenchNullNotificationService : ISystemNotificationService
{
    public bool IsSupported => false;
    public Task ShowAsync(SystemNotificationRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task WithdrawAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public static class HeadlessAppBootstrap
{
    private static int _initialized;

    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
        AppBuilder.Configure<Application>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions())
            .SetupWithoutStarting();
        SynchronizationContext.SetSynchronizationContext(null);
    }
}

public static class BenchConfigLoader
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppConfig LoadReadOnly(string configPath)
    {
        if (!File.Exists(configPath))
            throw new FileNotFoundException($"Athena config.json not found at: {configPath}");
        var raw = File.ReadAllText(configPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<AppConfig>(raw, JsonOpts)
               ?? throw new InvalidOperationException($"Failed to deserialize AppConfig from {configPath}");
    }

    public static AppConfig Clone(AppConfig source)
    {
        var raw = JsonSerializer.Serialize(source, JsonOpts);
        return JsonSerializer.Deserialize<AppConfig>(raw, JsonOpts)
               ?? throw new InvalidOperationException("Failed to clone AppConfig.");
    }

    /// <summary>
    /// Builds an isolated in-memory <see cref="AppConfig"/> pointed at the selected provider/model
    /// (falling back to <paramref name="useFallback"/> if requested) with all background/UI noise disabled.
    /// </summary>
    public static (AppConfig Config, string ProviderName, string ModelId) BuildIsolatedConfig(
        AppConfig source,
        BenchCliOptions opts,
        ToolApprovalMode approvalMode,
        bool useFallback = false,
        Action<AppConfig>? customize = null)
    {
        var copy = Clone(source);
        copy.OnboardingCompleted = true;
        copy.ModePortalCompleted = true;
        copy.SystemNotificationsEnabled = false;
        copy.VirtualPetEnabled = false;
        copy.ChatAudioEnabled = false;
        copy.KnowledgeMaintenanceEnabled = false;
        copy.ConversationReflectionEnabled = false;
        copy.EnableMcp = false;
        copy.WebSearchEnabled = false;
        copy.ImageGenerationEnabled = false;
        copy.DocumentParserEnabled = false;
        copy.ToolApprovalMode = approvalMode;
        copy.Timeout = Math.Max(copy.Timeout, Math.Clamp(opts.TimeoutSeconds, 60, 300));

        var wantedProvider = useFallback ? (opts.FallbackProvider ?? opts.Provider) : opts.Provider;
        var wantedModel = useFallback ? (opts.FallbackModel ?? opts.Model) : opts.Model;

        var provider = copy.AiModels.Providers.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.ApiKey)
            && (string.Equals(p.DisplayName, wantedProvider, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Id, wantedProvider, StringComparison.OrdinalIgnoreCase)));

        if (provider == null && !useFallback && !string.IsNullOrWhiteSpace(opts.FallbackProvider))
        {
            wantedProvider = opts.FallbackProvider;
            wantedModel = opts.FallbackModel ?? opts.Model;
            provider = copy.AiModels.Providers.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.ApiKey)
                && (string.Equals(p.DisplayName, wantedProvider, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Id, wantedProvider, StringComparison.OrdinalIgnoreCase)));
        }

        if (provider == null)
        {
            throw new InvalidOperationException(
                $"Provider '{wantedProvider}' with non-empty API key was not found in {opts.ConfigPath}.");
        }

        provider.Protocol = opts.Protocol;
        if (!provider.Models.Any(m => string.Equals(m.Id, wantedModel, StringComparison.Ordinal)))
        {
            provider.Models.Add(new ProviderModelDescriptor
            {
                Id = wantedModel,
                Capability = ModelCapability.Text
            });
        }

        var roles = new[]
        {
            copy.AiModels.MainConversation,
            copy.AiModels.TitleGeneration,
            copy.AiModels.ContextCompression,
            copy.AiModels.Approval,
            copy.AiModels.SubAgent,
            copy.AiModels.KnowledgeMaintenance,
            copy.AiModels.Companion
        };
        foreach (var role in roles)
        {
            if (role == null) continue;
            role.ProviderId = provider.Id;
            role.Model = wantedModel;
            if (opts.Effort.HasValue)
                role.ReasoningEffort = opts.Effort.Value;
        }

        if (opts.Effort.HasValue)
        {
            var profile = copy.AiModels.ModelMetadataProfiles.FirstOrDefault(p =>
                string.Equals(p.ProviderId, provider.Id, StringComparison.Ordinal)
                && string.Equals(p.ExternalModelId, wantedModel, StringComparison.Ordinal));
            if (profile == null)
            {
                profile = new ProviderModelMetadataProfile
                {
                    ProviderId = provider.Id,
                    ExternalModelId = wantedModel
                };
                copy.AiModels.ModelMetadataProfiles.Add(profile);
            }
            profile.Overrides.ReasoningEffort = opts.Effort.Value;
        }

        customize?.Invoke(copy);
        return (copy, provider.DisplayName, wantedModel);
    }

    /// <summary>
    /// Builds an isolated live <see cref="AppConfig"/> and runs a tiny lightweight preflight probe
    /// against the primary provider. If the primary provider is unavailable (e.g. quota exhausted HTTP 500/429/402)
    /// and a distinct fallback provider is configured, transparently switches to the fallback provider.
    /// </summary>
    public static async Task<(AppConfig Config, string ProviderName, string ModelId, bool UsedFallback)> BuildVerifiedLiveConfigAsync(
        AppConfig source,
        BenchCliOptions opts,
        ToolApprovalMode approvalMode,
        Action<AppConfig>? customize = null,
        CancellationToken cancellationToken = default)
    {
        var (primaryCfg, primaryProv, primaryModel) = BuildIsolatedConfig(source, opts, approvalMode, useFallback: false, customize);
        var (ok, err) = await ProbeProviderHealthAsync(primaryCfg, timeoutSeconds: 25, cancellationToken).ConfigureAwait(false);
        if (ok)
            return (primaryCfg, primaryProv, primaryModel, false);

        var hasDistinctFallback = !string.IsNullOrWhiteSpace(opts.FallbackProvider)
            && (!string.Equals(opts.FallbackProvider, primaryProv, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(opts.FallbackModel ?? opts.Model, primaryModel, StringComparison.Ordinal));

        if (!hasDistinctFallback)
        {
            Console.WriteLine($"  [PREFLIGHT WARN] Provider {primaryProv}/{primaryModel} probe failed ({err}); no distinct fallback configured.");
            return (primaryCfg, primaryProv, primaryModel, false);
        }

        Console.WriteLine($"  [PREFLIGHT FALLBACK] Primary {primaryProv}/{primaryModel} unavailable ({err}); switching to {opts.FallbackProvider}/{opts.FallbackModel ?? opts.Model}");
        var (fbCfg, fbProv, fbModel) = BuildIsolatedConfig(source, opts, approvalMode, useFallback: true, customize);
        var (fbOk, fbErr) = await ProbeProviderHealthAsync(fbCfg, timeoutSeconds: 25, cancellationToken).ConfigureAwait(false);
        if (!fbOk)
            Console.WriteLine($"  [PREFLIGHT WARN] Fallback {fbProv}/{fbModel} probe also failed ({fbErr}); proceeding anyway.");
        return (fbCfg, fbProv, fbModel, true);
    }

    public static async Task<(bool Ok, string? ErrorSummary)> ProbeProviderHealthAsync(
        AppConfig config,
        int timeoutSeconds = 25,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var factory = new OpenAiModelRuntimeFactory(new StaticBenchConfigService(config));
            // Auxiliary role guarantees Temperature = null (compatible with reasoning models).
            var effective = factory.Resolve(AiModelRole.KnowledgeMaintenance) with
            {
                Temperature = null
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 60)));

            if (ResponsesCallHelpers.ShouldUseResponses(effective))
            {
                var client = ResponsesCallHelpers.CreateResponsesClient(effective, timeoutSeconds);
                var options = ResponsesCallHelpers.CreateOptions(
                    effective,
                    "Reply with OK.",
                    temperature: null,
                    maxOutputTokens: 128,
                    jsonObjectFormat: false);
                options.InputItems.Add(ResponseItem.CreateUserMessageItem("ping"));
                _ = await client.CreateResponseAsync(options, cts.Token).ConfigureAwait(false);
            }
            else
            {
                var client = OpenAiModelRuntimeFactory.CreateClient(effective, timeoutSeconds).GetChatClient(effective.Model);
                var chatOpts = new ChatCompletionOptions { MaxOutputTokenCount = 128 };
                _ = await client.CompleteChatAsync(
                    [new SystemChatMessage("Reply with OK."), new UserChatMessage("ping")],
                    chatOpts,
                    cts.Token).ConfigureAwait(false);
            }
            return (true, null);
        }
        catch (Exception ex)
        {
            var msg = SecretRedactor.RedactGeneric(ex.Message).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (msg.Length > 140) msg = msg[..140] + "…";
            return (false, $"{ex.GetType().Name}: {msg}");
        }
    }

    /// <summary>
    /// Creates an isolated production DI container using <c>App.ConfigureServices</c> with all paths
    /// redirected to <paramref name="paths"/> and zero leakage into the host app data.
    /// </summary>
    public static ServiceProvider BuildIsolatedServiceProvider(
        AppConfig config,
        IsolatedBenchPathService paths,
        Action<IServiceCollection>? overrideServices = null)
    {
        HeadlessAppBootstrap.EnsureInitialized();
        typeof(App).GetField("_platformPathService", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, paths);

        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)
                        ?? throw new InvalidOperationException("App.ConfigureServices not found.");
        configure.Invoke(null, [services]);

        var staticCfg = new StaticBenchConfigService(config, paths.GetConfigFilePath());
        services.AddSingleton<IConfigService>(staticCfg);
        services.AddSingleton<IPlatformPathService>(paths);
        services.AddSingleton<ISystemNotificationService>(new BenchNullNotificationService());
        services.AddSingleton<IKnowledgeBaseService>(_ => new KnowledgeBaseService(Log.Logger, platformPathService: paths));

        overrideServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static IReadOnlyList<string> ExtractDeferredToolNames(Athena.UI.Models.ChatMessage msg)
    {
        if (msg.Role != "assistant" || string.IsNullOrWhiteSpace(msg.ToolCallsJson))
            return [];
        var names = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(msg.ToolCallsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return names;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? fn = null;
                foreach (var k in new[] { "FunctionName", "functionName", "name" })
                {
                    if (item.TryGetProperty(k, out var fv) && fv.ValueKind == JsonValueKind.String)
                    {
                        fn = fv.GetString();
                        break;
                    }
                }
                if (!string.Equals(fn, "invoke_tool", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? argsRaw = null;
                foreach (var k in new[] { "Arguments", "arguments", "FunctionArguments" })
                {
                    if (item.TryGetProperty(k, out var av) && av.ValueKind == JsonValueKind.String)
                    {
                        argsRaw = av.GetString();
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(argsRaw)) continue;

                using var argDoc = JsonDocument.Parse(argsRaw);
                if (argDoc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in new[] { "tool_name", "name", "toolName" })
                {
                    if (argDoc.RootElement.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String)
                    {
                        var s = val.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            names.Add(s);
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed JSON tool call metadata.
        }
        return names;
    }

    public static async Task DisposeHostResourcesAsync(ServiceProvider sp)
    {
        foreach (var svcTypeName in new[]
        {
            "Athena.UI.Services.Interfaces.IAgentShellSessionService",
            "Athena.UI.Services.Interfaces.IBackgroundJobService"
        })
        {
            var tSvc = typeof(App).Assembly.GetType(svcTypeName);
            if (tSvc != null && sp.GetService(tSvc) is IAsyncDisposable asyncDisp)
            {
                try { await asyncDisp.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
        await sp.DisposeAsync().ConfigureAwait(false);
    }
}
