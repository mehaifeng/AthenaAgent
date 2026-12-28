#pragma warning disable OPENAI001
using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Athena.UI.Models;
using Athena.UI.Models.Skills;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Skills;
using Serilog;

internal static class SkillMarketplaceTests
{
    public static async Task TestClawHubClientParsingAndErrorsAsync()
    {
        var requests = new List<string>();
        var zipBytes = CreateSkillZipBytes("github", "Interact with GitHub via gh CLI", "# GitHub\nRun `gh auth login`.");
        using var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requests.Add($"{req.Method} {url}");

            if (url.Contains("/api/v1/skills?sort=downloads", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "items": [
                    {
                      "ownerHandle": "steipete",
                      "slug": "github",
                      "displayName": "GitHub",
                      "summary": "Interact with GitHub using gh CLI.",
                      "categories": ["integrations"],
                      "topics": ["git", "github"],
                      "tags": { "latest": "1.2.0" },
                      "stats": { "downloads": 209301, "installs": 7683, "stars": 679 },
                      "updatedAt": 1781268517834,
                      "latestVersion": { "version": "1.2.0", "changelog": "Bug fixes" }
                    }
                  ],
                  "nextCursor": "{\"v\":1,\"id\":\"abc\"}"
                }
                """);
            }
            if (url.Contains("/api/v1/search?q=pdf", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "results": [
                    {
                      "slug": "pdf",
                      "ownerHandle": "awspace",
                      "displayName": "PDF Toolkit",
                      "summary": "Manipulate PDF files.",
                      "categories": ["productivity"],
                      "downloads": 12000,
                      "version": "2.0.1",
                      "official": true,
                      "native": {
                        "owner": { "handle": "awspace", "displayName": "AW Space", "official": true },
                        "skill": { "isSuspicious": false, "stats": { "downloads": 12000, "stars": 88, "installs": 500 } }
                      },
                      "trust": { "installability": "installable", "clawHubVerdict": "clean" }
                    },
                    {
                      "slug": "other-cat",
                      "ownerHandle": "someone",
                      "displayName": "Other",
                      "summary": "Different category.",
                      "categories": ["lifestyle"],
                      "downloads": 100
                    }
                  ]
                }
                """);
            }
            if (url.Contains("/api/v1/skills/github?owner=steipete", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "skill": {
                    "slug": "github",
                    "displayName": "GitHub",
                    "summary": "Use gh CLI.",
                    "description": "---\nname: github\ndescription: Use gh CLI.\n---\n\n# Body Markdown\nHello world.",
                    "stats": { "downloads": 209301, "stars": 679 }
                  },
                  "latestVersion": { "version": "1.2.0", "changelog": "Added PR helper", "license": "MIT" },
                  "metadata": null,
                  "owner": { "handle": "steipete", "displayName": "Peter" },
                  "moderation": null
                }
                """);
            }
            if (url.Contains("/api/v1/skills/ambiguous", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"code":"AMBIGUOUS_SKILL_SLUG"}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/api/v1/skills/ratelimited", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.Add("RateLimit-Reset", "30");
                return resp;
            }
            if (url.Contains("/api/v1/download?slug=github&owner=steipete", StringComparison.Ordinal))
            {
                Assert(req.Method == HttpMethod.Get, "ClawHub download must use GET, never HEAD.");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zipBytes)
                };
            }
            if (url.Contains("/api/v1/download?slug=badzip", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("not a zip archive")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new ClawHubClient(Log.Logger, http, "https://clawhub.ai");

        // 1. Browse + cursor
        var page = await client.BrowseSkillsAsync(ClawHubSortOrder.Downloads, category: "integrations", limit: 10);
        Assert(page.Items.Count == 1, "Expected 1 browse item.");
        Assert(page.HasMore && page.NextCursor == "{\"v\":1,\"id\":\"abc\"}", "Expected cursor pagination.");
        Assert(page.Items[0].CanonicalId == "clawhub:steipete/github", "Expected canonical owner/slug ID.");
        Assert(page.Items[0].LatestVersion == "1.2.0", "Expected parsed latestVersion.");

        // 2. Search schema normalization + client-side category filter
        var search = await client.SearchSkillsAsync("pdf", category: "productivity");
        Assert(search.Items.Count == 1 && search.Items[0].Slug == "pdf", "Expected category-filtered search result.");
        Assert(search.Items[0].IsOfficialPublisher && search.Items[0].Stars == 88, "Expected official flag and native stats.");

        // 3. Detail with null metadata/moderation + stripped frontmatter body
        var detail = await client.GetSkillDetailAsync("github", "steipete");
        Assert(detail.License == "MIT" && detail.BodyMarkdown.StartsWith("# Body Markdown", StringComparison.Ordinal),
            "Expected stripped markdown body and license.");

        // 4. 409 Ambiguous & 429 Rate limit
        await AssertThrowsAsync<ClawHubApiException>(
            () => client.GetSkillDetailAsync("ambiguous"),
            ex => ex.ErrorCode == "AMBIGUOUS_SLUG");
        await AssertThrowsAsync<ClawHubApiException>(
            () => client.GetSkillDetailAsync("ratelimited"),
            ex => ex.ErrorCode == "RATE_LIMITED" && ex.RetryAfter == TimeSpan.FromSeconds(30));

        // 5. GET ZIP download & non-PK validation
        var tmpDir = CreateTempDir("clawhub-dl");
        try
        {
            var zipPath = Path.Combine(tmpDir, "github.zip");
            await client.DownloadSkillArchiveAsync("github", "steipete", "1.2.0", zipPath);
            Assert(File.Exists(zipPath) && new FileInfo(zipPath).Length == zipBytes.Length, "Downloaded ZIP mismatch.");

            await AssertThrowsAsync<ClawHubApiException>(
                () => client.DownloadSkillArchiveAsync("badzip", null, null, Path.Combine(tmpDir, "bad.zip")),
                ex => ex.ErrorCode == "INVALID_ARCHIVE");
        }
        finally
        {
            TryDeleteDir(tmpDir);
        }
    }

    public static async Task TestInstallConflictsUpdatesAndNoPreInstallScanAsync()
    {
        var root = CreateTempDir("market-install");
        try
        {
            var paths = new TempPathService(root);
            var configService = new MemoryConfigService(new AppConfig());
            var workspaceDir = Path.Combine(root, "ws-alpha");
            Directory.CreateDirectory(workspaceDir);

            var catalog = new SkillCatalogService(paths, configService, Log.Logger);
            var store = new SkillMarketplaceStateStore(paths, Log.Logger);
            var inspector = new SkillDirectoryInspector();
            var usabilitySpy = new SpyUsabilityService();

            var v1Zip = CreateSkillZipBytes("gh-helper", "v1 description", "# v1 instructions", extraFiles: new Dictionary<string, string>
            {
                ["skill-card.md"] = "card",
                ["_meta.json"] = "{\"version\":\"1.0.0\"}"
            });
            var v2Zip = CreateSkillZipBytes("gh-helper", "v2 description", "# v2 updated instructions");
            var docxZip = CreateSkillZipBytes("docx", "External docx", "# External docx");

            var fakeClient = new FakeClawHubClient(
                items:
                [
                    new ClawHubSkillSummary { OwnerHandle = "steipete", Slug = "gh-helper", DisplayName = "GH Helper", Summary = "v1", LatestVersion = "1.0.0" },
                    new ClawHubSkillSummary { OwnerHandle = "someone", Slug = "docx", DisplayName = "Docx", Summary = "docx", LatestVersion = "1.0.0" },
                    new ClawHubSkillSummary { OwnerHandle = "bad", Slug = "blocked", DisplayName = "Blocked", IsMalwareBlocked = true, LatestVersion = "1.0.0" }
                ],
                zips: new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["steipete/gh-helper@1.0.0"] = v1Zip,
                    ["steipete/gh-helper@2.0.0"] = v2Zip,
                    ["someone/docx@1.0.0"] = docxZip
                });

            var market = new SkillMarketplaceService(fakeClient, catalog, store, inspector, Log.Logger, usabilitySpy);

            // 1. 浏览/搜索/预览绝不触发可用性扫描（无安装前触发）
            var browse = await market.BrowseAsync();
            await market.SearchAsync("gh");
            await market.GetDetailAsync("gh-helper", "steipete");
            Assert(usabilitySpy.TriggeredKeys.Count == 0, "Browse/Search/Detail must NEVER trigger usability scan.");

            // 2. 平台屏蔽项拒绝安装
            var blockedResult = await market.InstallFromClawHubAsync(browse.Items[2]);
            Assert(!blockedResult.Success && blockedResult.ErrorCode == "PLATFORM_BLOCKED", "Blocked skill must be rejected.");
            Assert(usabilitySpy.TriggeredKeys.Count == 0, "Blocked skill must not trigger scan.");

            // 3. 正常安装到应用级目录，验证不污染 Skill 目录、写入集中台账、且安装后触发快速模型检查
            var installResult = await market.InstallFromClawHubAsync(browse.Items[0]);
            Assert(installResult.Success && installResult.InstalledSkill != null, $"Install failed: {installResult.Message}");
            Assert(Directory.Exists(installResult.InstalledSkill!.RootDirectory), "Installed skill directory missing.");
            Assert(!File.Exists(Path.Combine(installResult.InstalledSkill.RootDirectory, "skill-marketplace-state.json")),
                "Marketplace metadata must stay outside Skill folder.");
            Assert(store.GetInstallRecord(installResult.InstalledSkill.StableKey)?.InstalledVersion == "1.0.0",
                "Install record must persist version 1.0.0.");
            Assert(usabilitySpy.TriggeredKeys.Count == 1 && usabilitySpy.TriggeredKeys[0] == installResult.InstalledSkill.StableKey,
                "Post-install background usability analysis must trigger exactly once after install.");

            // 4. 与内置 Skill (docx) 同名：禁止覆盖应用级目录，但允许安装到工作区
            var builtInConflict = await market.InstallFromClawHubAsync(browse.Items[1], SkillSourceScope.Application);
            Assert(!builtInConflict.Success && builtInConflict.ConflictKind == SkillInstallConflictKind.BuiltInSkill,
                "Installing built-in name to Application scope must be blocked with BuiltInSkill conflict.");

            var workspaceDocx = await market.InstallFromClawHubAsync(browse.Items[1], SkillSourceScope.Project, workspaceDir);
            Assert(workspaceDocx.Success && workspaceDocx.InstalledSkill?.SourceScope == SkillSourceScope.Project,
                $"Installing docx into workspace scope should succeed: {workspaceDocx.Message}");

            // 5. 更新检测 + 原子覆盖升级
            fakeClient.SetLatestVersion("steipete", "gh-helper", "2.0.0");
            var updates = await market.CheckUpdatesAsync();
            Assert(updates.Count == 1 && updates[0].LatestKnownVersion == "2.0.0", "Expected 1 update to v2.0.0.");

            var v2Summary = new ClawHubSkillSummary
            {
                OwnerHandle = "steipete",
                Slug = "gh-helper",
                DisplayName = "GH Helper",
                LatestVersion = "2.0.0"
            };
            var updateResult = await market.InstallFromClawHubAsync(v2Summary, SkillSourceScope.Application, overwriteExisting: true);
            Assert(updateResult.Success, $"Update failed: {updateResult.Message}");
            var updatedText = File.ReadAllText(Path.Combine(updateResult.InstalledSkill!.RootDirectory, "SKILL.md"));
            Assert(updatedText.Contains("v2 updated instructions", StringComparison.Ordinal), "Expected v2 SKILL.md content.");
            Assert(store.GetInstallRecord(updateResult.InstalledSkill.StableKey)?.InstalledVersion == "2.0.0",
                "Install record should update to 2.0.0.");

            // 6. 本地导入通知同样触发安装后检查
            var localZip = Path.Combine(root, "local-tool.zip");
            File.WriteAllBytes(localZip, CreateSkillZipBytes("local-tool", "Local skill", "# Local instructions"));
            var localImport = await catalog.ImportAsync(localZip, isArchive: true);
            Assert(localImport.IsValid && localImport.InstalledSkill != null, "Local import should return InstalledSkill.");
            market.NotifyLocalSkillInstalled(localImport.InstalledSkill!);
            Assert(usabilitySpy.TriggeredKeys.Contains(localImport.InstalledSkill!.StableKey),
                "Local imported skill must also trigger post-install usability analysis.");

            // 7. 卸载后清理安装记录
            var removed = await catalog.DeleteSkillAsync(updateResult.InstalledSkill);
            Assert(removed, "DeleteSkillAsync should remove installed ClawHub skill.");
            market.NotifySkillRemoved(updateResult.InstalledSkill.StableKey);
            Assert(store.GetInstallRecord(updateResult.InstalledSkill.StableKey) == null, "Removed skill record must be deleted.");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    public static async Task TestFastModelUsabilityAnalysisNoRiskAndNoTemperatureAsync()
    {
        var root = CreateTempDir("usability-llm");
        try
        {
            var paths = new TempPathService(root);
            var skillDir = Path.Combine(paths.GetAppDataDirectory(), "Skills", "gh-ops");
            Directory.CreateDirectory(Path.Combine(skillDir, "scripts"));
            File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
                ---
                name: gh-ops
                description: Automate GitHub PR workflows.
                ---
                Requires `gh` CLI and `GITHUB_TOKEN` or `gh auth login`.
                """);
            File.WriteAllText(Path.Combine(skillDir, "scripts", "run.py"), """
                #!/usr/bin/env python3
                import os
                token = os.environ["GITHUB_TOKEN"]
                """);

