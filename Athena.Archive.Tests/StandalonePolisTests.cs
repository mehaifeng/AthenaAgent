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
                Debates = new[] { new PolisContestRecord("c1", DateTimeOffset.UtcNow, 1, "修筑灯塔", null, 7, 3, "you", "说服力强") }
            };
            await store.SaveSlotAsync(s1, population: 18);

            s2 = s2 with { Resources = s2.Resources with { Silver = 123 } };
            await store.SaveSlotAsync(s2, population: 12);

            var l1 = await store.LoadSlotAsync(s1.SlotId);
            var l2 = await store.LoadSlotAsync(s2.SlotId);
            AssertTrue(l1 != null && l2 != null, "两个存档均可独立读回");
            AssertEqual(999, l1!.Resources.Silver, "槽位 1 银币隔离保存");
            AssertEqual(1, l1.Debates.Count, "槽位 1 辩论记录隔离保存");
            AssertEqual(123, l2!.Resources.Silver, "槽位 2 银币不受槽位 1 影响");
            AssertEqual(0, l2.Debates.Count, "槽位 2 辩论记录不受影响");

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

        // 颁布法令
        var decRes = PolisWorldSimulation.ApplyDecreeResult(doc, "militia_watch", passed: true);
        AssertTrue(decRes.Ok, "颁布城邦民兵联防令成功");
        doc = decRes.Doc;
        AssertTrue(doc.ActiveDecrees.Contains("militia_watch"), "生效法令列表包含 militia_watch");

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
        var peacefulDay2 = doc with { Day = 2, Onboarding = new PolisOnboardingState(true, 4, true), Conflicts = Array.Empty<PolisConflictIncident>(), Resources = doc.Resources with { Morale = 78, Food = 90 } };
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
            Debates = new[] { new PolisContestRecord("c-end", now, 20, "自由宪章", null, 8, 2, "you", "全城拥护") }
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
        AssertTrue(citizens.Count >= 6, $"初始建筑应衍生市民（实际 {citizens.Count} 位）");
        AssertTrue(citizens.All(c => c.Home.StartsWith("b:p_", StringComparison.Ordinal)), "市民住址绑定独立地块，不含任何文件夹路径");
        var uniqueKeys = citizens.Select(c => (c.Female, c.NameIndex, c.NameRound)).Distinct().Count();
        AssertEqual(citizens.Count, uniqueKeys, "全城希腊人名索引唯一");
        var maleNames = "德米特里俄斯|阿里斯通|克里同|斐德若|吕西斯|卡尔米德|欧绪弗洛|美诺|泰阿泰德|色诺芬";
        var femaleNames = "菲莉丝|达芙妮|克莱奥|海伦娜|伊瑞涅|塔伊丝|狄俄提玛|阿斯帕西娅|墨利萨|卡丽丝";
        var resolvedNames = citizens.Select(c => PolisCitizens.NameFor(c, maleNames, femaleNames, "{0}（{1}）")).ToList();
        AssertTrue(resolvedNames.All(n => !n.Contains('|') && !n.Contains('｜') && n.Length <= 12), "竖线分隔的希腊名表必须拆分为单人短名，不得把整张表拼成昵称");
        AssertTrue(resolvedNames.Distinct(StringComparer.Ordinal).Count() >= Math.Min(4, citizens.Count), "不同市民应获得各自独立的希腊名字");

        var guardsBefore = PolisCitizens.DeriveGuards(doc);
        AssertTrue(guardsBefore.Any(g => g.Role == "patrol"), "包含街头巡逻卫兵");
        AssertTrue(guardsBefore.Any(g => g.Role == "wall_archer"), "包含城墙弓箭手");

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
        AssertEqual(33, PolisIntents.TypeNames.Count, "纯游戏意图封闭集合共 33 条");
        var ctx = new PolisIntentContext(
            KnownCitizenIds: new HashSet<string>(StringComparer.Ordinal) { "n:a1", "n:b2" },
            KnownResidentIds: new HashSet<string>(StringComparer.Ordinal) { "herald", "smith" },
            KnownPlotIds: new HashSet<string>(StringComparer.Ordinal) { "p_0_-1", "p_2_1" },
            KnownEventIds: new HashSet<string>(StringComparer.Ordinal) { "ev-1" },
            KnownConflictIds: new HashSet<string>(StringComparer.Ordinal) { "inc-1" });

        foreach (var forbidden in new[] { "approve", "say", "draft", "open-file", "attach-file", "select-island", "select-conversation" })
        {
            var r = PolisIntents.Validate($$"""{"v":1,"type":"{{forbidden}}"}""", ctx);
            AssertFalse(r.Accepted, $"旧工作区/审批意图 {forbidden} 必须被硬拒绝");
        }

        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"clear-ruin","plotId":"p_2_1"}""", ctx).Accepted, "clear-ruin 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"build-plot","plotId":"p_2_1","kind":"tavern"}""", ctx).Accepted, "build-plot 放行");
        AssertFalse(PolisIntents.Validate("""{"v":1,"type":"build-plot","plotId":"p_2_1","kind":"nuclear_plant"}""", ctx).Accepted, "非法建筑类型拒绝");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"athena-chat","text":"雅典娜，今晚城防如何？"}""", ctx).Accepted, "athena-chat 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"resolve-conflict","incidentId":"inc-1","action":"arrest"}""", ctx).Accepted, "resolve-conflict(arrest) 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"trade-ship","action":"sell_crafts"}""", ctx).Accepted, "trade-ship 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"enact-decree","decreeId":"civic_festival"}""", ctx).Accepted, "enact-decree 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"interact-prop","propId":"world:well"}""", ctx).Accepted, "interact-prop 放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"intro-complete"}""", ctx).Accepted, "intro-complete 放行");
        var saveSettings = PolisIntents.Validate("""{"v":1,"type":"save-settings","fastProviderId":"prov-fast","fastModel":"flash-pro","fastMaxConcurrency":14,"narrativeProviderId":"prov-narr","narrativeModel":"story-pro","defaultTimeScale":2}""", ctx);
        AssertTrue(saveSettings.Accepted && saveSettings.Intent?.Settings?.FastMaxConcurrency == 14 && saveSettings.Intent.Settings.DefaultTimeScale == 2.0, "save-settings 校验放行");
        AssertTrue(PolisIntents.Validate("""{"v":1,"type":"open-app-providers"}""", ctx).Accepted, "open-app-providers 放行");
        return Task.CompletedTask;
    }

    public static Task TestPolisTalkAiDirectorAndDebateAsync()
    {
        var doc = PolisSaveDocument.CreateNew("ai-slot", "米利都", seed: 42, now: DateTimeOffset.UtcNow);
        var facts = new PolisWorldFacts(
            doc.CityName, doc.Day, doc.HourOfDay, doc.Season, doc.Weather, 14, doc.Resources,
            doc.Story.Act, new[] { "市集免税令" }, new[] { "麦香面包房", "港口卫戍营" }, new[] { "港口商船即将靠岸" });

        var athenaPrompt = PolisTalk.BuildAthenaChat(facts, "雅典娜", Array.Empty<PolisTalkTurn>(), "我们下一步该先建医馆还是兵营？", "清理废墟", "zh-CN");
        AssertTrue(athenaPrompt.System.Contains("米利都", StringComparison.Ordinal), "雅典娜提示词包含城邦名");
        AssertFalse(athenaPrompt.System.Contains("工作区", StringComparison.Ordinal) || athenaPrompt.System.Contains("文件夹", StringComparison.Ordinal),
            "雅典娜提示词彻底不含工作区/文件夹概念");

        // 监牢囚犯对话提示词：必须明确感知自己正在城邦监牢服刑并穿着囚衣
        var prisoner = new PolisSpeaker("卡尔米德", false, PolisCitizenAge.Adult, PolisTalk.PersonaFor(77, "baker", "zh-CN"), "你平日住在麦香面包房。");
        var prisonMoment = PolisTalk.MomentText(new PolisMoment(14.5, PolisWeather.Clear, "prison", "detained"), "麦香面包房", "zh-CN");
        var prisonCtx = new PolisTalkContext(
            Moment: prisonMoment,
            Detention: "【重要处境】你因当街斗殴被巡逻卫兵逮捕，正身穿粗麻囚衣关押在城北「城邦监牢」的铁栅拘留院内（还剩 2 天刑满获释）。执政官此刻站在铁栅外隔栏与你交谈，你的回答必须清楚自己正在坐牢，不得假装在街上自由活动。");
        var prisonPrompt = PolisTalk.BuildChat(facts, prisoner, prisonCtx, Array.Empty<PolisTalkTurn>(), "在里面反省得怎么样了？", "zh-CN");
        AssertTrue(prisonPrompt.System.Contains("城邦监牢", StringComparison.Ordinal) && prisonPrompt.System.Contains("囚衣", StringComparison.Ordinal),
            "监牢囚犯系统提示词明确告知正在坐牢且穿着囚衣");
        AssertTrue(PolisTalk.WhereKeys.Contains("prison") && PolisTalk.DoingKeys.Contains("detained"),
            "状态白名单包含 prison 与 detained");

        var samplePlans = """{"plans":[{"id":"n:1","goal":"tavern_drink","site":"tavern","mood":"joyful","line":"今晚去酒馆喝一杯！"}]}""";
        var parsedPlans = PolisAiDirector.ParseNpcBatchPlans(samplePlans, new HashSet<string>(StringComparer.Ordinal) { "n:1" });
        AssertEqual(1, parsedPlans.Count, "批量 NPC 计划解析 1 条");
        AssertEqual("tavern", parsedPlans[0].TargetSite, "目的地解析正确");
        AssertEqual("tavern_drink", parsedPlans[0].Goal, "行为意图解析正确");

        var verdict = PolisDebate.InterpretVerdict("""{"votes_for_you":7,"reason":"正方论据切中民生。"}""", "平局");
        AssertTrue(verdict.Winner == "you" && verdict.VotesForYou == 7 && verdict.VotesForAthena == 3, "7:3 判正方胜");
        var tie = PolisDebate.InterpretVerdict("""{"votes_for_you":5,"reason":"势均力敌。"}""", "平局");
        AssertTrue(tie.Winner == "tie", "5:5 判平局");

        // 辩论单轮教学与三轮正式状态流转（确保 SubmitAthena 确定性推进至 WaitingForYou 或 WaitingForJury）
        var d1 = PolisDebate.Start("d-onboard", "修筑灯塔", null, totalRounds: 1);
        d1 = PolisDebate.SubmitYou(d1, "灯塔护航商船");
        d1 = PolisDebate.SubmitAthena(d1, "维护成本不低");
        AssertEqual(PolisDebatePhase.WaitingForJury, d1.Phase, "单轮教学辩论在雅典娜反驳后立即进入陪审团裁决");
        d1 = PolisDebate.SubmitVerdict(d1, verdict);
        AssertEqual(PolisDebatePhase.Finished, d1.Phase, "裁决后辩论正常完结");

        var d3 = PolisDebate.Start("d-formal", "扩建港口", null, totalRounds: 3);
        d3 = PolisDebate.SubmitYou(d3, "第一轮论点");
        d3 = PolisDebate.SubmitAthena(d3, "第一轮反驳");
        AssertEqual(PolisDebatePhase.WaitingForYou, d3.Phase, "三轮正式辩论第一轮后解锁玩家下一轮输入");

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
}
