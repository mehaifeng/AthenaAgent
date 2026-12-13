using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using Serilog;

namespace Athena.UI.Services.Functions;

/// <summary>
/// 跨模式只读会话归档检索工具（供 Peripatos 漫游模式与后台对话反思例程使用）。
/// 绝不直接暴露原始 SQLite 或大块工具输出，所有结果均经分页、字段清洗与有界截断。
/// </summary>
public sealed class ConversationHistoryFunctions
{
    private const int MaxMessageContentChars = 2000;
    private const int MaxReadSliceLimit = 40;

    private readonly IConversationArchiveReader _archiveReader;
    private readonly IWorkspaceService? _workspaceService;
    private readonly ILogger _logger;

    public ConversationHistoryFunctions(
        IConversationArchiveReader archiveReader,
        ILogger logger,
        IWorkspaceService? workspaceService = null)
    {
        _archiveReader = archiveReader ?? throw new ArgumentNullException(nameof(archiveReader));
        _workspaceService = workspaceService;
        _logger = logger.ForContext<ConversationHistoryFunctions>();
    }

    public async Task<FunctionResult> ListConversationsAsync(
        string? mode = null,
        string? workspaceId = null,
        string? query = null,
        int? sinceDays = null,
        int limit = 20)
    {
        try
        {
            AppMode? parsedMode = null;
            if (!string.IsNullOrWhiteSpace(mode))
            {
                if (AppModeExtensions.TryParseStorageValue(mode, out var m))
                {
                    parsedMode = m;
                }
                else
                {
                    return FunctionResult.FailureResult("Invalid 'mode'. Use 'peripatos' (roaming), 'ergasterion' (workspace), or omit for both.");
                }
            }

            DateTimeOffset? sinceUtc = sinceDays is > 0
                ? DateTimeOffset.UtcNow.AddDays(-Math.Min(sinceDays.Value, 3650))
                : null;

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var entries = await _archiveReader.QueryDirectoryAsync(
                parsedMode, workspaceId, query, sinceUtc, Math.Clamp(limit, 1, 50), ct).ConfigureAwait(false);

            var workspaceNames = await LoadWorkspaceNameMapAsync().ConfigureAwait(false);
            var projected = entries.Select(e => new
            {
                historyId = e.HistoryId,
                conversationId = e.ConversationId,
                sessionMode = e.SessionMode.ToStorageValue(),
                workspaceId = e.WorkspaceId,
                workspaceName = e.WorkspaceId != null && workspaceNames.TryGetValue(e.WorkspaceId, out var name) ? name : null,
                title = e.Title,
                updatedAt = e.UpdatedAt.ToString("yyyy-MM-dd HH:mm"),
                isPinned = e.IsPinned
            }).ToArray();

            return FunctionResult.SuccessResult(
                $"Found {projected.Length} conversation(s).",
                new
                {
                    schema = "Each record has historyId (pass to read_conversation), conversationId, sessionMode ('peripatos'|'ergasterion'), workspaceId/workspaceName, title, updatedAt.",
                    count = projected.Length,
                    conversations = projected
                });
        }
        catch (OperationCanceledException)
        {
            return FunctionResult.FailureResult("Conversation listing cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "list_conversations failed");
            return FunctionResult.FailureResult($"Failed to list conversations: {ex.Message}");
        }
    }

    public async Task<FunctionResult> SearchConversationsAsync(
        string query,
        string? mode = null,
        string? workspaceId = null,
        int limit = 10)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(query))
                return FunctionResult.FailureResult("Error: 'query' parameter is required.");

            AppMode? parsedMode = null;
            if (!string.IsNullOrWhiteSpace(mode))
            {
                if (AppModeExtensions.TryParseStorageValue(mode, out var m))
                {
                    parsedMode = m;
                }
                else
                {
                    return FunctionResult.FailureResult("Invalid 'mode'. Use 'peripatos', 'ergasterion', or omit for both.");
                }
            }

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var hits = await _archiveReader.SearchSnippetsAsync(
                query.Trim(), parsedMode, workspaceId, Math.Clamp(limit, 1, 25), ct).ConfigureAwait(false);
            var workspaceNames = await LoadWorkspaceNameMapAsync().ConfigureAwait(false);

            var projected = hits.Select(h => new
            {
                historyId = h.HistoryId,
                conversationId = h.ConversationId,
                sessionMode = h.SessionMode.ToStorageValue(),
                workspaceId = h.WorkspaceId,
                workspaceName = h.WorkspaceId != null && workspaceNames.TryGetValue(h.WorkspaceId, out var name) ? name : null,
                title = h.Title,
                updatedAt = h.UpdatedAt.ToString("yyyy-MM-dd HH:mm"),
                matchRole = h.MatchRole,
                snippet = h.Snippet
            }).ToArray();

