using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services;

/// <summary>
/// 基于原子 JSON 文件的会话级右侧工作栏与壳层布局存档存储（存放于 AthenaData/SessionUiState/{id}.json）。
/// </summary>
public sealed class SessionUiStateStore : ISessionUiStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IPlatformPathService _pathService;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, SessionUiStateSnapshot?> _cache = new(StringComparer.Ordinal);
    private readonly object _fileIoGate = new();

    public SessionUiStateStore(IPlatformPathService pathService, ILogger? logger = null)
    {
        _pathService = pathService ?? throw new ArgumentNullException(nameof(pathService));
        _logger = (logger ?? Log.Logger).ForContext<SessionUiStateStore>();
    }

    public SessionUiStateSnapshot? Load(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            return null;

        var key = conversationId.Trim();
        if (_cache.TryGetValue(key, out var cached))
            return cached?.Clone();

        var path = ResolveFilePath(key);
        if (!File.Exists(path))
        {
            _cache[key] = null;
            return null;
        }

        try
        {
            string raw;
            lock (_fileIoGate)
            {
                if (!File.Exists(path))
                {
                    _cache[key] = null;
                    return null;
                }
                raw = File.ReadAllText(path, Encoding.UTF8);
            }

            var loaded = JsonSerializer.Deserialize<SessionUiStateSnapshot>(raw, JsonOptions);
            if (loaded == null || string.IsNullOrWhiteSpace(loaded.ConversationId))
            {
                _cache[key] = null;
                return null;
            }
            loaded.Tabs ??= [];
            _cache[key] = loaded.Clone();
            return loaded;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to read SessionUiState for conversation {ConversationId}", key);
            return null;
        }
    }

    public void Save(SessionUiStateSnapshot snapshot)
    {
        if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.ConversationId))
            return;

        var key = snapshot.ConversationId.Trim();
        var copy = snapshot.Clone();
        copy.ConversationId = key;
        copy.UpdatedAtUtc = DateTimeOffset.UtcNow;
        _cache[key] = copy.Clone();

        WriteAtomic(key, copy);
    }

    public Task SaveAsync(SessionUiStateSnapshot snapshot)
    {
        if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.ConversationId))
            return Task.CompletedTask;

        var key = snapshot.ConversationId.Trim();
        var copy = snapshot.Clone();
        copy.ConversationId = key;
        copy.UpdatedAtUtc = DateTimeOffset.UtcNow;
        _cache[key] = copy.Clone();

        return Task.Run(() => WriteAtomic(key, copy));
    }

    public void Delete(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            return;

        var key = conversationId.Trim();
        _cache.TryRemove(key, out _);

        var path = ResolveFilePath(key);
        try
        {
            lock (_fileIoGate)
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to delete SessionUiState for conversation {ConversationId}", key);
        }
    }

    private void WriteAtomic(string key, SessionUiStateSnapshot snapshot)
    {
        var path = ResolveFilePath(key);
        var dir = Path.GetDirectoryName(path);
        try
        {
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            lock (_fileIoGate)
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to persist SessionUiState for conversation {ConversationId}", key);
        }
    }

    internal string ResolveFilePath(string conversationId)
    {
        var dir = Path.Combine(_pathService.GetAppDataDirectory(), "SessionUiState");
        return Path.Combine(dir, SanitizeFileName(conversationId) + ".json");
    }

    private static string SanitizeFileName(string id)
    {
        var sb = new StringBuilder(id.Length);
        var needsHash = false;
        foreach (var ch in id)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(ch);
            else
            {
                sb.Append('_');
                needsHash = true;
            }
        }

        var safe = sb.Length > 0 ? sb.ToString() : "session";
        if (safe.Length > 64)
        {
            safe = safe[..64];
            needsHash = true;
        }

        if (needsHash)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12].ToLowerInvariant();
            safe = $"{safe}_{hash}";
        }

        return safe;
    }
}
