using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;

namespace Athena.UI.Services;

/// <summary>
/// 进程级静态运行时存储路径快照（整个进程生命周期恒定，注入顶部 System Prompt 不破坏 KV 缓存）。
/// </summary>
public sealed record RuntimeStoragePaths(
    string? AppDataDirectory,
    string? ConfigFilePath = null,
    string? ConversationsDatabasePath = null,
    string? KnowledgeBaseDirectory = null,
    string? GlauxDatabasePath = null)
{
    public static RuntimeStoragePaths? FromPlatformPaths(
        IPlatformPathService? pathService,
        string? fallbackConfigFilePath = null,
        bool includeGlauxDatabase = false)
    {
        if (pathService != null)
        {
            var appData = pathService.GetAppDataDirectory();
            return new RuntimeStoragePaths(
                AppDataDirectory: appData,
                ConfigFilePath: pathService.GetConfigFilePath(),
                ConversationsDatabasePath: Path.Combine(appData, "conversations.db"),
                KnowledgeBaseDirectory: pathService.GetKnowledgeBaseDirectory(),
                GlauxDatabasePath: includeGlauxDatabase ? pathService.GetGlauxDatabaseFilePath() : null);
        }

        if (!string.IsNullOrWhiteSpace(fallbackConfigFilePath))
        {
            var appData = Path.GetDirectoryName(fallbackConfigFilePath);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                return new RuntimeStoragePaths(
                    AppDataDirectory: appData,
                    ConfigFilePath: fallbackConfigFilePath,
                    ConversationsDatabasePath: Path.Combine(appData, "conversations.db"),
                    KnowledgeBaseDirectory: Path.Combine(appData, "KnowledgeBase"),
                    GlauxDatabasePath: includeGlauxDatabase ? Path.Combine(appData, "Glaux", "glaux.db") : null);
            }
        }

        return null;
    }
}

/// <summary>
/// 构造 AthenaAgent 的运行时自我状态感知文本，严格区分：
/// 1. 静态段（入顶部 SystemChatMessage）：当前会话模式、能力边界与恒定运行时存储路径，跨轮恒定保护 KV 缓存；
/// 2. 易变段（经 TurnWireAppendices 尾部按变化增量投递）：当前审批模式、已挂载目录/资源、MCP 连接与后台任务状态。
/// </summary>
public static class RuntimeSelfStateBuilder
{
    public static string BuildStaticModeIdentity(
        AppMode sessionMode,
        bool enableSkills,
        bool enableMcp,
        bool enableSubAgents,
        bool ptcEnabled,
        string? userProfilePath = null,
        RuntimeStoragePaths? storagePaths = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## AthenaAgent Runtime Self-Awareness");
        if (sessionMode == AppMode.Peripatos)
        {
            sb.AppendLine("- Active Mode: **Peripatos (漫游模式)** — session-centric, cross-directory personal assistant mode.");
            sb.AppendLine("- Session Isolation: Peripatos conversations are independent from Ergasterion (workspace) conversations and never convert between modes, but you have read-only access to archive search tools (`list_conversations`, `search_conversations`, `read_conversation`) covering both modes.");
            sb.AppendLine("- Dynamic Context: The user may mount or unmount 0..N local directories or external resources mid-session via drag-and-drop, the mount bar, `@` mentions, or `/mount`. Check `<session_context_updated>` blocks for the latest mounted scope.");
            if (!string.IsNullOrWhiteSpace(userProfilePath))
            {
                sb.AppendLine($"- Living User Profile: `{userProfilePath}` (update via `modify_system_file` when clear new preferences, habits, or working principles emerge).");
            }
        }
        else
        {
            sb.AppendLine("- Active Mode: **Ergasterion (工坊模式)** — workspace-centered deep project collaboration mode.");
            sb.AppendLine("- Session Isolation: Ergasterion conversations belong to their workspace context and remain independent from Peripatos conversations.");
        }

        var caps = new List<string>(5) { "KnowledgeBase" };
        if (enableSkills) caps.Add("AgentSkills");
        if (enableMcp) caps.Add("MCP");
        if (enableSubAgents) caps.Add("SubAgents");
        if (ptcEnabled) caps.Add("PTC");
        sb.Append("- Enabled Subsystems: ").AppendLine(string.Join(", ", caps));
        AppendStoragePathBullets(sb, storagePaths);
        return sb.ToString().TrimEnd();
    }

