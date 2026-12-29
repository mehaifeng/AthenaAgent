using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Serilog;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 跨模式会话与工作区调度器：
/// - 依据用户意图自动识别目标工作区或落入 Peripatos；
/// - 支持单发或 1–8 个并行派发并回收结果（支撑跨模式接力串联）；
/// - 统一给被操作会话与项目打上 Glaux 标记；
/// - 删除会话与项目一律先写入可配置的 Glaux 回收站并记入全量操作账本，绝不静默删用户硬盘源码目录。
/// </summary>
public sealed class GlauxSessionOrchestrator : IGlauxSessionOrchestrator
{
    private const int MaxParallelDispatches = 8;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly string[] RoamingIntentHints =
    [
        "周报", "日报", "月报", "总结", "文案", "润色", "翻译", "头脑风暴", "查资料", "对比方案", "汇报", "写作", "想法"
    ];

    private readonly IWorkspaceService _workspaceService;
    private readonly IConversationArchiveStore _archiveStore;
    private readonly IConversationArchiveReader _archiveReader;
    private readonly IGlauxNoteStore _noteStore;
    private readonly IGlauxRecycleBin _recycleBin;
    private readonly IGlauxAuditLedger _auditLedger;
    private readonly IPlatformPathService _paths;
    private readonly ICronTaskService? _cronTaskService;
    private readonly ILogger _logger;
    private IGlauxSessionHost? _host;

    public bool IsHostReady => _host != null;

    public GlauxSessionOrchestrator(
        IWorkspaceService workspaceService,
        IConversationArchiveStore archiveStore,
        IConversationArchiveReader archiveReader,
        IGlauxNoteStore noteStore,
        IGlauxRecycleBin recycleBin,
        IGlauxAuditLedger auditLedger,
        IPlatformPathService paths,
        ILogger logger,
        ICronTaskService? cronTaskService = null)
    {
        _workspaceService = workspaceService ?? throw new ArgumentNullException(nameof(workspaceService));
        _archiveStore = archiveStore ?? throw new ArgumentNullException(nameof(archiveStore));
        _archiveReader = archiveReader ?? throw new ArgumentNullException(nameof(archiveReader));
        _noteStore = noteStore ?? throw new ArgumentNullException(nameof(noteStore));
        _recycleBin = recycleBin ?? throw new ArgumentNullException(nameof(recycleBin));
        _auditLedger = auditLedger ?? throw new ArgumentNullException(nameof(auditLedger));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _cronTaskService = cronTaskService;
        _logger = logger.ForContext<GlauxSessionOrchestrator>();
    }

    public void AttachHost(IGlauxSessionHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger.Information("Glaux session host attached");
    }

    public void DetachHost(IGlauxSessionHost host)
    {
        if (ReferenceEquals(_host, host))
        {
            _host = null;
            _logger.Information("Glaux session host detached");
        }
    }

