using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Athena.UI.Services.GameMode;

/// <summary>AI 敌军战术指挥官制定的结构化进攻方案（经严格实体 ID 校验后直接驱动海陆战争引擎）。</summary>
public sealed record PolisEnemyTacticalPlan(
    string AttackMode,       // "land" | "naval" | "combined"
    string Title,
    string? TargetWallId,
    int Raiders,
    int Archers,
    int Rams,
    int Arsonists,
    int Galleys,
    int Transports,
    string TacticalBrief);

/// <summary>
/// 智能中枢 ①：AI 敌军战术指挥官（Fast 层）。
/// 读取城邦真实城墙缺口、箭塔等级、海军船坞与爱琴海舰队强弱，自主决定：
/// 陆地强攻薄弱城段、海上掠夺港湾、或海陆夹击，并以自然中文播报敌情研判。
/// </summary>
public static class PolisEnemyCommanderService
{
    public static PolisTalkPrompt BuildTacticalPlanPrompt(PolisSaveDocument doc, string difficulty, string language)
    {
        var zh = PolisTalk.IsChinese(language);
        var map = doc.Map;
        var breaches = map.Walls.Where(w => w.Condition == PolisWallCondition.Breached).ToList();
        var towersLv2 = map.Walls.Count(w => w.Type == PolisBuildingType.WatchTower && w.Level >= 2 && w.Condition != PolisWallCondition.Breached);
        var polisShips = doc.Fleet.Count(s => string.Equals(s.Side, "polis", StringComparison.OrdinalIgnoreCase));
        var hasShipyard = map.Buildings.Any(b => b.Type == PolisBuildingType.Shipyard && b.IsOperational);
        var hasLighthouse = map.Buildings.Any(b => b.Type == PolisBuildingType.Lighthouse && b.IsOperational);
        var wallIds = map.Walls
            .Where(w => w.Type is PolisBuildingType.WallSegment or PolisBuildingType.WallGate)
            .Select(w => $"{w.Id}({w.Condition},耐久{w.Health})")
            .Take(10);

        var sb = new StringBuilder();
        sb.AppendLine($"城邦：{doc.CityName}，第 {doc.Day} 日，难度={difficulty}");
        sb.AppendLine($"城墙缺口数={breaches.Count}，二级以上箭塔={towersLv2}，可选主攻墙段：{string.Join("、", wallIds)}");
        sb.AppendLine($"己方在役三列桨战舰={polisShips}，海军船坞={(hasShipyard ? "已建成" : "无")}，灯塔={(hasLighthouse ? "已建成" : "无")}");
        sb.AppendLine($"城内仓库存粮={map.TotalStored(PolisResourceType.Food)}，存木={map.TotalStored(PolisResourceType.Timber)}，城防={doc.Resources.Defense}");

        var system = zh
            ? "你是爱琴海敌对城邦与海盗联军的战术指挥官。请根据侦察到的城墙缺口、箭塔布防、海岸舰队强弱，为本次袭扰制定真实可执行的作战方案。"
              + "若城墙存在未修缺口，优先考虑陆路从缺口突击；若海岸无战舰防卫，可派海盗船队或海陆夹击。"
              + "attackMode 只能取 land、naval、combined；targetWallId 必须从上方列出的墙段 ID 中挑选或留空；"
              + "兵力保持合理规模（raiders 2..10，archers 1..5，rams 0..2，arsonists 0..3，galleys 0..3，transports 0..2）。"
              + "只输出一个 JSON 对象，不要附加解释："
              + "{\"attackMode\":\"land|naval|combined\",\"title\":\"不超过14字的战事标题\",\"targetWallId\":\"墙段ID或空\",\"raiders\":4,\"archers\":2,\"rams\":1,\"arsonists\":1,\"galleys\":0,\"transports\":0,\"tacticalBrief\":\"不超过42字的大白话敌情简报\"}。"
            : "You are the tactical enemy commander raiding this Greek polis. Inspect wall breaches, towers, and naval defenses to choose attackMode (land|naval|combined), a valid targetWallId from the list, bounded unit counts, and a concise tacticalBrief. Output ONLY one JSON object.";

        return new PolisTalkPrompt(system, new[] { ("user", sb.ToString()) }, MaxReplyChars: 600, Raw: true);
    }

