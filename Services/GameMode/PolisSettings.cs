using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Serilog;

namespace Athena.UI.Services.GameMode;

/// <summary>游戏内按供应商绑定的单个模型角色（快模型或叙事模型）。</summary>
public sealed record PolisModelBinding(
    string ProviderId,
    string Model,
    ReasoningEffort? ReasoningEffort = null)
{
    public static PolisModelBinding Empty { get; } = new(string.Empty, string.Empty, null);
}

/// <summary>
/// 城邦游戏独立配置（持久化于 <c>AthenaData/Game/settings.json</c>）：
/// 按应用供应商配置高并发快模型与强叙事模型；不提供离线或节能降级模式，未配置完成前游戏不可游玩。
/// </summary>
public sealed record PolisGameSettings
{
    public const int CurrentSchemaVersion = 1;
    public const int MinFastConcurrency = 4;
    public const int MaxFastConcurrency = 24;
    public const int DefaultFastConcurrency = 12;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public PolisModelBinding FastRole { get; init; } = PolisModelBinding.Empty;
    public int FastMaxConcurrency { get; init; } = DefaultFastConcurrency;
    public PolisModelBinding NarrativeRole { get; init; } = PolisModelBinding.Empty;
    public double DefaultTimeScale { get; init; } = 1.0;
    public bool ShowControlHints { get; init; } = true;
    public string? LastSlotId { get; init; }
    public string AiAutonomyLevel { get; init; } = "normal";      // low | normal | high
    public string Difficulty { get; init; } = "standard";         // gentle | standard | siege
    public string GraphicsQuality { get; init; } = "high";        // medium | high
    public string DefaultCameraMode { get; init; } = "strategy";  // strategy | avatar

    public int EffectiveFastConcurrency => Math.Clamp(FastMaxConcurrency, MinFastConcurrency, MaxFastConcurrency);
    public double EffectiveTimeScale => DefaultTimeScale >= 1.5 ? 2.0 : 1.0;

    public static PolisGameSettings Default { get; } = new();
}

/// <summary>游戏模型配置校验结果：两项角色均须绑定到有效供应商与模型。</summary>
public sealed record PolisModelValidationResult(
    bool IsReady,
    string? FastError,
    string? NarrativeError,
    EffectiveOpenAiModel? FastEffective = null,
    EffectiveOpenAiModel? NarrativeEffective = null);

public static class PolisModelConfigValidator
{
    public const int FastMaxOutputTokens = 1024;
    public const int NarrativeMaxOutputTokens = 1400;

    public static PolisModelValidationResult Validate(
        PolisGameSettings? settings,
        IReadOnlyList<OpenAiProviderConfiguration>? providers,
        IReadOnlyList<ProviderModelMetadataProfile>? metadataProfiles = null)
    {
        if (settings == null)
            return new PolisModelValidationResult(false, "未配置高并发快模型", "未配置强叙事与战略顾问模型");

        var list = providers ?? Array.Empty<OpenAiProviderConfiguration>();
        var profiles = metadataProfiles ?? Array.Empty<ProviderModelMetadataProfile>();

        // Fast 与 Narrative 层均不发送 temperature，避免推理模型返回 400 upstream_rejected_request
        var (fastModel, fastErr) = ResolveBinding(settings.FastRole, list, profiles, temperature: null, FastMaxOutputTokens, "高并发快模型");
        var (narrModel, narrErr) = ResolveBinding(settings.NarrativeRole, list, profiles, temperature: null, NarrativeMaxOutputTokens, "强叙事与战略顾问模型");

        return new PolisModelValidationResult(
            IsReady: fastErr == null && narrErr == null && fastModel.HasValue && narrModel.HasValue,
            FastError: fastErr,
            NarrativeError: narrErr,
            FastEffective: fastModel,
            NarrativeEffective: narrModel);
    }

