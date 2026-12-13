using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Athena.UI.Models;

namespace Athena.UI.Services;

/// <summary>
/// 构造 AthenaAgent 的运行时自我状态感知文本，严格区分：
/// 1. 静态段（入顶部 SystemChatMessage）：当前会话模式与能力边界，跨轮恒定保护 KV 缓存；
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
        string? userProfilePath = null)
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
        return sb.ToString().TrimEnd();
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
