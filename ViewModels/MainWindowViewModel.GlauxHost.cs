using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Avalonia.Threading;

namespace Athena.UI.ViewModels;

/// <summary>
/// <see cref="MainWindowViewModel"/> 对 <see cref="IGlauxSessionHost"/> 的宿主实现：
/// 负责代表 Glaux 在 Ergasterion / Peripatos 创建、续跑、标记、移除与还原真实会话，
/// 遵循「不抢夺用户当前正在看的 SelectedConversation」原则。
/// </summary>
public partial class MainWindowViewModel
{
    public async Task<GlauxSessionRunOutcome> CreateAndRunSessionAsync(
        GlauxSessionDispatchSpec spec,
        bool waitForCompletion,
        string glauxOperationNote,
        CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
                CreateAndRunSessionAsync(spec, waitForCompletion, glauxOperationNote, cancellationToken));
        }

        var targetMode = spec.TargetMode == AppMode.Ergasterion && !string.IsNullOrWhiteSpace(spec.WorkspaceId)
            ? AppMode.Ergasterion
            : AppMode.Peripatos;

        var targetGroup = targetMode == AppMode.Ergasterion
            ? ConversationGroups.FirstOrDefault(g => string.Equals(g.Workspace?.Id, spec.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            : GlobalConversationGroup;

        if (targetMode == AppMode.Ergasterion && targetGroup == null)
        {
            targetMode = AppMode.Peripatos;
            targetGroup = GlobalConversationGroup;
        }

        targetGroup ??= GlobalConversationGroup ?? ConversationGroups.FirstOrDefault()
            ?? throw new InvalidOperationException("No conversation group available for Glaux session.");

        var chat = CreateChatSession(targetGroup.Workspace, useInitial: false, sessionMode: targetMode);
        chat.MarkOperatedByGlaux("created", glauxOperationNote);

        var session = new ConversationSessionItemViewModel(chat, targetGroup.Workspace, _conversationStore, null, _localizationService)
        {
            Title = string.IsNullOrWhiteSpace(spec.Title) ? "Glaux 任务" : spec.Title.Trim()
        };
        session.ApplyGlauxMark(glauxOperationNote);

        WireSession(session);
        targetGroup.Conversations.Insert(0, session);
        RefreshPinnedConversations();
        OnConversationSearchTextChanged(ConversationSearchText);

        var runTask = ExecuteGlauxDispatchedTurnAsync(session, chat, spec.Instruction, cancellationToken);
        if (!waitForCompletion)
        {
            _ = ObserveSessionCommandAsync(runTask, nameof(ExecuteGlauxDispatchedTurnAsync), session);
            return new GlauxSessionRunOutcome(
                Succeeded: true,
                HistoryId: session.HistoryId,
                ConversationId: session.ConversationId,
                SessionMode: targetMode,
                WorkspaceId: targetGroup.Workspace?.Id,
                Title: session.Title,
                FinalReplyText: "(已在后台启动，正在执行)",
                ArtifactPaths: [],
                Error: null);
        }

        return await runTask.ConfigureAwait(false);
    }

    public async Task<GlauxSessionRunOutcome> ContinueSessionAsync(
        string historyId,
        string instruction,
        bool waitForCompletion,
        string glauxOperationNote,
        CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
                ContinueSessionAsync(historyId, instruction, waitForCompletion, glauxOperationNote, cancellationToken));
        }

        var session = FindSessionByHistoryOrConversationId(historyId);
        if (session == null)
        {
            return new GlauxSessionRunOutcome(false, historyId, string.Empty, AppMode.Peripatos, null, string.Empty, string.Empty, [], $"Session '{historyId}' not found.");
        }

        var chat = session.Chat;
        chat.MarkOperatedByGlaux("continued", glauxOperationNote);
        session.ApplyGlauxMark(glauxOperationNote);

        var runTask = ExecuteGlauxDispatchedTurnAsync(session, chat, instruction, cancellationToken);
        if (!waitForCompletion)
        {
            _ = ObserveSessionCommandAsync(runTask, nameof(ExecuteGlauxDispatchedTurnAsync), session);
            return new GlauxSessionRunOutcome(
                Succeeded: true,
                HistoryId: session.HistoryId,
                ConversationId: session.ConversationId,
                SessionMode: session.SessionMode,
                WorkspaceId: session.Workspace?.Id,
                Title: session.Title,
                FinalReplyText: "(已在后台继续执行)",
                ArtifactPaths: [],
                Error: null);
        }

        return await runTask.ConfigureAwait(false);
    }

    public async Task<bool> MarkSessionOperatedByGlauxAsync(
        string historyId,
        string operationKind,
        string? note,
        CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
                MarkSessionOperatedByGlauxAsync(historyId, operationKind, note, cancellationToken));
        }

        var session = FindSessionByHistoryOrConversationId(historyId);
        if (session == null) return false;

        session.Chat.MarkOperatedByGlaux(operationKind, note);
        session.ApplyGlauxMark(note);
        await session.PersistNowAsync().ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RemoveSessionFromTreeAsync(string historyId, CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => RemoveSessionFromTreeAsync(historyId, cancellationToken));
        }

        var session = FindSessionByHistoryOrConversationId(historyId);
        if (session == null) return false;

        foreach (var group in ConversationGroups)
        {
            if (group.Conversations.Remove(session))
            {
                if (ReferenceEquals(SelectedConversation, session))
                {
                    SelectedConversation = AllConversations.FirstOrDefault();
                }
                RefreshPinnedConversations();
                OnConversationSearchTextChanged(ConversationSearchText);
                return true;
            }
        }
        return false;
    }

    public async Task<bool> RestoreSessionToTreeAsync(ConversationHistoryItem item, CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => RestoreSessionToTreeAsync(item, cancellationToken));
        }

        if (FindSessionByHistoryOrConversationId(item.Id) != null) return true;

        var archived = ArchivedConversation.FromHistory(item);
        var group = archived.SessionMode == AppMode.Ergasterion && !string.IsNullOrWhiteSpace(archived.WorkspaceId)
            ? ConversationGroups.FirstOrDefault(g => string.Equals(g.Workspace?.Id, archived.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            : GlobalConversationGroup;
        group ??= GlobalConversationGroup ?? ConversationGroups.FirstOrDefault();
        if (group == null) return false;

        var session = RestoreConversationSession(archived, group.Workspace, forkDepth: 0);
        WireSession(session);
        group.Conversations.Insert(0, session);
        RefreshPinnedConversations();
        OnConversationSearchTextChanged(ConversationSearchText);
        return true;
    }

    public async Task RefreshWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        if (_workspaceService == null) return;
        var loaded = await _workspaceService.LoadAllAsync().ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var existingIds = ConversationGroups
                .Where(g => g.Workspace != null)
                .Select(g => g.Workspace!.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var loadedIds = loaded.Select(w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 移除已删除的工作区分组
            for (var i = ConversationGroups.Count - 1; i >= 0; i--)
            {
                var ws = ConversationGroups[i].Workspace;
                if (ws != null && !loadedIds.Contains(ws.Id))
                {
                    ConversationGroups.RemoveAt(i);
                }
            }

            // 补齐新创建的工作区分组
            foreach (var ws in loaded)
            {
                if (!existingIds.Contains(ws.Id))
                {
                    ConversationGroups.Add(new WorkspaceConversationGroupViewModel(ws, string.Empty, _localizationService));
                }
            }
            OnConversationSearchTextChanged(ConversationSearchText);
        });
    }

    public async Task NavigateToSessionAsync(string historyId, CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => NavigateToSessionAsync(historyId, cancellationToken));
            return;
        }

        var session = FindSessionByHistoryOrConversationId(historyId);
        if (session == null) return;
        if (session.SessionMode != ActiveAppMode)
        {
            ActiveAppMode = session.SessionMode;
        }
        SelectedConversation = session;
    }

    public async Task<IReadOnlyList<GlauxLiveSessionSummary>> GetLiveSessionsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => GetLiveSessionsSnapshotAsync(cancellationToken));
        }

        var list = new List<GlauxLiveSessionSummary>();
        foreach (var s in AllConversations)
        {
            list.Add(new GlauxLiveSessionSummary(
                HistoryId: s.HistoryId,
                ConversationId: s.ConversationId,
                SessionMode: s.SessionMode,
                WorkspaceId: s.Workspace?.Id,
                Title: s.Title,
                IsSending: s.IsRunning,
                HasPendingApproval: s.IsWaitingForApproval,
                HasPendingClarification: s.IsWaitingForClarification,
                LastRunFailed: s.ScheduledRunFailed || s.WasInterrupted,
                IsOperatedByGlaux: s.IsOperatedByGlaux,
                LastActivityUtc: s.UpdatedAt.ToUniversalTime()));
        }
        return list;
    }

    private async Task<GlauxSessionRunOutcome> ExecuteGlauxDispatchedTurnAsync(
        ConversationSessionItemViewModel session,
        MainConversationViewModel chat,
        string instruction,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await Dispatcher.UIThread.InvokeAsync(() =>
                chat.RunScheduledInstructionAsync(instruction, cancellationToken));
            var succeeded = result.Outcome == TaskExecutionOutcome.Succeeded;

            var (replyText, artifacts) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var lastAssistant = chat.Messages
                    .LastOrDefault(m => string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                                        && !string.IsNullOrWhiteSpace(m.Content));
                var extracted = SessionArtifactExtractor.Extract(chat.Messages)
                    .Select(a => a.FullPath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(12)
                    .ToArray();
                return (lastAssistant?.Content ?? result.Note ?? string.Empty, (IReadOnlyList<string>)extracted);
            });

            await session.PersistNowAsync().ConfigureAwait(false);
            return new GlauxSessionRunOutcome(
                Succeeded: succeeded,
                HistoryId: session.HistoryId,
                ConversationId: session.ConversationId,
                SessionMode: session.SessionMode,
                WorkspaceId: session.Workspace?.Id,
                Title: session.Title,
                FinalReplyText: replyText,
                ArtifactPaths: artifacts,
                Error: succeeded ? null : result.Note ?? result.Outcome.ToString());
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Glaux dispatched session {HistoryId} failed", session.HistoryId);
            return new GlauxSessionRunOutcome(
                Succeeded: false,
                HistoryId: session.HistoryId,
                ConversationId: session.ConversationId,
                SessionMode: session.SessionMode,
                WorkspaceId: session.Workspace?.Id,
                Title: session.Title,
                FinalReplyText: string.Empty,
                ArtifactPaths: [],
                Error: ex.Message);
        }
    }

    private ConversationSessionItemViewModel? FindSessionByHistoryOrConversationId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = id.Trim();
        return AllConversations.FirstOrDefault(s =>
            string.Equals(s.HistoryId, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.ConversationId, key, StringComparison.OrdinalIgnoreCase));
    }
}
