using System.Text;
using Athena.BenchCommon;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;

namespace Athena.HarnessEfficiencyBench;

public sealed record SeededEfficiencyWorld(
    string RepoRoot,
    string RepoWorkspaceId,
    string ScratchWorkspaceId,
    string ScratchWorkspaceRoot,
    string IsolatedAppDataRoot,
    int SeededTotalConversations,
    int SeededErgasterionCount,
    int SeededPeripatosCount);

/// <summary>
/// Seeds a clean, deterministic isolated environment inside <see cref="IsolatedBenchPathService"/>:
/// - 2 registered workspaces: read-only reference to AthenaAgent repo + dedicated scratch dir for write tests;
/// - 12 cross-mode SQLite conversations (7 Ergasterion across 2 workspaces + 5 Peripatos);
/// - Clean UserProfile.md + 3 KB notes.
/// Never touches the host's real AthenaData directory.
/// </summary>
public static class EfficiencySeedWorld
{
    public const string RepoWorkspaceId = "e1111111-1111-4111-8111-111111111101";
    public const string ScratchWorkspaceId = "e2222222-2222-4222-8222-222222222202";

    public static async Task<SeededEfficiencyWorld> SeedAsync(
        IsolatedBenchPathService paths,
        string repoRoot,
        IWorkspaceService workspaces,
        IConversationArchiveStore archiveStore,
        IKnowledgeBaseService kb,
        IUserProfileService userProfile)
    {
        var fullRepo = Path.GetFullPath(repoRoot);
        var scratchDir = Path.Combine(paths.WorkspaceRoot, "bench-scratch");
        Directory.CreateDirectory(scratchDir);

        await workspaces.SaveAsync(new WorkspaceProfile
        {
            Id = RepoWorkspaceId,
            Name = "AthenaAgent",
            DirectoryPath = fullRepo
        }).ConfigureAwait(false);

        await workspaces.SaveAsync(new WorkspaceProfile
        {
            Id = ScratchWorkspaceId,
            Name = "BenchScratch",
            DirectoryPath = scratchDir
        }).ConfigureAwait(false);

        // Seed UserProfile.md
        var profileText = """
            # User Profile

            ## Communication Preferences
            - 默认使用简洁、直接的中文结论，技术排查先给事实与路径，再给建议。
            - 避免冗余寒暄和重复搜索。

            ## Active Projects
            - AthenaAgent（.NET 10 + Avalonia UI 桌面 AI 助手）。
            """;
        await File.WriteAllTextAsync(userProfile.ProfileFilePath, profileText + "\n", new UTF8Encoding(false)).ConfigureAwait(false);

        // Seed 3 KB documents
        var kbDir = kb.KnowledgeBasePath;
        Directory.CreateDirectory(Path.Combine(kbDir, "projects"));
        await File.WriteAllTextAsync(
            Path.Combine(kbDir, "projects", "athena-architecture.md"),
            "# AthenaAgent 架构备忘\n- 主循环内核位于 `Services/AgentLoop/AgentLoopEngine.cs`。\n- 并发只读调度位于 `Services/ToolCallParallelism.cs`。\n",
            new UTF8Encoding(false)).ConfigureAwait(false);
        await File.WriteAllTextAsync(
            Path.Combine(kbDir, "projects", "fedora-host-rules.md"),
            "# Fedora 宿主规范\n- 大型构建与压测串行执行，临时产物放 `/var/tmp`。\n",
            new UTF8Encoding(false)).ConfigureAwait(false);

        // Seed 12 deterministic cross-mode conversations (7 Ergasterion + 5 Peripatos)
        var now = DateTime.Now;
        var items = new List<ConversationHistoryItem>();

        ConversationHistoryItem Make(string key, AppMode mode, string? wsId, string title, int hoursAgo, string summary)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"eff-seed-{key}"));
            var id = new Guid(hash.AsSpan(0, 16)).ToString();
            var t = now.AddHours(-hoursAgo);
            return new ConversationHistoryItem
            {
                Id = id,
                ConversationId = $"conv-{key}",
                SessionMode = mode,
                WorkspaceId = wsId,
                Summary = title,
                ContextSummary = summary,
                CreatedAt = t,
                UpdatedAt = t.AddMinutes(12),
                Revision = 1,
                MessageCount = 2,
                Messages =
                [
                    new ChatMessage { Id = Guid.NewGuid().ToString("N"), Role = "user", Content = $"讨论主题：{title}", Timestamp = t },
                    new ChatMessage { Id = Guid.NewGuid().ToString("N"), Role = "assistant", Content = summary, Timestamp = t.AddMinutes(2) }
                ]
            };
        }

        // 7 Ergasterion (5 AthenaAgent + 2 BenchScratch)
        items.Add(Make("erg-01", AppMode.Ergasterion, RepoWorkspaceId, "AgentLoop V2 流式抢跑排查", 2, "核查了 StreamingToolExecutor 对只读工具的流式抢跑与写屏障。"));
        items.Add(Make("erg-02", AppMode.Ergasterion, RepoWorkspaceId, "Glaux 标题栏入场动画微调", 5, "调整了 HeaderOwl 入场过渡帧与滚底逻辑。"));
        items.Add(Make("erg-03", AppMode.Ergasterion, RepoWorkspaceId, "上下文两层压缩阈值评估", 12, "对比了 SoftThreshold 与 HardThreshold 在长工具链路下的清理表现。"));
        items.Add(Make("erg-04", AppMode.Ergasterion, RepoWorkspaceId, "Avalonia 主题与配色对比", 24, "整理了深浅色主题 token 映射与可读性检查。"));
        items.Add(Make("erg-05", AppMode.Ergasterion, RepoWorkspaceId, "PTY 持久终端工作目录同步", 36, "确认 execute_terminal_command 通过 sentinel 上报最新 cwd。"));
        items.Add(Make("erg-06", AppMode.Ergasterion, ScratchWorkspaceId, "沙箱脚本导出表格测试", 48, "验证了 Office OOXML 表格创建与校验链路。"));
        items.Add(Make("erg-07", AppMode.Ergasterion, ScratchWorkspaceId, "临时基准数据格式整理", 72, "约定了 JSON 记分卡 13 个标准字段。"));

        // 5 Peripatos (roaming)
        items.Add(Make("per-01", AppMode.Peripatos, null, "Remotion 动效技术选型调研", 1, "评估了 Remotion 与桌面端 Avalonia 动效的差异。"));
        items.Add(Make("per-02", AppMode.Peripatos, null, "本周工作节奏与复盘清单", 8, "梳理了本周三项重点交付与时间安排。"));
        items.Add(Make("per-03", AppMode.Peripatos, null, "大模型推理强度与延迟权衡", 18, "讨论了 Max/High/Medium 档位在交互任务里的响应体感。"));
        items.Add(Make("per-04", AppMode.Peripatos, null, "阅读笔记：高性能桌面 UI 渲染", 30, "整理了合成线程动画与 UI 线程定时器开销的对比。"));
        items.Add(Make("per-05", AppMode.Peripatos, null, "Fedora Wayland 快捷键排障", 60, "记录了桌面环境全局快捷键回退策略。"));

        foreach (var item in items)
            await archiveStore.SaveAsync(item).ConfigureAwait(false);

        return new SeededEfficiencyWorld(
            RepoRoot: fullRepo,
            RepoWorkspaceId: RepoWorkspaceId,
            ScratchWorkspaceId: ScratchWorkspaceId,
            ScratchWorkspaceRoot: scratchDir,
            IsolatedAppDataRoot: paths.GetAppDataDirectory(),
            SeededTotalConversations: items.Count,
            SeededErgasterionCount: 7,
            SeededPeripatosCount: 5);
    }
}
