using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Athena.UI.Services.GameMode;

/// <summary>V2 活体市民心智规划结果（驱动真实搬运/施工/救火/酒馆/祈福/抗议等 3D 行为并写入个人记忆）。</summary>
public sealed record PolisLivingMindAction(
    string CitizenId,
    string Goal,     // work | haul | build | douse_fire | patrol | tavern | pray | protest | gossip
    string Mood,     // hopeful | steady | tired | worried | angry | proud
    string Thought);

/// <summary>
/// 智能中枢 ④（动态外交与灾后危机导演）、⑤（V2 活体市民心智与记忆演化）、⑥（史诗战报与 V2《城邦编年史》）。
/// </summary>
public static class PolisStoryAndChronicleService
{
    private static readonly HashSet<string> ValidMindGoals = new(StringComparer.OrdinalIgnoreCase)
    {
        "work", "haul", "build", "douse_fire", "patrol", "tavern", "pray", "protest", "gossip"
    };

    /// <summary>智能中枢 ④：基于城邦真实灾情、仓容、城墙缺口与海防状态生成动态危机或邻邦外交事件。</summary>
    public static PolisTalkPrompt BuildV2CrisisPrompt(PolisSaveDocument doc, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var briefing = PolisAdvisorService.BuildLiveV2Briefing(doc);
        var names = string.Join("、", doc.Map.LivingCitizens.Take(6).Select(c => $"{c.Name}(id={c.Id})"));
        var system = zh
            ? $"{briefing}\n\n在城幸存市民：{names}\n"
              + "你是古希腊城邦动态外交与危机导演。结合当前真实的洪灾重建、仓库存粮、城墙缺口或爱琴海贸易处境，"
              + "设计 1 个生动可玩的城邦抉择事件（如邻邦使节通商/索贡、受灾流民乘船求庇、粮仓防潮危机、海盗赎金通牒）。"
              + "必须用大白话写清处境与 2 到 3 个各有利弊的选项（银币 -50..+60，粮食 -30..+40，木材/石料 -20..+25，民心 -12..+12，声望 -6..+12）。"
              + "只输出一个 JSON 对象："
              + "{\"category\":\"crisis|trade|petition\",\"title\":\"不超过14字标题\",\"summary\":\"不超过90字大白话案情\",\"citizenId\":\"可选市民id\",\"options\":[{\"id\":\"o1\",\"label\":\"不超过16字选项\",\"outcome\":\"不超过50字结果\",\"silver\":0,\"food\":0,\"timber\":0,\"stone\":0,\"morale\":4,\"renown\":2,\"rumor\":\"不超过26字街巷传闻\"}]}。"
            : $"{briefing}\n\nCreate ONE grounded polis diplomacy or crisis event with 2-3 balanced options. Output ONLY one JSON object.";

        return new PolisTalkPrompt(system, new[] { ("user", zh ? "请生成一件紧扣当下局势的城邦外交或危机事件。" : "Generate a grounded crisis event.") }, MaxReplyChars: 1200, Raw: true);
    }

    public static PolisWorldEvent? ParseV2Crisis(string? raw, int day, IReadOnlySet<string> validCitizenIds)
        => PolisAiDirector.ParseDirectorEvent(raw, day, validCitizenIds);

    /// <summary>智能中枢 ⑤：为 V2 活体居民并发规划真实意图与个人记忆。</summary>
    public static PolisTalkPrompt BuildLivingCitizenMindPrompt(PolisSaveDocument doc, IReadOnlyList<PolisLivingCitizen> batch, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var sb = new StringBuilder();
        foreach (var c in batch)
        {
            var lastMem = c.Memories is { Count: > 0 } ? c.Memories[^1] : "刚从洪灾中幸存下来";
            sb.AppendLine($"- id={c.Id}, 姓名={c.Name}, 岗位={c.Role}, 所属阶层={c.Faction}, 情绪={c.Mood}, 近况={lastMem}");
        }

        var system = zh
            ? $"{PolisAdvisorService.BuildLiveV2Briefing(doc)}\n\n"
              + "你是城邦活体居民心智引擎。请根据每位居民的岗位、阶层、城中起火/缺口/政策与民心状况，为下面每位居民安排下一步真实行动与一句自然心声。"
              + "goal 只能取：work, haul, build, douse_fire, patrol, tavern, pray, protest, gossip。"
              + "mood 只能取：hopeful, steady, tired, worried, angry, proud。"
              + "只输出一个 JSON 对象：{\"actions\":[{\"id\":\"...\",\"goal\":\"...\",\"mood\":\"...\",\"thought\":\"不超过22字的大白话心声\"}]}。"
            : $"{PolisAdvisorService.BuildLiveV2Briefing(doc)}\n\nAssign next autonomous goal, mood, and brief thought for each living citizen. Output ONLY JSON.";

        return new PolisTalkPrompt(system, new[] { ("user", sb.ToString()) }, MaxReplyChars: 900, Raw: true);
    }

