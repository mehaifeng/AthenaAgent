using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.ModelMetadata;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Athena.UI.ViewModels;

/// <summary>
/// Presents one provider-inventory identity together with resolved built-in catalog facts and
/// user intent. Automatic match results remain derived and are never persisted.
/// </summary>
public sealed partial class ProviderModelMetadataItemViewModel : ViewModelBase
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new(BundledModelMetadataCatalog.JsonOptions)
    {
        WriteIndented = true
    };

    private readonly IModelMetadataResolver _resolver;
    private readonly Func<ModelCatalogSnapshot> _snapshot;
    private readonly Func<ProviderModelMetadataProfile?> _findProfile;
    private readonly Func<ProviderModelMetadataProfile> _ensureProfile;
    private readonly Func<string, string, string> _getString;
    private bool _loading;
    private long? _contextWindowOverride;
    private long? _maxCompletionOverride;
    private bool? _supportsToolsOverride;
    private bool? _supportsReasoningOverride;
    private bool? _supportsStructuredOutputOverride;
    private bool? _supportsResponsesOverride;
    private ReasoningEffort _reasoningEffortOverride = ReasoningEffort.Auto;
    private string _inputModalitiesOverride = string.Empty;
    private string _outputModalitiesOverride = string.Empty;
    private CatalogModelMetadata? _selectedPinnedModel;

    public ProviderModelMetadataItemViewModel(
        OpenAiProviderConfiguration provider,
        ProviderModelDescriptor model,
        IModelMetadataResolver resolver,
        Func<ModelCatalogSnapshot> snapshot,
        Func<ProviderModelMetadataProfile?> findProfile,
        Func<ProviderModelMetadataProfile> ensureProfile,
        Func<string, string, string> getString)
    {
        Provider = provider;
        Model = model;
        _resolver = resolver;
        _snapshot = snapshot;
        _findProfile = findProfile;
        _ensureProfile = ensureProfile;
        _getString = getString;
        // 展示顺序按强度从高到低；Auto 放最后表示"不设置"。枚举新增档位不得改变既有数字含义
        // （config.json 以数字持久化），新档位一律追加在末尾。
        ReloadFromProfile();
    }

    public OpenAiProviderConfiguration Provider { get; }
    public ProviderModelDescriptor Model { get; }
    public string ExternalModelId => Model.Id;
    public string DisplayName => Model.DisplayName;
    public ModelCapability Capability => Model.Capability;
    public bool IsAvailable => Model.IsAvailable;
    public string AvailabilityText => Model.IsAvailable
        ? _getString("ProviderModels.Metadata.Available", "Available")
        : _getString("ProviderModels.Metadata.ProviderUnavailable", "Provider unavailable");

    private ResolvedModelMetadata? _resolved;
    public ResolvedModelMetadata Resolved => _resolved ??=
        _resolver.Resolve(Provider, Model, _findProfile(), _snapshot());
    public ModelMatchStatus MatchStatus => Resolved.Match.Status;
    public string MatchStatusText => _getString($"ProviderModels.Match.{Resolved.Match.Status}", Resolved.Match.Status.ToString());
    public string MatchDetails
    {
        get
        {
            var layer = Resolved.Match.WinningLayer ?? "—";
            var score = Resolved.Match.Score?.ToString(CultureInfo.InvariantCulture) ?? "—";
            if (Resolved.Match.Margin is { } margin)
            {
                return string.Format(
                    _getString("ProviderModels.Metadata.MatchDetailsWithMargin", "{0} · score {1} · margin {2}"),
                    layer,
                    score,
                    margin.ToString(CultureInfo.InvariantCulture));
            }
            return string.Format(
                _getString("ProviderModels.Metadata.MatchDetails", "{0} · score {1}"),
                layer,
                score);
        }
    }

    public string CatalogModelId => Resolved.Match.SelectedCatalogModelId ?? "—";
    public string CatalogModelName => MatchedCatalogModel?.Name ?? "—";
    public string ContextWindowText => $"{Resolved.ContextWindowTokens.Value:N0} · {FormatSource(Resolved.ContextWindowTokens.Source)}";
    public string MaxCompletionText => $"{(Resolved.MaxCompletionTokens.Value.HasValue ? Resolved.MaxCompletionTokens.Value.Value.ToString("N0", CultureInfo.CurrentCulture) : "—")} · {FormatSource(Resolved.MaxCompletionTokens.Source)}";
    public string ToolsText => $"{FormatSupport(Resolved.SupportsTools.Value)} · {FormatSource(Resolved.SupportsTools.Source)}";
    public string ReasoningText => $"{FormatSupport(Resolved.SupportsReasoning.Value)} · {FormatSource(Resolved.SupportsReasoning.Source)}";
    public string StructuredOutputText => $"{FormatSupport(Resolved.SupportsStructuredOutput.Value)} · {FormatSource(Resolved.SupportsStructuredOutput.Source)}";
    public string ResponsesText => Resolved.SupportsResponses is { } responses
        ? $"{FormatSupport(responses.Value)} · {FormatSource(responses.Source)}"
        : "—";
    public string TemperatureText => Resolved.SupportsTemperature is { } temp
        ? $"{FormatSupport(temp.Value)} · {FormatSource(temp.Source)}"
        : "—";
    public string ReasoningEffortText => Resolved.ReasoningEffort is { } effort
        ? $"{GetEffortLabel(effort.Value)} · {FormatSource(effort.Source)}"
        : "—";

    public string SupportedEffortsText
    {
        get
        {
            if (Resolved.ReasoningEfforts is not { } efforts) return string.Empty;
            var parts = new List<string>();
            if (efforts.Supported.Count > 0)
            {
                var levels = string.Join(", ", efforts.Supported.Select(GetEffortLabel));
                if (efforts.Default is { } def)
                {
                    parts.Add(string.Format(
                        _getString("ProviderModels.Metadata.EffortsWithDefault", "{0} (default: {1})"),
                        levels,
                        GetEffortLabel(def)));
                }
                else
                {
                    parts.Add(levels);
                }
            }
            if (efforts.SupportsToggle)
                parts.Add(_getString("ProviderModels.Metadata.ReasoningToggle", "Toggle"));
            if (efforts.BudgetTokensMin.HasValue || efforts.BudgetTokensMax.HasValue)
            {
                parts.Add(efforts.BudgetTokensMin.HasValue && efforts.BudgetTokensMax.HasValue
                    ? $"Budget {efforts.BudgetTokensMin:N0}–{efforts.BudgetTokensMax:N0}"
                    : efforts.BudgetTokensMin.HasValue
                        ? $"Budget ≥ {efforts.BudgetTokensMin:N0}"
                        : $"Budget ≤ {efforts.BudgetTokensMax:N0}");
            }
            return string.Join(" · ", parts);
        }
    }

    public bool HasSupportedEfforts => !string.IsNullOrWhiteSpace(SupportedEffortsText);

    private IReadOnlyList<ReasoningEffortOption>? _effortOptions;
    public IReadOnlyList<ReasoningEffortOption> ReasoningEffortOptions => _effortOptions ??=
        [
            new ReasoningEffortOption(ReasoningEffort.Max, GetEffortLabel(ReasoningEffort.Max)),
            new ReasoningEffortOption(ReasoningEffort.XHigh, GetEffortLabel(ReasoningEffort.XHigh)),
            new ReasoningEffortOption(ReasoningEffort.High, GetEffortLabel(ReasoningEffort.High)),
            new ReasoningEffortOption(ReasoningEffort.Medium, GetEffortLabel(ReasoningEffort.Medium)),
            new ReasoningEffortOption(ReasoningEffort.Low, GetEffortLabel(ReasoningEffort.Low)),
            new ReasoningEffortOption(ReasoningEffort.Minimal, GetEffortLabel(ReasoningEffort.Minimal)),
            new ReasoningEffortOption(ReasoningEffort.None, GetEffortLabel(ReasoningEffort.None)),
            new ReasoningEffortOption(ReasoningEffort.Auto, GetEffortLabel(ReasoningEffort.Auto))
        ];
    public string InputModalitiesText => Resolved.InputModalities.Count == 0 ? "—" : string.Join(", ", Resolved.InputModalities.Order(StringComparer.OrdinalIgnoreCase));
    public string OutputModalitiesText => Resolved.OutputModalities.Count == 0 ? "—" : string.Join(", ", Resolved.OutputModalities.Order(StringComparer.OrdinalIgnoreCase));
    public string WarningText
    {
        get
        {
            var warnings = Resolved.Warnings
                .Select(warning => ModelWarnings.Describe(warning, _getString))
                .ToList();
            if (Resolved.Match.IsDeprecated)
                warnings.Add(ModelWarnings.Describe(ModelWarnings.CatalogModelDeprecated, _getString));
            return string.Join(Environment.NewLine, warnings);
        }
    }
    public bool HasWarnings => !string.IsNullOrWhiteSpace(WarningText);
    public bool IsDeprecated => Resolved.Match.IsDeprecated;
    public IReadOnlyList<ModelMatchCandidate> MatchCandidates => Resolved.Match.Candidates;
    public IReadOnlyList<CatalogModelMetadata> CatalogModels => _snapshot().Models;
    public CatalogModelMetadata? MatchedCatalogModel => Resolved.Match.SelectedCatalogModelId == null
        ? null
        : _snapshot().Models.FirstOrDefault(model => string.Equals(model.Id, Resolved.Match.SelectedCatalogModelId, StringComparison.Ordinal));
    public string CatalogEntryJson => MatchedCatalogModel is { } matched
        ? JsonSerializer.Serialize(matched, IndentedJsonOptions)
        : string.Empty;
    public bool HasCatalogEntryJson => MatchedCatalogModel != null;

    public ModelMetadataBindingMode BindingMode
    {
        get => _findProfile()?.BindingMode ?? ModelMetadataBindingMode.Automatic;
        set
        {
            if (BindingMode == value) return;
            var profile = _ensureProfile();
            profile.BindingMode = value;
            if (value != ModelMetadataBindingMode.PinnedCatalog) profile.PinnedCatalogModelId = null;
            RefreshResolved();
        }
    }

    public CatalogModelMetadata? SelectedPinnedModel
    {
        get => _selectedPinnedModel;
        set
        {
            if (ReferenceEquals(_selectedPinnedModel, value)) return;
            SetProperty(ref _selectedPinnedModel, value);
            if (_loading || value == null) return;
            var profile = _ensureProfile();
            profile.BindingMode = ModelMetadataBindingMode.PinnedCatalog;
            profile.PinnedCatalogModelId = value.Id;
            OnPropertyChanged(nameof(BindingMode));
            RefreshResolved();
        }
    }

    public long? ContextWindowOverride
    {
        get => _contextWindowOverride;
        set => SetOverride(ref _contextWindowOverride, value, (overrides, next) => overrides.ContextWindowTokens = next);
    }

    public long? MaxCompletionOverride
    {
        get => _maxCompletionOverride;
        set => SetOverride(ref _maxCompletionOverride, value, (overrides, next) => overrides.MaxCompletionTokens = next);
    }

    public bool? SupportsToolsOverride
    {
        get => _supportsToolsOverride;
        set => SetOverride(ref _supportsToolsOverride, value, (overrides, next) => overrides.SupportsTools = next);
    }

    public bool? SupportsReasoningOverride
    {
        get => _supportsReasoningOverride;
        set => SetOverride(ref _supportsReasoningOverride, value, (overrides, next) => overrides.SupportsReasoning = next);
    }

    public bool? SupportsStructuredOutputOverride
    {
        get => _supportsStructuredOutputOverride;
        set => SetOverride(ref _supportsStructuredOutputOverride, value, (overrides, next) => overrides.SupportsStructuredOutput = next);
    }

    public bool? SupportsResponsesOverride
    {
        get => _supportsResponsesOverride;
        set => SetOverride(ref _supportsResponsesOverride, value, (overrides, next) => overrides.SupportsResponses = next);
    }

    public ReasoningEffort ReasoningEffortOverride
    {
        get => _reasoningEffortOverride;
        set => SetOverride(ref _reasoningEffortOverride, value, (overrides, next) => overrides.ReasoningEffort = next);
    }

    public ReasoningEffortOption? SelectedEffortOption
    {
        get => ReasoningEffortOptions.FirstOrDefault(option => option.Value == ReasoningEffortOverride);
        set
        {
            if (value != null) ReasoningEffortOverride = value.Value;
        }
    }

    public string InputModalitiesOverride
    {
        get => _inputModalitiesOverride;
        set => SetModalities(ref _inputModalitiesOverride, value, (overrides, next) => overrides.InputModalities = next);
    }

    public string OutputModalitiesOverride
    {
        get => _outputModalitiesOverride;
        set => SetModalities(ref _outputModalitiesOverride, value, (overrides, next) => overrides.OutputModalities = next);
    }

    [RelayCommand]
    private void UseAutomaticMatch()
    {
        var profile = _ensureProfile();
        profile.BindingMode = ModelMetadataBindingMode.Automatic;
        profile.PinnedCatalogModelId = null;
        ReloadFromProfile();
    }

    [RelayCommand]
    private void UseCustomOnly()
    {
        var profile = _ensureProfile();
        profile.BindingMode = ModelMetadataBindingMode.CustomOnly;
        profile.PinnedCatalogModelId = null;
        ReloadFromProfile();
    }

    [RelayCommand]
    private void ResetOverrides()
    {
        var profile = _findProfile();
        if (profile == null) return;
        profile.Overrides = new ModelMetadataOverrides();
        ReloadFromProfile();
    }

    public void RefreshResolved()
    {
        _resolved = null;
        _loading = true;
        var pinned = _findProfile()?.PinnedCatalogModelId;
        _selectedPinnedModel = !string.IsNullOrWhiteSpace(pinned)
            ? _snapshot().Models.FirstOrDefault(model =>
                string.Equals(model.Id, pinned, StringComparison.Ordinal)
                || model.Aliases.Any(alias => string.Equals(alias, pinned, StringComparison.Ordinal)))
            : null;
        _loading = false;
        NotifyResolvedProperties();
    }

    private void ReloadFromProfile()
    {
        var profile = _findProfile();
        _loading = true;
        _contextWindowOverride = profile?.Overrides.ContextWindowTokens;
        _maxCompletionOverride = profile?.Overrides.MaxCompletionTokens;
        _supportsToolsOverride = profile?.Overrides.SupportsTools;
        _supportsReasoningOverride = profile?.Overrides.SupportsReasoning;
        _supportsStructuredOutputOverride = profile?.Overrides.SupportsStructuredOutput;
        _supportsResponsesOverride = profile?.Overrides.SupportsResponses;
        _reasoningEffortOverride = profile?.Overrides.ReasoningEffort ?? ReasoningEffort.Auto;
        _inputModalitiesOverride = Join(profile?.Overrides.InputModalities);
        _outputModalitiesOverride = Join(profile?.Overrides.OutputModalities);
        _loading = false;
        RefreshResolved();
        OnPropertyChanged(nameof(ContextWindowOverride));
        OnPropertyChanged(nameof(MaxCompletionOverride));
        OnPropertyChanged(nameof(SupportsToolsOverride));
        OnPropertyChanged(nameof(SupportsReasoningOverride));
        OnPropertyChanged(nameof(SupportsStructuredOutputOverride));
        OnPropertyChanged(nameof(SupportsResponsesOverride));
        OnPropertyChanged(nameof(ReasoningEffortOverride));
        OnPropertyChanged(nameof(SelectedEffortOption));
        OnPropertyChanged(nameof(InputModalitiesOverride));
        OnPropertyChanged(nameof(OutputModalitiesOverride));
    }

    private void SetOverride<T>(ref T field, T value, Action<ModelMetadataOverrides, T> apply)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        SetProperty(ref field, value);
        if (_loading) return;
        apply(_ensureProfile().Overrides, value);
        RefreshResolved();
    }

    private void SetModalities(
        ref string field,
        string value,
        Action<ModelMetadataOverrides, ObservableCollection<string>?> apply)
    {
        value ??= string.Empty;
        if (string.Equals(field, value, StringComparison.Ordinal)) return;
        SetProperty(ref field, value);
        if (_loading) return;
        var entries = value.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        apply(_ensureProfile().Overrides, entries.Count == 0 ? null : new ObservableCollection<string>(entries));
        RefreshResolved();
    }

    private void NotifyResolvedProperties()
    {
        OnPropertyChanged(nameof(AvailabilityText));
        OnPropertyChanged(nameof(Resolved));
        OnPropertyChanged(nameof(MatchStatus));
        OnPropertyChanged(nameof(MatchStatusText));
        OnPropertyChanged(nameof(MatchDetails));
        OnPropertyChanged(nameof(CatalogModelId));
        OnPropertyChanged(nameof(CatalogModelName));
        OnPropertyChanged(nameof(ContextWindowText));
        OnPropertyChanged(nameof(MaxCompletionText));
        OnPropertyChanged(nameof(ToolsText));
        OnPropertyChanged(nameof(ReasoningText));
        OnPropertyChanged(nameof(StructuredOutputText));
        OnPropertyChanged(nameof(ResponsesText));
        OnPropertyChanged(nameof(TemperatureText));
        OnPropertyChanged(nameof(ReasoningEffortText));
        OnPropertyChanged(nameof(SupportedEffortsText));
        OnPropertyChanged(nameof(HasSupportedEfforts));
        OnPropertyChanged(nameof(InputModalitiesText));
        OnPropertyChanged(nameof(OutputModalitiesText));
        OnPropertyChanged(nameof(WarningText));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(IsDeprecated));
        OnPropertyChanged(nameof(MatchCandidates));
        OnPropertyChanged(nameof(CatalogModels));
        OnPropertyChanged(nameof(MatchedCatalogModel));
        OnPropertyChanged(nameof(CatalogEntryJson));
        OnPropertyChanged(nameof(HasCatalogEntryJson));
        OnPropertyChanged(nameof(BindingMode));
        OnPropertyChanged(nameof(SelectedPinnedModel));
    }

    private static string Join(IEnumerable<string>? values) => values == null ? string.Empty : string.Join(", ", values);

    private static string GetEffortLabel(ReasoningEffort effort) =>
        ReasoningEffortDisplay.Format(effort);

    private string FormatSource(MetadataValueSource source) =>
        _getString($"ProviderModels.Source.{source}", source.ToString());

    private string FormatSupport(CapabilitySupport support) =>
        _getString($"ProviderModels.Support.{support}", support.ToString());
}

public sealed record ReasoningEffortOption(ReasoningEffort Value, string Label);

public sealed record ProviderMetadataFilterOption<T>(T Value, string Label);

public enum ProviderMetadataCapabilityFilter
{
    All,
    Text,
    Embedding,
    Image,
    Speech,
    Unknown
}

public enum ProviderMetadataMatchFilter
{
    All,
    Matched,
    Ambiguous,
    Unmatched,
    PinnedModelMissing,
    CustomOnly
}
