using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 无辩论政治点数与民意治理引擎（纯函数）：
/// 颁布政策无需任何辩论，严格受政治点数、仓库实体资源与当前政策槽上限（2→6，由广场与议政厅扩展）制约，
/// 颁布后立即对四大社会阶层与每位活体居民产生有好有坏的真实民意波动。
/// </summary>
public static class PoliticsEngine
{
    public static int ComputeMaxPolicySlots(PolisWorldMapV2 map)
    {
        var slots = 2;
        foreach (var b in map.Buildings.Where(x => x.IsOperational))
        {
            if (b.Type == PolisBuildingType.Agora) slots += 1;
            else if (b.Type == PolisBuildingType.CouncilHall) slots += Math.Clamp(b.Level, 1, 3);
        }
        return Math.Clamp(slots, 2, 6);
    }

    public static int EffectivePoliticalCost(PolisWorldMapV2 map, PolisPolicySpecV2 policy)
    {
        var hasLibrary = map.Buildings.Any(b => b.IsOperational && b.Type == PolisBuildingType.Library);
        return hasLibrary ? Math.Max(4, (int)Math.Round(policy.PoliticalCost * 0.8)) : policy.PoliticalCost;
    }

    /// <summary>无需辩论直接颁布 V2 城邦政策：校验槽位、政治点数与物理仓库库存，生效并刷新派系与个体民意。</summary>
    public static PolisActionResult EnactPolicy(PolisSaveDocument doc, string policyId)
    {
        var policy = PolisPolicyCatalog.Find(policyId);
        if (policy == null) return new PolisActionResult(false, doc, "未找到该项城邦政策。");
        if (doc.ActiveDecrees.Contains(policy.Id, StringComparer.OrdinalIgnoreCase))
            return new PolisActionResult(false, doc, $"「{policy.ZhTitle}」已在城邦生效中。");

        var maxSlots = ComputeMaxPolicySlots(doc.Map);
        var activeV2Count = doc.ActiveDecrees.Count(id => PolisPolicyCatalog.Find(id) != null);
        if (activeV2Count >= maxSlots)
            return new PolisActionResult(false, doc, $"现行政策槽已满（{activeV2Count}/{maxSlots}），请先废止旧政或兴建/升级议政厅扩充槽位。");

        var ppCost = EffectivePoliticalCost(doc.Map, policy);
        if (doc.PoliticalPower < ppCost)
            return new PolisActionResult(false, doc, $"政治点数不足：颁布「{policy.ZhTitle}」需 {ppCost} 点，当前仅 {doc.PoliticalPower} 点。");

        var buildings = doc.Map.Buildings.ToList();
        if (policy.ResourceCost.Count > 0 && !PolisMapMutations.TryTakeFromWarehouses(buildings, policy.ResourceCost, out _))
        {
            var req = string.Join("、", policy.ResourceCost.Select(kv => $"{PlacementValidator.ResourceLabel(kv.Key)} {kv.Value}"));
            return new PolisActionResult(false, doc, $"仓库实体物资不足：颁布「{policy.ZhTitle}」需 {req}。");
        }

        // 更新四大派系支持度（-100..+100）
        var factions = new Dictionary<PolisFaction, int>(doc.Factions);
        foreach (var (fac, delta) in policy.FactionApprovalDeltas)
            factions[fac] = Math.Clamp(factions.GetValueOrDefault(fac, 10) + delta, -100, 100);

        // 同步传导至每一位活体居民的个体民意与情绪（有欢呼拥护，也有不满抗议！）
        var citizens = doc.Map.LivingCitizens.Select(c =>
        {
            var facDelta = policy.FactionApprovalDeltas.GetValueOrDefault(c.Faction, 0);
            var delta = facDelta + policy.MoraleImmediateDelta / 2;
            var nextMorale = Math.Clamp(c.Morale + delta, 0, 100);
            var nextMood = nextMorale >= 72 ? "joyful" : nextMorale >= 48 ? "calm" : nextMorale >= 28 ? "worried" : "angry";
            var reaction = delta >= 4 ? $"支持新政「{policy.ZhTitle}」。"
                : delta <= -4 ? $"不满新政「{policy.ZhTitle}」损害自身生计。"
                : $"听闻城邦颁布了「{policy.ZhTitle}」。";
            var mems = (c.Memories ?? Array.Empty<string>()).Append(reaction).TakeLast(5).ToList();
            return c with { Morale = nextMorale, Mood = nextMood, Memories = mems };
        }).ToList();

        var nextMap = doc.Map with { Buildings = buildings, LivingCitizens = citizens };
        var avgMorale = citizens.Count > 0
            ? (int)Math.Round(citizens.Average(c => c.Morale))
            : Math.Clamp(doc.Resources.Morale + policy.MoraleImmediateDelta, 0, 100);
        var nextDoc = doc with
        {
            Map = nextMap,
            PoliticalPower = doc.PoliticalPower - ppCost,
            ActiveDecrees = doc.ActiveDecrees.Append(policy.Id).ToList(),
            Factions = factions,
            LastPolicyDay = doc.Day,
            Resources = PolisMapMutations.ComputeResourcesFromMap(
                nextMap,
                Math.Clamp(avgMorale, 0, 100),
                doc.Resources.Renown + 2,
                Math.Min(250, doc.Resources.Defense + policy.DailyDefenseBonus))
        };

        var posFacs = policy.FactionApprovalDeltas.Where(kv => kv.Value > 0).Select(kv => $"{FactionLabel(kv.Key)}+{kv.Value}");
        var negFacs = policy.FactionApprovalDeltas.Where(kv => kv.Value < 0).Select(kv => $"{FactionLabel(kv.Key)}{kv.Value}");
        var feedback = string.Join("；", new[]
        {
            posFacs.Any() ? "拥护：" + string.Join("、", posFacs) : null,
            negFacs.Any() ? "反对：" + string.Join("、", negFacs) : null
        }.Where(s => s != null));

        return new PolisActionResult(true, nextDoc, $"已颁布「{policy.ZhTitle}」（耗政治点 {ppCost}）。{feedback}", $"城邦颁布了{policy.ZhTitle}");
    }

    public static PolisActionResult RepealPolicy(PolisSaveDocument doc, string policyId)
    {
        var policy = PolisPolicyCatalog.Find(policyId);
        if (policy == null || !doc.ActiveDecrees.Contains(policy.Id, StringComparer.OrdinalIgnoreCase))
            return new PolisActionResult(false, doc, "该项政策当前并未生效。");

        var nextDecrees = doc.ActiveDecrees.Where(id => !string.Equals(id, policy.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var nextDoc = doc with { ActiveDecrees = nextDecrees };
        return new PolisActionResult(true, nextDoc, $"已废止「{policy.ZhTitle}」，腾出了 1 个政策槽位。", $"城邦废止了{policy.ZhTitle}");
    }

    public static double CombinedFireSuppressionBonus(IReadOnlyList<string> activeDecrees)
        => activeDecrees.Select(PolisPolicyCatalog.Find).Where(p => p != null).Sum(p => p!.FireSuppressionBonus);

    public static double CombinedCrimeSuppressionBonus(IReadOnlyList<string> activeDecrees)
        => activeDecrees.Select(PolisPolicyCatalog.Find).Where(p => p != null).Sum(p => p!.CrimeSuppressionBonus);

    public static string FactionLabel(PolisFaction fac) => fac switch
    {
        PolisFaction.Farmers => "农夫",
        PolisFaction.Artisans => "工匠",
        PolisFaction.Merchants => "商人",
        _ => "长老"
    };
}
