using System.IO.Compression;
using System.Text;
using Athena.UI;
using Athena.UI.Models;
using Athena.UI.Models.Skills;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Skills;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

internal static class SkillMarketplaceHeadlessTests
{
    public static void Run()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"athena-skill-market-headless-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var localization = App.Services!.GetRequiredService<ILocalizationService>();
        var previousLanguage = localization.CurrentLanguage;

        try
        {
            localization.SwitchLanguage("zh-CN");
            var paths = new TempPathService(tempRoot);
            var configService = new MemoryConfigService(new AppConfig());
            using var session = new AppConfigurationSession(configService);
            var catalog = new SkillCatalogService(paths, configService, Log.Logger);
            // 预置一个内置 Skill (xlsx) 和一个字母序更靠前的本地 Skill (aaa-local)，验证内置 Skill 始终置顶
            var builtInDir = Path.Combine(catalog.ApplicationSkillsDirectory, "xlsx");
            Directory.CreateDirectory(builtInDir);
            File.WriteAllText(Path.Combine(builtInDir, "SKILL.md"), "---\nname: xlsx\ndescription: \"Built-in spreadsheet workflow\"\n---\n\n# xlsx");
            var localDir = Path.Combine(catalog.ApplicationSkillsDirectory, "aaa-local");
            Directory.CreateDirectory(localDir);
            File.WriteAllText(Path.Combine(localDir, "SKILL.md"), "---\nname: aaa-local\ndescription: \"Local custom skill\"\n---\n\n# aaa-local");

            var store = new SkillMarketplaceStateStore(paths, Log.Logger);
            var inspector = new SkillDirectoryInspector();
            var fakeUsability = new FakeUsabilityService(store);
            var fakeClient = new FakeMarketClient();
            var marketService = new SkillMarketplaceService(fakeClient, catalog, store, inspector, Log.Logger, fakeUsability);

            using var skillsVm = new SkillsViewModel(
                catalog,
                configService,
                workspaceService: null,
                localization,
                userInteraction: null,
                marketplace: marketService,
                usabilityService: fakeUsability,
                urlOpener: null);
            skillsVm.Initialize(session);

            using var mcpVm = new McpConnectionsViewModel();
            using var speechVm = new SpeechSettingsViewModel(session);
            using var imageVm = new ImageGenerationSettingsViewModel(session);
            using var webVm = new WebSearchSettingsViewModel(session);
            using var docVm = new DocumentParserSettingsViewModel(session);
            using var connectorsVm = new SkillsConnectorsViewModel(
                skillsVm,
                mcpVm,
                speechVm,
                imageVm,
                webVm,
                docVm,
                localization);

            var connectorsView = new SkillsConnectorsView { DataContext = connectorsVm };
            var window = new Window
            {
                Content = connectorsView,
                Width = 1280,
                Height = 820
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            try
            {
                var contentHost = connectorsView.FindControl<ContentControl>("ConnectorContentHost")
                    ?? throw new InvalidOperationException("ConnectorContentHost missing.");
                var skillsView = contentHost.GetVisualDescendants().OfType<SkillsView>().Single();
                var mainScroll = skillsView.FindControl<ScrollViewer>("MainScrollViewer")
                    ?? throw new InvalidOperationException("MainScrollViewer missing.");

                // 1. 默认在「已安装」标签：页面与 ScrollViewer 铺满整个右侧面板，仅内部表单 600 DIP 居中，且两侧空白区可响应滚轮
                Check(contentHost.Bounds.Width > 1000,
                    $"ConnectorContentHost must fill right pane, got {contentHost.Bounds.Width}.");
                Check(Math.Abs(mainScroll.Bounds.Width - contentHost.Bounds.Width) < 1,
                    $"Form ScrollViewer must span full page width ({contentHost.Bounds.Width}), got {mainScroll.Bounds.Width}.");
                Check(fakeUsability.AnalyzeCount == 0, "Initial render must not trigger usability scan.");

                // 填充足够条目后，在左侧和右侧空白区发送鼠标滚轮，断言 ScrollViewer 均能正常上下滚动
                for (var i = 0; i < 20; i++)
                    skillsVm.Skills.Add(new SkillItemViewModel(new SkillDescriptor { Name = $"filler-{i}", Description = "padding" }, _ => Task.CompletedTask));
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var scrollOriginInWindow = mainScroll.TranslatePoint(default, window)
                    ?? throw new InvalidOperationException("MainScrollViewer not attached to window.");
                // 左侧空白区（600 DIP 居中列左侧）向下滚轮
                window.MouseWheel(new Point(scrollOriginInWindow.X + 20, scrollOriginInWindow.Y + 120), new Vector(0, -3), RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Check(mainScroll.Offset.Y > 0, "Mouse wheel in left empty margin of centered form must scroll the page.");
                var offsetAfterLeftWheel = mainScroll.Offset.Y;
                // 右侧空白区（600 DIP 居中列右侧）继续向下滚轮
                window.MouseWheel(new Point(scrollOriginInWindow.X + mainScroll.Bounds.Width - 28, scrollOriginInWindow.Y + 120), new Vector(0, -3), RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Check(mainScroll.Offset.Y > offsetAfterLeftWheel, "Mouse wheel in right empty margin of centered form must scroll the page.");
                skillsVm.RefreshSkillsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();

                // 2. 切到「市场」标签：直接铺满整个页面（无特殊宽度切换逻辑），列表加载，选中预览不触发安装前扫描
                skillsVm.SelectMarketTabCommand.Execute(null);
                WaitUntil(() => skillsVm.Marketplace.Items.Count == 2 && skillsVm.Marketplace.SelectedDetail != null);

                var marketView = contentHost.GetVisualDescendants().OfType<SkillMarketplaceView>().Single();
                Check(marketView.Bounds.Width >= contentHost.Bounds.Width - 50,
                    $"SkillMarketplaceView should fill the page directly ({contentHost.Bounds.Width}), got {marketView.Bounds.Width}.");
                Check(fakeUsability.AnalyzeCount == 0, "Browsing and previewing details in Marketplace must NEVER trigger usability scan.");
                Check(skillsVm.Marketplace.CategoryChips.Count == 12, "Expected All + 11 standard ClawHub categories.");
                Check(skillsVm.Marketplace.CategoryChips[0].Label == "全部", "Expected zh-CN category chip label.");
                TrySaveShot(window, "skill-market-zh.png");

                // 3. 点击安装：Skill 落盘 + 安装后触发快速模型检查 + 切回已安装展示依赖与凭证状态
                skillsVm.Marketplace.InstallToApplicationCommand.Execute(null);
                WaitUntil(() => skillsVm.Skills.Any(s => s.Skill.Name == "github") && fakeUsability.AnalyzeCount == 1);

                var installedVm = skillsVm.Skills.Single(s => s.Skill.Name == "github");
                Check(installedVm.SourceLabel == "ClawHub", $"Expected ClawHub source badge, got {installedVm.SourceLabel}.");
                Check(installedVm.IconKey == skillsVm.Marketplace.Items[0].IconKey && installedVm.IconKey == "AthenaIconBranch",
                    $"Expected matching icon key across marketplace and installed list, got {installedVm.IconKey}.");
                Check(installedVm.EffectiveUsabilityStatus == SkillUsabilityStatus.MissingRequirements,
                    $"Expected MissingRequirements after post-install check, got {installedVm.EffectiveUsabilityStatus}.");
                Check(installedVm.SoftwareItems.Count == 1 && installedVm.CredentialItems.Count == 2,
                    "Expected 1 software dependency and 2 credential requirements rendered.");

                // 4. 展开并校验内置置顶分区与中文→英文动态双语切换
                skillsVm.SelectInstalledTabCommand.Execute(null);
                installedVm.IsExpanded = true;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Check(Math.Abs(mainScroll.Bounds.Width - contentHost.Bounds.Width) < 1, "Returning to Installed tab must keep full-width ScrollViewer.");
                Check(skillsVm.BuiltInSkills.Count == 1 && skillsVm.BuiltInSkills[0].Skill.Name == "xlsx",
                    "Built-in Skill (xlsx) must stay in BuiltInSkills section.");
                Check(!skillsVm.BuiltInSkills[0].ShowSourceBadge,
                    "Built-in Skill must not show redundant source badge under the Built-in section header.");
                Check(skillsVm.CustomSkills.Select(s => s.Skill.Name).SequenceEqual(["aaa-local", "github"]),
                    "Local & ClawHub Skills must appear in CustomSkills section below built-in Skills.");
                Check(skillsVm.CustomSkills.All(s => s.ShowSourceBadge),
                    "Added Skills (Local / ClawHub) should show their source badge.");
                Check(skillsVm.Skills[0].Skill.IsBuiltIn, "Built-in Skills must always sort ahead of custom Skills even when custom names sort earlier alphabetically.");
                var builtInSection = skillsView.FindControl<StackPanel>("BuiltInSkillsSection")!;
                var customSection = skillsView.FindControl<StackPanel>("CustomSkillsSection")!;
                var builtInOrigin = builtInSection.TranslatePoint(default, skillsView);
                var customOrigin = customSection.TranslatePoint(default, skillsView);
                Check(builtInOrigin != null && customOrigin != null && builtInOrigin.Value.Y < customOrigin.Value.Y,
                    "Built-in Skills section must render strictly above Added section.");
                Check(installedVm.UsabilityStatusText == "缺少依赖", $"Expected zh-CN status badge, got {installedVm.UsabilityStatusText}.");
                Check(installedVm.UsabilitySummary.Contains("需要安装 gh", StringComparison.Ordinal), "Expected zh-CN summary.");
                TrySaveShot(window, "skill-installed-usability-zh.png");

                // 5. 验证「待确认」项具备确认通道：点击确认后立即转为「就绪」，撤销恢复「待确认」
                var pendingCred = installedVm.CredentialItems.Single(c => c.CanConfirm);
                skillsVm.ConfirmUsabilityItemCommand.Execute(pendingCred);
                Dispatcher.UIThread.RunJobs();
                Check(installedVm.CredentialItems.Single(c => c.ItemKey == pendingCred.ItemKey).UserConfirmed,
                    "Clicking confirm on NeedsConfirmation item must mark it UserConfirmed.");
                skillsVm.UndoConfirmUsabilityItemCommand.Execute(installedVm.CredentialItems.Single(c => c.ItemKey == pendingCred.ItemKey));
                Dispatcher.UIThread.RunJobs();
                Check(installedVm.CredentialItems.Single(c => c.ItemKey == pendingCred.ItemKey).CanConfirm,
                    "Undoing confirmation must return item to NeedsConfirmation.");

                localization.SwitchLanguage("en-US");
                Dispatcher.UIThread.RunJobs();
                Check(installedVm.UsabilityStatusText == "Missing requirements", $"Expected en-US status badge, got {installedVm.UsabilityStatusText}.");
                Check(installedVm.UsabilitySummary.Contains("Requires gh", StringComparison.Ordinal), "Expected en-US summary.");
                Check(skillsVm.Marketplace.CategoryChips[0].Label == "All", "Expected en-US category chip label.");
                Check(skillsVm.Marketplace.SortOptions[0].Label == "Downloads", "Expected en-US sort label.");
                Check(skillsVm.Marketplace.InstallFeedback.Contains("Installed 'github'", StringComparison.Ordinal),
                    $"Expected InstallFeedback to re-localize to en-US, got: {skillsVm.Marketplace.InstallFeedback}");
                TrySaveShot(window, "skill-installed-usability-en.png");

                skillsVm.SelectMarketTabCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                TrySaveShot(window, "skill-market-en.png");
                skillsVm.SelectInstalledTabCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();

                // 确认 SkillUsabilitySectionView 已挂载渲染
                var usabilitySection = connectorsView.GetVisualDescendants().OfType<SkillUsabilitySectionView>().FirstOrDefault();
                Check(usabilitySection != null, "SkillUsabilitySectionView must mount inside expanded Skill card.");

                Console.WriteLine("[PASS] skill-marketplace headless UI: full-bleed page scroll (including side margins), full-fill marketplace, zero pre-install scan, ClawHub install + post-install usability report, and zh-CN/en-US dynamic switching");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            localization.SwitchLanguage(previousLanguage);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
            catch { }
        }
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
        if (!predicate())
            throw new TimeoutException("Timed out waiting for Skill marketplace headless condition.");
    }

    private static void TrySaveShot(Window window, string fileName)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        foreach (var icon in window.GetVisualDescendants().OfType<PathIcon>().Where(i => i.IsEffectivelyVisible))
        {
            if (icon.Data == null)
                throw new InvalidOperationException($"Visible PathIcon '{icon.Name ?? "(unnamed)"}' has null Geometry Data.");
        }

        var dir = Environment.GetEnvironmentVariable("ATHENA_SKILL_MARKET_SHOT_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        using var frame = window.CaptureRenderedFrame();
        if (frame == null) return;
        using var output = File.Create(Path.Combine(dir, fileName));
        frame.Save(output, PngBitmapEncoderOptions.Default);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TempPathService(string root) : IPlatformPathService
    {
        public string GetAppDataDirectory() => Path.Combine(root, "AppData");
        public string GetConfigFilePath() => Path.Combine(root, "AppData", "config.json");
        public string GetLogDirectory() => Path.Combine(root, "AppData", "Logs");
        public string GetKnowledgeBaseDirectory() => Path.Combine(root, "AppData", "Knowledge");
        public string GetHistoryDirectory() => Path.Combine(root, "AppData", "History");
        public string GetPendingArchiveDirectory() => Path.Combine(root, "AppData", "PendingArchive");
        public string GetAttachmentDirectory() => Path.Combine(root, "AppData", "Attachments");
        public string GetImageGenerationSessionDirectory() => Path.Combine(root, "AppData", "Images");
        public string GetCronTasksFilePath() => Path.Combine(root, "AppData", "cron-tasks.json");
        public string GetLegacyScheduledTasksFilePath() => Path.Combine(root, "AppData", "scheduled-tasks.json");
        public string GetVectorStoreFilePath() => Path.Combine(root, "AppData", "vector.db");
        public string GetWorkspacesDirectory() => Path.Combine(root, "AppData", "Workspaces");
        public string GetWorkspaceKnowledgeDirectory(string workspaceId) => Path.Combine(root, "AppData", "Workspaces", workspaceId);
    }

    private sealed class MemoryConfigService(AppConfig config) : IConfigService
    {
        public string ConfigFilePath => Path.Combine(Path.GetTempPath(), "athena-test-config.json");
        public event EventHandler<AppConfig>? ConfigChanged { add { } remove { } }
        public Task<AppConfig> LoadAsync() => Task.FromResult(config);
        public AppConfig Load() => config;
        public Task SaveAsync(AppConfig updated) => Task.CompletedTask;
    }

    private sealed class FakeMarketClient : IClawHubClient
    {
        private readonly ClawHubSkillSummary[] _items =
        [
            new()
            {
                OwnerHandle = "steipete",
                OwnerDisplayName = "Peter",
                IsOfficialPublisher = true,
                Slug = "github",
                DisplayName = "GitHub",
                Summary = "Interact with GitHub using gh CLI.",
                LatestVersion = "1.0.0",
                Categories = ["integrations"],
                Downloads = 209301,
                Stars = 679,
                WebUrl = "https://clawhub.ai/steipete/skills/github"
            },
            new()
            {
                OwnerHandle = "awspace",
                OwnerDisplayName = "AW",
                Slug = "pdf",
                DisplayName = "PDF Tools",
                Summary = "Process PDF files.",
                LatestVersion = "2.1.0",
                Categories = ["productivity"],
                Downloads = 18000,
                Stars = 95,
                WebUrl = "https://clawhub.ai/awspace/skills/pdf"
            }
        ];

        public Task<ClawHubPageResult> BrowseSkillsAsync(ClawHubSortOrder sort = ClawHubSortOrder.Downloads, string? category = null, string? cursor = null, int limit = 20, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(new ClawHubPageResult { Items = _items });

        public Task<ClawHubPageResult> SearchSkillsAsync(string query, string? category = null, int limit = 30, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(new ClawHubPageResult
            {
                Items = _items.Where(i => i.Slug.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray()
            });

        public Task<ClawHubSkillDetail> GetSkillDetailAsync(string slug, string? ownerHandle = null, bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            var match = _items.First(i => i.Slug == slug);
            return Task.FromResult(new ClawHubSkillDetail
            {
                Summary = match,
                SkillMarkdown = $"---\nname: {match.Slug}\ndescription: {match.Summary}\n---\n\n# {match.DisplayName}\nUsage guide.",
                BodyMarkdown = $"# {match.DisplayName}\nUsage guide.",
                License = "MIT"
            });
        }

        public Task DownloadSkillArchiveAsync(string slug, string? ownerHandle, string? version, string destinationZipPath, CancellationToken cancellationToken = default)
        {
            using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);
            var entry = archive.CreateEntry("SKILL.md");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write($"---\nname: {slug}\ndescription: \"GitHub CLI helper\"\n---\n\n# {slug}\nRun gh auth login.");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeUsabilityService(SkillMarketplaceStateStore store) : ISkillUsabilityService
    {
        public int AnalyzeCount { get; private set; }
        public event EventHandler<SkillUsabilityReportUpdatedEventArgs>? ReportUpdated;

        public SkillUsabilityReport? GetCachedReport(string stableKey) => store.GetUsabilityReport(stableKey);
        public bool IsChecking(string stableKey) => false;

        public Task<SkillUsabilityReport> AnalyzeInstalledSkillAsync(SkillDescriptor skill, bool forceRecheck = false, CancellationToken cancellationToken = default)
        {
            AnalyzeCount++;
            var report = new SkillUsabilityReport
            {
                StableKey = skill.StableKey,
                SkillName = skill.Name,
                CheckedAtUtc = DateTimeOffset.UtcNow,
                CurrentOsCompatible = true,
                OverallStatus = SkillUsabilityStatus.MissingRequirements,
                SummaryZh = "需要安装 gh 并配置 GitHub 登录凭证。",
                SummaryEn = "Requires gh CLI and GitHub authentication.",
                SoftwareDependencies =
                [
                    new SkillSoftwareRequirement
                    {
                        Name = "GitHub CLI",
                        BinaryNames = ["gh"],
                        Required = true,
                        Status = SkillRequirementStatus.Missing,
                        PurposeZh = "调用 GitHub API",
                        PurposeEn = "Call GitHub API"
                    }
                ],
                Credentials =
                [
                    new SkillCredentialRequirement
                    {
                        Name = "GitHub Authentication",
                        Kind = "cli_login",
                        EnvVars = ["GITHUB_TOKEN"],
                        CliTool = "gh",
                        Required = true,
                        Status = SkillRequirementStatus.Missing,
                        HintZh = "配置 GITHUB_TOKEN 或执行 gh auth login",
                        HintEn = "Set GITHUB_TOKEN or run gh auth login"
                    },
                    new SkillCredentialRequirement
                    {
                        Name = "Organization SSO Session",
                        Kind = "oauth_or_account",
                        Required = false,
                        Status = SkillRequirementStatus.NeedsConfirmation,
                        HintZh = "如访问私有组织仓库，请在浏览器确认 SSO 授权",
                        HintEn = "Confirm browser SSO authorization if accessing private org repos"
                    }
                ]
            };
            store.UpsertUsabilityReport(report);
            ReportUpdated?.Invoke(this, new SkillUsabilityReportUpdatedEventArgs(skill.StableKey, report));
            return Task.FromResult(report);
        }

        public void TriggerBackgroundAnalysis(SkillDescriptor skill, bool forceRecheck = false)
            => _ = AnalyzeInstalledSkillAsync(skill, forceRecheck);

        public Task<SkillUsabilityReport?> GetLiveReportForActivationAsync(SkillDescriptor skill, CancellationToken cancellationToken = default)
            => Task.FromResult(store.GetUsabilityReport(skill.StableKey));

        public Task<SkillUsabilityReport?> SetRequirementConfirmedAsync(string stableKey, string itemKey, bool confirmed, CancellationToken cancellationToken = default)
        {
            var report = store.GetUsabilityReport(stableKey);
            if (report == null) return Task.FromResult<SkillUsabilityReport?>(null);
            foreach (var cred in report.Credentials)
            {
                if (string.Equals(SkillUsabilityReport.MakeCredentialKey(cred.Name), itemKey, StringComparison.OrdinalIgnoreCase))
                {
                    cred.UserConfirmed = confirmed;
                    cred.Status = confirmed ? SkillRequirementStatus.Satisfied : SkillRequirementStatus.NeedsConfirmation;
                }
            }
            report.OverallStatus = SkillEnvironmentProber.ComputeOverallStatus(report);
            store.UpsertUsabilityReport(report);
            ReportUpdated?.Invoke(this, new SkillUsabilityReportUpdatedEventArgs(stableKey, report));
            return Task.FromResult<SkillUsabilityReport?>(report);
        }

        public Task<SkillUsabilityReport?> ConfirmAllPendingAsync(string stableKey, CancellationToken cancellationToken = default)
        {
            var report = store.GetUsabilityReport(stableKey);
            if (report == null) return Task.FromResult<SkillUsabilityReport?>(null);
            foreach (var cred in report.Credentials.Where(c => c.Status == SkillRequirementStatus.NeedsConfirmation))
            {
                cred.UserConfirmed = true;
                cred.Status = SkillRequirementStatus.Satisfied;
            }
            report.OverallStatus = SkillEnvironmentProber.ComputeOverallStatus(report);
            store.UpsertUsabilityReport(report);
            ReportUpdated?.Invoke(this, new SkillUsabilityReportUpdatedEventArgs(stableKey, report));
            return Task.FromResult<SkillUsabilityReport?>(report);
        }

        public void RemoveReport(string stableKey) => store.RemoveUsabilityReport(stableKey);
    }
}