            return FunctionResult.SuccessResult(
                projected.Length == 0 ? "No matching conversations found." : $"Found {projected.Length} matching conversation(s).",
                new { count = projected.Length, hits = projected });
        }
        catch (OperationCanceledException)
        {
            return FunctionResult.FailureResult("Conversation search cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "search_conversations failed");
            return FunctionResult.FailureResult($"Failed to search conversations: {ex.Message}");
        }
    }

    public async Task<FunctionResult> ReadConversationAsync(
        string historyId,
        bool includeSummary = true,
        int offset = 0,
        int limit = 20,
        bool includeToolNamesOnly = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(historyId))
                return FunctionResult.FailureResult("Error: 'historyId' parameter is required (obtain it from list_conversations or search_conversations).");

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var item = await _archiveReader.LoadConversationAsync(historyId.Trim(), ct).ConfigureAwait(false);
            if (item == null)
                return FunctionResult.FailureResult($"Conversation not found: {historyId}");

            // 清洗消息：默认跳过 raw tool output 与隐藏思考块，仅保留 user/assistant 正文与工具调用名列表。
            var cleaned = new List<object>();
            var visibleMessages = item.Messages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var safeOffset = Math.Clamp(offset, 0, visibleMessages.Count);
            var safeLimit = Math.Clamp(limit, 1, MaxReadSliceLimit);
            var slice = visibleMessages.Skip(safeOffset).Take(safeLimit).ToList();

            for (var i = 0; i < slice.Count; i++)
            {
                var msg = slice[i];
                var text = msg.Content ?? string.Empty;
                var truncated = false;
                if (text.Length > MaxMessageContentChars)
                {
                    text = text[..MaxMessageContentChars] + $"…[truncated from {text.Length} chars]";
                    truncated = true;
                }

                string[]? toolNames = null;
                if (includeToolNamesOnly)
                {
                    toolNames = ExtractToolNames(msg);
                }

                cleaned.Add(new
                {
                    index = safeOffset + i,
                    role = msg.Role,
                    timestamp = msg.Timestamp.ToString("yyyy-MM-dd HH:mm"),
                    content = text,
                    truncated,
                    toolCalls = toolNames
                });
            }

            var workspaceNames = await LoadWorkspaceNameMapAsync().ConfigureAwait(false);
            return FunctionResult.SuccessResult(
                $"Loaded messages [{safeOffset}..{safeOffset + slice.Count}) of {visibleMessages.Count} total visible messages.",
                new
                {
                    historyId = item.Id,
                    conversationId = item.ConversationId,
                    sessionMode = item.EffectiveSessionMode.ToStorageValue(),
                    workspaceId = item.WorkspaceId,
                    workspaceName = item.WorkspaceId != null && workspaceNames.TryGetValue(item.WorkspaceId, out var name) ? name : null,
                    title = item.Summary,
                    createdAt = item.CreatedAt.ToString("yyyy-MM-dd HH:mm"),
                    updatedAt = item.UpdatedAt.ToString("yyyy-MM-dd HH:mm"),
                    contextSummary = includeSummary ? item.ContextSummary : null,
                    totalVisibleMessages = visibleMessages.Count,
                    offset = safeOffset,
                    returnedCount = slice.Count,
                    hasMore = safeOffset + slice.Count < visibleMessages.Count,
                    messages = cleaned
                });
        }
        catch (OperationCanceledException)
        {
            return FunctionResult.FailureResult("Conversation read cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "read_conversation failed for {HistoryId}", historyId);
            return FunctionResult.FailureResult($"Failed to read conversation: {ex.Message}");
        }
    }

    private static string[]? ExtractToolNames(ChatMessage msg)
    {
        var names = new List<string>();
        if (msg.Segments is { Count: > 0 })
        {
            foreach (var seg in msg.Segments)
            {
                if (seg.ToolCalls is not { Count: > 0 }) continue;
                foreach (var call in seg.ToolCalls)
                {
                    if (!string.IsNullOrWhiteSpace(call.Name))
                        names.Add(call.Name);
                }
            }
        }

        if (names.Count == 0 && !string.IsNullOrWhiteSpace(msg.ToolCallsJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(msg.ToolCallsJson);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("FunctionName", out var fn) && fn.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(fn.GetString()))
                            names.Add(fn.GetString()!);
                        else if (el.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()))
                            names.Add(n.GetString()!);
                        else if (el.TryGetProperty("function", out var fnObj) && fnObj.ValueKind == System.Text.Json.JsonValueKind.Object
                                 && fnObj.TryGetProperty("name", out var fnName) && fnName.ValueKind == System.Text.Json.JsonValueKind.String
                                 && !string.IsNullOrWhiteSpace(fnName.GetString()))
                            names.Add(fnName.GetString()!);
                    }
                }
            }
            catch
            {
                // Ignore malformed historical tool JSON; never fail read_conversation.
            }
        }

        return names.Count == 0 ? null : names.Distinct(StringComparer.Ordinal).ToArray();
    }

    private async Task<Dictionary<string, string>> LoadWorkspaceNameMapAsync()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_workspaceService == null) return map;
        try
        {
            var all = await _workspaceService.LoadAllAsync().ConfigureAwait(false);
            foreach (var ws in all)
            {
                if (!string.IsNullOrWhiteSpace(ws.Id))
                    map[ws.Id] = ws.Name;
            }
        }
        catch
        {
            // Workspace listing is purely best-effort display enrichment.
        }
        return map;
    }
}
