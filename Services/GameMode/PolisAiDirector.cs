using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Athena.UI.Services.GameMode;

/// <summary>高并发快模型为单个 NPC 生成的结构化微意图。</summary>
public sealed record PolisNpcIntentPlan(
    string CitizenId,
    string Goal,         // work | tavern_drink | shop_market | pray_temple | gossip | protest | shove_rival | start_brawl | stroll_harbor | watch_odeon
    string TargetSite,   // agora | market | harbor | temple | tavern | odeon | library | fields | pasture | home
    string Mood,         // joyful | calm | worried | angry | tipsy | devout | restless
    string? Line,
    string? TargetCitizenId = null);

/// <summary>
/// 高并发 AI 导演与 NPC 自主决策提示词/解析器（纯函数，严格 JSON 校验，保证 LLM 输出绝不越界破坏模拟）。
/// 彻底打破“AI 只用于单向闲聊”的局限，将高并发快模型用于：
/// 1) 批量并发 NPC 微意图规划（驱动逛酒馆、市集采购、祈福、散播流言、街头推搡与斗殴）；
/// 2) 事实→派系流言演化；
/// 3) AI 叙事导演生成带实体场景线索与多分支处置的动态城邦事件/悬疑小案；
/// 4) 终局强模型撰写的专属《城邦编年史》。
/// </summary>
public static class PolisAiDirector
{
    private static readonly HashSet<string> AllowedGoals = new(StringComparer.OrdinalIgnoreCase)
    {
        "work", "tavern_drink", "shop_market", "pray_temple", "gossip",
        "protest", "shove_rival", "start_brawl", "stroll_harbor", "watch_odeon"
    };

    private static readonly HashSet<string> AllowedSites = new(StringComparer.OrdinalIgnoreCase)
    {
        "agora", "market", "harbor", "temple", "tavern", "odeon", "library", "fields", "pasture", "home"
    };

    public static PolisTalkPrompt BuildNpcBatchPlanPrompt(
        PolisWorldFacts world,
        IReadOnlyList<(string Id, string Name, string Trade, string Temper, int MoraleToYou, string? RivalId, string? RivalName)> batch,
        string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var sb = new StringBuilder();
        foreach (var n in batch)
        {
            sb.Append($"- id={n.Id}, 姓名={n.Name}, 职业={n.Trade}, 脾气={n.Temper}, 对执政官好感={n.MoraleToYou}");
            if (!string.IsNullOrEmpty(n.RivalId)) sb.Append($", 死对头={n.RivalName}({n.RivalId})");
            sb.AppendLine();
        }

        var system = string.Join("\n\n", PolisTalk.WorldText(world, language), zh
            ? "你是城邦市民行为大脑。请根据当下时刻、天气、粮银民心、流言与市民脾气，为下面每位市民决定接下来的自主行动。"
              + "平时城邦秩序安定时，市民以劳作、逛市集、海港散步、酒馆小酌、剧场观戏、神庙祈福或街坊闲聊为主，切勿无故动武；"
              + "仅当城邦民心明显低迷（<55）、深夜醉酒（tipsy）或列表里明确存在死对头且矛盾激化时，才可由极少数脾气暴躁者提议 shove_rival（推搡）或 start_brawl（斗殴）或 protest（广场抗议），且 line 必须点明具体起因。"
              + "goal 只能取：work, tavern_drink, shop_market, pray_temple, gossip, protest, shove_rival, start_brawl, stroll_harbor, watch_odeon。"
              + "site 只能取：agora, market, harbor, temple, tavern, odeon, library, fields, pasture, home。"
              + "mood 只能取：joyful, calm, worried, angry, tipsy, devout, restless。"
              + "只输出恰好一个 JSON 对象，不要其他文字：{\"plans\":[{\"id\":\"...\",\"goal\":\"...\",\"site\":\"...\",\"mood\":\"...\",\"line\":\"不超过20字的心声或喊话\",\"targetId\":\"可选死对头id\"}]}。"
            : "You are the autonomous NPC planner for this Greek polis. During peaceful times citizens focus on daily work, markets, harbor walks, taverns, prayers, and gossip. ONLY when morale is low (<55), late-night tipsy, or bitter rivals listed above cross paths may a hot-tempered citizen propose shove_rival, start_brawl, or protest, and line must explain why. Output ONLY one JSON object: {\"plans\":[{\"id\":\"...\",\"goal\":\"...\",\"site\":\"...\",\"mood\":\"...\",\"line\":\"<=20 words\",\"targetId\":\"optional\"}]}.");

        return new PolisTalkPrompt(system, new[] { ("user", sb.ToString()) }, MaxReplyChars: 1400, Raw: true);
    }