    public static IReadOnlyList<PolisLivingMindAction> ParseLivingCitizenMind(string? raw, IReadOnlySet<string> validIds)
    {
        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _))
            return Array.Empty<PolisLivingMindAction>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("actions", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<PolisLivingMindAction>();

            var list = new List<PolisLivingMindAction>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = GetStr(item, "id");
                if (string.IsNullOrEmpty(id) || !validIds.Contains(id)) continue;
                var goal = GetStr(item, "goal");
                if (string.IsNullOrEmpty(goal) || !ValidMindGoals.Contains(goal)) goal = "work";
                var mood = GetStr(item, "mood") ?? "steady";
                var thought = PolisTalk.Sanitize(GetStr(item, "thought"), 32) ?? "先把眼前的活干好。";
                list.Add(new PolisLivingMindAction(id, goal.ToLowerInvariant(), mood.ToLowerInvariant(), thought));
            }
            return list;
        }
        catch
        {
            return Array.Empty<PolisLivingMindAction>();
        }
    }

    /// <summary>智能中枢 ⑥A：海陆大战结算后由 Narrative 层撰写简短生动的史诗战报。</summary>
    public static PolisTalkPrompt BuildBattleReportPrompt(PolisSaveDocument doc, PolisSiegeBattle battle, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var won = string.Equals(battle.Phase, "victory", StringComparison.OrdinalIgnoreCase);
        var outcome = won ? "守城大捷" : "城防受创";
        var summary = $"战事：{battle.Title}；结果：{outcome}；城墙留存缺口：{doc.Map.Walls.Count(w => w.Condition == PolisWallCondition.Breached)} 处；在役三列桨战舰：{doc.Fleet.Count(s => s.Side == "polis")} 艘。";
        var system = zh
            ? $"你是古希腊城邦「{doc.CityName}」的随军史官。请把刚结束的这场城防战写成 2 句铿锵有力、通俗易懂的战报快讯（不超过 90 字），提及城墙守军与居民的真实付出。"
            : $"You are the military chronicler of {doc.CityName}. Write a vivid 2-sentence battle dispatch (<= 60 words) for the concluded siege.";
        return new PolisTalkPrompt(system, new[] { ("user", summary) }, MaxReplyChars: 240);
    }

    /// <summary>智能中枢 ⑥B：V2《城邦编年史》——串联大洪水开局、重建建筑、所颁政策与海陆战役。</summary>
    public static PolisTalkPrompt BuildV2ChroniclePrompt(PolisSaveDocument doc, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var standingBuildings = doc.Map.Buildings
            .Where(b => b.Condition == PolisBuildingCondition.Standing)
            .Select(b => $"{b.CustomName ?? PolisBuildingCatalog.SpecOf(b.Type).ZhName}(Lv.{b.Level})")
            .Take(14)
            .ToList();
        var entries = string.Join("\n", doc.Story.Entries.TakeLast(12).Select(e => $"- 第{e.Day}日 {e.Title}：{e.Detail}"));
        var userMsg = $"{PolisAdvisorService.BuildLiveV2Briefing(doc)}\n已建成地标与建筑：{(standingBuildings.Count > 0 ? string.Join("、", standingBuildings) : "仍在艰苦重建")}\n大事记：\n{(string.IsNullOrEmpty(entries) ? "- 洪水退去后从两间幸存民宅艰难起步" : entries)}";

        var system = zh
            ? $"你是爱琴海史官，正在为「{doc.CityName}」执笔《城邦编年史》。"
              + "请写 3 段优美凝练、人人读得懂的中文史诗散文（总字数约 260–380 字）："
              + "第一段写大洪水退去后仅凭两间幸存民宅与六位幸存者白手起家；"
              + "第二段写仓储、民居、城墙修复与所颁政令引发的民心起伏；"
              + "第三段写守军与舰队护城迎敌以及雅典娜对这座新城邦的寄语。严禁出现任何现代技术词或游戏界面词。"
            : $"Write a 3-paragraph Hellenic chronicle (~220 words) tracing {doc.CityName} from its flooded two-cottage survival start through rebuilding, policies, and defense.";
        return new PolisTalkPrompt(system, new[] { ("user", userMsg) }, MaxReplyChars: 1100);
    }

    private static string? GetStr(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
