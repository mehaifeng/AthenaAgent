using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Athena.UI.Services.GameMode;

/// <summary>政策颁布前的民意预演与市民陈情摘要。</summary>
public sealed record PolisPolicyPreviewResult(
    string PolicyId,
    string Forecast,
    IReadOnlyList<string> Petitions);

/// <summary>
/// 智能中枢 ②（雅典娜战略顾问，Narrative 层）与 ③（政策民意预演与陈情，Fast 层）。
/// 直接读取 V2 实体仓库库存、满仓停产、住房与人力缺口、城墙缺口、火警与海陆战况，
/// 用清晰易懂的大白话为玩家提供有据可查的建城与治理建议。
/// </summary>
public static class PolisAdvisorService
{
    public static string BuildLiveV2Briefing(PolisSaveDocument doc)
    {
        var map = doc.Map;
        var econ = LogisticsAndLaborEngine.Summarize(map);
        var order = DomesticOrderEngine.Evaluate(doc);
        var food = map.TotalStored(PolisResourceType.Food);
        var timber = map.TotalStored(PolisResourceType.Timber);
        var stone = map.TotalStored(PolisResourceType.Stone);
        var metal = map.TotalStored(PolisResourceType.Metal);
        var silver = map.TotalStored(PolisResourceType.Silver);
        var breaches = map.Walls.Count(w => w.Condition == PolisWallCondition.Breached);
        var puddles = map.FloodPuddles.Count(p => p.WaterLevel > 0.05);
        var ruins = map.Buildings.Count(b => b.Condition == PolisBuildingCondition.Ruin);
        var burned = map.Buildings.Count(b => b.Condition == PolisBuildingCondition.Burned);
        var polisShips = doc.Fleet.Count(s => string.Equals(s.Side, "polis", StringComparison.OrdinalIgnoreCase));
        var pirateShips = doc.Fleet.Count(s => string.Equals(s.Side, "pirate", StringComparison.OrdinalIgnoreCase));
        var activePolicies = doc.ActiveDecrees
            .Select(id => PolisPolicyCatalog.Find(id)?.ZhTitle ?? id)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"【城邦实况简报 · {doc.CityName} 第 {doc.Day} 日】");
        sb.AppendLine($"实体仓储：粮食 {food}、木材 {timber}、石料 {stone}、金属 {metal}、银币 {silver}；全城总仓容 {econ.StorageUsed}/{econ.StorageCapacity}"
            + (econ.PausedFullBuildings > 0 ? $"（注意：已有 {econ.PausedFullBuildings} 处产区因仓库装满暂停产出）" : string.Empty));
        sb.AppendLine($"人口与人力：实住居民 {econ.Population}/{econ.HousingCapacity} 人，在岗 {econ.EmployedWorkers}/{econ.TotalWorkerSlots} 岗位，闲置劳力 {econ.IdleLaborers} 人。");
        sb.AppendLine($"灾后环境与城防：未修城墙缺口 {breaches} 处，未排积水 {puddles} 处，可拆废墟 {ruins} 处，焦骸建筑 {burned} 处，综合城防 {doc.Resources.Defense}。");
        sb.AppendLine($"海陆军情：己方三列桨战舰 {polisShips} 艘，敌方海盗船 {pirateShips} 艘"
            + (doc.ActiveSiege is { Resolved: false } s ? $"；正在经历陆地攻城战「{s.Title}」（阶段：{s.Phase}）" : "；当前无陆地攻城战") + "。");
        var orderSummary = order.ActiveFireCount > 0
            ? $"起火 {order.ActiveFireCount} 处"
            : order.ActiveRiotCount > 0 ? $"街巷骚乱 {order.ActiveRiotCount} 起"
            : order.UnrestRisk > 0.45 ? "民心浮躁，有骚乱隐患" : "街巷安稳";
        sb.AppendLine($"政务与治安：政治点数 {doc.PoliticalPower}，民心 {doc.Resources.Morale}，已颁布政策：{(activePolicies.Count > 0 ? string.Join("、", activePolicies) : "暂无")}；城内治安：{orderSummary}（在押 {order.DetainedCount} 人）。");
        return sb.ToString().TrimEnd();
    }

    public static PolisTalkPrompt BuildStrategicAdvicePrompt(
        PolisSaveDocument doc,
        string athenaName,
        IReadOnlyList<PolisTalkTurn> history,
        string userQuestion,
        string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var briefing = BuildLiveV2Briefing(doc);
        var system = zh
            ? $"你是古希腊城邦「{doc.CityName}」的守护女神与首席战略顾问{athenaName}。\n\n{briefing}\n\n"
              + "回答原则：\n"
              + "1. 必须紧扣上方真实的粮食、仓容、人口、城墙缺口、治安与海防数字给出可执行建议，绝不编造不存在的数据。\n"
              + "2. 用清晰、温润、一听就懂的中文大白话沟通，不要使用任何程序术语或生硬简称。\n"
              + "3. 每次回答控制在 2 到 4 句话，直接点出眼下最紧迫的 1 至 2 件事和理由。"
            : $"You are {athenaName}, guardian goddess and strategic advisor of {doc.CityName}.\n\n{briefing}\n\nGive concise, actionable strategic advice in 2-4 sentences strictly grounded in the live physical numbers above.";

        var messages = new List<(string Role, string Content)>();
        foreach (var turn in history.TakeLast(4))
        {
            messages.Add(("user", turn.You));
            messages.Add(("assistant", turn.Them));
        }
        messages.Add(("user", userQuestion));
        return new PolisTalkPrompt(system, messages, MaxReplyChars: 420);
    }

    public static PolisTalkPrompt BuildPolicyPreviewPrompt(PolisSaveDocument doc, PolisPolicySpecV2 policy, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var citizens = doc.Map.LivingCitizens.Take(6)
            .Select(c => $"{c.Name}({c.Faction})")
            .ToList();
        var userMsg = $"拟颁布政策：{policy.ZhTitle}（{policy.ZhSummary}；已知取舍：{policy.ZhProsCons}）。在城市民示例：{string.Join("、", citizens)}。";
        var system = zh
            ? $"{BuildLiveV2Briefing(doc)}\n\n你是城邦舆情推演官。请预判若此刻颁布该政策，城中民众会有何真实反应（既说清正面收益也说清谁会不满），并给出 2 条具名市民的简短街头议论（人名必须来自上方列表且不超过 4 字）。"
              + "只输出 JSON：{\"forecast\":\"不超过55字的大白话局势预判\",\"petitions\":[\"市民甲：...\",\"市民乙：...\"]}。"
            : $"{BuildLiveV2Briefing(doc)}\n\nForecast how citizens will react to this policy with pros and cons plus 2 brief citizen petitions. Output ONLY JSON: {{\"forecast\":\"...\",\"petitions\":[\"...\",\"...\"]}}.";
        return new PolisTalkPrompt(system, new[] { ("user", userMsg) }, MaxReplyChars: 480, Raw: true);
    }

    public static PolisPolicyPreviewResult ParsePolicyPreview(string? raw, PolisPolicySpecV2 policy)
    {
        var fallback = new PolisPolicyPreviewResult(
            policy.Id,
            policy.ZhProsCons,
            new[] { $"颁布「{policy.ZhTitle}」后，获益行会将拍手称快，受损阶层则会在街巷议论纷纷。" });

        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _))
            return fallback;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var forecast = PolisTalk.Sanitize(
                root.TryGetProperty("forecast", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null, 80);
            var petitions = new List<string>();
            if (root.TryGetProperty("petitions", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || petitions.Count >= 3) continue;
                    var clean = PolisTalk.Sanitize(item.GetString(), 48);
                    if (!string.IsNullOrEmpty(clean)) petitions.Add(clean);
                }
            }
            return new PolisPolicyPreviewResult(
                policy.Id,
                string.IsNullOrEmpty(forecast) ? fallback.Forecast : forecast,
                petitions.Count > 0 ? petitions : fallback.Petitions);
        }
        catch
        {
            return fallback;
        }
    }
}