    public async Task<GlauxWorkspaceIntentResolution> ResolveWorkspaceForIntentAsync(
        string intent,
        CancellationToken cancellationToken = default)
    {
        var text = (intent ?? string.Empty).Trim();
        var workspaces = await _workspaceService.LoadAllAsync().ConfigureAwait(false);
        if (workspaces.Count == 0 || string.IsNullOrEmpty(text))
        {
            return new GlauxWorkspaceIntentResolution(
                AppMode.Peripatos, null, null,
                workspaces.Count == 0 ? "当前尚无已注册工作区，建议在 Peripatos 创建会话。" : "意图为空，默认归入 Peripatos。",
                []);
        }

        var queryTerms = GlauxCjkTokenizer.ExtractQueryTerms(text);
        var mappings = await _noteStore.ListAsync(GlauxNoteKind.ContextMapping, cancellationToken: cancellationToken).ConfigureAwait(false);
        var recentSessions = await _archiveReader.QueryDirectoryAsync(
            AppMode.Ergasterion, sinceUtc: DateTimeOffset.UtcNow.AddDays(-14), limit: 60, cancellationToken: cancellationToken).ConfigureAwait(false);
        var activityByWs = recentSessions
            .Where(s => !string.IsNullOrWhiteSpace(s.WorkspaceId))
            .GroupBy(s => s.WorkspaceId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var candidates = new List<GlauxWorkspaceIntentCandidate>();
        foreach (var ws in workspaces)
        {
            double score = 0;
            var reasons = new List<string>();
            var folderName = string.IsNullOrWhiteSpace(ws.DirectoryPath)
                ? string.Empty
                : Path.GetFileName(ws.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            // 1) 显式提及工作区名称或目录名
            if (!string.IsNullOrWhiteSpace(ws.Name) && text.Contains(ws.Name, StringComparison.OrdinalIgnoreCase))
            {
                score += 10.0;
                reasons.Add($"直接提到了工作区「{ws.Name}」");
            }
            else if (!string.IsNullOrWhiteSpace(folderName) && text.Contains(folderName, StringComparison.OrdinalIgnoreCase))
            {
                score += 8.5;
                reasons.Add($"直接提到了目录名「{folderName}」");
            }

            // 2) Glaux 个人业务语境映射命中
            foreach (var map in mappings.Where(m => string.Equals(m.WorkspaceId, ws.Id, StringComparison.OrdinalIgnoreCase)))
            {
                var mapTerms = GlauxCjkTokenizer.ExtractQueryTerms(map.Content);
                var overlap = mapTerms.Count(t => t.Length >= 2 && queryTerms.Contains(t, StringComparer.Ordinal));
                if (overlap > 0)
                {
                    score += Math.Min(6.5, overlap * 2.5);
                    reasons.Add($"命中已记录的业务映射（{Trim(map.Content, 36)}）");
                    break;
                }
            }

            // 3) 工作区知识文件（workspace.md）关键词命中
            var kbPath = await _workspaceService.GetKnowledgeFilePathAsync(ws.Id).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(kbPath) && File.Exists(kbPath))
            {
                try
                {
                    var kbText = await File.ReadAllTextAsync(kbPath, cancellationToken).ConfigureAwait(false);
                    var head = kbText.Length > 6000 ? kbText[..6000] : kbText;
                    var kbHits = queryTerms.Count(t => t.Length >= 2 && head.Contains(t, StringComparison.OrdinalIgnoreCase));
                    if (kbHits > 0)
                    {
                        score += Math.Min(5.0, kbHits * 1.1);
                        reasons.Add($"工作区知识文档命中 {kbHits} 个关键词");
                    }
                }
                catch (IOException)
                {
                    // Skip unreadable workspace knowledge file gracefully.
                }
            }

            // 4) 最近两周同类标题活跃度加成
            var matchedRecent = recentSessions.Count(s =>
                string.Equals(s.WorkspaceId, ws.Id, StringComparison.OrdinalIgnoreCase)
                && queryTerms.Any(t => t.Length >= 2 && s.Title.Contains(t, StringComparison.OrdinalIgnoreCase)));
            if (matchedRecent > 0)
            {
                score += Math.Min(4.0, matchedRecent * 1.8);
                reasons.Add($"近期有 {matchedRecent} 条相关会话");
            }

            if (score > 0 && activityByWs.TryGetValue(ws.Id, out var count) && count > 0)
            {
                score += Math.Min(1.0, count * 0.15);
            }

            if (score > 0)
            {
                candidates.Add(new GlauxWorkspaceIntentCandidate(
                    ws.Id, ws.Name, ws.DirectoryPath, Math.Round(score, 2), string.Join("；", reasons)));
            }
        }

        var ordered = candidates.OrderByDescending(c => c.Score).Take(5).ToArray();
        var top = ordered.FirstOrDefault();
        var looksRoamingOnly = RoamingIntentHints.Any(h => text.Contains(h, StringComparison.OrdinalIgnoreCase));

        if (top == null || (looksRoamingOnly && top.Score < 8.0))
        {
            var why = top == null
                ? "未命中具体工作区，属于跨项目或通用任务，建议放在 Peripatos。"
                : $"偏通用整理/写作任务且未明确绑定工作区（最高候选「{top.WorkspaceName}」仅 {top.Score} 分），建议放在 Peripatos。";
            return new GlauxWorkspaceIntentResolution(AppMode.Peripatos, null, null, why, ordered);
        }

        return new GlauxWorkspaceIntentResolution(
            AppMode.Ergasterion,
            top.WorkspaceId,
            top.WorkspaceName,
            $"归入 Ergasterion · {top.WorkspaceName}：{top.Reason}。",
            ordered);
    }

    public async Task<IReadOnlyList<GlauxSessionRunOutcome>> DispatchSessionsAsync(
        IReadOnlyList<GlauxSessionDispatchSpec> specs,
        bool waitForAll = true,
        CancellationToken cancellationToken = default)
    {
        var host = _host ?? throw new InvalidOperationException("Glaux session host is not attached.");
        if (specs == null || specs.Count == 0) return [];
        var bounded = specs.Take(MaxParallelDispatches).ToList();
        var source = ToolApprovalContext.CurrentGlauxSource;

        async Task<GlauxSessionRunOutcome> RunOneAsync(GlauxSessionDispatchSpec spec)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var mode = spec.TargetMode == AppMode.Ergasterion && !string.IsNullOrWhiteSpace(spec.WorkspaceId)
                ? AppMode.Ergasterion
                : AppMode.Peripatos;
            var normalizedSpec = spec with
            {
                TargetMode = mode,
                WorkspaceId = mode == AppMode.Ergasterion ? spec.WorkspaceId : null,
                Title = string.IsNullOrWhiteSpace(spec.Title) ? Trim(spec.Instruction, 20) : spec.Title.Trim()
            };

            var outcome = await host.CreateAndRunSessionAsync(
                normalizedSpec,
                waitForAll,
                $"由 Glaux 派发（{source}）",
                cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (!string.IsNullOrWhiteSpace(normalizedSpec.WorkspaceId))
            {
                await TouchWorkspaceGlauxTimestampAsync(normalizedSpec.WorkspaceId!).ConfigureAwait(false);
            }

            await _auditLedger.RecordAsync(new GlauxAuditEntry(
                Id: string.Empty,
                SeqId: 0,
                TimestampUtc: DateTimeOffset.UtcNow,
                TriggerSource: source,
                ActionType: "dispatch_session",
                ToolName: "glaux_dispatch_sessions",
                TargetType: mode.ToStorageValue(),
                TargetId: outcome.HistoryId,
                Summary: $"新建会话「{outcome.Title}」· {mode.GetDisplayName()}",
                ArgumentsPreview: normalizedSpec.Instruction,
                ResultSummary: outcome.Succeeded ? Trim(outcome.FinalReplyText, 240) : outcome.Error,
                Succeeded: outcome.Succeeded,
                DurationMs: sw.ElapsedMilliseconds,
                RecycleBinId: null,
                IsUndone: false), cancellationToken).ConfigureAwait(false);

            return outcome;
        }

        var tasks = bounded.Select(RunOneAsync).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public async Task<GlauxSessionRunOutcome> ContinueSessionAsync(
        string historyId,
        string instruction,
        bool waitForCompletion = true,
        CancellationToken cancellationToken = default)
    {
        var host = _host ?? throw new InvalidOperationException("Glaux session host is not attached.");
        var source = ToolApprovalContext.CurrentGlauxSource;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var outcome = await host.ContinueSessionAsync(
            historyId, instruction, waitForCompletion, $"由 Glaux 续跑（{source}）", cancellationToken).ConfigureAwait(false);
        sw.Stop();

        await _auditLedger.RecordAsync(new GlauxAuditEntry(
            Id: string.Empty,
            SeqId: 0,
            TimestampUtc: DateTimeOffset.UtcNow,
            TriggerSource: source,
            ActionType: "continue_session",
            ToolName: "glaux_continue_session",
            TargetType: outcome.SessionMode.ToStorageValue(),
            TargetId: outcome.HistoryId,
            Summary: $"续跑会话「{outcome.Title}」",
            ArgumentsPreview: instruction,
            ResultSummary: outcome.Succeeded ? Trim(outcome.FinalReplyText, 240) : outcome.Error,
            Succeeded: outcome.Succeeded,
            DurationMs: sw.ElapsedMilliseconds,
            RecycleBinId: null,
            IsUndone: false), cancellationToken).ConfigureAwait(false);

        return outcome;
    }

    public async Task<bool> AdoptSessionAsync(string historyId, string? note = null, CancellationToken cancellationToken = default)
    {
        var host = _host;
        var ok = host != null
            && await host.MarkSessionOperatedByGlauxAsync(historyId, "adopted", note ?? "已交给 Glaux 跟进", cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            var item = await _archiveReader.LoadConversationAsync(historyId, cancellationToken).ConfigureAwait(false);
            if (item == null) return false;
            var now = DateTimeOffset.UtcNow;
            item.GlauxMetadata ??= new GlauxConversationMetadata();
            item.GlauxMetadata.OperatedByGlaux = true;
            item.GlauxMetadata.FirstOperatedAtUtc ??= now;
            item.GlauxMetadata.LastOperatedAtUtc = now;
            item.GlauxMetadata.LastOperationKind = "adopted";
            item.GlauxMetadata.LastOperationNote = note ?? "已交给 Glaux 跟进";
            await _archiveStore.SaveLatestAsync(item).ConfigureAwait(false);
            ok = true;
        }

        await _auditLedger.RecordAsync(new GlauxAuditEntry(
            Id: string.Empty,
            SeqId: 0,
            TimestampUtc: DateTimeOffset.UtcNow,
            TriggerSource: ToolApprovalContext.CurrentGlauxSource,
            ActionType: "adopt_session",
            ToolName: "glaux_adopt_session",
            TargetType: "conversation",
            TargetId: historyId,
            Summary: $"接管跟进会话 {historyId}",
            ArgumentsPreview: note,
            ResultSummary: "Adopted and tagged",
            Succeeded: ok,
            DurationMs: 0,
            RecycleBinId: null,
            IsUndone: false), cancellationToken).ConfigureAwait(false);
        return ok;
    }

    public async Task<(bool Succeeded, string? RecycleBinId, string Message)> DeleteSessionAsync(
        string historyId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(historyId))
            return (false, null, "historyId is required.");

        var item = await _archiveReader.LoadConversationAsync(historyId.Trim(), cancellationToken).ConfigureAwait(false);
        if (item == null)
            return (false, null, $"Conversation '{historyId}' not found.");

        var source = ToolApprovalContext.CurrentGlauxSource;
        var payloadJson = JsonSerializer.Serialize(item, JsonOptions);
        var recycle = await _recycleBin.AddAsync(
            GlauxRecycleKind.Conversation,
            item.Id,
            string.IsNullOrWhiteSpace(item.Summary) ? item.Id : item.Summary,
            item.WorkspaceId,
            source,
            string.IsNullOrWhiteSpace(reason) ? "由 Glaux 删除会话" : reason.Trim(),
            payloadJson,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (_host != null)
        {
            await _host.RemoveSessionFromTreeAsync(item.Id, cancellationToken).ConfigureAwait(false);
        }
        await _archiveStore.DeleteAsync(item.Id).ConfigureAwait(false);

        await _auditLedger.RecordAsync(new GlauxAuditEntry(
            Id: string.Empty,
            SeqId: 0,
            TimestampUtc: DateTimeOffset.UtcNow,
            TriggerSource: source,
            ActionType: "delete_session",
            ToolName: "glaux_delete_session",
            TargetType: "conversation",
            TargetId: item.Id,
            Summary: $"删除会话「{recycle.DisplayTitle}」（可恢复）",
            ArgumentsPreview: reason,
            ResultSummary: $"Moved to recycle bin {recycle.Id}",
            Succeeded: true,
            DurationMs: 0,
            RecycleBinId: recycle.Id,
            IsUndone: false), cancellationToken).ConfigureAwait(false);

        return (true, recycle.Id, $"会话「{recycle.DisplayTitle}」已移入 Glaux 回收站（保留至 {recycle.ExpiresAtUtc.ToLocalTime():yyyy-MM-dd}）。");
    }

    public async Task<(bool Succeeded, WorkspaceProfile? Workspace, string Message)> CreateWorkspaceAsync(
        string name,
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (false, null, "Workspace name is required.");
        if (string.IsNullOrWhiteSpace(directoryPath))
            return (false, null, "Workspace directoryPath is required.");

        var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directoryPath.Trim()));
        var existing = await _workspaceService.FindByDirectoryAsync(fullPath).ConfigureAwait(false);
        if (existing != null)
            return (false, existing, $"Directory '{fullPath}' is already bound to workspace '{existing.Name}' ({existing.Id}).");

        Directory.CreateDirectory(fullPath);
        var now = DateTimeOffset.UtcNow;
        var profile = new WorkspaceProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name.Trim(),
            DirectoryPath = fullPath,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
            CreatedByGlaux = true,
            LastOperatedByGlauxAtUtc = now
        };
        await _workspaceService.SaveAsync(profile).ConfigureAwait(false);
        if (_host != null)
        {
            await _host.RefreshWorkspacesAsync(cancellationToken).ConfigureAwait(false);
        }

