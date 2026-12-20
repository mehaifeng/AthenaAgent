using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.GameMode;

public interface IPolisSaveStore
{
    Task<IReadOnlyList<PolisSaveSlotMeta>> ListSlotsAsync(CancellationToken cancellationToken = default);
    Task<PolisSaveDocument> CreateSlotAsync(string cityName, int? seed = null, CancellationToken cancellationToken = default);
    Task<PolisSaveDocument?> LoadSlotAsync(string slotId, CancellationToken cancellationToken = default);
    Task SaveSlotAsync(PolisSaveDocument document, int population, CancellationToken cancellationToken = default);
    Task<bool> DeleteSlotAsync(string slotId, CancellationToken cancellationToken = default);
    Task<PolisSaveDocument?> RenameSlotAsync(string slotId, string newCityName, int population, CancellationToken cancellationToken = default);
}

/// <summary>
/// 独立城邦游戏多存档存储（<c>AthenaData/Game/saves/&lt;slotId&gt;/world.json</c> + <c>meta.json</c>）。
/// 最多支持 6 个独立城邦存档槽；原子写入、轮换 <c>.bak</c>；旧版本（Schema &lt; 5）或损坏存档在大厅明确提示「文件损坏」且只能删除。
/// </summary>
public sealed class PolisSaveStore : IPolisSaveStore
{
    public const int MaxSlots = 6;
    public const string WorldFileName = "world.json";
    public const string MetaFileName = "meta.json";

    private readonly string _savesRoot;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public PolisSaveStore(IPlatformPathService paths, ILogger logger)
        : this(Path.Combine((paths ?? throw new ArgumentNullException(nameof(paths))).GetAppDataDirectory(), "Game", "saves"), logger)
    {
    }

    public PolisSaveStore(string savesRoot, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(savesRoot);
        _savesRoot = Path.GetFullPath(savesRoot);
        _logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<PolisSaveStore>();
    }

    public string SavesRoot => _savesRoot;

    public static bool IsSafeSlotId(string? slotId)
        => !string.IsNullOrWhiteSpace(slotId)
           && slotId.Length <= 48
           && slotId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private string SlotDirectory(string slotId)
    {
        if (!IsSafeSlotId(slotId)) throw new ArgumentException($"Invalid save slot ID '{slotId}'.", nameof(slotId));
        return Path.Combine(_savesRoot, slotId);
    }