    private static (EffectiveOpenAiModel? Effective, string? Error) ResolveBinding(
        PolisModelBinding? binding,
        IReadOnlyList<OpenAiProviderConfiguration> providers,
        IReadOnlyList<ProviderModelMetadataProfile> profiles,
        double? temperature,
        int maxOutputTokens,
        string label)
    {
        if (binding == null || string.IsNullOrWhiteSpace(binding.ProviderId))
            return (null, $"{label}未选择供应商");
        if (string.IsNullOrWhiteSpace(binding.Model))
            return (null, $"{label}未选择或填写模型 ID");

        var provider = providers.FirstOrDefault(p => string.Equals(p.Id, binding.ProviderId, StringComparison.Ordinal));
        if (provider == null)
            return (null, $"{label}绑定的供应商不存在或已被删除");
        if (string.IsNullOrWhiteSpace(provider.BaseUrl))
            return (null, $"供应商「{provider.DisplayName}」未配置接口地址");
        if (string.IsNullOrWhiteSpace(provider.ApiKey))
            return (null, $"供应商「{provider.DisplayName}」未配置 API Key");

        var profile = profiles.FirstOrDefault(p =>
            string.Equals(p.ProviderId, provider.Id, StringComparison.Ordinal)
            && string.Equals(p.ExternalModelId, binding.Model.Trim(), StringComparison.Ordinal));
        var effort = binding.ReasoningEffort ?? profile?.Overrides.ReasoningEffort ?? ReasoningEffort.Auto;

        var effective = new EffectiveOpenAiModel(
            provider.ProviderPreset,
            provider.DisplayName,
            provider.BaseUrl.Trim(),
            provider.ApiKey.Trim(),
            binding.Model.Trim(),
            temperature,
            maxOutputTokens,
            provider.Protocol,
            effort);

        return (effective, null);
    }
}

public interface IPolisSettingsStore
{
    PolisGameSettings Load();
    Task SaveAsync(PolisGameSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>独立游戏设置存储：<c>AthenaData/Game/settings.json</c>（原子写，带缓存）。</summary>
public sealed class PolisSettingsStore : IPolisSettingsStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _path;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PolisGameSettings? _cached;

    public PolisSettingsStore(string path, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<PolisSettingsStore>();
    }

    public string FilePath => _path;

    public PolisGameSettings Load()
    {
        if (_cached != null) return _cached;
        try
        {
            if (!File.Exists(_path))
            {
                _cached = PolisGameSettings.Default;
                return _cached;
            }
            var text = File.ReadAllText(_path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<PolisGameSettings>(text, JsonOptions);
            _cached = Normalize(loaded ?? PolisGameSettings.Default);
            return _cached;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to read polis settings at {Path}; using defaults", _path);
            _cached = PolisGameSettings.Default;
            return _cached;
        }
    }

    public async Task SaveAsync(PolisGameSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = Normalize(settings);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, $".settings.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(normalized, JsonOptions).Replace("\r\n", "\n") + "\n";
            try
            {
                await File.WriteAllTextAsync(temp, json, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                File.Move(temp, _path, overwrite: true);
                _cached = normalized;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static PolisGameSettings Normalize(PolisGameSettings s) => s with
    {
        SchemaVersion = PolisGameSettings.CurrentSchemaVersion,
        FastRole = s.FastRole ?? PolisModelBinding.Empty,
        NarrativeRole = s.NarrativeRole ?? PolisModelBinding.Empty,
        FastMaxConcurrency = Math.Clamp(s.FastMaxConcurrency, PolisGameSettings.MinFastConcurrency, PolisGameSettings.MaxFastConcurrency),
        DefaultTimeScale = s.DefaultTimeScale >= 1.5 ? 2.0 : 1.0,
        AiAutonomyLevel = s.AiAutonomyLevel is "low" or "normal" or "high" ? s.AiAutonomyLevel : "normal",
        Difficulty = s.Difficulty is "gentle" or "standard" or "siege" ? s.Difficulty : "standard",
        GraphicsQuality = s.GraphicsQuality is "medium" or "high" ? s.GraphicsQuality : "high",
        DefaultCameraMode = s.DefaultCameraMode is "strategy" or "avatar" ? s.DefaultCameraMode : "strategy"
    };

    public void Dispose() => _gate.Dispose();
}
