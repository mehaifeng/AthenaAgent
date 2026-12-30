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

internal static class LiveProgressAndSessionUiStateTests
{
    public static async Task TestSessionUiStateStoreRoundTripCorruptionAndDeleteAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"athena-session-ui-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new TempPathService(tempDir);
            var store = new SessionUiStateStore(paths, Log.Logger);

            const string convA = "conv-alpha-01";
            const string convWeird = "glaux:main/../weird";

            var snapA = new SessionUiStateSnapshot
            {
                ConversationId = convA,
                Layout = new SessionLayoutState
                {
                    LeftPanelCollapsed = false,
                    RightPanelCollapsed = false,
                    LeftWidth = 288,
                    RightWidth = 542,
                    IsRightPanelExpanded = true
                },
                IsLauncherActive = false,
                ActiveTabId = "browser:tab-1",
                Tabs =
                [
                    new SessionRightPaneTabState
                    {
                        Kind = "Browser",
                        Id = "browser:tab-1",
                        BrowserUrl = "https://example.com/release",
                        BrowserTitle = "Release Notes",
                        BrowserIsMuted = true
                    },
                    new SessionRightPaneTabState
                    {
                        Kind = "Logs",
                        Id = "logs"
                    },
                    new SessionRightPaneTabState
                    {
                        Kind = "FileEditor",
                        Id = "file:/tmp/demo.md",
                        FilePath = "/tmp/demo.md",
                        EditorMode = "Preview"
                    }
                ]
            };

            // 1) Synchronous atomic save & immediate in-memory read (returns defensive clone)
            store.Save(snapA);
            var cached = store.Load(convA);
            Assert(cached != null, "Expected saved SessionUiStateSnapshot to load immediately.");
            Assert(cached!.Layout != null && Math.Abs(cached.Layout.RightWidth - 542) < 0.01 && cached.Layout.IsRightPanelExpanded,
                "Saved layout dimensions and expansion flag must round-trip.");
            Assert(cached.Tabs.Count == 3 && cached.ActiveTabId == "browser:tab-1" && !cached.IsLauncherActive,
                "Saved right-pane tab list and active tab ID must round-trip.");
            Assert(cached.Tabs[0].BrowserUrl == "https://example.com/release" && cached.Tabs[0].BrowserIsMuted,
                "Browser tab URL and mute flag must round-trip.");

            // Mutating returned snapshot must not corrupt store cache
            cached.Layout!.RightWidth = 999;
            cached.Tabs.Clear();
            Assert(Math.Abs(store.Load(convA)!.Layout!.RightWidth - 542) < 0.01 && store.Load(convA)!.Tabs.Count == 3,
                "SessionUiStateStore must isolate returned snapshots from internal cache.");

            // 2) Cold restart simulation: fresh store instance reads exact disk archive
            var restartedStore = new SessionUiStateStore(paths, Log.Logger);
            var reloaded = restartedStore.Load(convA);
            Assert(reloaded != null && reloaded.Tabs.Count == 3 && reloaded.Tabs[2].EditorMode == "Preview",
                "Fresh SessionUiStateStore must restore persisted JSON archive from disk.");

            // 3) Tricky conversation IDs sanitize safely inside SessionUiState folder
            await restartedStore.SaveAsync(new SessionUiStateSnapshot
            {
                ConversationId = convWeird,
                Layout = new SessionLayoutState { RightPanelCollapsed = true, RightWidth = 400 },
                IsLauncherActive = true
            });
            var reloadedWeird = new SessionUiStateStore(paths, Log.Logger).Load(convWeird);
            Assert(reloadedWeird != null && reloadedWeird.Layout!.RightPanelCollapsed,
                "Tricky conversation IDs must sanitize safely without escaping SessionUiState directory.");
            var dirFiles = Directory.GetFiles(Path.Combine(tempDir, "SessionUiState"), "*.json");
            Assert(dirFiles.Length == 2, $"Expected 2 session UI state files inside SessionUiState dir, got {dirFiles.Length}.");

            // 4) Corrupted JSON fails gracefully to null without crashing
            var corruptFile = dirFiles.First(f => f.Contains("conv-alpha-01", StringComparison.Ordinal));
            await File.WriteAllTextAsync(corruptFile, "{ not-valid-json");
            var afterCorrupt = new SessionUiStateStore(paths, Log.Logger).Load(convA);
            Assert(afterCorrupt == null, "Corrupted SessionUiState JSON must return null gracefully.");