    public async Task<IReadOnlyList<PolisSaveSlotMeta>> ListSlotsAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_savesRoot)) return Array.Empty<PolisSaveSlotMeta>();
        var list = new List<PolisSaveSlotMeta>();
        foreach (var dir in Directory.EnumerateDirectories(_savesRoot))
        {
            var slotId = Path.GetFileName(dir);
            if (!IsSafeSlotId(slotId)) continue;
            var meta = await InspectSlotAsync(dir, slotId, cancellationToken).ConfigureAwait(false);
            list.Add(meta);
        }
        return list.OrderBy(m => m.IsCorrupted).ThenByDescending(m => m.LastPlayedAt).ToList();
    }

    private async Task<PolisSaveSlotMeta> InspectSlotAsync(string dir, string slotId, CancellationToken cancellationToken)
    {
        var worldPath = Path.Combine(dir, WorldFileName);
        var metaPath = Path.Combine(dir, MetaFileName);
        var dirTime = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero);

        // 先尝试读出可用摘要（仅用于保留旧/损坏存档的城市名与时间）
        string? hintCity = null;
        var hintCreated = dirTime;
        var hintPlayed = dirTime;
        var detectedVersion = 0;

        if (File.Exists(metaPath))
        {
            try
            {
                var metaText = await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false);
                using var jdoc = JsonDocument.Parse(metaText);
                var root = jdoc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("cityName", out var cn) && cn.ValueKind == JsonValueKind.String)
                        hintCity = cn.GetString();
                    if (root.TryGetProperty("createdAt", out var ca) && ca.TryGetDateTimeOffset(out var cdt))
                        hintCreated = cdt;
                    if (root.TryGetProperty("lastPlayedAt", out var lp) && lp.TryGetDateTimeOffset(out var ldt))
                        hintPlayed = ldt;
                    if (root.TryGetProperty("schemaVersion", out var sv) && sv.TryGetInt32(out var ver))
                        detectedVersion = ver;
                }
            }
            catch { /* 损坏的 meta.json 不影响后续 world.json 检验 */ }
        }

        // 只读检查 world.json（必要时检查 .bak）：严禁跳过旧版本或损坏槽位，也绝不在列表扫描时静默修改磁盘
        PolisSaveDocument? validDoc = null;
        if (File.Exists(worldPath))
        {
            try
            {
                var raw = await File.ReadAllTextAsync(worldPath, cancellationToken).ConfigureAwait(false);
                validDoc = PolisSaveFormat.Parse(raw);
                if (validDoc == null)
                    ExtractCorruptHints(raw, ref hintCity, ref detectedVersion);
            }
            catch { validDoc = null; }
        }
        if (validDoc == null)
            validDoc = await TryLoadBackupAsync(worldPath, cancellationToken).ConfigureAwait(false);

        if (validDoc == null)
            return PolisSaveFormat.BuildCorruptedMeta(slotId, hintCity, hintCreated, hintPlayed, detectedVersion);

        // 有效 v5 存档：尽量使用匹配 v5 的 meta.json，否则即时构造
        if (File.Exists(metaPath))
        {
            try
            {
                var metaText = await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false);
                var cached = JsonSerializer.Deserialize<PolisSaveSlotMeta>(metaText, PolisSaveFormat.JsonOptions);
                if (cached != null && cached.SchemaVersion == PolisSaveDocument.CurrentSchemaVersion && !cached.IsCorrupted)
                    return cached;
            }
            catch { }
        }
        return PolisSaveFormat.BuildMeta(validDoc, EstimatePopulation(validDoc));
    }

    private static void ExtractCorruptHints(string raw, ref string? cityName, ref int detectedVersion)
    {
        try
        {
            using var jdoc = JsonDocument.Parse(raw);
            var root = jdoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (string.IsNullOrWhiteSpace(cityName) && root.TryGetProperty("cityName", out var cn) && cn.ValueKind == JsonValueKind.String)
                cityName = cn.GetString();
            if (root.TryGetProperty("schemaVersion", out var sv) && sv.TryGetInt32(out var ver))
                detectedVersion = ver;
        }
        catch { }
    }

    public async Task<PolisSaveDocument> CreateSlotAsync(string cityName, int? seed = null, CancellationToken cancellationToken = default)
    {
        var existing = await ListSlotsAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Count >= MaxSlots)
            throw new InvalidOperationException($"存档槽已达上限（最多 {MaxSlots} 个），请先删除旧存档。");

        var slotId = "polis_" + Guid.NewGuid().ToString("N")[..10];
        var actualSeed = seed ?? Random.Shared.Next(10000, 9999999);
        var doc = PolisSaveDocument.CreateNew(slotId, cityName, actualSeed, DateTimeOffset.UtcNow);
        await SaveSlotAsync(doc, EstimatePopulation(doc), cancellationToken).ConfigureAwait(false);
        return doc;
    }

    public async Task<PolisSaveDocument?> LoadSlotAsync(string slotId, CancellationToken cancellationToken = default)
    {
        if (!IsSafeSlotId(slotId)) return null;
        var worldPath = Path.Combine(SlotDirectory(slotId), WorldFileName);
        var gate = GateFor(slotId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(worldPath))
                return await TryLoadBackupAsync(worldPath, cancellationToken).ConfigureAwait(false);

            var raw = await File.ReadAllTextAsync(worldPath, cancellationToken).ConfigureAwait(false);
            var parsed = PolisSaveFormat.Parse(raw);
            if (parsed != null) return parsed;

            // 若 .bak 是有效的当前 v5 版本则自动回退；否则保持原文件标记为损坏，等待用户在大厅删除
            var bak = await TryLoadBackupAsync(worldPath, cancellationToken).ConfigureAwait(false);
            if (bak != null)
            {
                var corrupt = worldPath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(worldPath, corrupt, overwrite: true);
                _logger.Warning("Polis save {Path} corrupted; moved to {Corrupt} and restored from valid v5 backup", worldPath, corrupt);
                return bak;
            }

            _logger.Warning("Polis save {Path} is corrupted or incompatible with schema v{Version}", worldPath, PolisSaveDocument.CurrentSchemaVersion);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveSlotAsync(PolisSaveDocument document, int population, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var dir = SlotDirectory(document.SlotId);
        var worldPath = Path.Combine(dir, WorldFileName);
        var metaPath = Path.Combine(dir, MetaFileName);
        var gate = GateFor(document.SlotId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(dir);
            if (File.Exists(worldPath))
            {
                var current = await File.ReadAllTextAsync(worldPath, cancellationToken).ConfigureAwait(false);
                if (PolisSaveFormat.Parse(current) != null)
                    File.Copy(worldPath, worldPath + ".bak", overwrite: true);
            }
            var stamped = document with { SchemaVersion = PolisSaveDocument.CurrentSchemaVersion, LastPlayedAt = DateTimeOffset.UtcNow };
            await WriteAtomicAsync(worldPath, PolisSaveFormat.Serialize(stamped), cancellationToken).ConfigureAwait(false);
            await WriteAtomicAsync(metaPath, PolisSaveFormat.SerializeMeta(PolisSaveFormat.BuildMeta(stamped, population)), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> DeleteSlotAsync(string slotId, CancellationToken cancellationToken = default)
    {
        if (!IsSafeSlotId(slotId)) return false;
        var dir = SlotDirectory(slotId);
        var gate = GateFor(slotId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(dir)) return false;
            Directory.Delete(dir, recursive: true);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PolisSaveDocument?> RenameSlotAsync(string slotId, string newCityName, int population, CancellationToken cancellationToken = default)
    {
        var doc = await LoadSlotAsync(slotId, cancellationToken).ConfigureAwait(false);
        if (doc == null) return null;
        var clean = string.IsNullOrWhiteSpace(newCityName) ? doc.CityName : newCityName.Trim();
        if (clean.Length > 24) clean = clean[..24];
        var updated = doc with { CityName = clean };
        await SaveSlotAsync(updated, population, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private static async Task<PolisSaveDocument?> TryLoadBackupAsync(string worldPath, CancellationToken cancellationToken)
    {
        var bak = worldPath + ".bak";
        if (!File.Exists(bak)) return null;
        try
        {
            var text = await File.ReadAllTextAsync(bak, cancellationToken).ConfigureAwait(false);
            return PolisSaveFormat.Parse(text);
        }
        catch { return null; }
    }

    private static int EstimatePopulation(PolisSaveDocument doc)
        => doc.Plots.Where(p => p.IsStanding && p.Kind.HasValue)
            .Sum(p => PolisBuildings.SpecOf(p.Kind!.Value).HousingCapacity + Math.Max(0, p.Level - 1));

    private SemaphoreSlim GateFor(string slotId) => _gates.GetOrAdd(slotId, static _ => new SemaphoreSlim(1, 1));

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                await writer.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }
}
