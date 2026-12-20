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
/// 最多支持 6 个独立城邦存档槽；原子写入、轮换 <c>.bak</c>、损坏隔离 <c>.corrupt-*</c>；完全不依赖任何工作区。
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
            var metaPath = Path.Combine(dir, MetaFileName);
            PolisSaveSlotMeta? meta = null;
            if (File.Exists(metaPath))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false);
                    meta = JsonSerializer.Deserialize<PolisSaveSlotMeta>(text, PolisSaveFormat.JsonOptions);
                }
                catch { meta = null; }
            }
            if (meta == null)
            {
                var doc = await LoadSlotAsync(slotId, cancellationToken).ConfigureAwait(false);
                if (doc != null) meta = PolisSaveFormat.BuildMeta(doc, EstimatePopulation(doc));
            }
            if (meta != null) list.Add(meta);
        }
        return list.OrderByDescending(m => m.LastPlayedAt).ToList();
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

            var corrupt = worldPath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Move(worldPath, corrupt, overwrite: true);
            _logger.Warning("Polis save {Path} unreadable; moved to {Corrupt} and trying backup", worldPath, corrupt);
            return await TryLoadBackupAsync(worldPath, cancellationToken).ConfigureAwait(false);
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
            var stamped = document with { LastPlayedAt = DateTimeOffset.UtcNow };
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
