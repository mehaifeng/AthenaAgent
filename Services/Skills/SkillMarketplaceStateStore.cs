using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Athena.UI.Models.Skills;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Skills;

/// <summary>
/// 集中管理 AthenaData/skill-marketplace-state.json（市场安装来源与安装后可用性报告），
/// 绝不向 Skill 目录写入 Athena 专有文件。
/// </summary>
public sealed class SkillMarketplaceStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _stateFilePath;
    private readonly ILogger _logger;
    private readonly object _sync = new();
    private SkillMarketplaceStateFile _state;

    public SkillMarketplaceStateStore(IPlatformPathService paths, ILogger logger)
    {
        _logger = logger.ForContext<SkillMarketplaceStateStore>();
        var appData = paths.GetAppDataDirectory();
        Directory.CreateDirectory(appData);
        _stateFilePath = Path.Combine(appData, "skill-marketplace-state.json");
        _state = LoadFromDisk();
    }

    public string StateFilePath => _stateFilePath;

    public SkillInstallRecord? GetInstallRecord(string stableKey)
    {
        if (string.IsNullOrWhiteSpace(stableKey)) return null;
        lock (_sync)
        {
            return _state.Installs.TryGetValue(stableKey, out var record) ? CloneInstallRecord(record) : null;
        }
    }

    public IReadOnlyList<SkillInstallRecord> GetAllInstallRecords()
    {
        lock (_sync)
        {
            return _state.Installs.Values.Select(CloneInstallRecord).ToArray();
        }
    }

    public SkillInstallRecord? FindInstallByCanonicalId(string canonicalId, SkillSourceScope? scope = null)
    {
        if (string.IsNullOrWhiteSpace(canonicalId)) return null;
        lock (_sync)
        {
            var match = _state.Installs.Values.FirstOrDefault(r =>
                string.Equals(r.CanonicalId, canonicalId, StringComparison.OrdinalIgnoreCase)
                && (scope == null || r.Scope == scope.Value));
            return match == null ? null : CloneInstallRecord(match);
        }
    }

    public void UpsertInstallRecord(SkillInstallRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.StableKey)) return;
        lock (_sync)
        {
            _state.Installs[record.StableKey] = CloneInstallRecord(record);
            SaveToDiskLocked();
        }
    }

    public void RemoveInstallRecord(string stableKey)
    {
        if (string.IsNullOrWhiteSpace(stableKey)) return;
        lock (_sync)
        {
            var changed = _state.Installs.Remove(stableKey);
            changed |= _state.UsabilityReports.Remove(stableKey);
            if (changed) SaveToDiskLocked();
        }
    }

    public SkillUsabilityReport? GetUsabilityReport(string stableKey)
    {
        if (string.IsNullOrWhiteSpace(stableKey)) return null;
        lock (_sync)
        {
            return _state.UsabilityReports.TryGetValue(stableKey, out var report) ? report.Clone() : null;
        }
    }

    public void UpsertUsabilityReport(SkillUsabilityReport report)
    {
        if (string.IsNullOrWhiteSpace(report.StableKey)) return;
        lock (_sync)
        {
            _state.UsabilityReports[report.StableKey] = report.Clone();
            SaveToDiskLocked();
        }
    }

    public void RemoveUsabilityReport(string stableKey)
    {
        if (string.IsNullOrWhiteSpace(stableKey)) return;
        lock (_sync)
        {
            if (_state.UsabilityReports.Remove(stableKey))
                SaveToDiskLocked();
        }
    }

    private SkillMarketplaceStateFile LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_stateFilePath))
                return new SkillMarketplaceStateFile();

            var json = File.ReadAllText(_stateFilePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<SkillMarketplaceStateFile>(json, JsonOptions);
            if (parsed == null)
                return new SkillMarketplaceStateFile();

            return new SkillMarketplaceStateFile
            {
                SchemaVersion = parsed.SchemaVersion,
                Installs = new Dictionary<string, SkillInstallRecord>(
                    parsed.Installs ?? new(), StringComparer.OrdinalIgnoreCase),
                UsabilityReports = new Dictionary<string, SkillUsabilityReport>(
                    parsed.UsabilityReports ?? new(), StringComparer.OrdinalIgnoreCase)
            };
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to load Skill marketplace state from {Path}; starting fresh", _stateFilePath);
            return new SkillMarketplaceStateFile();
        }
    }

    private void SaveToDiskLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = Path.Combine(dir ?? ".", $".skill-marketplace-state.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(_state, JsonOptions);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to persist Skill marketplace state to {Path}", _stateFilePath);
        }
    }

    private static SkillInstallRecord CloneInstallRecord(SkillInstallRecord r) => new()
    {
        StableKey = r.StableKey,
        FolderName = r.FolderName,
        SkillName = r.SkillName,
        Scope = r.Scope,
        Provider = r.Provider,
        CanonicalId = r.CanonicalId,
        OwnerHandle = r.OwnerHandle,
        Slug = r.Slug,
        DisplayName = r.DisplayName,
        IconHint = r.IconHint,
        Categories = new List<string>(r.Categories),
        InstalledVersion = r.InstalledVersion,
        LatestKnownVersion = r.LatestKnownVersion,
        ContentSha256 = r.ContentSha256,
        InstalledAtUtc = r.InstalledAtUtc
    };
}