    public static string BuildStaticRuntimePathsBlock(RuntimeStoragePaths? storagePaths)
    {
        if (storagePaths == null) return string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("## AthenaAgent Runtime Storage Paths");
        AppendStoragePathBullets(sb, storagePaths);
        var text = sb.ToString().TrimEnd();
        return text.Equals("## AthenaAgent Runtime Storage Paths", StringComparison.Ordinal) ? string.Empty : text;
    }

    private static void AppendStoragePathBullets(StringBuilder sb, RuntimeStoragePaths? storagePaths)
    {
        if (storagePaths == null) return;
        if (!string.IsNullOrWhiteSpace(storagePaths.AppDataDirectory))
            sb.AppendLine($"- Runtime Data Root (`AthenaData`): `{storagePaths.AppDataDirectory}`");
        if (!string.IsNullOrWhiteSpace(storagePaths.ConfigFilePath))
            sb.AppendLine($"- Configuration File: `{storagePaths.ConfigFilePath}` (inspect via config tools or read-only inspection; never raw-write)");
        if (!string.IsNullOrWhiteSpace(storagePaths.ConversationsDatabasePath))
            sb.AppendLine($"- Conversation Archive SQLite: `{storagePaths.ConversationsDatabasePath}`");
        if (!string.IsNullOrWhiteSpace(storagePaths.KnowledgeBaseDirectory))
            sb.AppendLine($"- Knowledge Base Directory: `{storagePaths.KnowledgeBaseDirectory}`");
        if (!string.IsNullOrWhiteSpace(storagePaths.GlauxDatabasePath))
            sb.AppendLine($"- Glaux Eternal Thread & Notes SQLite: `{storagePaths.GlauxDatabasePath}`");
    }

    public static (string Payload, string Digest) BuildVolatileRuntimeState(
        ToolApprovalMode approvalMode,
        IReadOnlyList<string>? connectedMcpServers,
        int activeBackgroundJobs,
        bool webSearchEnabled)
    {
        var servers = connectedMcpServers is { Count: > 0 }
            ? string.Join(", ", connectedMcpServers.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            : "none";

        var payload = new StringBuilder()
            .AppendLine("Current AthenaAgent runtime status:")
            .Append("- Tool approval mode: ").AppendLine(approvalMode.ToString())
            .Append("- Web search: ").AppendLine(webSearchEnabled ? "enabled" : "disabled")
            .Append("- Connected MCP servers: ").AppendLine(servers)
            .Append("- Active background jobs in this conversation: ").Append(activeBackgroundJobs)
            .ToString();

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        return (payload, digest);
    }

    public static string BuildSessionContextMountsDelta(IReadOnlyList<SessionContextMount>? mounts)
    {
        if (mounts == null || mounts.Count == 0)
        {
            return "All dynamic session context mounts have been cleared. You now have no pinned directories mounted (you can still inspect paths explicitly requested by the user within security policy).";
        }

        var sb = new StringBuilder();
        sb.AppendLine("Current dynamically mounted contexts for this session (treat all mounted directories below as active focus scopes):");
        foreach (var mount in mounts)
        {
            var kind = mount.Kind switch
            {
                SessionContextMountKind.Directory => "Directory",
                SessionContextMountKind.File => "File",
                SessionContextMountKind.KnowledgeTopic => "KnowledgeTopic",
                SessionContextMountKind.McpResource => "McpResource",
                _ => mount.Kind.ToString()
            };
            sb.Append("- [").Append(kind).Append("] ").Append(mount.Label)
              .Append(" → `").Append(mount.TargetPathOrUri).Append('`');
            if (!string.IsNullOrWhiteSpace(mount.SecondaryKey))
            {
                sb.Append(" (").Append(mount.SecondaryKey).Append(')');
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }
}
