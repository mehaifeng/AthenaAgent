using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.SubAgents;
using Serilog;

namespace Athena.UI.Services.Functions;

/// <summary>
/// Glaux 跨模式会话/工作区编排与回收站工具组（仅在 <see cref="ToolApprovalContext.ExecutionMode.GlauxAutonomous"/> 下可见）。
/// </summary>
public sealed class GlauxOrchestrationFunctions
{
    private readonly IGlauxSessionOrchestrator _orchestrator;
    private readonly ILogger _logger;

    public GlauxOrchestrationFunctions(IGlauxSessionOrchestrator orchestrator, ILogger logger)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _logger = logger.ForContext<GlauxOrchestrationFunctions>();
    }

    public async Task<FunctionResult> ResolveWorkspaceAsync(string intent)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(intent))
                return FunctionResult.FailureResult("Error: 'intent' is required.");

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var res = await _orchestrator.ResolveWorkspaceForIntentAsync(intent, ct).ConfigureAwait(false);
            return FunctionResult.SuccessResult(res.Rationale, new
            {
                recommendedMode = res.RecommendedMode.ToStorageValue(),
                recommendedWorkspaceId = res.RecommendedWorkspaceId,
                recommendedWorkspaceName = res.RecommendedWorkspaceName,
                rationale = res.Rationale,
                candidates = res.Candidates
            });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_resolve_workspace failed");
            return FunctionResult.FailureResult($"Failed to resolve workspace: {ex.Message}");
        }
    }

    public async Task<FunctionResult> DispatchSessionsAsync(string tasksJson, bool waitForAll = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(tasksJson))
                return FunctionResult.FailureResult("Error: 'tasksJson' is required.");

            var specs = ParseSpecs(tasksJson);
            if (specs.Count == 0)
                return FunctionResult.FailureResult("Error: 'tasksJson' must contain 1 to 8 valid task objects with 'instruction'.");

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var outcomes = await _orchestrator.DispatchSessionsAsync(specs, waitForAll, ct).ConfigureAwait(false);
            var okCount = outcomes.Count(o => o.Succeeded);
            return FunctionResult.SuccessResult(
                $"Dispatched {outcomes.Count} session(s) ({okCount} succeeded).",
                new
                {
                    total = outcomes.Count,
                    succeeded = okCount,
                    results = outcomes.Select(o => new
                    {
                        succeeded = o.Succeeded,
                        historyId = o.HistoryId,
                        conversationId = o.ConversationId,
                        mode = o.SessionMode.ToStorageValue(),
                        workspaceId = o.WorkspaceId,
                        title = o.Title,
                        finalReply = o.FinalReplyText,
                        artifacts = o.ArtifactPaths,
                        error = o.Error
                    }).ToArray()
                });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_dispatch_sessions failed");
            return FunctionResult.FailureResult($"Failed to dispatch sessions: {ex.Message}");
        }
    }

    public async Task<FunctionResult> ContinueSessionAsync(string historyId, string instruction, bool waitForCompletion = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(historyId) || string.IsNullOrWhiteSpace(instruction))
                return FunctionResult.FailureResult("Error: 'historyId' and 'instruction' are required.");

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var o = await _orchestrator.ContinueSessionAsync(historyId.Trim(), instruction.Trim(), waitForCompletion, ct).ConfigureAwait(false);
            return o.Succeeded
                ? FunctionResult.SuccessResult($"Continued session '{o.Title}'.", new
                {
                    historyId = o.HistoryId,
                    conversationId = o.ConversationId,
                    mode = o.SessionMode.ToStorageValue(),
                    finalReply = o.FinalReplyText,
                    artifacts = o.ArtifactPaths
                })
                : FunctionResult.FailureResult($"Session continuation failed: {o.Error}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_continue_session failed");
            return FunctionResult.FailureResult($"Failed to continue session: {ex.Message}");
        }
    }

    public async Task<FunctionResult> AdoptSessionAsync(string historyId, string? note = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(historyId))
                return FunctionResult.FailureResult("Error: 'historyId' is required.");

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var ok = await _orchestrator.AdoptSessionAsync(historyId.Trim(), note, ct).ConfigureAwait(false);
            return ok
                ? FunctionResult.SuccessResult($"Adopted session '{historyId}' for Glaux tracking.")
                : FunctionResult.FailureResult($"Session '{historyId}' not found.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_adopt_session failed");
            return FunctionResult.FailureResult($"Failed to adopt session: {ex.Message}");
        }
    }

    public async Task<FunctionResult> DeleteSessionAsync(string historyId, string reason = "由 Glaux 清理会话")
    {
        try
        {
            var ct = ToolExecutionContext.CurrentCancellationToken;
            var (ok, recycleId, msg) = await _orchestrator.DeleteSessionAsync(historyId, reason, ct).ConfigureAwait(false);
            return ok
                ? FunctionResult.SuccessResult(msg, new { historyId, recycleBinId = recycleId })
                : FunctionResult.FailureResult(msg);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_delete_session failed");
            return FunctionResult.FailureResult($"Failed to delete session: {ex.Message}");
        }
    }

    public async Task<FunctionResult> CreateWorkspaceAsync(string name, string directoryPath)
    {
        try
        {
            var ct = ToolExecutionContext.CurrentCancellationToken;
            var (ok, ws, msg) = await _orchestrator.CreateWorkspaceAsync(name, directoryPath, ct).ConfigureAwait(false);
            return ok && ws != null
                ? FunctionResult.SuccessResult(msg, new { workspaceId = ws.Id, name = ws.Name, directoryPath = ws.DirectoryPath })
                : FunctionResult.FailureResult(msg);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_create_workspace failed");
            return FunctionResult.FailureResult($"Failed to create workspace: {ex.Message}");
        }
    }

    public async Task<FunctionResult> DeleteWorkspaceAsync(string workspaceId, string reason = "由 Glaux 移除项目")
    {
        try
        {
            var ct = ToolExecutionContext.CurrentCancellationToken;
            var (ok, recycleId, msg) = await _orchestrator.DeleteWorkspaceAsync(workspaceId, reason, ct).ConfigureAwait(false);
            return ok
                ? FunctionResult.SuccessResult(msg, new { workspaceId, recycleBinId = recycleId })
                : FunctionResult.FailureResult(msg);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_delete_workspace failed");
            return FunctionResult.FailureResult($"Failed to delete workspace: {ex.Message}");
        }
    }

    public async Task<FunctionResult> RestoreRecycledAsync(string recycleBinId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(recycleBinId))
                return FunctionResult.FailureResult("Error: 'recycleBinId' is required.");

            var ct = ToolExecutionContext.CurrentCancellationToken;
            var res = await _orchestrator.RestoreFromRecycleBinAsync(recycleBinId.Trim(), ct).ConfigureAwait(false);
            return res.Succeeded
                ? FunctionResult.SuccessResult(res.Message, new { kind = res.Kind?.ToString(), restoredId = res.RestoredId })
                : FunctionResult.FailureResult(res.Message);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "glaux_restore_recycled failed");
            return FunctionResult.FailureResult($"Failed to restore item: {ex.Message}");
        }
    }

    private static List<GlauxSessionDispatchSpec> ParseSpecs(string tasksJson)
    {
        var specs = new List<GlauxSessionDispatchSpec>();
        using var doc = JsonDocument.Parse(tasksJson);
        IEnumerable<JsonElement> elements = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray()
            : doc.RootElement.ValueKind == JsonValueKind.Object
                ? [doc.RootElement]
                : [];

        foreach (var el in elements)
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var instruction = el.TryGetProperty("instruction", out var iEl) && iEl.ValueKind == JsonValueKind.String
                ? iEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(instruction)) continue;

            var wsId = el.TryGetProperty("workspaceId", out var wEl) && wEl.ValueKind == JsonValueKind.String
                ? wEl.GetString()
                : null;
            var modeStr = el.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString()
                : null;
            var title = el.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? string.Empty
                : string.Empty;

            var mode = AppModeExtensions.TryParseStorageValue(modeStr, out var parsed) && parsed.IsConversationMode()
                ? parsed
                : (string.IsNullOrWhiteSpace(wsId) ? AppMode.Peripatos : AppMode.Ergasterion);

            specs.Add(new GlauxSessionDispatchSpec(mode, wsId, title, instruction.Trim()));
            if (specs.Count >= 8) break;
        }
        return specs;
    }
}
