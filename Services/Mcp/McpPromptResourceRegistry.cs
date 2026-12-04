using System;
using System.Collections.Generic;
using System.Linq;
using Athena.UI.Models.Mcp;

namespace Athena.UI.Services.Mcp;

/// <summary>
/// 线程安全的 MCP Prompts / Resources 快照索引。
/// 与 <see cref="McpToolRegistry"/> 同构：按服务器原子替换与清理，并在目录变化时发出事件通知补全层刷新。
/// </summary>
public sealed class McpPromptResourceRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<McpPromptDescriptor>> _promptsByServer = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<McpResourceDescriptor>> _resourcesByServer = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler? CatalogChanged;

    public void ReplaceServerPrompts(string server, IEnumerable<McpPromptDescriptor> prompts)
    {
        lock (_gate)
        {
            _promptsByServer[server] = prompts.ToList();
        }
        CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ReplaceServerResources(string server, IEnumerable<McpResourceDescriptor> resources)
    {
        lock (_gate)
        {
            _resourcesByServer[server] = resources.ToList();
        }
        CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveServer(string server)
    {
        bool changed;
        lock (_gate)
        {
            changed = _promptsByServer.Remove(server) | _resourcesByServer.Remove(server);
        }
        if (changed) CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<McpPromptDescriptor> SnapshotPrompts(string? serverFilter = null)
    {
        lock (_gate)
        {
            IEnumerable<McpPromptDescriptor> src = string.IsNullOrEmpty(serverFilter)
                ? _promptsByServer.Values.SelectMany(list => list)
                : _promptsByServer.TryGetValue(serverFilter, out var list) ? list : Enumerable.Empty<McpPromptDescriptor>();
            return src
                .OrderBy(p => p.Server, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public McpPromptDescriptor? FindPrompt(string server, string promptName)
    {
        lock (_gate)
        {
            if (!_promptsByServer.TryGetValue(server, out var list)) return null;
            return list.FirstOrDefault(p => string.Equals(p.Name, promptName, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<McpResourceDescriptor> SnapshotResources(string? serverFilter = null)
    {
        lock (_gate)
        {
            IEnumerable<McpResourceDescriptor> src = string.IsNullOrEmpty(serverFilter)
                ? _resourcesByServer.Values.SelectMany(list => list)
                : _resourcesByServer.TryGetValue(serverFilter, out var list) ? list : Enumerable.Empty<McpResourceDescriptor>();
            return src
                .OrderBy(r => r.Server, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Uri, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public McpResourceDescriptor? FindResource(string server, string uri)
    {
        lock (_gate)
        {
            if (!_resourcesByServer.TryGetValue(server, out var list)) return null;
            return list.FirstOrDefault(r => string.Equals(r.Uri, uri, StringComparison.OrdinalIgnoreCase));
        }
    }
}