            // 5) Delete cleans up target without affecting sibling sessions
            restartedStore.Save(snapA);
            restartedStore.Delete(convA);
            Assert(restartedStore.Load(convA) == null, "Deleted conversation state must disappear from cache and disk.");
            Assert(new SessionUiStateStore(paths, Log.Logger).Load(convA) == null, "Deleted conversation state must not persist on disk.");
            Assert(new SessionUiStateStore(paths, Log.Logger).Load(convWeird) != null, "Deleting convA must not affect sibling conversations.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static Task TestLocaleParityForLiveProgressAndMonitorKeysAsync()
    {
        var repoRoot = FindRepoRoot();
        var zhPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.zh-CN.axaml");
        var enPath = Path.Combine(repoRoot, "Assets", "Locales", "Locale.en-US.axaml");

        static Dictionary<string, string> LoadLocale(string path)
        {
            var doc = XDocument.Load(path);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            return doc.Descendants()
                .Where(e => e.Name.LocalName == "String" && e.Attribute(x + "Key") != null)
                .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Value, StringComparer.Ordinal);
        }

        var zh = LoadLocale(zhPath);
        var en = LoadLocale(enPath);

        var requiredKeys = new[]
        {
            "RightPane.TerminalMonitor.StatusRunning",
            "RightPane.TerminalMonitor.StatusSucceeded",
            "RightPane.TerminalMonitor.StatusSucceededCode",
            "RightPane.TerminalMonitor.StatusFailed",
            "RightPane.TerminalMonitor.StatusFailedCode",
            "RightPane.TerminalMonitor.StatusTimedOut",
            "RightPane.TerminalMonitor.StatusCancelled",
            "RightPane.TerminalMonitor.WaitingOutput",
            "RightPane.TerminalMonitor.NoOutput",
            "RightPane.TerminalMonitor.ToggleCommand",
            "RightPane.TerminalMonitor.Search",
            "RightPane.TerminalMonitor.SearchPlaceholder",
            "RightPane.TerminalMonitor.ClearFilter",
            "RightPane.TerminalMonitor.MatchCount",
            "RightPane.TerminalMonitor.WordWrap",
            "RightPane.TerminalMonitor.CopyOutput",
            "RightPane.TerminalMonitor.CopyCommand",
            "RightPane.TerminalMonitor.JumpToBottom",
            "Tool.PinToMonitor",
            "Tool.PinToMonitorActive",
            "Tool.LiveSilenceHint",
            "Chat.BackgroundJobs.WatchInRightPane"
        };

        foreach (var key in requiredKeys)
        {
            Assert(zh.TryGetValue(key, out var zhVal) && !string.IsNullOrWhiteSpace(zhVal),
                $"Locale.zh-CN.axaml missing or empty key: {key}");
            Assert(en.TryGetValue(key, out var enVal) && !string.IsNullOrWhiteSpace(enVal),
                $"Locale.en-US.axaml missing or empty key: {key}");
        }

        var missingInEn = zh.Keys.Except(en.Keys, StringComparer.Ordinal).ToList();
        var missingInZh = en.Keys.Except(zh.Keys, StringComparer.Ordinal).ToList();
        Assert(missingInEn.Count == 0 && missingInZh.Count == 0,
            $"Locale dictionaries diverged! Missing in en-US: [{string.Join(", ", missingInEn)}]; Missing in zh-CN: [{string.Join(", ", missingInZh)}]");

        return Task.CompletedTask;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Athena.UI.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Cannot locate repository root containing Athena.UI.sln.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TempPathService(string root) : IPlatformPathService
    {
        public string GetAppDataDirectory() => root;
        public string GetConfigFilePath() => Path.Combine(root, "config.json");
        public string GetLogDirectory() => Path.Combine(root, "Logs");
        public string GetKnowledgeBaseDirectory() => Path.Combine(root, "KnowledgeBase");
        public string GetHistoryDirectory() => Path.Combine(root, "History");
        public string GetPendingArchiveDirectory() => Path.Combine(root, "PendingArchive");
        public string GetAttachmentDirectory() => Path.Combine(root, "Attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(root, "ImageSessions");
        public string GetCronTasksFilePath() => Path.Combine(root, "cron_tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(root, "scheduled_tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(root, "vectors.db");
        public string GetWorkspacesDirectory() => Path.Combine(root, "Workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(root, "Workspaces", workspaceId);
    }
}