            var descriptor = new SkillDescriptor
            {
                Name = "gh-ops",
                Description = "Automate GitHub PR workflows.",
                RootDirectory = skillDir,
                SkillFilePath = Path.Combine(skillDir, "SKILL.md"),
                SourceScope = SkillSourceScope.Application,
                StableKey = $"Application:{Path.GetFullPath(skillDir)}",
                IsEnabled = true,
                IsEffective = true
            };

            const string modelJson = """
            {
              "supportedOs": ["linux", "macos", "windows"],
              "osNoteZh": "",
              "osNoteEn": "",
              "softwareDependencies": [
                { "name": "GitHub CLI", "kind": "cli", "binaryNames": ["gh"], "minVersion": "2.0.0", "required": true, "purposeZh": "操作 GitHub PR 与 Issue", "purposeEn": "Interact with GitHub PRs and issues" },
                { "name": "Python 3", "kind": "runtime", "binaryNames": ["python3", "python"], "minVersion": "3.10", "required": true, "purposeZh": "运行附带脚本", "purposeEn": "Run bundled script" }
              ],
              "credentials": [
                { "name": "GitHub Token / Login", "kind": "cli_login", "envVars": ["GITHUB_TOKEN"], "cliTool": "gh", "required": true, "purposeZh": "访问 GitHub API", "purposeEn": "Access GitHub API", "hintZh": "设置 GITHUB_TOKEN 或运行 gh auth login", "hintEn": "Set GITHUB_TOKEN or run gh auth login" }
              ],
              "capabilities": [],
              "summaryZh": "需要安装 gh 与 Python 3，并完成 GitHub 凭据配置。",
              "summaryEn": "Requires gh and Python 3 plus GitHub authentication."
            }
            """;

