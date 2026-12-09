using Athena.UI.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Athena.UI.Services;

public enum SessionArtifactSource
{
    GeneratedImage,
    ToolOutput,
    ConversationAttachment
}

public sealed record SessionArtifactItem(
    string FullPath,
    string DisplayName,
    string Subtitle,
    bool IsImage,
    SessionArtifactSource Source,
    DateTime Timestamp,
    bool ExistsOnDisk,
    bool PreferMarkdownPreview);

/// <summary>
/// 从当前会话的既有 <see cref="ChatMessage"/> 实时派生「工件栏」资料列表（零持久化字段侵入）：
/// 1. 助手生成的图片附件与 GeneratedImage 段；
/// 2. 成功完成的产出类工具调用创建/修改/导出/下载的本地文件（含 invoke_tool 解包）；
/// 3. 用户在当前会话中附带的非纯语音本地文件。
/// 全部按规范化绝对路径去重并按最新时间倒序排列。
/// </summary>
public static class SessionArtifactExtractor
{
    private static readonly Dictionary<string, (string[] PathKeys, string ActionKind)> ToolOutputSpecs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["write_system_file"] = (["path"], "write"),
            ["modify_system_file"] = (["path"], "edit"),
            ["create_document"] = (["outputPath", "path"], "create"),
            ["edit_document"] = (["outputPath", "path"], "edit"),
            ["convert_document"] = (["outputPath", "path"], "convert"),
            ["create_spreadsheet"] = (["outputPath", "path"], "create"),
            ["edit_spreadsheet"] = (["outputPath", "path"], "edit"),
            ["modify_spreadsheet_structure"] = (["outputPath", "path"], "edit"),
            ["convert_spreadsheet"] = (["outputPath", "path"], "convert"),
            ["create_presentation"] = (["outputPath", "path"], "create"),
            ["edit_presentation"] = (["outputPath", "path"], "edit"),
            ["fetch_url_to_file"] = (["outputPath", "path"], "download"),
            ["create_new_memory"] = (["filePath", "path"], "memory")
        };

    public static IReadOnlyList<SessionArtifactItem> Extract(
        IEnumerable<ChatMessage>? messages,
        string? workspaceRoot = null,
        string? knowledgeBaseDirectory = null)
    {
        if (messages == null) return Array.Empty<SessionArtifactItem>();

        var byKey = new Dictionary<string, (SessionArtifactItem Item, int Sequence)>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var sequence = 0;

        foreach (var message in messages)
        {
            if (message == null || message.IsHidden) continue;

            // 1. 附件（助手生成图优先归为 GeneratedImage，用户非纯语音文件归为 ConversationAttachment）
            var isAssistant = string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase);
            var isUser = string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase);

            if ((isAssistant || isUser) && message.Attachments.Count > 0)
            {
                foreach (var attachment in message.Attachments)
                {
                    if (attachment == null || attachment.IsAudio || string.IsNullOrWhiteSpace(attachment.StoredPath))
                        continue;

                    var fullPath = NormalizePath(attachment.StoredPath, workspaceRoot);
                    if (fullPath == null) continue;

                    var displayName = !string.IsNullOrWhiteSpace(attachment.FileName)
                        ? attachment.FileName.Trim()
                        : Path.GetFileName(fullPath);
                    var source = isAssistant && attachment.IsImage
                        ? SessionArtifactSource.GeneratedImage
                        : SessionArtifactSource.ConversationAttachment;

                    Upsert(byKey, new SessionArtifactItem(
                        FullPath: fullPath,
                        DisplayName: displayName,
                        Subtitle: BuildSubtitle(fullPath, workspaceRoot),
                        IsImage: attachment.IsImage,
                        Source: source,
                        Timestamp: attachment.CreatedAt != default ? attachment.CreatedAt : message.Timestamp,
                        ExistsOnDisk: File.Exists(fullPath),
                        PreferMarkdownPreview: IsMarkdownFile(fullPath)), ++sequence);
                }
            }

            // 2. 工具调用产出的本地文件
            if (isAssistant && message.Segments.Count > 0)
            {
                foreach (var segment in message.Segments)
                {
                    if (segment.IsGeneratedImage && segment.Attachment is { StoredPath.Length: > 0 } segAtt)
                    {
                        var fullPath = NormalizePath(segAtt.StoredPath, workspaceRoot);
                        if (fullPath != null)
                        {
                            var displayName = !string.IsNullOrWhiteSpace(segAtt.FileName)
                                ? segAtt.FileName.Trim()
                                : Path.GetFileName(fullPath);
                            Upsert(byKey, new SessionArtifactItem(
                                FullPath: fullPath,
                                DisplayName: displayName,
                                Subtitle: BuildSubtitle(fullPath, workspaceRoot),
                                IsImage: true,
                                Source: SessionArtifactSource.GeneratedImage,
                                Timestamp: segAtt.CreatedAt != default ? segAtt.CreatedAt : message.Timestamp,
                                ExistsOnDisk: File.Exists(fullPath),
                                PreferMarkdownPreview: false), ++sequence);
                        }
                        continue;
                    }

                    if (!segment.IsToolCallGroup) continue;
                    foreach (var call in segment.ToolCalls)
                    {
                        if (call.Status != ToolCallStatus.Success) continue;
                        if (!TryResolveToolArtifactPath(call, workspaceRoot, knowledgeBaseDirectory, out var fullPath))
                            continue;

                        var displayName = Path.GetFileName(fullPath);
                        if (string.IsNullOrWhiteSpace(displayName)) continue;

                        Upsert(byKey, new SessionArtifactItem(
                            FullPath: fullPath,
                            DisplayName: displayName,
                            Subtitle: BuildSubtitle(fullPath, workspaceRoot),
                            IsImage: IsImageFile(fullPath),
                            Source: SessionArtifactSource.ToolOutput,
                            Timestamp: message.Timestamp,
                            ExistsOnDisk: File.Exists(fullPath),
                            PreferMarkdownPreview: IsMarkdownFile(fullPath)), ++sequence);
                    }
                }
            }
        }

        return byKey.Values
            .OrderByDescending(entry => entry.Item.Timestamp)
            .ThenByDescending(entry => entry.Sequence)
            .Select(entry => entry.Item)
            .ToList();
    }

    private static void Upsert(
        Dictionary<string, (SessionArtifactItem Item, int Sequence)> byKey,
        SessionArtifactItem candidate,
        int sequence)
    {
        if (byKey.TryGetValue(candidate.FullPath, out var existing))
        {
            // 同一文件若同时存在附件与工具产出，保留最新时间；时间戳一致时后出现项优先。
            if (candidate.Timestamp >= existing.Item.Timestamp)
                byKey[candidate.FullPath] = (candidate, sequence);
        }
        else
        {
            byKey[candidate.FullPath] = (candidate, sequence);
        }
    }

    private static bool TryResolveToolArtifactPath(
        ToolCallEntry call,
        string? workspaceRoot,
        string? knowledgeBaseDirectory,
        out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(call.Name) || string.IsNullOrWhiteSpace(call.Arguments))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            var toolName = call.Name.Trim();
            var argsElement = doc.RootElement;

            // 兼容统一目录包装调用 invoke_tool({ name / tool_name, arguments })
            if (string.Equals(toolName, "invoke_tool", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetStringProperty(argsElement, out var innerName, "name", "tool_name", "toolName")
                    || string.IsNullOrWhiteSpace(innerName))
                    return false;
                toolName = innerName.Trim();
                if (TryGetObjectOrJsonString(argsElement, "arguments", out var unwrappedDoc, out var unwrappedElement))
                {
                    using (unwrappedDoc)
                    {
                        return TryExtractFromSpec(toolName, unwrappedElement, workspaceRoot, knowledgeBaseDirectory, out fullPath);
                    }
                }
                return false;
            }

            return TryExtractFromSpec(toolName, argsElement, workspaceRoot, knowledgeBaseDirectory, out fullPath);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryExtractFromSpec(
        string toolName,
        JsonElement argsElement,
        string? workspaceRoot,
        string? knowledgeBaseDirectory,
        out string fullPath)
    {
        fullPath = string.Empty;
        if (!ToolOutputSpecs.TryGetValue(toolName, out var spec))
            return false;

        if (!TryGetStringProperty(argsElement, out var rawPath, spec.PathKeys)
            || string.IsNullOrWhiteSpace(rawPath))
            return false;

        var baseDir = spec.ActionKind == "memory" ? knowledgeBaseDirectory : workspaceRoot;
        var resolved = NormalizePath(rawPath, baseDir);
        if (string.IsNullOrWhiteSpace(resolved))
            return false;

        fullPath = resolved;
        return true;
    }

    private static bool TryGetStringProperty(JsonElement obj, out string? value, params string[] names)
    {
        value = null;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    value = prop.Value.GetString();
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryGetObjectOrJsonString(
        JsonElement obj,
        string name,
        out JsonDocument? ownedDoc,
        out JsonElement element)
    {
        ownedDoc = null;
        element = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                element = prop.Value;
                return true;
            }
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var raw = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(raw)) return false;
                ownedDoc = JsonDocument.Parse(raw);
                if (ownedDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    element = ownedDoc.RootElement;
                    return true;
                }
                ownedDoc.Dispose();
                ownedDoc = null;
                return false;
            }
        }
        return false;
    }

    private static string? NormalizePath(string rawPath, string? baseDir)
    {
        var trimmed = rawPath.Trim();
        if (trimmed.Length == 0) return null;

        try
        {
            if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed == "~")
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    trimmed = trimmed.Length == 1
                        ? home
                        : Path.Combine(home, trimmed[2..]);
                }
            }

            if (Path.IsPathRooted(trimmed))
                return Path.GetFullPath(trimmed);

            if (!string.IsNullOrWhiteSpace(baseDir))
                return Path.GetFullPath(Path.Combine(baseDir, trimmed));

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string BuildSubtitle(string fullPath, string? workspaceRoot)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var normalizedRoot = Path.GetFullPath(workspaceRoot);
                var rel = Path.GetRelativePath(normalizedRoot, fullPath);
                if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                {
                    var dir = Path.GetDirectoryName(rel);
                    return string.IsNullOrWhiteSpace(dir) ? "." : dir.Replace('\\', '/');
                }
            }

            var parent = Path.GetDirectoryName(fullPath);
            return string.IsNullOrWhiteSpace(parent) ? string.Empty : Path.GetFileName(parent);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsMarkdownFile(string fullPath)
    {
        var ext = Path.GetExtension(fullPath);
        return string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".markdown", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsImageFile(string fullPath)
    {
        var ext = Path.GetExtension(fullPath);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
    }
}
