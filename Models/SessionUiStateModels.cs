using System;
using System.Collections.Generic;

namespace Athena.UI.Models;

/// <summary>
/// 单个会话绑定的壳层布局快照（左右侧边栏折叠状态、宽度及右侧栏最大化状态）。
/// </summary>
public sealed class SessionLayoutState
{
    public bool LeftPanelCollapsed { get; set; }
    public bool RightPanelCollapsed { get; set; }
    public double LeftWidth { get; set; }
    public double RightWidth { get; set; }
    public bool IsRightPanelExpanded { get; set; }

    public SessionLayoutState Clone() => new()
    {
        LeftPanelCollapsed = LeftPanelCollapsed,
        RightPanelCollapsed = RightPanelCollapsed,
        LeftWidth = LeftWidth,
        RightWidth = RightWidth,
        IsRightPanelExpanded = IsRightPanelExpanded
    };
}

/// <summary>
/// 右侧工作栏持久化标签页描述（不含纯内存瞬态的 TerminalMonitor 标签）。
/// </summary>
public sealed class SessionRightPaneTabState
{
    public string Kind { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string? FilePath { get; set; }
    public string? EditorMode { get; set; }
    public string? BrowserUrl { get; set; }
    public string? BrowserTitle { get; set; }
    public bool BrowserIsMuted { get; set; }

    public SessionRightPaneTabState Clone() => new()
    {
        Kind = Kind,
        Id = Id,
        FilePath = FilePath,
        EditorMode = EditorMode,
        BrowserUrl = BrowserUrl,
        BrowserTitle = BrowserTitle,
        BrowserIsMuted = BrowserIsMuted
    };
}

/// <summary>
/// 单个会话绑定的右侧工作栏与壳层布局持久化存档（独立落盘于 SessionUiState/{conversationId}.json，
/// 不污染 conversations.db 的 ChatMessage 白名单）。
/// </summary>
public sealed class SessionUiStateSnapshot
{
    public int SchemaVersion { get; set; } = 1;
    public string ConversationId { get; set; } = string.Empty;
    public SessionLayoutState? Layout { get; set; }
    public bool IsLauncherActive { get; set; } = true;
    public string? ActiveTabId { get; set; }
    public List<SessionRightPaneTabState> Tabs { get; set; } = [];
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public SessionUiStateSnapshot Clone()
    {
        var copy = new SessionUiStateSnapshot
        {
            SchemaVersion = SchemaVersion,
            ConversationId = ConversationId,
            Layout = Layout?.Clone(),
            IsLauncherActive = IsLauncherActive,
            ActiveTabId = ActiveTabId,
            UpdatedAtUtc = UpdatedAtUtc
        };
        foreach (var tab in Tabs)
            copy.Tabs.Add(tab.Clone());
        return copy;
    }
}