            // A) ChatCompletions 协议 + 优先选用 TitleGeneration 快速模型 + 禁止发送 temperature
            var capturedRequests = new List<string>();
            using var chatHandler = new AsyncStubHttpMessageHandler(async req =>
            {
                var body = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;
                capturedRequests.Add(body);
                return JsonResponse(WrapChatCompletionJson(modelJson));
            });
            using var chatHttp = new HttpClient(chatHandler);
            using var chatTransport = new HttpClientPipelineTransport(chatHttp);

            var config = BuildTestModelConfig(ProviderProtocol.ChatCompletions, "fast-title-model");
            var modelFactory = new OpenAiModelRuntimeFactory(new MemoryConfigService(config));
            var store = new SkillMarketplaceStateStore(paths, Log.Logger);
            var inspector = new SkillDirectoryInspector();
            var probeBackend = new FakeProbeBackend(
                currentOs: "linux",
                binaries: new Dictionary<string, string> { ["python3"] = "/usr/bin/python3" },
                versions: new Dictionary<string, string> { ["/usr/bin/python3"] = "Python 3.12.2" },
                envVars: new HashSet<string>());
            var prober = new SkillEnvironmentProber(probeBackend);
            var service = new SkillUsabilityService(modelFactory, inspector, prober, store, Log.Logger, chatTransport);

