using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Athena.UI.Models;
using Athena.UI.Services;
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

        var appIcons = File.ReadAllText(Path.Combine(repoRoot, "Styles", "AppIcons.axaml"));
        var gnomeIcons = File.ReadAllText(Path.Combine(repoRoot, "Styles", "GnomeIcons.axaml"));
        AssertTrue(appIcons.Contains("x:Key=\"AthenaIconClock\"", StringComparison.Ordinal), "Styles/AppIcons.axaml 应声明 AthenaIconClock");
        AssertTrue(appIcons.Contains("x:Key=\"AthenaIconDirectory\"", StringComparison.Ordinal), "Styles/AppIcons.axaml 应声明 AthenaIconDirectory");
        AssertTrue(gnomeIcons.Contains("x:Key=\"GnomeIconClock\"", StringComparison.Ordinal), "Styles/GnomeIcons.axaml 应包含生成的 GnomeIconClock");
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
