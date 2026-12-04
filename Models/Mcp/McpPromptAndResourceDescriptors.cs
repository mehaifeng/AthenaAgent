using System.Collections.Generic;

namespace Athena.UI.Models.Mcp;

/// <summary>MCP Prompt 声明的单个参数描述。</summary>
public sealed record McpPromptArgumentDescriptor(
    string Name,
    string? Title,
    string? Description,
    bool Required);

/// <summary>从已连接 MCP 服务器发现的 Prompt 模板描述。</summary>
public sealed record McpPromptDescriptor(
    string Server,
    string Name,
    string? Title,
    string Description,
    IReadOnlyList<McpPromptArgumentDescriptor> Arguments)
{
    public string CommandKey => $"mcp:{Server}:{Name}";
}

/// <summary>调用 MCP prompts/get 后的规范化文本结果。</summary>
public sealed record McpPromptExecutionResult(
    bool IsError,
    string? Description,
    string RenderedText,
    bool WasTruncated);

/// <summary>从已连接 MCP 服务器发现的静态 Resource 描述。</summary>
public sealed record McpResourceDescriptor(
    string Server,
    string Uri,
    string Name,
    string? Title,
    string Description,
    string? MimeType);

/// <summary>调用 MCP resources/read 后的规范化文本结果。</summary>
public sealed record McpResourceReadResult(
    bool IsError,
    string Uri,
    string? MimeType,
    string Content,
    bool WasTruncated);