            var report = await service.AnalyzeInstalledSkillAsync(descriptor);
            Assert(capturedRequests.Count == 1, "Expected 1 fast-model request.");
            Assert(capturedRequests[0].Contains("\"model\":\"fast-title-model\"", StringComparison.Ordinal), "Expected TitleGeneration model.");
            Assert(!capturedRequests[0].Contains("\"temperature\"", StringComparison.Ordinal), "Auxiliary fast model must NEVER send temperature.");
            Assert(capturedRequests[0].Contains("Do NOT assess security risk", StringComparison.Ordinal), "Prompt must explicitly exclude risk assessment.");
            Assert(capturedRequests[0].Contains("scripts/run.py", StringComparison.Ordinal), "Digest must inspect newly installed directory scripts.");
            Assert(report.OverallStatus == SkillUsabilityStatus.MissingRequirements, $"Expected MissingRequirements, got {report.OverallStatus}.");
            Assert(report.SoftwareDependencies.Single(d => d.Name == "GitHub CLI").Status == SkillRequirementStatus.Missing, "gh should be missing.");
            Assert(report.SoftwareDependencies.Single(d => d.Name == "Python 3").Status == SkillRequirementStatus.Satisfied, "python3 should be satisfied.");
            Assert(report.Credentials.Single().Status == SkillRequirementStatus.Missing, "GitHub credential should be missing.");

            // B) 同内容指纹再次检查（forceRecheck=false）命中缓存，不再调用模型，但刷新本机探针
            probeBackend.Binaries["gh"] = "/usr/bin/gh";
            probeBackend.Versions["/usr/bin/gh"] = "gh version 2.65.0";
            probeBackend.EnvVars.Add("GITHUB_TOKEN");
            var cachedReprobed = await service.AnalyzeInstalledSkillAsync(descriptor, forceRecheck: false);
            Assert(capturedRequests.Count == 1, "Same content hash must reuse cached extraction without calling LLM again.");
            Assert(cachedReprobed.OverallStatus == SkillUsabilityStatus.Ready, "After env & gh added, reprobed status should become Ready.");

            // C) Responses 协议验证 + 无 temperature
            var responsesCaptured = new List<string>();
            using var respHandler = new AsyncStubHttpMessageHandler(async req =>
            {
                var body = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;
                responsesCaptured.Add(body);
                return JsonResponse(WrapResponsesJson(modelJson));
            });
            using var respHttp = new HttpClient(respHandler);
            using var responsesTransport = new HttpClientPipelineTransport(respHttp);
            var respConfig = BuildTestModelConfig(ProviderProtocol.Responses, "fast-resp-model");
            var respService = new SkillUsabilityService(
                new OpenAiModelRuntimeFactory(new MemoryConfigService(respConfig)),
                inspector,
                prober,
                store,
                Log.Logger,
                responsesTransport);
            var respReport = await respService.AnalyzeInstalledSkillAsync(descriptor, forceRecheck: true);
            Assert(responsesCaptured.Count == 1, "Expected 1 Responses request.");
            Assert(!responsesCaptured[0].Contains("\"temperature\"", StringComparison.Ordinal), "Responses fast model must NEVER send temperature.");
            Assert(respReport.OverallStatus == SkillUsabilityStatus.Ready, "Responses report should parse and probe cleanly.");

