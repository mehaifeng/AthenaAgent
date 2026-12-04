using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models.Mcp;

namespace Athena.UI.Services.Mcp;

/// <summary>
/// MCP Prompts 宿主抽象（用户显式通过 /mcp:&lt;server&gt;:&lt;prompt&gt; 触发）。
/// 与 <see cref="IMcpToolHost"/> 分离以保持既有工具链路接口不变，并便于单测替换 fake 实现。
/// </summary>
public interface IMcpPromptHost
{
    event EventHandler? CatalogChanged;

    IReadOnlyList<McpPromptDescriptor> ListPrompts(string? serverFilter = null);

    McpPromptDescriptor? FindPrompt(string server, string promptName);

    Task<McpPromptExecutionResult> GetPromptAsync(
        string server,
        string promptName,
        IReadOnlyDictionary<string, string>? arguments,
        CancellationToken cancellationToken);
}

/// <summary>
/// MCP Resources 宿主抽象（用户显式通过 @mcp:&lt;server&gt;:&lt;resource&gt; 引用）。
/// </summary>
public interface IMcpResourceHost
{
    event EventHandler? CatalogChanged;

    IReadOnlyList<McpResourceDescriptor> ListResources(string? serverFilter = null);

    McpResourceDescriptor? FindResource(string server, string uri);

    Task<McpResourceReadResult> ReadResourceAsync(
        string server,
        string uri,
        CancellationToken cancellationToken);
}
