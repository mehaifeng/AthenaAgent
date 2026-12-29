using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Context;
using Athena.UI.Services.Interfaces;
using Serilog;

internal static class SidebarSessionEnhancementsTests
{
    public static async Task RunAsync()
    {
        VerifyRelativeTimeFormatting();
        VerifyUpdatedAtFormatting();
        VerifyBoundDirectoryFormatting();
        await VerifyArchiveDirectoryExtractsMountedDirectoriesAsync();
        VerifyLocaleAndIconParity();
        VerifyRawContextTokenAttribution();
    }

    private static void VerifyRelativeTimeFormatting()
    {
        var now = new DateTime(2026, 12, 18, 14, 30, 0, DateTimeKind.Local);

        AssertEqual("now", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddSeconds(25), now), "未来时间偏移应回落为 now");
        AssertEqual("now", ConversationSessionTimeFormatter.FormatRelativeTime(now, now), "0 秒应显示 now");
        AssertEqual("now", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddSeconds(-59), now), "59 秒仍应显示 now");
        AssertEqual("1m", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddSeconds(-60), now), "60 秒应显示 1m");
        AssertEqual("5m", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddMinutes(-5), now), "5 分钟应显示 5m");
        AssertEqual("59m", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddMinutes(-59).AddSeconds(-59), now), "59 分 59 秒应显示 59m");
        AssertEqual("1h", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddMinutes(-60), now), "60 分钟应显示 1h");
        AssertEqual("3h", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddHours(-3), now), "3 小时应显示 3h");
        AssertEqual("10h", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddHours(-10), now), "10 小时应显示 10h");
        AssertEqual("23h", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddHours(-23).AddMinutes(-59), now), "23 小时 59 分应显示 23h");
        AssertEqual("1d", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddHours(-24), now), "24 小时应显示 1d");
        AssertEqual("3d", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddDays(-3), now), "3 天应显示 3d");
        AssertEqual("123d", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddDays(-123), now), "123 天应保持 d 单位显示 123d");
        AssertEqual("400d", ConversationSessionTimeFormatter.FormatRelativeTime(now.AddDays(-400), now), "超过一年仍应使用最大单位 d");

        var utcFiveMinutesAgo = now.AddMinutes(-5).ToUniversalTime();
        AssertEqual("5m", ConversationSessionTimeFormatter.FormatRelativeTime(utcFiveMinutesAgo, now), "UTC 时间戳应正确换算到本地时间");
    }

    private static void VerifyUpdatedAtFormatting()
    {
        var local = new DateTime(2026, 12, 18, 9, 5, 42, DateTimeKind.Local);
        AssertEqual("2026-12-18 09:05", ConversationSessionTimeFormatter.FormatUpdatedAt(local), "本地时间应按 yyyy-MM-dd HH:mm 格式化");

        var utc = local.ToUniversalTime();
        AssertEqual("2026-12-18 09:05", ConversationSessionTimeFormatter.FormatUpdatedAt(utc), "UTC 时间应转换为本地 yyyy-MM-dd HH:mm");
    }

    private static void VerifyBoundDirectoryFormatting()
    {
        var ws = new WorkspaceProfile { Name = "AthenaAgent", DirectoryPath = "/home/user/AthenaAgent" };
        AssertEqual("AthenaAgent · /home/user/AthenaAgent",
            ConversationSessionTimeFormatter.FormatBoundDirectory(ws, null),
            "含名称与路径的工作区应同时展示名称和目录路径");

        var sameNamePath = new WorkspaceProfile { Name = "/tmp/ws", DirectoryPath = "/tmp/ws" };
        AssertEqual("/tmp/ws",
            ConversationSessionTimeFormatter.FormatBoundDirectory(sameNamePath, null),
            "名称与路径相同时不应重复拼接");

        var nameOnly = new WorkspaceProfile { Name = "UnnamedDir", DirectoryPath = "" };
        AssertEqual("UnnamedDir",
            ConversationSessionTimeFormatter.FormatBoundDirectory(nameOnly, null),
            "仅含工作区名时应显示工作区名");

        AssertEqual("NULL",
            ConversationSessionTimeFormatter.FormatBoundDirectory(null, null),
            "无绑定工作区且无挂载目录时应显示 NULL");

        AssertEqual("NULL",
            ConversationSessionTimeFormatter.FormatBoundDirectory(null, Array.Empty<string>()),
            "空挂载集合应显示 NULL");

        AssertEqual("/work/docs",
            ConversationSessionTimeFormatter.FormatBoundDirectory(null, new[] { " /work/docs ", "/work/docs" }),
            "单个挂载目录应去重去空白显示");

        AssertEqual("/work/a\n/work/b",
            ConversationSessionTimeFormatter.FormatBoundDirectory(null, new[] { "/work/a", "/work/b" }),
            "多个挂载目录应换行列出");
    }

    private static async Task VerifyArchiveDirectoryExtractsMountedDirectoriesAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"athena-sidebar-dir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var pathService = new SidebarTestPathService(tempRoot);
            using var store = new ConversationArchiveStore(pathService, Log.Logger);
            var withMountsId = Guid.NewGuid().ToString();
            var withoutMountsId = Guid.NewGuid().ToString();

            await store.SaveAsync(new ConversationHistoryItem
            {
                Id = withMountsId,
                ConversationId = "conv-mounted",
                Summary = "Mounted Peripatos",
                SessionMode = AppMode.Peripatos,
                UpdatedAt = DateTime.Now.AddMinutes(-12),
                MountedContexts =
                [
                    new SessionContextMount("m1", SessionContextMountKind.Directory, "docs", "/tmp/project-docs"),
                    new SessionContextMount("m2", SessionContextMountKind.File, "README.md", "/tmp/project-docs/README.md"),
                    new SessionContextMount("m3", SessionContextMountKind.Directory, "specs", "/tmp/project-specs")
                ],
                Messages = [new ChatMessage { Role = "user", Content = "hello" }]
            });

            await store.SaveAsync(new ConversationHistoryItem
            {
                Id = withoutMountsId,
                ConversationId = "conv-unmounted",
                Summary = "Plain Peripatos",
                SessionMode = AppMode.Peripatos,
                UpdatedAt = DateTime.Now.AddMinutes(-20),
                Messages = [new ChatMessage { Role = "user", Content = "world" }]
            });

            IConversationDirectory directory = store;
            var entries = await directory.ReadDirectoryAsync();

            var mountedEntry = entries.Single(e => e.Id == withMountsId);
            AssertTrue(mountedEntry.MountedDirectoryPaths != null && mountedEntry.MountedDirectoryPaths.Count == 2,
                "索引读取应仅提取目录类型的挂载路径");
            AssertEqual("/tmp/project-docs", mountedEntry.MountedDirectoryPaths![0], "第一个挂载目录应准确还原");
            AssertEqual("/tmp/project-specs", mountedEntry.MountedDirectoryPaths![1], "第二个挂载目录应准确还原");

            var plainEntry = entries.Single(e => e.Id == withoutMountsId);
            AssertTrue(plainEntry.MountedDirectoryPaths == null || plainEntry.MountedDirectoryPaths.Count == 0,
                "无挂载目录的会话索引读取应返回空目录集合");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void VerifyLocaleAndIconParity()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var zh = ReadLocaleValues(Path.Combine(repoRoot, "Assets", "Locales", "Locale.zh-CN.axaml"));
        var en = ReadLocaleValues(Path.Combine(repoRoot, "Assets", "Locales", "Locale.en-US.axaml"));

        AssertEqual("展开{0}个会话", zh.GetValueOrDefault("MainWindow.Group.ShowMore"), "zh-CN 应定义 MainWindow.Group.ShowMore");
        AssertEqual("Show {0} More", en.GetValueOrDefault("MainWindow.Group.ShowMore"), "en-US 应定义 MainWindow.Group.ShowMore");
        AssertTrue(zh.ContainsKey("MainWindow.Group.ShowLess") && en.ContainsKey("MainWindow.Group.ShowLess"),
            "zh-CN 与 en-US 均应定义 MainWindow.Group.ShowLess");

        // 上下文检查器「原始上下文」及逐消息 API Token 展示双语资源
        AssertEqual("原始上下文", zh.GetValueOrDefault("ContextInspector.Tab.Raw"), "zh-CN 应将 ContextInspector.Tab.Raw 本地化为「原始上下文」");
        AssertEqual("Raw context", en.GetValueOrDefault("ContextInspector.Tab.Raw"), "en-US 应定义 ContextInspector.Tab.Raw");
        foreach (var key in new[]
                 {
                     "ContextInspector.Raw.TokenOutput",
                     "ContextInspector.Raw.TokenOutputTooltip",
                     "ContextInspector.Raw.TokenInputCumulative",
                     "ContextInspector.Raw.TokenInputCumulativeTooltip",
                     "ContextInspector.Raw.TokenInputDeltaSingle",
                     "ContextInspector.Raw.TokenInputDeltaSingleTooltip",
                     "ContextInspector.Raw.TokenInputDeltaGroup",
                     "ContextInspector.Raw.TokenInputDeltaGroupTooltip",
                     "ContextInspector.Raw.TokenCachedSuffix"
                 })
        {
            AssertTrue(zh.ContainsKey(key) && en.ContainsKey(key), $"zh-CN 与 en-US 均应定义 {key}");
        }

        // 模型供应商业务模型分工：Embedding 与 Computer Use 双语资源
        AssertEqual("向量嵌入", zh.GetValueOrDefault("ProviderModels.Role.Embedding"), "zh-CN 应定义 ProviderModels.Role.Embedding");
        AssertEqual("Embedding", en.GetValueOrDefault("ProviderModels.Role.Embedding"), "en-US 应定义 ProviderModels.Role.Embedding");
        AssertEqual("电脑操作", zh.GetValueOrDefault("ProviderModels.Role.ComputerUse"), "zh-CN 应定义 ProviderModels.Role.ComputerUse");
        AssertEqual("Computer Use", en.GetValueOrDefault("ProviderModels.Role.ComputerUse"), "en-US 应定义 ProviderModels.Role.ComputerUse");
        AssertEqual("向量嵌入", zh.GetValueOrDefault("ProviderModels.Filter.Embedding"), "zh-CN 应定义 ProviderModels.Filter.Embedding");
        AssertEqual("Embedding", en.GetValueOrDefault("ProviderModels.Filter.Embedding"), "en-US 应定义 ProviderModels.Filter.Embedding");

        var appIcons = File.ReadAllText(Path.Combine(repoRoot, "Styles", "AppIcons.axaml"));
        var gnomeIcons = File.ReadAllText(Path.Combine(repoRoot, "Styles", "GnomeIcons.axaml"));
        AssertTrue(appIcons.Contains("x:Key=\"AthenaIconClock\"", StringComparison.Ordinal), "Styles/AppIcons.axaml 应声明 AthenaIconClock");
        AssertTrue(appIcons.Contains("x:Key=\"AthenaIconDirectory\"", StringComparison.Ordinal), "Styles/AppIcons.axaml 应声明 AthenaIconDirectory");
        AssertTrue(gnomeIcons.Contains("x:Key=\"GnomeIconClock\"", StringComparison.Ordinal), "Styles/GnomeIcons.axaml 应包含生成的 GnomeIconClock");
    }

    private static void VerifyRawContextTokenAttribution()
    {
        var messages = new List<ContextMessage>
        {
            new() { Id = "m0", Role = "user", Content = "你好", Timestamp = DateTime.Now },
            new() { Id = "m1", Role = "assistant", Content = "调用工具", Timestamp = DateTime.Now },
            new() { Id = "m2", Role = "tool", Content = "{\"ok\":true}", Timestamp = DateTime.Now },
            new() { Id = "m3", Role = "assistant", Content = "工具执行完成", Timestamp = DateTime.Now },
            new() { Id = "m4", Role = "user", Content = "追问一句", Timestamp = DateTime.Now },
            new() { Id = "m5", Role = "user", Content = "再补一句", Timestamp = DateTime.Now },
            new() { Id = "m6", Role = "assistant", Content = "好的，都收到了", Timestamp = DateTime.Now },
            new() { Id = "m7", Role = "user", Content = "尚未发送的草稿消息", Timestamp = DateTime.Now }
        };

        // 1. 无 API 返回的锚点时，绝不捏造任何 Token 数值
        var emptyBadges = RawContextTokenAttribution.Resolve(messages, []);
        AssertTrue(emptyBadges.Count == 0, "没有 API 返回锚点时不应生成任何消息 Token 标签");

        // 2. 同 regime 下的多轮锚点 + 跨 regime 锚点 + 过期摘要锚点
        var anchors = new List<ContextAnchorRecord>
        {
            new()
            {
                PrefixMessageCount = 1,
                PrefixDigest = ContextAnchorLedger.ComputePrefixDigest(messages, 1),
                InputTokens = 10_000,
                CachedInputTokens = 8_000,
                OutputTokens = 120,
                ProfileKey = "model-A",
                FixedOverheadFingerprint = "fp-1",
                Revision = 1,
                ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10)
            },
            new()
            {
                PrefixMessageCount = 3,
                PrefixDigest = ContextAnchorLedger.ComputePrefixDigest(messages, 3),
                InputTokens = 10_450,
                CachedInputTokens = 9_500,
                OutputTokens = 260,
                ProfileKey = "model-A",
                FixedOverheadFingerprint = "fp-1",
                Revision = 2,
                ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-8)
            },
            // Prefix=5 与 Prefix=6 相邻（单条消息步进），用于校验精确单条输入差值
            new()
            {
                PrefixMessageCount = 5,
                PrefixDigest = ContextAnchorLedger.ComputePrefixDigest(messages, 5),
                InputTokens = 11_000,
                OutputTokens = 0,
                ProfileKey = "model-B",
                FixedOverheadFingerprint = "fp-2",
                Revision = 3,
                ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5)
            },
            new()
            {
                PrefixMessageCount = 6,
                PrefixDigest = ContextAnchorLedger.ComputePrefixDigest(messages, 6),
                InputTokens = 11_180,
                OutputTokens = 95,
                ProfileKey = "model-B",
                FixedOverheadFingerprint = "fp-2",
                Revision = 4,
                ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-4)
            },
            // 摘要不匹配的陈旧锚点必须被忽略
            new()
            {
                PrefixMessageCount = 8,
                PrefixDigest = "stale-digest",
                InputTokens = 99_999,
                OutputTokens = 500,
                ProfileKey = "model-B",
                FixedOverheadFingerprint = "fp-2",
                Revision = 5,
                ObservedAtUtc = DateTimeOffset.UtcNow
            }
        };

        var badges = RawContextTokenAttribution.Resolve(messages, anchors);
        AssertTrue(badges.TryGetValue(0, out var b0) && b0.ReportedTokens == 10_000 && b0.Tooltip.Contains("8,000", StringComparison.Ordinal),
            "首轮前缀边界消息应展示累计输入 Token 并在提示中包含缓存命中数");
        AssertTrue(badges.TryGetValue(1, out var b1) && b1.ReportedTokens == 120 && b1.DisplayText.Contains("120", StringComparison.Ordinal),
            "首轮助手消息应精确展示 API 返回的 OutputTokens=120");
        AssertTrue(badges.TryGetValue(2, out var b2) && b2.ReportedTokens == 450 && b2.DisplayText.Contains("450", StringComparison.Ordinal) && b2.DisplayText.Contains("10,450", StringComparison.Ordinal),
            "同 regime 的多消息步进应展示本轮新增输入 (+450) 与累计输入 (10,450)");
        AssertTrue(badges.TryGetValue(3, out var b3) && b3.ReportedTokens == 260,
            "第二轮助手消息应精确展示 API 返回的 OutputTokens=260");
        AssertTrue(badges.TryGetValue(4, out var b4) && b4.ReportedTokens == 11_000 && !b4.DisplayText.Contains("+550", StringComparison.Ordinal),
            "跨 regime (model-A -> model-B) 时不应错误相减，应回退展示累计输入 11,000");
        AssertTrue(badges.TryGetValue(5, out var b5) && b5.ReportedTokens == 180 && b5.DisplayText.Contains("180", StringComparison.Ordinal),
            "同 regime 单条消息步进应展示精确单条增量 (+180)");
        AssertTrue(badges.TryGetValue(6, out var b6) && b6.ReportedTokens == 95,
            "最新助手消息应精确展示 OutputTokens=95");
        AssertTrue(!badges.ContainsKey(7), "陈旧摘要或尚未测量的尾部消息绝不显示 Token");
    }

    private static Dictionary<string, string> ReadLocaleValues(string path)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(path);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var el in doc.Root!.Elements())
        {
            var key = el.Attribute(x + "Key")?.Value;
            if (!string.IsNullOrEmpty(key))
                map[key] = el.Value;
        }
        return map;
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void AssertEqual(string? expected, string? actual, string message)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new InvalidOperationException($"{message} (expected: '{expected}', actual: '{actual}')");
    }

    private sealed class SidebarTestPathService(string root) : IPlatformPathService
    {
        public string GetAppDataDirectory() => root;
        public string GetConfigFilePath() => Path.Combine(root, "config.json");
        public string GetLogDirectory() => Path.Combine(root, "logs");
        public string GetKnowledgeBaseDirectory() => Path.Combine(root, "kb");
        public string GetHistoryDirectory() => Path.Combine(root, "history");
        public string GetPendingArchiveDirectory() => Path.Combine(root, "pending");
        public string GetAttachmentDirectory() => Path.Combine(root, "attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(root, "images");
        public string GetCronTasksFilePath() => Path.Combine(root, "cron_tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(root, "scheduled_tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(root, "vectors.db");
        public string GetWorkspacesDirectory() => Path.Combine(root, "workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(root, "workspaces", workspaceId, "knowledge");
    }
}