            // D) 未配置模型时优雅降级为 CheckFailed
            var emptyModelService = new SkillUsabilityService(
                new OpenAiModelRuntimeFactory(new MemoryConfigService(new AppConfig())),
                inspector,
                prober,
                store,
                Log.Logger);
            var failed = await emptyModelService.AnalyzeInstalledSkillAsync(descriptor, forceRecheck: true);
            Assert(failed.OverallStatus == SkillUsabilityStatus.CheckFailed, "Missing model must degrade gracefully to CheckFailed.");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    public static async Task TestReadOnlyEnvironmentProberAndCredentialPrivacyAsync()
    {
        // 1. OS 不兼容 → Incompatible
        var linuxBackend = new FakeProbeBackend(currentOs: "linux");
        var prober = new SkillEnvironmentProber(linuxBackend);

        var macOnly = new SkillUsabilityReport
        {
            SupportedOs = ["darwin"],
            SummaryEn = "Uses AppleScript on macOS."
        };
        var macResult = await prober.ProbeAsync(macOnly);
        Assert(!macResult.CurrentOsCompatible && macResult.OverallStatus == SkillUsabilityStatus.Incompatible,
            "macOS-only skill on Linux must be Incompatible.");

        // 2. CLI 版本不足 → MissingRequirements
        linuxBackend.Binaries["node"] = "/usr/bin/node";
        linuxBackend.Versions["/usr/bin/node"] = "v16.14.0";
        var nodeReq = new SkillUsabilityReport
        {
            SoftwareDependencies =
            [
                new SkillSoftwareRequirement { Name = "Node.js", BinaryNames = ["node"], MinVersion = "18.0.0", Required = true }
            ]
        };
        var nodeResult = await prober.ProbeAsync(nodeReq);
        Assert(nodeResult.SoftwareDependencies[0].Status == SkillRequirementStatus.Missing
               && nodeResult.SoftwareDependencies[0].DetectedVersion == "16.14.0",
            "Node 16.14.0 must fail >= 18.0.0 check.");

        // 3. 白名单 gh auth status / aws 文件存在性 / 未具名 OAuth → NeedsConfirmation
        linuxBackend.Binaries["gh"] = "/usr/bin/gh";
        linuxBackend.CliAuthExitCodes["gh"] = 0;
        linuxBackend.HomeFiles.Add(Path.Combine(".aws", "credentials"));
        linuxBackend.ConnectedMcps.Add("playwright");

        var mixedReport = new SkillUsabilityReport
        {
            Credentials =
            [
                new SkillCredentialRequirement { Name = "GitHub CLI", Kind = "cli_login", CliTool = "gh", Required = true },
                new SkillCredentialRequirement { Name = "AWS Credentials", Kind = "cli_login", CliTool = "aws", Required = true },
                new SkillCredentialRequirement { Name = "Notion Browser Account", Kind = "oauth_or_account", Required = true }
            ],
            Capabilities =
            [
                new SkillCapabilityRequirement { Kind = "mcp_server", Name = "playwright", Required = true }
            ]
        };
        var mixedResult = await prober.ProbeAsync(mixedReport);
        Assert(mixedResult.Credentials[0].Status == SkillRequirementStatus.Satisfied, "gh auth exit 0 should be Satisfied.");
        Assert(mixedResult.Credentials[1].Status == SkillRequirementStatus.Satisfied, "AWS credentials file existence should be Satisfied.");
        Assert(mixedResult.Credentials[2].Status == SkillRequirementStatus.NeedsConfirmation, "OAuth/account login must be NeedsConfirmation.");
        Assert(mixedResult.Capabilities[0].Status == SkillRequirementStatus.Satisfied, "Connected playwright MCP should be Satisfied.");
        Assert(mixedResult.OverallStatus == SkillUsabilityStatus.NeedsConfirmation, "Overall status should be NeedsConfirmation.");
    }