        await _auditLedger.RecordAsync(new GlauxAuditEntry(
            Id: string.Empty,
            SeqId: 0,
            TimestampUtc: now,
            TriggerSource: ToolApprovalContext.CurrentGlauxSource,
            ActionType: "create_workspace",
            ToolName: "glaux_create_workspace",
            TargetType: "workspace",
            TargetId: profile.Id,
            Summary: $"新建项目「{profile.Name}」",
            ArgumentsPreview: fullPath,
            ResultSummary: $"Workspace {profile.Id} created",
            Succeeded: true,
            DurationMs: 0,
            RecycleBinId: null,
            IsUndone: false), cancellationToken).ConfigureAwait(false);

        return (true, profile, $"已新建项目「{profile.Name}」并绑定目录 {fullPath}。");
    }

    public async Task<(bool Succeeded, string? RecycleBinId, string Message)> DeleteWorkspaceAsync(
        string workspaceId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return (false, null, "workspaceId is required.");

        var profile = await _workspaceService.LoadByIdAsync(workspaceId.Trim()).ConfigureAwait(false);
        if (profile == null)
            return (false, null, $"Workspace '{workspaceId}' not found.");

        // 仅软删 Athena 内的项目注册与工作区知识目录快照，绝不触碰硬盘上的真实源码目录。
        var wsMetaDir = Path.Combine(_paths.GetWorkspacesDirectory(), profile.Id);
        var source = ToolApprovalContext.CurrentGlauxSource;
        var recycle = await _recycleBin.AddAsync(
            GlauxRecycleKind.Workspace,
            profile.Id,
            profile.Name,
            profile.Id,
            source,
            string.IsNullOrWhiteSpace(reason) ? "由 Glaux 移除项目注册" : reason.Trim(),
            JsonSerializer.Serialize(profile, JsonOptions),
            sourceAuxiliaryDirectory: Directory.Exists(wsMetaDir) ? wsMetaDir : null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var deleted = await _workspaceService.DeleteAsync(profile.Id).ConfigureAwait(false);
        if (!deleted)
            return (false, null, $"Failed to delete workspace '{profile.Id}'.");

        if (_host != null)
        {
            await _host.RefreshWorkspacesAsync(cancellationToken).ConfigureAwait(false);
        }

        await _auditLedger.RecordAsync(new GlauxAuditEntry(
            Id: string.Empty,
            SeqId: 0,
            TimestampUtc: DateTimeOffset.UtcNow,
            TriggerSource: source,
            ActionType: "delete_workspace",
            ToolName: "glaux_delete_workspace",
            TargetType: "workspace",
            TargetId: profile.Id,
            Summary: $"移除项目「{profile.Name}」（源码目录未动，可恢复）",
            ArgumentsPreview: reason,
            ResultSummary: $"Moved registration & knowledge to recycle bin {recycle.Id}",
            Succeeded: true,
            DurationMs: 0,
            RecycleBinId: recycle.Id,
            IsUndone: false), cancellationToken).ConfigureAwait(false);

        return (true, recycle.Id, $"项目「{profile.Name}」已从 Athena 移除并放入回收站（源码目录 {profile.DirectoryPath} 保留未动）。");
    }

    public async Task<GlauxRestoreOutcome> RestoreFromRecycleBinAsync(
        string recycleBinId,
        CancellationToken cancellationToken = default)
    {
        var item = await _recycleBin.GetByIdAsync(recycleBinId, cancellationToken).ConfigureAwait(false);
        if (item == null)
            return new GlauxRestoreOutcome(false, null, null, $"Recycle bin item '{recycleBinId}' not found.");
        if (item.RestoredAtUtc.HasValue)
            return new GlauxRestoreOutcome(false, item.Kind, item.OriginalId, "该条目已经还原过了。");

        string? restoredId = null;
        switch (item.Kind)
        {
            case GlauxRecycleKind.Conversation:
            {
                var conv = JsonSerializer.Deserialize<ConversationHistoryItem>(item.PayloadJson, JsonOptions);
                if (conv == null)
                    return new GlauxRestoreOutcome(false, item.Kind, null, "会话快照损坏，无法还原。");
                conv.Revision = Math.Max(1, conv.Revision + 1);
                await _archiveStore.SaveLatestAsync(conv).ConfigureAwait(false);
                if (_host != null)
                {
                    await _host.RestoreSessionToTreeAsync(conv, cancellationToken).ConfigureAwait(false);
                }
                restoredId = conv.Id;
                break;
            }
            case GlauxRecycleKind.Workspace:
            {
                var ws = JsonSerializer.Deserialize<WorkspaceProfile>(item.PayloadJson, JsonOptions);
                if (ws == null)
                    return new GlauxRestoreOutcome(false, item.Kind, null, "项目快照损坏，无法还原。");
                await _workspaceService.SaveAsync(ws).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(item.AuxiliaryPayloadPath) && Directory.Exists(item.AuxiliaryPayloadPath))
                {
                    var destDir = Path.Combine(_paths.GetWorkspacesDirectory(), ws.Id);
                    await Task.Run(() => CopyDirectoryRecursive(item.AuxiliaryPayloadPath!, destDir), cancellationToken).ConfigureAwait(false);
                }
                if (_host != null)
                {
                    await _host.RefreshWorkspacesAsync(cancellationToken).ConfigureAwait(false);
                }
                restoredId = ws.Id;
                break;
            }
            case GlauxRecycleKind.Note:
            {
                var note = JsonSerializer.Deserialize<GlauxNoteRecord>(item.PayloadJson);
                if (note == null)
                    return new GlauxRestoreOutcome(false, item.Kind, null, "备忘快照损坏，无法还原。");
                await _noteStore.UpsertAsync(note, cancellationToken).ConfigureAwait(false);
                restoredId = note.Id;
                break;
            }
            case GlauxRecycleKind.CronTask:
            {
                if (_cronTaskService == null)
                    return new GlauxRestoreOutcome(false, item.Kind, null, "定时任务服务未就绪，无法还原。");
                var task = JsonSerializer.Deserialize<CronTask>(item.PayloadJson, JsonOptions);
                if (task == null)
                    return new GlauxRestoreOutcome(false, item.Kind, null, "定时任务快照损坏，无法还原。");
                var created = await _cronTaskService.CreateAsync(new CronTaskDraft
                {
                    Name = task.Name,
                    CronExpression = task.CronExpression,
                    TimeZoneId = task.TimeZoneId,
                    RunOnce = task.RunOnce,
                    Instruction = task.Instruction,
                    WorkspaceId = task.WorkspaceId,
                    IsEnabled = task.IsEnabled,
                    NotifyOnCompletion = task.NotifyOnCompletion
                }).ConfigureAwait(false);
                if (!created.Success || created.Task == null)
                    return new GlauxRestoreOutcome(false, item.Kind, null, "定时任务校验失败，无法还原。");
                restoredId = created.Task.Id;
                break;
            }
        }

        await _recycleBin.MarkRestoredAsync(item.Id, cancellationToken).ConfigureAwait(false);
        await _auditLedger.MarkUndoneByRecycleIdAsync(item.Id, cancellationToken).ConfigureAwait(false);
        await _auditLedger.RecordAsync(new GlauxAuditEntry(
            Id: string.Empty,
            SeqId: 0,
            TimestampUtc: DateTimeOffset.UtcNow,
            TriggerSource: ToolApprovalContext.CurrentGlauxSource,
            ActionType: "restore_recycled",
            ToolName: "glaux_restore_recycled",
            TargetType: item.Kind.ToString(),
            TargetId: restoredId,
            Summary: $"已从回收站还原「{item.DisplayTitle}」",
            ArgumentsPreview: recycleBinId,
            ResultSummary: "Restored",
            Succeeded: true,
            DurationMs: 0,
            RecycleBinId: null,
            IsUndone: false), cancellationToken).ConfigureAwait(false);

        return new GlauxRestoreOutcome(true, item.Kind, restoredId, $"已还原「{item.DisplayTitle}」。");
    }

    public Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default)
        => _host != null
            ? _host.GetLiveSessionsSnapshotAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<GlauxLiveSessionSummary>>([]);

    public Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default)
        => _host != null ? _host.NavigateToSessionAsync(historyId, cancellationToken) : Task.CompletedTask;

    private async Task TouchWorkspaceGlauxTimestampAsync(string workspaceId)
    {
        try
        {
            var ws = await _workspaceService.LoadByIdAsync(workspaceId).ConfigureAwait(false);
            if (ws == null) return;
            ws.LastOperatedByGlauxAtUtc = DateTimeOffset.UtcNow;
            await _workspaceService.SaveAsync(ws).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to update LastOperatedByGlauxAtUtc for workspace {WorkspaceId}", workspaceId);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
    }

    private static string Trim(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