    public static IReadOnlyList<PolisNpcIntentPlan> ParseNpcBatchPlans(string? raw, IReadOnlySet<string> validIds)
    {
        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _))
            return Array.Empty<PolisNpcIntentPlan>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("plans", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<PolisNpcIntentPlan>();
            var list = new List<PolisNpcIntentPlan>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var id = GetStr(el, "id");
                if (string.IsNullOrEmpty(id) || !validIds.Contains(id)) continue;
                var goal = GetStr(el, "goal");
                if (string.IsNullOrEmpty(goal) || !AllowedGoals.Contains(goal)) goal = "work";
                var site = GetStr(el, "site");
                if (string.IsNullOrEmpty(site) || !AllowedSites.Contains(site)) site = "agora";
                var mood = GetStr(el, "mood") ?? "calm";
                var line = PolisTalk.Sanitize(GetStr(el, "line"), 34);
                var targetId = GetStr(el, "targetId");
                if (!string.IsNullOrEmpty(targetId) && !validIds.Contains(targetId)) targetId = null;
                list.Add(new PolisNpcIntentPlan(id, goal.ToLowerInvariant(), site.ToLowerInvariant(), mood.ToLowerInvariant(), line, targetId));
            }
            return list;
        }
        catch { return Array.Empty<PolisNpcIntentPlan>(); }
    }

    public static PolisTalkPrompt BuildRumorMutationPrompt(PolisWorldFacts world, string factTopic, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var system = string.Join("\n\n", PolisTalk.WorldText(world, language), zh
            ? "城邦刚发生了一件事，请生成 1 条街头市井口吻的简短流言（不超过 28 字）和情绪倾向 sentiment（-2 到 +2 整数）。只输出 JSON：{\"text\":\"...\",\"sentiment\":1}。"
            : "A city event just occurred. Generate 1 short street rumour (<= 20 words) and sentiment (-2..+2). Output ONLY JSON: {\"text\":\"...\",\"sentiment\":1}.");
        return new PolisTalkPrompt(system, new[] { ("user", factTopic) }, MaxReplyChars: 300, Raw: true);
    }

    public static (string Text, int Sentiment)? ParseRumorMutation(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var text = PolisTalk.Sanitize(GetStr(doc.RootElement, "text"), 48);
            if (string.IsNullOrEmpty(text)) return null;
            var sent = doc.RootElement.TryGetProperty("sentiment", out var s) && s.TryGetInt32(out var v) ? Math.Clamp(v, -2, 2) : 0;
            return (text, sent);
        }
        catch { return null; }
    }

    public static PolisTalkPrompt BuildDirectorEventPrompt(PolisWorldFacts world, IReadOnlyList<(string Id, string Name, string Trade)> sampleCitizens, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var names = string.Join("、", sampleCitizens.Take(6).Select(c => $"{c.Name}({c.Trade},id={c.Id})"));
        var system = string.Join("\n\n", PolisTalk.WorldText(world, language), zh
            ? $"你是古希腊城邦 AI 叙事导演。结合当前第 {world.Day} 日局势与在场市民（{names}），创作 1 个生动可玩的城邦突发事件（可为市民请愿 petition、失窃/走私悬疑案 mystery、贸易奇遇 trade 或节庆危机 festival）。"
              + "如果是 mystery，请附带 1–2 个可落地在广场/港口/市集附近的实体物证线索（clues，坐标 x 在 -18..18、z 在 -14..14）。"
              + "必须给出 2–3 个有明确取舍的处置选项（options），每项数值变动保持克制（银币 -50..+60，粮食 -30..+40，木材/石材 -20..+25，民心 -12..+12，声望 -6..+12）。"
              + "只输出一个 JSON 对象：{\"category\":\"petition|mystery|trade|festival\",\"title\":\"...\",\"summary\":\"...\",\"citizenId\":\"可选\",\"clues\":[{\"title\":\"...\",\"desc\":\"...\",\"x\":4,\"z\":5}],\"options\":[{\"id\":\"opt1\",\"label\":\"...\",\"outcome\":\"...\",\"silver\":0,\"food\":0,\"timber\":0,\"stone\":0,\"morale\":4,\"renown\":2,\"rumor\":\"...\"}]}。"
            : $"You are the AI Story Director for this polis on Day {world.Day}. Citizens: {names}. Create ONE playable dynamic city event (petition, mystery with 1-2 physical clues in x:-18..18 z:-14..14, trade, or festival) with 2-3 balanced options. Output ONLY one JSON object matching the schema.");
        return new PolisTalkPrompt(system, new[] { ("user", zh ? "请生成今日的城邦动态事件。" : "Generate today's dynamic polis event.") }, MaxReplyChars: 1500, Raw: true);
    }

    public static PolisWorldEvent? ParseDirectorEvent(string? raw, int day, IReadOnlySet<string> validCitizenIds)
    {
        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var title = PolisTalk.Sanitize(GetStr(root, "title"), 32);
            var summary = PolisTalk.Sanitize(GetStr(root, "summary"), 160);
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(summary)) return null;

            var cat = GetStr(root, "category") is "petition" or "mystery" or "trade" or "festival" or "crisis" ? GetStr(root, "category")! : "petition";
            var cid = GetStr(root, "citizenId");
            if (!string.IsNullOrEmpty(cid) && !validCitizenIds.Contains(cid)) cid = null;

            var evId = $"ev_d{day}_{Guid.NewGuid().ToString("N")[..6]}";
            var clues = new List<PolisClue>();
            if (root.TryGetProperty("clues", out var clArr) && clArr.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var cl in clArr.EnumerateArray())
                {
                    if (clues.Count >= 2 || cl.ValueKind != JsonValueKind.Object) continue;
                    var ct = PolisTalk.Sanitize(GetStr(cl, "title"), 24);
                    var cd = PolisTalk.Sanitize(GetStr(cl, "desc"), 90);
                    if (string.IsNullOrEmpty(ct) || string.IsNullOrEmpty(cd)) continue;
                    var x = cl.TryGetProperty("x", out var xe) && xe.TryGetDouble(out var xv) ? Math.Clamp(xv, -18, 18) : 5.5;
                    var z = cl.TryGetProperty("z", out var ze) && ze.TryGetDouble(out var zv) ? Math.Clamp(zv, -12, 12) : 6.0;
                    clues.Add(new PolisClue($"{evId}_c{idx++}", ct, cd, x, z, Found: false));
                }
            }

            var options = new List<PolisEventOption>();
            if (root.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var op in optArr.EnumerateArray())
                {
                    if (options.Count >= 3 || op.ValueKind != JsonValueKind.Object) continue;
                    var lbl = PolisTalk.Sanitize(GetStr(op, "label"), 26);
                    var outc = PolisTalk.Sanitize(GetStr(op, "outcome"), 90);
                    if (string.IsNullOrEmpty(lbl) || string.IsNullOrEmpty(outc)) continue;
                    options.Add(new PolisEventOption(
                        Id: $"o{idx++}",
                        Label: lbl,
                        OutcomeSummary: outc,
                        SilverDelta: ClampInt(op, "silver", -50, 60),
                        FoodDelta: ClampInt(op, "food", -30, 40),
                        TimberDelta: ClampInt(op, "timber", -20, 25),
                        StoneDelta: ClampInt(op, "stone", -20, 25),
                        CraftsDelta: ClampInt(op, "crafts", -12, 18),
                        MoraleDelta: ClampInt(op, "morale", -12, 12),
                        RenownDelta: ClampInt(op, "renown", -6, 12),
                        DefenseDelta: ClampInt(op, "defense", -8, 10),
                        RumorSeed: PolisTalk.Sanitize(GetStr(op, "rumor"), 40)));
                }
            }
            if (options.Count < 2) return null;

            return new PolisWorldEvent(evId, cat, title, summary, day, cid, clues, options);
        }
        catch { return null; }
    }

    public static PolisTalkPrompt BuildChroniclePrompt(PolisSaveDocument doc, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var entries = string.Join("\n", doc.Story.Entries.TakeLast(24).Select(e => $"- 第{e.Day}日（{e.Season}）{e.Title}：{e.Detail}"));
        var debates = string.Join("\n", doc.Debates.TakeLast(8).Select(d => $"- 辩题「{d.Motion}」：{d.VotesForYou}:{d.VotesForAthena}（{d.Winner}）"));
        var system = zh
            ? $"你是古希腊史官兼雅典娜的神殿书记，请为刚刚走过三幕历程的城邦「{doc.CityName}」撰写一篇史诗感与人情味兼备的《城邦编年史》终局铭文（350–500字，分三段：立城之艰、兴邦风云、雅典娜的终局评语）。城邦最终品格：{doc.Story.Ethos}，第 {doc.Day} 日，银币 {doc.Resources.Silver}，民心 {doc.Resources.Morale}/100，声望 {doc.Resources.Renown}，城防 {doc.Resources.Defense}。不要使用 Markdown 标题符号。"
            : $"Write a rich 250-350 word ancient Greek Chronicle summarizing the three-act journey of \"{doc.CityName}\" (Ethos: {doc.Story.Ethos}, Day {doc.Day}, Morale {doc.Resources.Morale}/100, Renown {doc.Resources.Renown}), closing with Athena's personal judgment. Plain prose, no Markdown headers.";
        var user = $"大事记：\n{entries}\n\n公民大会辩论记录：\n{(string.IsNullOrEmpty(debates) ? "无" : debates)}";
        return new PolisTalkPrompt(system, new[] { ("user", user) }, MaxReplyChars: 1400, Raw: true);
    }

    private static string? GetStr(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int ClampInt(JsonElement el, string name, int min, int max)
        => el.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? Math.Clamp(v, min, max) : 0;
}
