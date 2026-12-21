using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Services.GameMode;
using Athena.UI.Services.SubAgents;
using Serilog;

internal static class StandalonePolisTests
{
    private static void AssertTrue(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException($"Assertion failed: {msg}");
    }

    private static void AssertFalse(bool cond, string msg) => AssertTrue(!cond, msg);

    private static void AssertEqual<T>(T expected, T actual, string msg)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Assertion failed: {msg} (expected={expected}, actual={actual})");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Athena.UI.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }

    public static Task TestSubAgentZoneToolCoverageAsync()
    {
        var registry = File.ReadAllText(Path.Combine(FindRepoRoot(), "Services", "Functions", "FunctionRegistry.cs"));
        var registered = Regex.Matches(registry, "RegisterFunction\\(\\s*\"([a-z_]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        AssertTrue(registered.Count >= 50, $"FunctionRegistry.cs 应解析出全部工具（实际 {registered.Count} 个）");

        var missing = registered.Where(name => !SubAgentZones.IsRegistered(name)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        AssertTrue(missing.Count == 0, $"SubAgentZones 缺少工具映射：{string.Join(", ", missing)}");

        var stale = SubAgentZones.RegisteredTools.Where(name => !registered.Contains(name)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        AssertTrue(stale.Count == 0, $"SubAgentZones 存在已下线的工具：{string.Join(", ", stale)}");

        AssertEqual(SubAgentZone.Workshop, SubAgentZones.ForTool("mcp__some_server__tool"), "MCP 未知工具归 Workshop");
        AssertEqual(SubAgentZone.Files, SubAgentZones.ForTool("search_in_directory"), "目录搜索归 Files");
        AssertEqual(SubAgentZone.Web, SubAgentZones.ForTool("fetch_url_to_file"), "抓取网页归 Web");
        AssertEqual(SubAgentZone.Library, SubAgentZones.ForTool("recall_from_memory"), "记忆召回归 Library");
        return Task.CompletedTask;
    }

    public static async Task TestPolisSettingsAndModelGateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "athena-polis-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new PolisSettingsStore(Path.Combine(root, "settings.json"), Log.Logger);
            var initial = store.Load();
            AssertEqual(PolisGameSettings.CurrentSchemaVersion, initial.SchemaVersion, "初始 schema 正确");
            AssertTrue(initial.FastMaxConcurrency is >= 4 and <= 24, "初始并发路数在 4–24 之间");

            var providers = new List<OpenAiProviderConfiguration>
            {
                new() { Id = "p-fast", DisplayName = "FastVendor", BaseUrl = "https://api.fast.test/v1", ApiKey = "sk-fast", Models = [new ProviderModelDescriptor { Id = "flash-1", DisplayName = "flash-1" }] },
                new() { Id = "p-nokey", DisplayName = "EmptyKey", BaseUrl = "https://api.empty.test/v1", ApiKey = "", Models = [new ProviderModelDescriptor { Id = "m1", DisplayName = "m1" }] },
                new() { Id = "p-narr", DisplayName = "NarrativeVendor", BaseUrl = "https://api.narr.test/v1", ApiKey = "sk-narr", Models = [new ProviderModelDescriptor { Id = "pro-1", DisplayName = "pro-1" }] }
            };

            var r0 = PolisModelConfigValidator.Validate(initial, providers);
            AssertFalse(r0.IsReady, "未配置模型时游戏模式必须不可用");
            AssertTrue(r0.FastError != null && r0.NarrativeError != null, "快模型与叙事模型均未就绪");

            var missingKey = initial with
            {
                FastRole = new PolisModelBinding("p-nokey", "m1"),
                NarrativeRole = new PolisModelBinding("p-narr", "pro-1")
            };
            var r1 = PolisModelConfigValidator.Validate(missingKey, providers);
            AssertFalse(r1.IsReady, "缺少 API Key 的供应商不可用");
            AssertTrue(r1.NarrativeError == null && r1.FastError != null, "应准确区分缺失 Key 的槽位");

            var valid = new PolisGameSettings
            {
                SchemaVersion = PolisGameSettings.CurrentSchemaVersion,
                FastRole = new PolisModelBinding("p-fast", "flash-1"),
                NarrativeRole = new PolisModelBinding("p-narr", "pro-1"),
                FastMaxConcurrency = 99,
                LastSlotId = "slot-1"
            };
            await store.SaveAsync(valid);

            using var store2 = new PolisSettingsStore(Path.Combine(root, "settings.json"), Log.Logger);
            var reloaded = store2.Load();
            AssertEqual(24, reloaded.FastMaxConcurrency, "并发路数应钳制在上限 24");
            AssertEqual("p-fast", reloaded.FastRole.ProviderId, "快模型供应商持久化");
            AssertEqual("pro-1", reloaded.NarrativeRole.Model, "叙事模型持久化");
            AssertEqual("slot-1", reloaded.LastSlotId, "上次槽位持久化");

            var r2 = PolisModelConfigValidator.Validate(reloaded, providers);
            AssertTrue(r2.IsReady && r2.FastError == null && r2.NarrativeError == null, "双槽均绑定有效供应商后游戏模式就绪");
            AssertEqual("sk-fast", r2.FastEffective!.Value.ApiKey, "返回真实快模型供应商配置");
            AssertEqual("sk-narr", r2.NarrativeEffective!.Value.ApiKey, "返回真实叙事供应商配置");
            AssertTrue(r2.FastEffective.Value.Temperature == null, "快模型角色不发送 temperature 以兼容推理模型");
            AssertTrue(r2.NarrativeEffective.Value.Temperature == null, "叙事模型角色不发送 temperature 以兼容推理模型");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public static Task TestPolisBuildingsAndStarterPlotsAsync()
    {
        AssertEqual(14, PolisBuildings.Catalog.Count, "应包含 14 类可建造古希腊建筑");
        foreach (var kind in Enum.GetValues<PolisBuildingKind>())
        {
            var spec = PolisBuildings.SpecOf(kind);
            AssertTrue(PolisBuildings.TryParseKind(spec.Slug, out var parsed) && parsed == kind, $"slug 往返解析一致：{spec.Slug}");
            var (us, ut, ust) = PolisBuildings.UpgradeCost(kind, 1);
            AssertTrue(us > 0 && ut >= 0 && ust >= 0, $"升级费用为正：{spec.Slug}");
            var (rs, rt, rst) = PolisBuildings.RepairCost(kind);
            AssertTrue(rs >= 15 && rt >= 4 && rst >= 4, $"修缮费用合理：{spec.Slug}");
        }

        var starter = PolisBuildings.CreateStarterPlots();
        AssertEqual(16, starter.Count, "初始城邦包含 16 块独立地块");
        AssertEqual(3, starter.Count(p => p.Condition == PolisPlotCondition.Ruin), "包含 3 处震后废墟供清理");
        AssertEqual(7, starter.Count(p => p.Condition == PolisPlotCondition.Empty), "包含 7 块待开发空地");
        AssertEqual(6, starter.Count(p => p.Condition == PolisPlotCondition.Healthy), "包含 6 座初始活跃建筑");
        AssertTrue(starter.Any(p => p.Kind == PolisBuildingKind.Barracks), "初始包含 1 座卫戍兵营支撑城防卫队");
        return Task.CompletedTask;
    }

    public static async Task TestPolisMultiSlotSaveStoreAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "athena-polis-saves-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PolisSaveStore(root, Log.Logger);
            AssertEqual(0, (await store.ListSlotsAsync()).Count, "空目录无存档");

            var s1 = await store.CreateSlotAsync("艾吉翁");
            var s2 = await store.CreateSlotAsync("米利都");
            AssertTrue(s1.SlotId != s2.SlotId, "不同槽位 ID 独立");
            AssertEqual("艾吉翁", s1.CityName, "城邦名称保存正确");

            s1 = s1 with
            {
                Resources = s1.Resources with { Silver = 999 },
                ActiveDecrees = new[] { "militia_watch" }
            };
            await store.SaveSlotAsync(s1, population: 18);

            s2 = s2 with { Resources = s2.Resources with { Silver = 123 } };
            await store.SaveSlotAsync(s2, population: 12);

            var l1 = await store.LoadSlotAsync(s1.SlotId);
            var l2 = await store.LoadSlotAsync(s2.SlotId);
            AssertTrue(l1 != null && l2 != null, "两个存档均可独立读回");
            AssertEqual(999, l1!.Resources.Silver, "槽位 1 银币隔离保存");
            AssertEqual(1, l1.ActiveDecrees.Count, "槽位 1 政策记录隔离保存");
            AssertEqual(123, l2!.Resources.Silver, "槽位 2 银币不受槽位 1 影响");
            AssertEqual(0, l2.ActiveDecrees.Count, "槽位 2 政策记录不受影响");

            // 模拟旧版 v4 存档与结构损坏存档：大厅必须提示文件损坏、禁止载入、仅允许删除
            var legacyDir = Path.Combine(root, "polis_legacy_v4");
            Directory.CreateDirectory(legacyDir);
            await File.WriteAllTextAsync(Path.Combine(legacyDir, "world.json"), """{"schemaVersion":4,"slotId":"polis_legacy_v4","cityName":"旧版城邦"}""");
            var brokenDir = Path.Combine(root, "polis_broken");
            Directory.CreateDirectory(brokenDir);
            await File.WriteAllTextAsync(Path.Combine(brokenDir, "world.json"), "{ not valid json");

            var listedWithBad = await store.ListSlotsAsync();
            var legacyMeta = listedWithBad.FirstOrDefault(m => m.SlotId == "polis_legacy_v4");
            var brokenMeta = listedWithBad.FirstOrDefault(m => m.SlotId == "polis_broken");
            AssertTrue(legacyMeta != null && legacyMeta.IsCorrupted && !legacyMeta.CanLoad && legacyMeta.CityName == "旧版城邦", "旧版 v4 存档标记为文件损坏且禁止载入");
            AssertTrue(brokenMeta != null && brokenMeta.IsCorrupted && !brokenMeta.CanLoad && (brokenMeta.CorruptReason?.Contains("损坏", StringComparison.Ordinal) ?? false), "坏 JSON 存档标记为文件损坏且提示原因");
            AssertTrue(await store.LoadSlotAsync("polis_legacy_v4") == null, "旧版 v4 存档拒绝加载");
            AssertTrue(await store.LoadSlotAsync("polis_broken") == null, "损坏存档拒绝加载");
            AssertTrue(await store.DeleteSlotAsync("polis_legacy_v4"), "旧版损坏存档支持直接删除");
            AssertTrue(await store.DeleteSlotAsync("polis_broken"), "坏 JSON 存档支持直接删除");

            for (var i = 3; i <= PolisSaveStore.MaxSlots; i++)
                await store.CreateSlotAsync($"城邦{i}");
            AssertEqual(PolisSaveStore.MaxSlots, (await store.ListSlotsAsync()).Count, "应成功创建满 6 个槽位");

            var threw = false;
            try { await store.CreateSlotAsync("超限城邦"); }
            catch (InvalidOperationException) { threw = true; }
            AssertTrue(threw, "超过 6 个存档槽位应拒绝创建");

            AssertTrue(await store.DeleteSlotAsync(s2.SlotId), "删除槽位返回 true");
            AssertTrue(await store.LoadSlotAsync(s2.SlotId) == null, "已删除槽位读回为 null");
            AssertEqual(PolisSaveStore.MaxSlots - 1, (await store.ListSlotsAsync()).Count, "槽位总数减 1");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public static Task TestPolisWorldSimulationAndGameplayAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var doc = PolisSaveDocument.CreateNew("sim-slot", "德尔斐", seed: 777, now: now);
        var ruinId = doc.Plots.First(p => p.Condition == PolisPlotCondition.Ruin).PlotId;
        var timberBefore = doc.Resources.Timber;

        var clearRes = PolisWorldSimulation.ClearRuin(doc, ruinId);
        AssertTrue(clearRes.Ok, "清理废墟成功");
        doc = clearRes.Doc;
        AssertEqual(PolisPlotCondition.Empty, doc.Plots.First(p => p.PlotId == ruinId).Condition, "废墟变为待建空地");
        AssertTrue(doc.Resources.Timber > timberBefore, "清理废墟回收木材");

        var buildRes = PolisWorldSimulation.StartBuild(doc, ruinId, PolisBuildingKind.Tavern);
        AssertTrue(buildRes.Ok, "空地动工兴建酒馆成功");
        doc = buildRes.Doc;
        AssertEqual(PolisPlotCondition.UnderConstruction, doc.Plots.First(p => p.PlotId == ruinId).Condition, "进入施工脚手架状态");

        // 推进游戏时间直到施工完工（每 5 realSeconds @ 4× = 1 游戏小时）
        for (var i = 0; i < 40 && doc.Plots.First(p => p.PlotId == ruinId).Condition == PolisPlotCondition.UnderConstruction; i++)
            doc = PolisWorldSimulation.AdvanceTime(doc, realSeconds: 5, timeScale: 4.0).Doc;
        AssertEqual(PolisPlotCondition.Healthy, doc.Plots.First(p => p.PlotId == ruinId).Condition, "施工推进后自动完工");

        // 升级与受损修复
        doc = doc with { Resources = doc.Resources with { Silver = 800, Timber = 300, Stone = 300 } };
        var upRes = PolisWorldSimulation.UpgradeBuilding(doc, ruinId);
        AssertTrue(upRes.Ok, "启动升级成功");
        doc = upRes.Doc;
        for (var i = 0; i < 40 && doc.Plots.First(p => p.PlotId == ruinId).Condition == PolisPlotCondition.UnderConstruction; i++)
            doc = PolisWorldSimulation.AdvanceTime(doc, realSeconds: 5, timeScale: 4.0).Doc;
        AssertEqual(2, doc.Plots.First(p => p.PlotId == ruinId).Level, "建筑成功升级至 Lv.2");

        var damagedPlots = doc.Plots.Select(p => p.PlotId == ruinId ? p with { Condition = PolisPlotCondition.Damaged, Health = 45 } : p).ToList();
        doc = doc with { Plots = damagedPlots };
        var repRes = PolisWorldSimulation.RepairBuilding(doc, ruinId);
        AssertTrue(repRes.Ok, "受损建筑成功修复");
        doc = repRes.Doc;
        var repaired = doc.Plots.First(p => p.PlotId == ruinId);
        AssertTrue(repaired.Condition == PolisPlotCondition.Healthy && repaired.Health == 100, "建筑恢复完好且耐久 100");

        // 商船停靠与交易
        doc = doc with
        {
            MerchantShip = new PolisMerchantShip(true, "罗德岛", doc.Day, doc.Day + 2, CraftBuyPrice: 22, FoodBuyPrice: 4, TimberSellPrice: 2, StoneSellPrice: 3),
            Resources = doc.Resources with { Crafts = 20, Silver = 100 }
        };
        var sellRes = PolisWorldSimulation.TradeWithMerchantShip(doc, "sell_crafts");
        AssertTrue(sellRes.Ok, "向异邦商船出售工艺品成功");
        doc = sellRes.Doc;
        AssertTrue(doc.Resources.Crafts < 20 && doc.Resources.Silver > 100, "出售后工艺品减少、银币增加");

        // 颁布政策（无需辩论）
        var decRes = PolisWorldSimulation.EnactDecree(doc, "militia_watch");
        AssertTrue(decRes.Ok, "无需辩论直接颁布城邦政策成功");
        doc = decRes.Doc;
        AssertTrue(doc.ActiveDecrees.Contains("militia_watch"), "生效政策列表包含 militia_watch");

        // 街头冲突（劝架 & 逮捕）与海盗劫掠（督战击退）
        doc = doc with
        {
            Conflicts = new[]
            {
                new PolisConflictIncident("inc-brawl", "brawl", "市场争执斗殴", 2, 3, new[] { "c1" }, new[] { "c2" }, 2, doc.Day),
                new PolisConflictIncident("inc-shove", "shove", "酒馆外推搡", -3, 2, new[] { "c3" }, new[] { "c4" }, 2, doc.Day),
                new PolisConflictIncident("inc-raid", "raid", "海盗突袭北门", 9, -36, new[] { "raider" }, Array.Empty<string>(), 3, doc.Day),
            }
        };
        var medRes = PolisWorldSimulation.ResolveStreetConflict(doc, "inc-brawl", "mediate", now);
        AssertTrue(medRes.Ok, "劝架平息街头斗殴");
        doc = medRes.Doc;
        AssertTrue(doc.Conflicts.First(c => c.Id == "inc-brawl").Resolved, "斗殴已标记平息");

        var arrRes = PolisWorldSimulation.ResolveStreetConflict(doc, "inc-shove", "arrest", now);
        AssertTrue(arrRes.Ok, "下令逮捕成功");
        doc = arrRes.Doc;
        AssertTrue(doc.Conflicts.First(c => c.Id == "inc-shove").Resolved && doc.DetainedUntilDay.ContainsKey("c3"), "闹事者已被巡逻兵押走拘留");
        AssertTrue(arrRes.Message.Contains("城邦监牢", StringComparison.Ordinal), "逮捕通告明确指向城北城邦监牢");

        // 街头冲突因果与冷却约束：引导未完、开局前2日、冷却不足或和平无诱因一律禁止
        var peacefulDay2 = doc with { Day = 2, Onboarding = new PolisOnboardingState(Step: 3, Completed: true), Conflicts = Array.Empty<PolisConflictIncident>(), Resources = doc.Resources with { Morale = 78, Food = 90 } };
        AssertTrue(!PolisWorldSimulation.IsStreetConflictAllowed(peacefulDay2, -99, TimeSpan.FromMinutes(10)), "开局前 2 日不触发街头斗殴");
        var peacefulDay5 = peacefulDay2 with { Day = 5, Rumors = Array.Empty<PolisRumor>() };
        AssertTrue(PolisWorldSimulation.IsStreetConflictAllowed(peacefulDay5, 2, TimeSpan.FromSeconds(180)), "完成引导且满 2 日及 120 秒冷却后允许判定");
        AssertTrue(!PolisWorldSimulation.IsStreetConflictAllowed(peacefulDay5, 4, TimeSpan.FromSeconds(180)), "间隔不足 2 游戏日禁止再次斗殴");
        AssertTrue(!PolisWorldSimulation.IsStreetConflictAllowed(peacefulDay5, 1, TimeSpan.FromSeconds(45)), "间隔不足 120 现实秒禁止再次斗殴");
        AssertTrue(!PolisWorldSimulation.TryEvaluateStreetConflictCause(peacefulDay5, rivalScore: 0, mood: "calm", line: "今天真晴朗", out _), "城邦和平且无宿怨/醉酒诱因时绝不凭空斗殴");
        AssertTrue(PolisWorldSimulation.TryEvaluateStreetConflictCause(peacefulDay5, rivalScore: -28, mood: "angry", line: "欠债还钱", out var feudCause) && feudCause.Contains("死对头", StringComparison.Ordinal), "宿怨死对头可构成真实冲突诱因");
        AssertTrue(PolisWorldSimulation.TryEvaluateStreetConflictCause(peacefulDay5 with { Resources = peacefulDay5.Resources with { Morale = 42 } }, rivalScore: 0, mood: "restless", line: null, out var lowMoraleCause) && lowMoraleCause.Contains("民心", StringComparison.Ordinal), "民心低迷可构成真实冲突诱因");

        // 拘留期满推进跨日后自动释放并产出监牢获释通告
        var detainDoc = doc with { HourOfDay = 23.8, DetainedUntilDay = new Dictionary<string, int> { ["c3"] = doc.Day + 1 } };
        var releaseStep = PolisWorldSimulation.AdvanceTime(detainDoc, realSeconds: 5, timeScale: 2.0);
        AssertTrue(!releaseStep.Doc.DetainedUntilDay.ContainsKey("c3"), "跨日期满后移除拘留记录");
        AssertTrue(releaseStep.Notices.Any(n => n.Contains("城邦监牢", StringComparison.Ordinal)), "期满释放应产出走出城邦监牢的通告");

        var defRes = PolisWorldSimulation.ResolveStreetConflict(doc, "inc-raid", "defend", now);
        AssertTrue(defRes.Ok, "吹响号角督战成功");
        doc = defRes.Doc;
        AssertTrue(doc.Conflicts.First(c => c.Id == "inc-raid").Resolved, "海盗劫掠已结算");

        // 环境物件互动
        var wellRes = PolisWorldSimulation.InteractWorldProp(doc, "world:well");
        AssertTrue(wellRes.Ok, "城邦喷泉互动成功");
        doc = wellRes.Doc;

        // 推进至第三幕结局并检验 Ethos 定评
        doc = doc with
        {
            Day = 20,
            Resources = doc.Resources with { Renown = 120, Morale = 85 },
            Story = doc.Story with { Act = 3 },
            ActiveDecrees = new[] { "militia_watch", "civic_festival", "artisan_guild" }
        };
        var endStep = PolisWorldSimulation.AdvanceTime(doc, realSeconds: 5, timeScale: 4.0);
        AssertTrue(!string.IsNullOrWhiteSpace(PolisWorldSimulation.ComputeEthos(endStep.Doc)), "应生成城邦精神定评");
        return Task.CompletedTask;
    }

    public static Task TestPolisCitizensGuardsAndRelationsAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var doc = PolisSaveDocument.CreateNew("cit-slot", "科林斯", seed: 1024, now: now);
        var citizens = PolisCitizens.Derive(doc);
        AssertEqual(6, citizens.Count, $"洪灾开局 2 间完好住宅应衍生 6 位幸存居民（实际 {citizens.Count} 位）");
        AssertTrue(citizens.All(c => c.Home.StartsWith("b:bld_", StringComparison.Ordinal)), "市民住址严格绑定 V2 物理住宅 ID，不含任何文件夹路径");
        var uniqueKeys = citizens.Select(c => (c.Female, c.NameIndex, c.NameRound)).Distinct().Count();
        AssertEqual(citizens.Count, uniqueKeys, "全城希腊人名索引唯一");
        var maleNames = Athena.UI.ViewModels.GameMode.PolisLocale.Citizen.First(c => c.JsKey == "namesMale").Fallback;
        var femaleNames = Athena.UI.ViewModels.GameMode.PolisLocale.Citizen.First(c => c.JsKey == "namesFemale").Fallback;
        var allCatalogNames = maleNames.Split('|').Concat(femaleNames.Split('|')).ToList();
        AssertTrue(allCatalogNames.All(n => n.Length is >= 1 and <= 4), "所有市民中文名严格不超过 4 个字");
        AssertTrue(Athena.UI.ViewModels.GameMode.PolisLocale.Residents.All(r => r.GreekFallback.Length is >= 1 and <= 4), "所有常驻贤达中文名严格不超过 4 个字");
        var resolvedNames = citizens.Select(c => PolisCitizens.NameFor(c, maleNames, femaleNames, "{0}{1}")).ToList();
        AssertTrue(resolvedNames.All(n => !n.Contains('|') && !n.Contains('｜') && n.Length <= 4), "运行期派生的市民名严格不超过 4 字且无竖线");
        AssertTrue(resolvedNames.Distinct(StringComparer.Ordinal).Count() >= Math.Min(4, citizens.Count), "不同市民应获得各自独立名字");

        var guardsBefore = PolisCitizens.DeriveGuards(doc);
        AssertTrue(guardsBefore.Any(g => g.Role == "patrol"), "包含街头巡逻卫兵");
        AssertTrue(guardsBefore.Any(g => g.Role == "wall_archer"), "包含城墙弓箭手");
        AssertTrue(guardsBefore.All(g => g.Name.Length is >= 1 and <= 4), "所有守卫与弓手中文名严格不超过 4 个字（不硬拼职业前缀）");

        doc = doc with { ActiveDecrees = doc.ActiveDecrees.Append("militia_watch").ToList() };
        var guardsAfter = PolisCitizens.DeriveGuards(doc);
        AssertTrue(guardsAfter.Count > guardsBefore.Count, "颁布民兵联防令后巡逻兵与弓箭手数量增加");

        var p = PolisRelations.CitizenPerson(citizens[0], PolisPlotCondition.Healthy, doc.Resources.Morale);
        var beforeScore = PolisRelations.ToYou(p, doc.Relations, now).Score;
        doc = doc with { Relations = PolisRelations.RecordPlayerEvent(doc.Relations, p.Id, PolisRelationEvent.MediatedFight, now) };
        var afterScore = PolisRelations.ToYou(p, doc.Relations, now).Score;
        AssertTrue(afterScore > beforeScore, "劝架帮助市民后好感度上升");
        return Task.CompletedTask;
    }

    public static Task TestPolisIntentsClosedSetAsync()
    {
        AssertEqual(44, PolisIntents.TypeNames.Count, "纯游戏意图封闭集合共 44 条（含造舰与战备姿态意图）");
        var ctx = new PolisIntentContext(
            KnownCitizenIds: new HashSet<string>(StringComparer.Ordinal) { "n:a1", "n:b2" },
            KnownResidentIds: new HashSet<string>(StringComparer.Ordinal) { "herald", "smith" },
            KnownPlotIds: new HashSet<string>(StringComparer.Ordinal) { "p_0_-1", "p_2_1" },
            KnownEventIds: new HashSet<string>(StringComparer.Ordinal) { "ev-1" },
            KnownConflictIds: new HashSet<string>(StringComparer.Ordinal) { "inc-1" },
            KnownBuildingIds: new HashSet<string>(StringComparer.Ordinal) { "bld_agora", "bld_ruin_1" },
            KnownPuddleIds: new HashSet<string>(StringComparer.Ordinal) { "flood_agora_sw" },
            KnownWallIds: new HashSet<string>(StringComparer.Ordinal) { "wall_seg_n1", "wall_gate_n", "wall_tower_n1" });

        foreach (var forbidden in new[] { "approve", "say", "draft", "open-file", "attach-file", "select-island", "select-conversation", "debate-start", "debate-say", "debate-end", "intro-complete" })
        {
            var r = PolisIntents.Validate($$"""{"v":1,"type":"{{forbidden}}"}""", ctx);
            AssertFalse(r.Accepted, $"旧工作区/辩论/播片意图 {forbidden} 必须被硬拒绝");
        }

        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"clear-ruin","plotId":"p_2_1"}""", ctx).Accepted, "clear-ruin 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"build-plot","plotId":"p_2_1","kind":"tavern"}""", ctx).Accepted, "build-plot 放行");
        AssertFalse(PolisIntents.Validate("""{"v":1,"type":"build-plot","plotId":"p_2_1","kind":"nuclear_plant"}""", ctx).Accepted, "非法建筑类型拒绝");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"athena-chat","text":"雅典娜，今晚城防如何？"}""", ctx).Accepted, "athena-chat 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"resolve-conflict","incidentId":"inc-1","action":"arrest"}""", ctx).Accepted, "resolve-conflict(arrest) 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"trade-ship","action":"sell_crafts"}""", ctx).Accepted, "trade-ship 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"enact-decree","decreeId":"civic_festival"}""", ctx).Accepted, "enact-decree 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"interact-prop","propId":"world:well"}""", ctx).Accepted, "interact-prop 放行");
        var saveSettings = PolisIntents.Validate("""{"v":1,"type":"save-settings","fastProviderId":"prov-fast","fastModel":"flash-pro","fastMaxConcurrency":14,"narrativeProviderId":"prov-narr","narrativeModel":"story-pro","defaultTimeScale":2}""", ctx);
        AssertTrue(saveSettings.Accepted && saveSettings.Intent?.Settings?.FastMaxConcurrency == 14 && saveSettings.Intent.Settings.DefaultTimeScale == 2.0, "save-settings 校验放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"open-app-providers"}""", ctx).Accepted, "open-app-providers 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"place-building","buildingType":"cottage","x":-10,"z":-24,"rotationDeg":90}""", ctx).Accepted, "place-building 放行");
        AssertFalse(PolisIntents.Validate("""{"v":1,"type":"place-building","buildingType":"spaceship","x":0,"z":0}""", ctx).Accepted, "非法 V2 建筑类型拒绝");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"demolish-building","buildingId":"bld_ruin_1"}""", ctx).Accepted, "demolish-building 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"paint-roads","kind":"dirt","tiles":[[0,5],[1,5]]}""", ctx).Accepted, "paint-roads 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"drain-flood","puddleId":"flood_agora_sw"}""", ctx).Accepted, "drain-flood 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"set-camera-mode","mode":"strategy"}""", ctx).Accepted, "set-camera-mode 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"repair-wall","wallId":"wall_seg_n1"}""", ctx).Accepted, "repair-wall 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"upgrade-wall","wallId":"wall_tower_n1"}""", ctx).Accepted, "upgrade-wall 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"toggle-wall-gate","wallId":"wall_gate_n"}""", ctx).Accepted, "toggle-wall-gate 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"enact-policy","policyId":"flood_relief_ration"}""", ctx).Accepted, "enact-policy 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"repeal-policy","policyId":"flood_relief_ration"}""", ctx).Accepted, "repeal-policy 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"build-warship","shipyardId":"bld_yard"}""", ctx).Accepted, "build-warship 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"set-military-stance","stance":"alert"}""", ctx).Accepted, "set-military-stance 放行");
        return Task.CompletedTask;
    }

    public static Task TestPolisV2SiegeAndNavalWarfareAsync()
    {
        var doc = PolisSaveDocument.CreateNew("war-slot", "雅典", seed: 606, now: DateTimeOffset.UtcNow);
        // 补充仓库物资以便建造海岸船坞与 2 艘三列桨战舰
        var blds = doc.Map.Buildings.ToList();
        var depotIdx = blds.FindIndex(b => b.Id == "bld_depot");
        blds[depotIdx] = blds[depotIdx] with
        {
            Level = 2,
            Condition = PolisBuildingCondition.Standing,
            Storage = new Dictionary<PolisResourceType, int>
            {
                [PolisResourceType.Food] = 120,
                [PolisResourceType.Timber] = 180,
                [PolisResourceType.Stone] = 140,
                [PolisResourceType.Metal] = 60,
                [PolisResourceType.Silver] = 350
            }
        };
        // 直接放置一座完好海军船坞（Lv.2 可停 2 艘三列桨）与一座海港灯塔
        var coastZ = Math.Round(PolisTerrain.ShoreZAt(10) - 4.0);
        blds.Add(new PolisBuildingEntity("bld_yard_1", PolisBuildingType.Shipyard, "雅典海军船坞", 10, coastZ, 0, PolisBuildingCondition.Standing, 2, 2, 1.0, 100));
        blds.Add(new PolisBuildingEntity("bld_lh_1", PolisBuildingType.Lighthouse, "法洛斯灯塔", -38, Math.Round(PolisTerrain.ShoreZAt(-38) - 4.0), 0, PolisBuildingCondition.Standing, 1, 1, 1.0, 100));
        doc = doc with { Map = doc.Map with { Buildings = blds } };

        // 1. 打造 2 艘三列桨战舰（严格扣物理木材/铜铁/银币，船名 ≤ 4 字）
        var s1 = NavalCombatEngine.BuildWarTrireme(doc, "bld_yard_1");
        AssertTrue(s1.Ok, $"建造第 1 艘三列桨战舰成功：{s1.Message}");
        doc = s1.Doc;
        var s2 = NavalCombatEngine.BuildWarTrireme(doc, "bld_yard_1");
        AssertTrue(s2.Ok, $"建造第 2 艘三列桨战舰成功：{s2.Message}");
        doc = s2.Doc;
        AssertEqual(2, doc.Fleet.Count, "爱琴海已有 2 艘城邦三列桨战舰");
        AssertTrue(doc.Fleet.All(sh => sh.Name.Length is >= 1 and <= 4), "战舰名严格 ≤ 4 字");

        // 2. 海盗舰队来袭 -> 己方战舰全自主迎击并全歼敌舰（无需主角干预，绝不死锁）
        var notices = new List<string>();
        var navalDoc = NavalCombatEngine.LaunchPirateFleet(doc, galleyCount: 2, transportCount: 0);
        AssertEqual(4, navalDoc.Fleet.Count, "海上共 2 己方战舰 vs 2 海盗战船");
        for (var step = 0; step < 30 && navalDoc.Fleet.Any(sh => sh.Side == "pirate"); step++)
            navalDoc = NavalCombatEngine.StepNavalWarfare(navalDoc, deltaHours: 0.4, notices);
        AssertFalse(navalDoc.Fleet.Any(sh => sh.Side == "pirate"), "三列桨舰队自主击沉全部海盗战船");
        AssertTrue(navalDoc.Fleet.Any(sh => sh.Side == "polis"), "己方至少保留幸存战舰");

        // 3. 无海军守备时，海盗登陆艇自动抢滩登陆并无缝触发陆地城防战！
        var undefendedDoc = NavalCombatEngine.LaunchPirateFleet(doc with { Fleet = Array.Empty<PolisWarship>() }, galleyCount: 0, transportCount: 1);
        for (var step = 0; step < 20 && undefendedDoc.ActiveSiege == null; step++)
            undefendedDoc = NavalCombatEngine.StepNavalWarfare(undefendedDoc, deltaHours: 0.5, notices);
        AssertTrue(undefendedDoc.ActiveSiege != null && !undefendedDoc.ActiveSiege.Resolved, "失去制海权后海盗登陆艇自动抢滩并触发陆地城防战");

        // 4. 陆地攻城战（攻城锤撞墙 + 城头弓箭/箭塔反击）100% 全自主交战并有限步内自动结算！
        var siegeDoc = LandCombatEngine.LaunchLandSiege(doc, preferredWallId: "wall_seg_n2", raiders: 6, archers: 2, arsonists: 2, rams: 1);
        AssertTrue(siegeDoc.ActiveSiege != null && !siegeDoc.ActiveSiege.Resolved, "陆地攻城战已发起");
        for (var step = 0; step < 30 && !siegeDoc.ActiveSiege!.Resolved; step++)
            siegeDoc = LandCombatEngine.StepLandSiege(siegeDoc, deltaHours: 0.35, notices);
        AssertTrue(siegeDoc.ActiveSiege!.Resolved, "陆地攻城战无需主角介入在有限步内自动分出胜负（绝不死锁）");
        AssertTrue(siegeDoc.ActiveSiege.Phase is "victory" or "defeat", $"攻城战已正常结算：{siegeDoc.ActiveSiege.Phase}");
        return Task.CompletedTask;
    }

    public static Task TestPolisV2PoliciesAndDomesticOrderAsync()
    {
        var doc = PolisSaveDocument.CreateNew("pol-slot", "底比斯", seed: 505, now: DateTimeOffset.UtcNow);
        AssertEqual(12, PolisPolicyCatalog.All.Count, "V2 政策目录含 12 项无辩论古希腊法典");
        AssertEqual(2, PoliticsEngine.ComputeMaxPolicySlots(doc.Map), "初始破败城邦政策槽为 2");

        // 1. 无需辩论，直接耗政治点与实体粮食颁布「灾后平价救济粮」，产生正负混合民意（农夫/工匠赞，长老嫌耗费）
        var foodBefore = doc.Map.TotalAvailableInWarehouses(PolisResourceType.Food);
        var farmersBefore = doc.Factions[PolisFaction.Farmers];
        var eldersBefore = doc.Factions[PolisFaction.Elders];
        var p1 = PoliticsEngine.EnactPolicy(doc, "flood_relief_ration");
        AssertTrue(p1.Ok, $"直接颁布救济粮令成功：{p1.Message}");
        doc = p1.Doc;
        AssertEqual(foodBefore - 20, doc.Map.TotalAvailableInWarehouses(PolisResourceType.Food), "政策真实消耗物理仓库 20 粮食");
        AssertTrue(doc.Factions[PolisFaction.Farmers] > farmersBefore, "农夫阶层支持度上升");
        AssertTrue(doc.Factions[PolisFaction.Elders] < eldersBefore, "长老阶层因财政开支产生负面民意");
        AssertEqual(12, doc.PoliticalPower, "政治点数正确扣除 12 点");

        // 2. 再颁布争议政策「战时重税令」占满 2 槽，再颁布第 3 项应被槽位上限拒绝，废止后恢复可用
        var p2 = PoliticsEngine.EnactPolicy(doc, "heavy_war_tax");
        AssertTrue(p2.Ok, "颁布战时重税令占满第 2 槽");
        doc = p2.Doc;
        var p3 = PoliticsEngine.EnactPolicy(doc with { PoliticalPower = 50 }, "night_curfew_watch");
        AssertFalse(p3.Ok, "超过当前政策槽上限（2/2）应拒绝颁布");
        var rep = PoliticsEngine.RepealPolicy(doc, "heavy_war_tax");
        AssertTrue(rep.Ok, "废止旧政策腾出槽位");
        doc = rep.Doc;
        var pFire = PoliticsEngine.EnactPolicy(doc with { PoliticalPower = 40 }, "fire_bucket_brigade");
        AssertTrue(pFire.Ok, "腾出槽位后成功颁布全城邻里救火制");
        doc = pFire.Doc;

        // 3. 失火与全自主居民救火：居民自动扑灭保住建筑
        var notices = new List<string>();
        var ignited = DomesticOrderEngine.IgniteBuilding(doc, "bld_cot_1", 0.5);
        AssertTrue(ignited.Map.Buildings.First(b => b.Id == "bld_cot_1").OnFire, "目标建筑起火");
        for (var i = 0; i < 6 && ignited.Map.Buildings.First(b => b.Id == "bld_cot_1").OnFire; i++)
            ignited = DomesticOrderEngine.StepDomesticOrder(ignited, deltaHours: 0.5, dayRolled: false, notices);
        AssertFalse(ignited.Map.Buildings.First(b => b.Id == "bld_cot_1").OnFire, "全城居民与守卫自动提水扑灭大火，无需主角操作");
        AssertTrue(ignited.Map.Buildings.First(b => b.Id == "bld_cot_1").Condition != PolisBuildingCondition.Burned, "及时救火保住了建筑未烧成焦骸");

        // 4. 无人救火的大火会真实把建筑烧成 Burned 焦骸
        var unmannedFire = DomesticOrderEngine.IgniteBuilding(
            doc with { Map = doc.Map with { LivingCitizens = Array.Empty<PolisLivingCitizen>() }, ActiveDecrees = Array.Empty<string>() },
            "bld_cot_2", 1.0);
        for (var i = 0; i < 12; i++)
            unmannedFire = DomesticOrderEngine.StepDomesticOrder(unmannedFire, deltaHours: 1.0, dayRolled: false, notices);
        AssertEqual(PolisBuildingCondition.Burned, unmannedFire.Map.Buildings.First(b => b.Id == "bld_cot_2").Condition, "无人扑救的猛火最终将建筑烧毁为 Burned 焦骸");

        // 5. 城内暴乱破坏铺装道路变为狼藉道路（Wrecked），且巡逻守卫全自主逮捕送入监牢、期满自动释放
        var paintRes = PolisMapMutations.PaintRoads(doc, new[] { (-8, -3), (-7, -3) }, PolisRoadKind.Stone);
        AssertTrue(paintRes.Ok, $"在老宅门前铺设石板路成功：{paintRes.Message}");
        var riotDoc = paintRes.Doc;
        var rioterId = riotDoc.Map.LivingCitizens[0].Id;
        riotDoc = riotDoc with
        {
            Conflicts = new[]
            {
                new PolisConflictIncident("riot_test", "riot", "灾民抗议暴乱", -15, -5, new[] { rioterId }, Array.Empty<string>(), 2, riotDoc.Day)
            }
        };
        riotDoc = DomesticOrderEngine.StepDomesticOrder(riotDoc, deltaHours: 1.0, dayRolled: false, notices);
        AssertTrue(riotDoc.Map.Roads.Any(r => r.Wrecked), "暴乱破坏了邻近石板路使其变为狼藉道路");
        AssertTrue(riotDoc.Conflicts.First(c => c.Id == "riot_test").Resolved, "巡逻守卫全自主平息暴乱");
        AssertTrue(riotDoc.Map.LivingCitizens.First(c => c.Id == rioterId).DetainedUntilDay > riotDoc.Day, "闹事者被守卫自动逮捕送入监牢");
        var releaseDoc = DomesticOrderEngine.StepDomesticOrder(riotDoc with { Day = riotDoc.Day + 3 }, deltaHours: 1.0, dayRolled: true, notices);
        AssertEqual(0, releaseDoc.Map.LivingCitizens.First(c => c.Id == rioterId).DetainedUntilDay, "刑满后自动走出监牢返岗");
        return Task.CompletedTask;
    }

    public static Task TestPolisV2WallTopologyAsync()
    {
        var doc = PolisSaveDocument.CreateNew("wall-slot", "斯巴达", seed: 300, now: DateTimeOffset.UtcNow);
        AssertEqual(3, doc.Map.Walls.Count(w => w.Condition == PolisWallCondition.Breached), "初始城墙含 3 处洪水豁口");
        AssertEqual(3, doc.Map.Walls.Count(w => w.Type == PolisBuildingType.WallStair), "初始配备 3 座实体登城石马道");

        // 1. 封堵洪水豁口 wall_seg_n1，消耗物理石料/木材并提升城防
        var stoneBefore = doc.Map.TotalAvailableInWarehouses(PolisResourceType.Stone);
        var repairBreach = PolisWallTopology.RepairWallPiece(doc, "wall_seg_n1");
        AssertTrue(repairBreach.Ok, $"堵复洪水缺口应成功：{repairBreach.Message}");
        doc = repairBreach.Doc;
        AssertEqual(PolisWallCondition.Intact, doc.Map.Walls.First(w => w.Id == "wall_seg_n1").Condition, "修缮后缺口变为完好城墙");
        AssertTrue(doc.Map.TotalAvailableInWarehouses(PolisResourceType.Stone) < stoneBefore, "修缮城墙消耗真实物理石料");

        // 2. 清藤修缮箭塔并升级至 Lv.2（架设扭力弩炮台）
        var repTower = PolisWallTopology.RepairWallPiece(doc, "wall_tower_n1");
        AssertTrue(repTower.Ok, "清理箭塔藤蔓成功");
        doc = repTower.Doc;
        var upTower = PolisWallTopology.UpgradeWallPiece(doc, "wall_tower_n1");
        AssertTrue(upTower.Ok, $"升级箭塔至 Lv.2 应成功：{upTower.Message}");
        doc = upTower.Doc;
        AssertEqual(2, doc.Map.Walls.First(w => w.Id == "wall_tower_n1").Level, "箭塔升至 Lv.2");

        // 3. 开关城门
        var closeGate = PolisWallTopology.ToggleWallGate(doc, "wall_gate_n");
        AssertTrue(closeGate.Ok && closeGate.Doc.Map.Walls.First(w => w.Id == "wall_gate_n").GateClosed, "北门成功落闸关闭");
        doc = closeGate.Doc;

        // 4. 攻城锤轰击城墙至受损与轰塌
        doc = PolisWallTopology.ApplyWallDamage(doc, "wall_seg_n1", 90, out var breached1);
        AssertFalse(breached1, "未归零时不坍塌");
        AssertEqual(PolisWallCondition.Damaged, doc.Map.Walls.First(w => w.Id == "wall_seg_n1").Condition, "血量过半下降为 Damaged");
        doc = PolisWallTopology.ApplyWallDamage(doc, "wall_seg_n1", 120, out var breached2);
        AssertTrue(breached2, "耐久归零触发 Breached 坍塌");
        AssertEqual(PolisWallCondition.Breached, doc.Map.Walls.First(w => w.Id == "wall_seg_n1").Condition, "坍塌后状态为 Breached");
        return Task.CompletedTask;
    }

    public static Task TestPolisV2ConservationEconomyAndLaborAsync()
    {
        var doc = PolisSaveDocument.CreateNew("econ-slot", "罗德岛", seed: 404, now: DateTimeOffset.UtcNow);

        // 1. 建造农庄、伐木营、综合仓库与民宅，检验全程 30 游戏日物理守恒误差严格 == 0
        var farmRes = PolisMapMutations.PlaceBuilding(doc, PolisBuildingType.Farm, 38, -8, 0);
        AssertTrue(farmRes.Ok, $"肥沃平原建造麦田农庄成功：{farmRes.Message}");
        doc = farmRes.Doc;

        var lumberRes = PolisMapMutations.PlaceBuilding(doc, PolisBuildingType.LumberCamp, -40, -24, 0);
        AssertTrue(lumberRes.Ok, $"林地旁建造伐木营成功：{lumberRes.Message}");
        doc = lumberRes.Doc;

        var houseRes = PolisMapMutations.PlaceBuilding(doc, PolisBuildingType.Cottage, -24, -28, 0);
        AssertTrue(houseRes.Ok, $"建造新民宅成功：{houseRes.Message}");
        doc = houseRes.Doc;

        var notices = new List<string>();
        var totalTimberProduced = 0;

        // 连续模拟 30 个游戏日（每天推进 24 小时），每一步硬校验 ResourceLedger.VerifyConservation == true！
        for (var day = 1; day <= 30; day++)
        {
            var before = ResourceLedger.SnapshotTotals(doc.Map);
            var (nextDoc, netDelta, _) = LogisticsAndLaborEngine.StepSimulation(doc with { Day = day }, deltaHours: 8.0, dayRolled: true, notices);
            var after = ResourceLedger.SnapshotTotals(nextDoc.Map);
            AssertTrue(ResourceLedger.VerifyConservation(before, after, netDelta, out var err), err ?? "物理资源守恒校验通过");
            if (netDelta.TryGetValue(PolisResourceType.Timber, out var td) && td > 0) totalTimberProduced += td;
            doc = nextDoc;
        }

        var econ = LogisticsAndLaborEngine.Summarize(doc.Map);
        AssertTrue(econ.Population <= econ.HousingCapacity, $"总人口 ({econ.Population}) 绝不超过完好住宅容量 ({econ.HousingCapacity})");
        AssertTrue(econ.EmployedWorkers > 0 && econ.EmployedWorkers <= econ.Population, "雇佣工人严格源于在城活体居民");
        AssertTrue(totalTimberProduced > 0, "伐木营有雇员在场内加工时持续产出木材并保持物理账本守恒");

        // 2. 无人到岗的资源建筑产出严格 == 0；满仓建筑自动停产！
        var noWorkerDoc = doc with { Map = doc.Map with { LivingCitizens = Array.Empty<PolisLivingCitizen>() } };
        var (_, zeroDelta, _) = LogisticsAndLaborEngine.StepSimulation(noWorkerDoc, deltaHours: 4.0, dayRolled: true, notices);
        AssertEqual(0, zeroDelta.GetValueOrDefault(PolisResourceType.Food, 0), "无人到岗时农庄粮食产出严格为 0");
        AssertEqual(0, zeroDelta.GetValueOrDefault(PolisResourceType.Timber, 0), "无人到岗时伐木营木材产出严格为 0");

        // 3. 满仓停产检验：把伐木营本地库存塞满（40/40），应无法再 Harvest
        var lumberIdx = doc.Map.Buildings.ToList().FindIndex(b => b.Type == PolisBuildingType.LumberCamp);
        AssertTrue(lumberIdx >= 0, "存在已竣工伐木营");
        var blds = doc.Map.Buildings.ToList();
        var cap = PolisBuildingCatalog.SpecOf(PolisBuildingType.LumberCamp).StorageCapacityAtLevel(Math.Max(1, blds[lumberIdx].Level));
        blds[lumberIdx] = blds[lumberIdx] with { Storage = new Dictionary<PolisResourceType, int> { [PolisResourceType.Timber] = cap } };
        var nodesList = doc.Map.ResourceNodes.ToList();
        var fullDelta = new Dictionary<PolisResourceType, int>();
        var harvestedWhenFull = ResourceLedger.HarvestToBuilding(blds, nodesList, lumberIdx, PolisResourceType.Timber, 10, PolisResourceNodeKind.Forest, fullDelta);
        AssertEqual(0, harvestedWhenFull, "建筑本地仓满时必须严格停产（产出=0）");
        return Task.CompletedTask;
    }

    public static Task TestPolisV2FloodStarterAndFreePlacementAsync()
    {
        var doc = PolisSaveDocument.CreateNew("v2-slot", "萨摩斯", seed: 2026, now: DateTimeOffset.UtcNow);
        var map = doc.Map;

        // 1. 洪灾开局硬不变量
        AssertEqual("strategy", doc.CameraMode, "V2 默认自由战略镜头模式");
        AssertEqual(0, map.Roads.Count, "洪灾开局零初始道路");
        AssertEqual(6, map.FloodPuddles.Count, "洪灾开局含 6 处积水洼地");
        AssertEqual(6, map.LivingCitizens.Count, "开局仅 2 间完好住宅的 6 名活体幸存者");
        AssertTrue(map.LivingCitizens.All(c => c.Name.Length is >= 1 and <= 4), "所有 V2 活体居民姓名严格 ≤ 4 字");
        AssertEqual(2, map.Buildings.Count(b => b.Type == PolisBuildingType.Cottage && b.Condition == PolisBuildingCondition.Standing), "开局仅存 2 间完好住宅");
        AssertEqual(7, map.Buildings.Count(b => b.Id.StartsWith("bld_ruin_", StringComparison.Ordinal) && b.Condition == PolisBuildingCondition.Ruin), "开局含 7 处可拆除灾后残屋");
        AssertEqual(PolisBuildingCondition.Ruin, map.Buildings.First(b => b.Type == PolisBuildingType.Agora).Condition, "中央市政广场开局为破败态");
        AssertEqual(3, map.Walls.Count(w => w.Condition == PolisWallCondition.Breached), "古城墙开局存在 3 处洪水缺口");
        AssertTrue(map.ResourceNodes.Count >= 20, "地图分布真实自然资源节点");
        AssertEqual(32, PolisBuildingCatalog.All.Count, "V2 目录包含五大类共 32 种建筑与城防（2住宅+10资源+10军事城防+4娱乐+6地标）");

        // 2. 六重自由建造校验
        var inWater = PlacementValidator.ValidatePlacement(map, PolisBuildingType.Cottage, 0, 72, 0, doc.PoliticalPower);
        AssertFalse(inWater.Allowed, "陆地建筑不得建于海中");
        AssertEqual("in_water", inWater.ReasonCode, "海水拦截原因码准确");

        var needCoast = PlacementValidator.ValidatePlacement(map, PolisBuildingType.Fishery, 0, -20, 0, doc.PoliticalPower);
        AssertFalse(needCoast.Allowed, "渔港必须建在海岸带");
        AssertEqual("requires_coast", needCoast.ReasonCode, "海岸拦截原因码准确");

        var onFlood = PlacementValidator.ValidatePlacement(map, PolisBuildingType.Cottage, -8, 7, 0, doc.PoliticalPower);
        AssertFalse(onFlood.Allowed, "未干涸洪灾积水洼地禁止建房");
        AssertEqual("flooded_ground", onFlood.ReasonCode, "洪灾洼地拦截原因码准确");

        var overlap = PlacementValidator.ValidatePlacement(map, PolisBuildingType.Cottage, -16, -12, 0, doc.PoliticalPower);
        AssertFalse(overlap.Allowed, "不得与现有建筑重叠");
        AssertEqual("overlap_building", overlap.ReasonCode, "净空防重叠原因码准确");

        // 资源与军事建筑全城生效，不再依据自然节点距离或服务半径限制修建
        var freeLumber = PlacementValidator.ValidatePlacement(map, PolisBuildingType.LumberCamp, -8, -32, 0, doc.PoliticalPower);
        AssertTrue(freeLumber.Allowed, $"伐木营全城生效可自由选址：{freeLumber.ReasonZh}");
        var freeQuarry = PlacementValidator.ValidatePlacement(map, PolisBuildingType.Quarry, 34, -22, 0, doc.PoliticalPower);
        AssertTrue(freeQuarry.Allowed, $"采石场全城生效可自由选址：{freeQuarry.ReasonZh}");
        var freeMine = PlacementValidator.ValidatePlacement(map, PolisBuildingType.IronMine, 36, 4, 0, doc.PoliticalPower);
        AssertTrue(freeMine.Allowed, $"铜铁矿冶全城生效可自由选址：{freeMine.ReasonZh}");
        var freeGuard = PlacementValidator.ValidatePlacement(map, PolisBuildingType.GuardPost, -34, -26, 0, doc.PoliticalPower);
        AssertTrue(freeGuard.Allowed, $"军事/治安建筑全城生效可自由选址：{freeGuard.ReasonZh}");

        var outTerritory = PlacementValidator.ValidatePlacement(map, PolisBuildingType.Cottage, -95, -20, 0, doc.PoliticalPower);
        AssertFalse(outTerritory.Allowed, "超出当前疆域控制圈禁止建造");
        AssertEqual("outside_territory", outTerritory.ReasonCode, "疆域控制圈拦截原因码准确");

        // 3. 合法空地自由建造 + 物理守恒验证
        var timberBefore = map.TotalStored(PolisResourceType.Timber);
        var stoneBefore = map.TotalStored(PolisResourceType.Stone);
        var placeRes = PolisMapMutations.PlaceBuilding(doc, PolisBuildingType.Cottage, -24, -28, 90);
        AssertTrue(placeRes.Ok, $"合法干地自由建造民宅应成功：{placeRes.Message}");
        doc = placeRes.Doc;
        AssertEqual(timberBefore, doc.Map.TotalStored(PolisResourceType.Timber), "刚动工时木材仅从仓库转入工地备料，全城实存总量严格守恒");
        AssertEqual(stoneBefore, doc.Map.TotalStored(PolisResourceType.Stone), "刚动工时石料严格守恒");
        var newHouse = doc.Map.Buildings.Last();
        AssertEqual(PolisBuildingCondition.Construction, newHouse.Condition, "新建建筑进入施工中状态");

        // 4. 推进施工直至竣工 & 吸引新居民入住
        var popBefore = doc.Map.LivingCitizens.Count;
        for (var i = 0; i < 40 && doc.Map.Buildings.First(b => b.Id == newHouse.Id).Condition == PolisBuildingCondition.Construction; i++)
            doc = PolisWorldSimulation.AdvanceTime(doc, realSeconds: 5, timeScale: 4.0).Doc;
        AssertEqual(PolisBuildingCondition.Standing, doc.Map.Buildings.First(b => b.Id == newHouse.Id).Condition, "自由建造的民宅推进后竣工");
        AssertTrue(doc.Map.LivingCitizens.Count > popBefore, "新民宅竣工吸引流民定居");
        AssertTrue(doc.Map.LivingCitizens.All(c => c.Name.Length is >= 1 and <= 4), "新迁入居民姓名同样严格 ≤ 4 字");

        // 5. 拆除灾后废墟回收实体物资 + 修缮破败市政广场 + 自由铺设土路/石路 + 排水解放积水地
        var depotTimberBefore = doc.Map.TotalAvailableInWarehouses(PolisResourceType.Timber);
        var clearRes = PolisMapMutations.DemolishOrClearBuilding(doc, "bld_ruin_1");
        AssertTrue(clearRes.Ok, "拆除灾后废墟成功");
        doc = clearRes.Doc;
        AssertTrue(doc.Map.TotalAvailableInWarehouses(PolisResourceType.Timber) > depotTimberBefore, "清理废墟真实回收木材入库");
        AssertFalse(doc.Map.Buildings.Any(b => b.Id == "bld_ruin_1"), "已清理废墟从地图移除");

        var repairAgora = PolisMapMutations.StartRepair(doc, "bld_agora");
        AssertTrue(repairAgora.Ok, $"修缮破败市政广场应成功：{repairAgora.Message}");
        doc = repairAgora.Doc;
        AssertEqual(PolisBuildingCondition.Standing, doc.Map.Buildings.First(b => b.Id == "bld_agora").Condition, "市政广场修缮后恢复完好");

        var dirtRoad = PolisMapMutations.PaintRoads(doc, new[] { (0, 6), (1, 6), (2, 6) }, PolisRoadKind.Dirt);
        AssertTrue(dirtRoad.Ok, "免费铺设夯土路成功");
        doc = dirtRoad.Doc;
        AssertEqual(3, doc.Map.Roads.Count, "地图新增 3 格动态道路");

        var stoneBeforeRoad = doc.Map.TotalAvailableInWarehouses(PolisResourceType.Stone);
        var stoneRoad = PolisMapMutations.PaintRoads(doc, new[] { (0, 6), (1, 6) }, PolisRoadKind.Stone);
        AssertTrue(stoneRoad.Ok, "升级为石板路成功");
        doc = stoneRoad.Doc;
        AssertTrue(doc.Map.TotalAvailableInWarehouses(PolisResourceType.Stone) < stoneBeforeRoad, "石板路真实消耗物理仓库石料");

        // 连续排水两次使南低地积水洼地彻底干涸，随后该位置允许建房
        var beforeDrain = PlacementValidator.ValidatePlacement(doc.Map, PolisBuildingType.Cottage, -24, 22, 0, doc.PoliticalPower, checkResources: false);
        AssertFalse(beforeDrain.Allowed, "排水前南低地积水洼地禁止建房");
        AssertEqual("flooded_ground", beforeDrain.ReasonCode, "排水前明确因积水洼地拦截");
        var d1 = PolisMapMutations.DrainFloodPuddle(doc, "flood_south_west");
        AssertTrue(d1.Ok, "第一次疏通排水成功");
        doc = d1.Doc;
        var d2 = PolisMapMutations.DrainFloodPuddle(doc, "flood_south_west");
        AssertTrue(d2.Ok, "第二次疏通排水成功并彻底排干");
        doc = d2.Doc;
        AssertFalse(doc.Map.FloodPuddles.Any(p => p.Id == "flood_south_west"), "排干后的积水洼地已移除");
        var afterDrain = PlacementValidator.ValidatePlacement(doc.Map, PolisBuildingType.Cottage, -24, 22, 0, doc.PoliticalPower, checkResources: false);
        AssertTrue(afterDrain.Allowed, $"排干积水后该区域应允许自由建造（实际拒绝：{afterDrain.ReasonZh}）");
        return Task.CompletedTask;
    }

    public static Task TestPolisTalkAiDirectorAndAssetsAsync()
    {
        var doc = PolisSaveDocument.CreateNew("ai-slot", "米利都", seed: 42, now: DateTimeOffset.UtcNow);
        var facts = new PolisWorldFacts(
            doc.CityName, doc.Day, doc.HourOfDay, doc.Season, doc.Weather, 14, doc.Resources,
            doc.Story.Act, new[] { "市集免税令" }, new[] { "麦香面包房", "港口卫戍营" }, new[] { "港口商船即将靠岸" });

        var athenaPrompt = PolisTalk.BuildAthenaChat(facts, "雅典娜", Array.Empty<PolisTalkTurn>(), "我们下一步该先建医馆还是兵营？", "清理废墟", "zh-CN");
        AssertTrue(athenaPrompt.System.Contains("米利都", StringComparison.Ordinal), "雅典娜提示词包含城邦名");
        AssertFalse(athenaPrompt.System.Contains("工作区", StringComparison.Ordinal) || athenaPrompt.System.Contains("文件夹", StringComparison.Ordinal) || athenaPrompt.System.Contains("辩论", StringComparison.Ordinal),
            "雅典娜提示词彻底不含工作区/文件夹/辩论概念");

        // 监牢囚犯对话提示词：必须明确感知自己正在城邦监牢服刑并穿着囚衣
        var prisoner = new PolisSpeaker("卡尔米", false, PolisCitizenAge.Adult, PolisTalk.PersonaFor(77, "baker", "zh-CN"), "你平日住在麦香面包房。");
        var prisonMoment = PolisTalk.MomentText(new PolisMoment(14.5, PolisWeather.Clear, "prison", "detained"), "麦香面包房", "zh-CN");
        var prisonCtx = new PolisTalkContext(
            Moment: prisonMoment,
            Detention: "【重要处境】你因当街斗殴被巡逻卫兵逮捕，正身穿粗麻囚衣关押在城北「城邦监牢」的铁栅拘留院内（还剩 2 天刑满获释）。执政官此刻站在铁栅外隔栏与你交谈，你的回答必须清楚自己正在坐牢，不得假装在街上自由活动。");
        var prisonPrompt = PolisTalk.BuildChat(facts, prisoner, prisonCtx, Array.Empty<PolisTalkTurn>(), "在里面反省得怎么样了？", "zh-CN");
        AssertTrue(prisonPrompt.System.Contains("城邦监牢", StringComparison.Ordinal) && prisonPrompt.System.Contains("囚衣", StringComparison.Ordinal),
            "监牢囚犯系统提示词明确告知正在坐牢且穿着囚衣");
        AssertTrue(PolisTalk.WhereKeys.Contains("prison") && PolisTalk.DoingKeys.Contains("detained") && !PolisTalk.WhereKeys.Contains("bema"),
            "状态白名单包含 prison/detained 且已彻底移除 bema");

        var samplePlans = """{"plans":[{"id":"n:1","goal":"tavern_drink","site":"tavern","mood":"joyful","line":"今晚去酒馆喝一杯！"}]}""";
        var parsedPlans = PolisAiDirector.ParseNpcBatchPlans(samplePlans, new HashSet<string>(StringComparer.Ordinal) { "n:1" });
        AssertEqual(1, parsedPlans.Count, "批量 NPC 计划解析 1 条");
        AssertEqual("tavern", parsedPlans[0].TargetSite, "目的地解析正确");
        AssertEqual("tavern_drink", parsedPlans[0].Goal, "行为意图解析正确");

        var manifestJson = """
        {
          "schema": 1,
          "assets": {
            "figure.guard": {
              "model": "hoplite.glb",
              "scale": 1.0,
              "animations": { "rangedAttack": "Shoot", "meleeAttack": "Thrust", "warn": "Halt", "arrest": "Escort" }
            },
            "building.bad": { "model": "../escape.glb" }
          }
        }
        """;
        var parsedManifest = PolisAssetManifest.Parse(manifestJson, name => name == "hoplite.glb");
        AssertEqual(1, parsedManifest.Assets.Count, "合法战斗角色覆盖被保留");
        AssertTrue(parsedManifest.Rejections.Count >= 1, "路径逃逸覆盖被拒绝");
        return Task.CompletedTask;
    }

    public static Task TestPolisV2AiHubsAsync()
    {
        var doc = PolisSaveDocument.CreateNew("ai-hub-slot", "雅典新邦", 88, DateTimeOffset.UtcNow);

        // 1. AI 敌军战术指挥官（侦察真实城墙缺口 + 过滤幻觉墙段 ID + 真实落地启动海陆战事）
        var cmdPrompt = PolisEnemyCommanderService.BuildTacticalPlanPrompt(doc, "standard", "zh-CN");
        AssertTrue(cmdPrompt.System.Contains("attackMode", StringComparison.Ordinal) && cmdPrompt.Messages[0].Text.Contains("城墙缺口数=3", StringComparison.Ordinal),
            "敌军指挥官提示词包含真实城墙缺口侦察数据");
        var hallucinatedJson = """{"attackMode":"combined","title":"破口海陆夹击","targetWallId":"nonexistent_wall","raiders":99,"archers":2,"rams":5,"arsonists":1,"galleys":9,"transports":1,"tacticalBrief":"趁洪灾缺口未修海陆并进！"}""";
        var plan = PolisEnemyCommanderService.ParseTacticalPlan(hallucinatedJson, doc.Map, "standard", doc.Day);
        AssertEqual("combined", plan.AttackMode, "解析海陆夹击模式");
        AssertTrue(doc.Map.Walls.Any(w => w.Id == plan.TargetWallId), "幻觉墙段 ID 被强制纠偏为真实存在的墙段");
        AssertTrue(plan.Raiders <= 10 && plan.Rams <= 2 && plan.Galleys <= 3, "敌军兵力被安全钳位在平衡上限内");

        var (afterRaid, raidSummary) = PolisEnemyCommanderService.ExecuteTacticalPlan(doc, plan);
        AssertTrue(afterRaid.ActiveSiege is { Resolved: false }, "AI 指挥官方案真实触发陆地攻城战");
        AssertTrue(afterRaid.Fleet.Any(s => s.Side == "pirate"), "AI 指挥官方案真实派出爱琴海海盗船队");
        AssertTrue(!string.IsNullOrWhiteSpace(raidSummary), "敌情播报非空");

        // 2. 雅典娜战略顾问 + 政策民意预演（真实仓储/人口/缺口入模 + 零工作区/辩论污染）
        var econ = LogisticsAndLaborEngine.Summarize(doc.Map);
        var briefing = PolisAdvisorService.BuildLiveV2Briefing(doc);
        AssertTrue(briefing.Contains($"{econ.StorageUsed}/{econ.StorageCapacity}", StringComparison.Ordinal), "简报包含真实物理仓容");
        AssertTrue(briefing.Contains("6/6", StringComparison.Ordinal) && briefing.Contains("未修城墙缺口 3 处", StringComparison.Ordinal),
            "简报准确反映幸存人口与 3 处洪水缺口");
        var advicePrompt = PolisAdvisorService.BuildStrategicAdvicePrompt(doc, "雅典娜", Array.Empty<PolisTalkTurn>(), "接下来先修城墙还是先扩粮仓？", "zh-CN");
        AssertTrue(!advicePrompt.System.Contains("辩论", StringComparison.Ordinal) && !advicePrompt.System.Contains("工作区", StringComparison.Ordinal),
            "战略顾问提示词严禁含旧辩论或工作区污染词");

        var policy = PolisPolicyCatalog.Find("debt_amnesty_law")!;
        var previewPrompt = PolisAdvisorService.BuildPolicyPreviewPrompt(doc, policy, "zh-CN");
        AssertTrue(previewPrompt.Messages[0].Text.Contains("解负安民法", StringComparison.Ordinal), "政策预演包含目标法典");
        var preview = PolisAdvisorService.ParsePolicyPreview(
            """{"forecast":"农夫欢呼雀跃，但商人工会与长老会在街巷强烈反对。","petitions":["阿历克：终于能喘口气修屋子了！","尼基亚：这叫我们商铺怎么收账？"]}""",
            policy);
        AssertEqual(2, preview.Petitions.Count, "政策预演解析出 2 条具名市民陈情");

        // 3. 动态外交与危机导演 + V2 活体市民心智 + 史诗战报 & 编年史
        var crisisPrompt = PolisStoryAndChronicleService.BuildV2CrisisPrompt(doc, "zh-CN");
        AssertTrue(!crisisPrompt.System.Contains("辩论", StringComparison.Ordinal) && crisisPrompt.System.Contains("洪灾", StringComparison.Ordinal),
            "危机导演紧扣灾后实情且无辩论残留");
        var crisisJson = """{"category":"crisis","title":"提洛岛难民求庇","summary":"一艘载着四名受灾农夫的渔船靠岸请求安顿。","options":[{"id":"o1","label":"拨粮收留","outcome":"城邦人丁兴旺，民心大涨。","silver":-10,"food":-15,"timber":0,"stone":0,"morale":8,"renown":4,"rumor":"执政官仁厚收留了外乡灾民"},{"id":"o2","label":"赠予干粮婉拒","outcome":"保住了有限房源，但百姓颇感惋惜。","silver":0,"food":-5,"timber":0,"stone":0,"morale":-3,"renown":0,"rumor":"港口外乡灾民被迫扬帆离去"}]}""";
        var parsedCrisis = PolisStoryAndChronicleService.ParseV2Crisis(crisisJson, doc.Day, doc.Map.LivingCitizens.Select(c => c.Id).ToHashSet(StringComparer.Ordinal));
        AssertTrue(parsedCrisis != null && parsedCrisis.Options.Count == 2, "动态危机事件 JSON 解析成功");

        var firstCit = doc.Map.LivingCitizens[0];
        var mindPrompt = PolisStoryAndChronicleService.BuildLivingCitizenMindPrompt(doc, doc.Map.LivingCitizens, "zh-CN");
        AssertTrue(mindPrompt.Messages[0].Text.Contains(firstCit.Name, StringComparison.Ordinal), "活体市民心智提示词含真实 <=4 字居民名");
        var mindActions = PolisStoryAndChronicleService.ParseLivingCitizenMind(
            $$"""{"actions":[{"id":"{{firstCit.Id}}","goal":"douse_fire","mood":"worried","thought":"快提水去救老酒馆！"},{"id":"fake_id","goal":"work","mood":"steady","thought":"忽略"}]}""",
            doc.Map.LivingCitizens.Select(c => c.Id).ToHashSet(StringComparer.Ordinal));
        AssertEqual(1, mindActions.Count, "仅保留有效活体市民 ID 的心智行动");
        AssertEqual("douse_fire", mindActions[0].Goal, "救火目标解析正确");

        var reportPrompt = PolisStoryAndChronicleService.BuildBattleReportPrompt(afterRaid, afterRaid.ActiveSiege! with { Resolved = true, Phase = "victory" }, "zh-CN");
        var chronPrompt = PolisStoryAndChronicleService.BuildV2ChroniclePrompt(doc, "zh-CN");
        AssertTrue(reportPrompt.Messages[0].Text.Contains("守城大捷", StringComparison.Ordinal), "战报提示词反映真实胜负");
        AssertTrue(chronPrompt.System.Contains("大洪水", StringComparison.Ordinal) && !chronPrompt.System.Contains("辩论", StringComparison.Ordinal),
            "V2 编年史串联洪灾重建起点且无辩论词");

        return Task.CompletedTask;
    }

    public static Task TestPolisV2Round2ProductionDeductionAndDescriptionsAsync()
    {
        // 1. 建筑说明简洁明了，不包含画蛇添足的「无需邻近/无需紧贴/不受距离限制/不必靠近/无辩论台」负向措辞
        string[] bannedPhrases = { "无需邻近", "无需紧贴", "不受距离限制", "不必靠近", "无辩论台" };
        foreach (var spec in PolisBuildingCatalog.All)
        {
            foreach (var phrase in bannedPhrases)
                AssertFalse(spec.ZhDesc.Contains(phrase, StringComparison.Ordinal), $"建筑「{spec.ZhName}」说明不应含画蛇添足措辞「{phrase}」：{spec.ZhDesc}");
        }

        var doc = PolisSaveDocument.CreateNew("r2-slot", "科林斯", seed: 707, now: DateTimeOffset.UtcNow);
        var lumberSpec = PolisBuildingCatalog.SpecOf(PolisBuildingType.LumberCamp);

        // 2. 新建建筑时顶部资源栏（doc.Resources）立即实时扣减，而 TotalStored 严格守恒
        var hudTimberBefore = doc.Resources.Timber;
        var hudSilverBefore = doc.Resources.Silver;
        var totalTimberBefore = doc.Map.TotalStored(PolisResourceType.Timber);

        var buildRes = PolisMapMutations.PlaceBuilding(doc, PolisBuildingType.LumberCamp, -8, -32, 0);
        AssertTrue(buildRes.Ok, $"建造伐木营成功：{buildRes.Message}");
        doc = buildRes.Doc;
        var lumberId = doc.Map.Buildings.Last().Id;

        AssertEqual(hudTimberBefore - lumberSpec.TimberCost, doc.Resources.Timber, "建造动工后顶部资源栏木材必须实时减扣");
        AssertEqual(hudSilverBefore - lumberSpec.SilverCost, doc.Resources.Silver, "建造动工后顶部资源栏银币必须实时减扣");
        AssertEqual(totalTimberBefore, doc.Map.TotalStored(PolisResourceType.Timber), "建筑备料仍在工地，全城物理守恒总量不变");

        // 推进竣工
        for (var i = 0; i < 40 && doc.Map.Buildings.First(b => b.Id == lumberId).Condition == PolisBuildingCondition.Construction; i++)
            doc = PolisWorldSimulation.AdvanceTime(doc, realSeconds: 5, timeScale: 4.0).Doc;
        AssertEqual(PolisBuildingCondition.Standing, doc.Map.Buildings.First(b => b.Id == lumberId).Condition, "伐木营竣工启用");

        // 3. 升级建筑时顶部资源栏（doc.Resources）必须立即实时扣减升级花费！
        var upCost = lumberSpec.UpgradeCostDict(1);
        var hudTimberPreUp = doc.Resources.Timber;
        var hudStonePreUp = doc.Resources.Stone;
        var hudSilverPreUp = doc.Resources.Silver;
        var totalTimberPreUp = doc.Map.TotalStored(PolisResourceType.Timber);

        var upRes = PolisMapMutations.StartUpgrade(doc, lumberId);
        AssertTrue(upRes.Ok, $"发起伐木营升级至 Lv.2 应成功：{upRes.Message}");
        doc = upRes.Doc;

        AssertEqual(hudTimberPreUp - upCost.GetValueOrDefault(PolisResourceType.Timber, 0), doc.Resources.Timber, "点击升级后顶部资源栏木材必须实时扣减");
        AssertEqual(hudStonePreUp - upCost.GetValueOrDefault(PolisResourceType.Stone, 0), doc.Resources.Stone, "点击升级后顶部资源栏石料必须实时扣减");
        AssertEqual(hudSilverPreUp - upCost.GetValueOrDefault(PolisResourceType.Silver, 0), doc.Resources.Silver, "点击升级后顶部资源栏银币必须实时扣减");
        AssertEqual(totalTimberPreUp, doc.Map.TotalStored(PolisResourceType.Timber), "升级备料转入工地期间物理账本总量保持守恒");

        // 4. 实时连续采集增长（非跨天短时间内即看到增长）+ 每次升级采集速度显著提升（Lv.3 > Lv.2 > Lv.1）
        static int MeasureSubDayTimberOutput(PolisSaveDocument baseDoc, string bldId, int level, double hours)
        {
            var blds = baseDoc.Map.Buildings.Select(b =>
                b.Id == bldId
                    ? b with { Condition = PolisBuildingCondition.Standing, Level = level, TargetLevel = level, BuildProgress = 1.0, Health = 100, DeliveredMaterials = null, Storage = new Dictionary<PolisResourceType, int>() }
                    : b).ToList();
            var testDoc = baseDoc with { HourOfDay = 8.0, Map = baseDoc.Map with { Buildings = blds } };
            var notices = new List<string>();
            var before = ResourceLedger.SnapshotTotals(testDoc.Map);
            var (afterDoc, netDelta, _) = LogisticsAndLaborEngine.StepSimulation(testDoc, deltaHours: hours, dayRolled: false, notices, prevHourOfDay: 8.0);
            var after = ResourceLedger.SnapshotTotals(afterDoc.Map);
            AssertTrue(ResourceLedger.VerifyConservation(before, after, netDelta, out var err), err ?? "短时实时产出守恒通过");
            return netDelta.GetValueOrDefault(PolisResourceType.Timber, 0);
        }

        var lv1Gain = MeasureSubDayTimberOutput(doc, lumberId, level: 1, hours: 3.0);
        var lv2Gain = MeasureSubDayTimberOutput(doc, lumberId, level: 2, hours: 3.0);
        var lv3Gain = MeasureSubDayTimberOutput(doc, lumberId, level: 3, hours: 3.0);

        AssertTrue(lv1Gain >= 3, $"Lv.1 伐木营在日内仅推进 3 游戏小时就应明显产出木材（实际 +{lv1Gain}）");
        AssertTrue(lv2Gain > lv1Gain, $"升级至 Lv.2 后采集速率必须明显高于 Lv.1（Lv.2=+{lv2Gain} vs Lv.1=+{lv1Gain}）");
        AssertTrue(lv3Gain > lv2Gain, $"升级至 Lv.3 后采集速率必须明显高于 Lv.2（Lv.3=+{lv3Gain} vs Lv.2=+{lv2Gain}）");
        return Task.CompletedTask;
    }
}