    public static async Task TestMainConversationActivationReadinessPayloadAsync()
    {
        var root = CreateTempDir("skill-activate-readiness");
        try
        {
            var paths = new TempPathService(root);
            var configService = new MemoryConfigService(new AppConfig());
            var catalog = new SkillCatalogService(paths, configService, Log.Logger);
            var store = new SkillMarketplaceStateStore(paths, Log.Logger);

            var skillDir = Path.Combine(catalog.ApplicationSkillsDirectory, "notion-sync");
            Directory.CreateDirectory(skillDir);
            File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
                ---
                name: notion-sync
                description: Sync pages with Notion API.
                ---
                Use NOTION_API_KEY to query Notion.
                """);

            var descriptor = catalog.GetSnapshot().EffectiveSkills.Single(s => s.Name == "notion-sync");
            store.UpsertUsabilityReport(new SkillUsabilityReport
            {
                StableKey = descriptor.StableKey,
                SkillName = descriptor.Name,
                ContentSha256 = "abc",
                CheckedAtUtc = DateTimeOffset.UtcNow,
                CurrentOsCompatible = true,
                OverallStatus = SkillUsabilityStatus.MissingRequirements,
                Credentials =
                [
                    new SkillCredentialRequirement
                    {
                        Name = "Notion API Key",
                        Kind = "api_key",
                        EnvVars = ["NOTION_API_KEY"],
                        Required = true,
                        HintEn = "Provide NOTION_API_KEY",
                        HintZh = "请提供 NOTION_API_KEY",
                        Status = SkillRequirementStatus.Missing
                    }
                ]
            });

            var probeBackend = new FakeProbeBackend(currentOs: "linux");
            var prober = new SkillEnvironmentProber(probeBackend);
            var usabilityService = new SkillUsabilityService(
                new OpenAiModelRuntimeFactory(configService),
                new SkillDirectoryInspector(),
                prober,
                store,
                Log.Logger);
            var functions = new SkillFunctions(catalog, Log.Logger, session: null, usabilityService: usabilityService);

            // 1. 缺失凭证时，activate_skill 返回 readiness + actionNote 促使主对话模型自主询问用户
            var missingRes = await functions.ActivateSkillAsync("notion-sync");
            Assert(missingRes.Success, "Activation should succeed.");
            var missingJson = JsonSerializer.Serialize(missingRes.Data);
            Assert(missingJson.Contains("\"readiness\"", StringComparison.Ordinal), "Expected readiness payload when credential is missing.");
            Assert(missingJson.Contains("NOTION_API_KEY", StringComparison.Ordinal), "Expected env var name in readiness.");
            Assert(missingJson.Contains("proactively inform the user", StringComparison.Ordinal), "Expected proactive prompt guidance.");

        // 2. 环境变量就绪后，实时复核不再注入冗余 readiness
            probeBackend.EnvVars.Add("NOTION_API_KEY");
            var readyRes = await functions.ActivateSkillAsync("notion-sync");
            var readyJson = JsonSerializer.Serialize(readyRes.Data);
            Assert(!readyJson.Contains("\"readiness\"", StringComparison.Ordinal), "Ready skill should omit readiness payload.");

            // 3. 无法自动验证的待确认项（OAuth/浏览器账号）：用户确认后转为 Ready 且不再提醒，撤销后恢复 NeedsConfirmation；客观 Missing 项不可被确认覆盖
            store.UpsertUsabilityReport(new SkillUsabilityReport
            {
                StableKey = descriptor.StableKey,
                SkillName = descriptor.Name,
                ContentSha256 = "abc",
                CheckedAtUtc = DateTimeOffset.UtcNow,
                CurrentOsCompatible = true,
                OverallStatus = SkillUsabilityStatus.NeedsConfirmation,
                Credentials =
                [
                    new SkillCredentialRequirement
                    {
                        Name = "Notion Browser Account",
                        Kind = "oauth_or_account",
                        Required = true,
                        Status = SkillRequirementStatus.NeedsConfirmation
                    }
                ]
            });

            var unconfirmedRes = await functions.ActivateSkillAsync("notion-sync");
            Assert(JsonSerializer.Serialize(unconfirmedRes.Data).Contains("\"readiness\"", StringComparison.Ordinal),
                "Unconfirmed OAuth credential must still trigger readiness prompt.");

            var confirmedReport = await usabilityService.SetRequirementConfirmedAsync(
                descriptor.StableKey,
                SkillUsabilityReport.MakeCredentialKey("Notion Browser Account"),
                confirmed: true);
            Assert(confirmedReport?.OverallStatus == SkillUsabilityStatus.Ready && confirmedReport.Credentials[0].UserConfirmed,
                "Confirming NeedsConfirmation item must transition report to Ready.");

            var confirmedActivateRes = await functions.ActivateSkillAsync("notion-sync");
            Assert(!JsonSerializer.Serialize(confirmedActivateRes.Data).Contains("\"readiness\"", StringComparison.Ordinal),
                "Confirmed credential should stop injecting readiness prompt on activation.");

            var undoneReport = await usabilityService.SetRequirementConfirmedAsync(
                descriptor.StableKey,
                SkillUsabilityReport.MakeCredentialKey("Notion Browser Account"),
                confirmed: false);
            Assert(undoneReport?.OverallStatus == SkillUsabilityStatus.NeedsConfirmation && !undoneReport.Credentials[0].UserConfirmed,
                "Undoing confirmation must return item to NeedsConfirmation.");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    public static Task TestSkillMarketplaceLocaleKeyParityAsync()
    {
        var repoRoot = FindRepoRoot();
        var zhKeys = LoadLocaleKeys(Path.Combine(repoRoot, "Assets", "Locales", "Locale.zh-CN.axaml"));
        var enKeys = LoadLocaleKeys(Path.Combine(repoRoot, "Assets", "Locales", "Locale.en-US.axaml"));

        var zhSkillKeys = zhKeys.Where(k => k.Key.StartsWith("Skills.", StringComparison.Ordinal)).ToDictionary(k => k.Key, k => k.Value);
        var enSkillKeys = enKeys.Where(k => k.Key.StartsWith("Skills.", StringComparison.Ordinal)).ToDictionary(k => k.Key, k => k.Value);

        var missingInEn = zhSkillKeys.Keys.Except(enSkillKeys.Keys, StringComparer.Ordinal).ToArray();
        var missingInZh = enSkillKeys.Keys.Except(zhSkillKeys.Keys, StringComparer.Ordinal).ToArray();
        Assert(missingInEn.Length == 0, $"Skills.* keys missing in en-US: {string.Join(", ", missingInEn)}");
        Assert(missingInZh.Length == 0, $"Skills.* keys missing in zh-CN: {string.Join(", ", missingInZh)}");
        Assert(zhSkillKeys.Values.All(v => !string.IsNullOrWhiteSpace(v)), "All zh-CN Skills.* values must be non-empty.");
        Assert(enSkillKeys.Values.All(v => !string.IsNullOrWhiteSpace(v)), "All en-US Skills.* values must be non-empty.");

        // 核验 SkillIconResolver 返回的全部图标键均存在于 Styles/AppIcons.axaml
        var appIcons = LoadLocaleKeys(Path.Combine(repoRoot, "Styles", "AppIcons.axaml"));
        var samples = new List<string>
        {
            SkillIconResolver.ResolveIconKey("docx"),
            SkillIconResolver.ResolveIconKey("xlsx"),
            SkillIconResolver.ResolveIconKey("pptx"),
            SkillIconResolver.ResolveIconKey("documentation"),
            SkillIconResolver.ResolveIconKey("skill-creator"),
            SkillIconResolver.ResolveIconKey("self-improving-agent", remoteIconHint: "lucide:Brain"),
            SkillIconResolver.ResolveIconKey("github", "Interact with GitHub"),
            SkillIconResolver.ResolveIconKey("pdf", "PDF tools"),
            SkillIconResolver.ResolveIconKey("unknown-tool")
        };
        foreach (var cat in ClawHubCategoryCatalog.StandardCategories)
            samples.Add(SkillIconResolver.ResolveIconKey("generic-skill", categories: [cat]));

        foreach (var iconKey in samples.Distinct(StringComparer.Ordinal))
            Assert(appIcons.ContainsKey(iconKey), $"SkillIconResolver returned unregistered icon key '{iconKey}'.");

        Assert(SkillIconResolver.ResolveIconKey("self-improving-agent", remoteIconHint: "lucide:Brain") == "AthenaIconMemoryRecall",
            "Expected lucide:Brain to map to AthenaIconMemoryRecall.");
        Assert(SkillIconResolver.ResolveIconKey("github", categories: ["integrations"]) == "AthenaIconBranch",
            "Expected github skill to map to AthenaIconBranch.");
        return Task.CompletedTask;
    }

    private static Dictionary<string, string> LoadLocaleKeys(string path)
    {
        var doc = XDocument.Load(path);
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var el in doc.Root!.Elements())
        {
            var key = el.Attribute(xNs + "Key")?.Value;
            if (!string.IsNullOrEmpty(key))
                map[key] = el.Value;
        }
        return map;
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
        return Directory.GetCurrentDirectory();
    }

    private static byte[] CreateSkillZipBytes(
        string name,
        string description,
        string body,
        Dictionary<string, string>? extraFiles = null)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var skillMd = $"---\nname: {name}\ndescription: \"{description}\"\n---\n\n{body}\n";
            WriteZipEntry(archive, "SKILL.md", skillMd);
            if (extraFiles != null)
            {
                foreach (var pair in extraFiles)
                    WriteZipEntry(archive, pair.Key, pair.Value);
            }
        }
        return ms.ToArray();
    }

    private static void WriteZipEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static AppConfig BuildTestModelConfig(ProviderProtocol protocol, string modelId)
    {
        var provider = new OpenAiProviderConfiguration
        {
            Id = "test-provider",
            DisplayName = "Test",
            BaseUrl = "https://example.invalid/v1",
            ApiKey = "sk-test-123",
            Protocol = protocol
        };
        var cfg = new AppConfig();
        cfg.AiModels.Providers.Add(provider);
        cfg.AiModels.TitleGeneration.ProviderId = provider.Id;
        cfg.AiModels.TitleGeneration.Model = modelId;
        return cfg;
    }

    private static string WrapChatCompletionJson(string contentJson)
        => JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            @object = "chat.completion",
            created = 1767545344,
            model = "fast-title-model",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = contentJson },
                    finish_reason = "stop"
                }
            }
        });

    private static string WrapResponsesJson(string contentJson)
        => JsonSerializer.Serialize(new
        {
            id = "resp-test",
            @object = "response",
            created_at = 1767545344,
            status = "completed",
            model = "fast-resp-model",
            output = new[]
            {
                new
                {
                    id = "msg-1",
                    type = "message",
                    role = "assistant",
                    status = "completed",
                    content = new[]
                    {
                        new { type = "output_text", text = contentJson, annotations = Array.Empty<object>() }
                    }
                }
            }
        });

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"athena-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task AssertThrowsAsync<TEx>(Func<Task> action, Func<TEx, bool> predicate) where TEx : Exception
    {
        try
        {
            await action();
        }
        catch (TEx ex) when (predicate(ex))
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(TEx).Name} matching predicate.");
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class AsyncStubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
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

    private sealed class SpyUsabilityService : ISkillUsabilityService
    {
        public List<string> TriggeredKeys { get; } = new();
        public event EventHandler<SkillUsabilityReportUpdatedEventArgs>? ReportUpdated { add { } remove { } }
        public SkillUsabilityReport? GetCachedReport(string stableKey) => null;
        public bool IsChecking(string stableKey) => false;
        public Task<SkillUsabilityReport> AnalyzeInstalledSkillAsync(SkillDescriptor skill, bool forceRecheck = false, CancellationToken cancellationToken = default)
        {
            TriggeredKeys.Add(skill.StableKey);
            return Task.FromResult(new SkillUsabilityReport { StableKey = skill.StableKey, SkillName = skill.Name, OverallStatus = SkillUsabilityStatus.Ready });
        }
        public void TriggerBackgroundAnalysis(SkillDescriptor skill, bool forceRecheck = false)
            => TriggeredKeys.Add(skill.StableKey);
        public Task<SkillUsabilityReport?> GetLiveReportForActivationAsync(SkillDescriptor skill, CancellationToken cancellationToken = default)
            => Task.FromResult<SkillUsabilityReport?>(null);
        public Task<SkillUsabilityReport?> SetRequirementConfirmedAsync(string stableKey, string itemKey, bool confirmed, CancellationToken cancellationToken = default)
            => Task.FromResult<SkillUsabilityReport?>(null);
        public Task<SkillUsabilityReport?> ConfirmAllPendingAsync(string stableKey, CancellationToken cancellationToken = default)
            => Task.FromResult<SkillUsabilityReport?>(null);
        public void RemoveReport(string stableKey) { }
    }

    private sealed class FakeClawHubClient(
        IReadOnlyList<ClawHubSkillSummary> items,
        Dictionary<string, byte[]> zips) : IClawHubClient
    {
        private readonly Dictionary<string, string> _latestOverrides = new(StringComparer.OrdinalIgnoreCase);

        public void SetLatestVersion(string owner, string slug, string version)
            => _latestOverrides[$"{owner}/{slug}"] = version;

        public Task<ClawHubPageResult> BrowseSkillsAsync(ClawHubSortOrder sort = ClawHubSortOrder.Downloads, string? category = null, string? cursor = null, int limit = 20, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(new ClawHubPageResult { Items = items });

        public Task<ClawHubPageResult> SearchSkillsAsync(string query, string? category = null, int limit = 30, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult(new ClawHubPageResult
            {
                Items = items.Where(i => i.Slug.Contains(query, StringComparison.OrdinalIgnoreCase) || i.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray()
            });

        public Task<ClawHubSkillDetail> GetSkillDetailAsync(string slug, string? ownerHandle = null, bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            var match = items.First(i => string.Equals(i.Slug, slug, StringComparison.OrdinalIgnoreCase)
                                         && (string.IsNullOrEmpty(ownerHandle) || string.Equals(i.OwnerHandle, ownerHandle, StringComparison.OrdinalIgnoreCase)));
            var key = $"{match.OwnerHandle}/{match.Slug}";
            var version = _latestOverrides.TryGetValue(key, out var v) ? v : match.LatestVersion;
            var summary = new ClawHubSkillSummary
            {
                OwnerHandle = match.OwnerHandle,
                Slug = match.Slug,
                DisplayName = match.DisplayName,
                Summary = match.Summary,
                LatestVersion = version,
                IsMalwareBlocked = match.IsMalwareBlocked
            };
            return Task.FromResult(new ClawHubSkillDetail { Summary = summary, SkillMarkdown = $"# {match.DisplayName}", BodyMarkdown = $"# {match.DisplayName}" });
        }

        public Task DownloadSkillArchiveAsync(string slug, string? ownerHandle, string? version, string destinationZipPath, CancellationToken cancellationToken = default)
        {
            var key = $"{ownerHandle}/{slug}@{version}";
            if (!zips.TryGetValue(key, out var bytes))
                throw new ClawHubApiException("NOT_FOUND", $"Missing fake zip {key}", HttpStatusCode.NotFound);
            File.WriteAllBytes(destinationZipPath, bytes);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProbeBackend : ISkillEnvironmentProbeBackend
    {
        public FakeProbeBackend(
            string currentOs = "linux",
            Dictionary<string, string>? binaries = null,
            Dictionary<string, string>? versions = null,
            HashSet<string>? envVars = null)
        {
            CurrentOs = currentOs;
            Binaries = binaries ?? new(StringComparer.OrdinalIgnoreCase);
            Versions = versions ?? new(StringComparer.OrdinalIgnoreCase);
            EnvVars = envVars ?? new(StringComparer.OrdinalIgnoreCase);
        }

        public string CurrentOs { get; }
        public Dictionary<string, string> Binaries { get; }
        public Dictionary<string, string> Versions { get; }
        public HashSet<string> EnvVars { get; }
        public HashSet<string> HomeFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> CliAuthExitCodes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ConnectedMcps { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? FindExecutableOnPath(string binaryName)
            => Binaries.TryGetValue(binaryName, out var path) ? path : null;

        public bool IsEnvironmentVariableSet(string variableName)
            => EnvVars.Contains(variableName);

        public bool UserHomeFileExists(string relativePath)
            => HomeFiles.Contains(relativePath);

        public Task<(int ExitCode, string Output)> RunWhitelistedProbeAsync(string executablePath, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            if (arguments.Count >= 2 && arguments[0] == "auth" && arguments[1] == "status")
            {
                var bin = Path.GetFileNameWithoutExtension(executablePath);
                var code = CliAuthExitCodes.TryGetValue(bin, out var exit) ? exit : 1;
                return Task.FromResult((code, string.Empty));
            }
            if (Versions.TryGetValue(executablePath, out var ver))
                return Task.FromResult((0, ver));
            return Task.FromResult((-1, string.Empty));
        }

        public (bool Configured, bool Enabled, bool Connected) CheckMcpServerStatus(string serverName)
            => ConnectedMcps.Contains(serverName) ? (true, true, true) : (false, false, false);
    }
}