    public static PolisEnemyTacticalPlan ParseTacticalPlan(string? raw, PolisWorldMapV2 map, string difficulty, int day)
    {
        var fallback = ComputeFallbackPlan(map, difficulty, day);
        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _))
            return fallback;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var mode = GetStr(root, "attackMode")?.ToLowerInvariant();
            if (mode is not ("land" or "naval" or "combined"))
                mode = fallback.AttackMode;

            var validWallIds = map.Walls.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
            var targetWallId = GetStr(root, "targetWallId");
            if (string.IsNullOrWhiteSpace(targetWallId) || !validWallIds.Contains(targetWallId))
                targetWallId = fallback.TargetWallId;

            var scale = difficulty == "siege" ? 1.25 : difficulty == "gentle" ? 0.75 : 1.0;
            int ScaleCount(string key, int min, int max, int def)
            {
                var v = root.TryGetProperty(key, out var p) && p.TryGetInt32(out var n) ? n : def;
                return Math.Clamp((int)Math.Round(v * scale), min, max);
            }

            var raiders = mode == "naval" ? 0 : ScaleCount("raiders", 2, 10, fallback.Raiders);
            var archers = mode == "naval" ? 0 : ScaleCount("archers", 1, 5, fallback.Archers);
            var rams = mode == "naval" ? 0 : ScaleCount("rams", 0, 2, fallback.Rams);
            var arsonists = mode == "naval" ? 0 : ScaleCount("arsonists", 0, 3, fallback.Arsonists);
            var galleys = mode == "land" ? 0 : ScaleCount("galleys", 1, 3, Math.Max(1, fallback.Galleys));
            var transports = mode == "land" ? 0 : ScaleCount("transports", 0, 2, fallback.Transports);

            var title = PolisTalk.Sanitize(GetStr(root, "title"), 20);
            if (string.IsNullOrEmpty(title)) title = fallback.Title;
            var brief = PolisTalk.Sanitize(GetStr(root, "tacticalBrief"), 60);
            if (string.IsNullOrEmpty(brief)) brief = fallback.TacticalBrief;

            return new PolisEnemyTacticalPlan(mode, title, targetWallId, raiders, archers, rams, arsonists, galleys, transports, brief);
        }
        catch
        {
            return fallback;
        }
    }

    public static PolisEnemyTacticalPlan ComputeFallbackPlan(PolisWorldMapV2 map, string difficulty, int day)
    {
        var breach = map.Walls.FirstOrDefault(w => w.Condition == PolisWallCondition.Breached);
        var gate = map.Walls.FirstOrDefault(w => w.Type == PolisBuildingType.WallGate);
        var targetId = breach?.Id ?? gate?.Id ?? map.Walls.FirstOrDefault()?.Id;
        var diffBoost = difficulty == "siege" ? 2 : difficulty == "gentle" ? -1 : 0;

        if (breach != null)
        {
            return new PolisEnemyTacticalPlan(
                AttackMode: "land",
                Title: "城墙缺口突袭",
                TargetWallId: targetId,
                Raiders: Math.Max(3, 4 + diffBoost + Math.Min(3, day / 5)),
                Archers: Math.Max(1, 2 + Math.Max(0, diffBoost)),
                Rams: 1,
                Arsonists: 1,
                Galleys: 0,
                Transports: 0,
                TacticalBrief: "敌军侦知城墙仍有未修缺口，正集结攻城锤与纵火兵直扑破口。");
        }

        return new PolisEnemyTacticalPlan(
            AttackMode: day % 2 == 0 ? "naval" : "combined",
            Title: "爱琴海盗突袭",
            TargetWallId: targetId,
            Raiders: Math.Max(2, 3 + diffBoost),
            Archers: 2,
            Rams: 1,
            Arsonists: 1,
            Galleys: Math.Max(1, 2 + Math.Max(0, diffBoost)),
            Transports: 1,
            TacticalBrief: "海盗黑帆战船逼近南部海湾，企图夺取制海权并抢滩袭城。");
    }

    /// <summary>将校验通过的敌军战术方案真实落地到海陆战争引擎。</summary>
    public static (PolisSaveDocument Doc, string Summary) ExecuteTacticalPlan(PolisSaveDocument doc, PolisEnemyTacticalPlan plan)
    {
        var cur = doc;
        var notes = new List<string>();

        if (plan.AttackMode is "land" or "combined" && (cur.ActiveSiege == null || cur.ActiveSiege.Resolved))
        {
            cur = LandCombatEngine.LaunchLandSiege(
                cur,
                preferredWallId: plan.TargetWallId,
                raiders: Math.Max(2, plan.Raiders),
                archers: Math.Max(1, plan.Archers),
                arsonists: plan.Arsonists,
                rams: plan.Rams,
                tacticalNote: plan.TacticalBrief);
            notes.Add($"陆路敌军（{plan.Title}）已逼近城墙！");
        }

        if (plan.AttackMode is "naval" or "combined" && !cur.Fleet.Any(s => string.Equals(s.Side, "pirate", StringComparison.OrdinalIgnoreCase)))
        {
            cur = NavalCombatEngine.LaunchPirateFleet(
                cur,
                galleyCount: Math.Max(1, plan.Galleys),
                transportCount: Math.Max(0, plan.Transports));
            notes.Add($"海盗黑帆舰队（{Math.Max(1, plan.Galleys)} 艘战船）正从南部外海杀来！");
        }

        var summary = notes.Count > 0 ? $"{plan.TacticalBrief} {string.Join(" ", notes)}" : plan.TacticalBrief;
        return (cur, summary);
    }

    private static string? GetStr(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
