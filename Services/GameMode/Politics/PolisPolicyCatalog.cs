using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>V2 无辩论城邦政策规格：以政治点数与真实仓库物资直接颁布，同时产生有好有坏的派系与市民民意。</summary>
public sealed record PolisPolicySpecV2(
    string Id,
    string Domain,          // civic | economy | military | law
    string ZhTitle,
    string ZhSummary,
    string ZhProsCons,      // 大白话说明正面收益与负面民意代价
    int PoliticalCost,
    IReadOnlyDictionary<PolisResourceType, int> ResourceCost,
    IReadOnlyDictionary<PolisFaction, int> FactionApprovalDeltas,
    int MoraleImmediateDelta,
    double BuildSpeedMultiplier = 1.0,
    double CrimeSuppressionBonus = 0.0,
    double FireSuppressionBonus = 0.0,
    int DailyDefenseBonus = 0,
    int DailyTaxBonus = 0);

public static class PolisPolicyCatalog
{
    private static IReadOnlyDictionary<PolisResourceType, int> Cost(params (PolisResourceType K, int V)[] pairs)
        => pairs.ToDictionary(p => p.K, p => p.V);

    private static IReadOnlyDictionary<PolisFaction, int> Approval(int farmers, int artisans, int merchants, int elders) => new Dictionary<PolisFaction, int>
    {
        [PolisFaction.Farmers] = farmers,
        [PolisFaction.Artisans] = artisans,
        [PolisFaction.Merchants] = merchants,
        [PolisFaction.Elders] = elders,
    };

    public static IReadOnlyList<PolisPolicySpecV2> All { get; } = new[]
    {
        new PolisPolicySpecV2("flood_relief_ration", "civic", "灾后平价救济粮",
            "开仓向受灾百姓发放平价口粮，迅速安抚灾民。",
            "正面：农夫与工匠高度赞誉、民心大涨；负面：消耗仓库实体粮食，长老嫌开支过重。",
            PoliticalCost: 12, Cost((PolisResourceType.Food, 20)), Approval(+12, +8, -2, -5), MoraleImmediateDelta: +8),

        new PolisPolicySpecV2("corvee_rebuild", "civic", "城建征役令",
            "动员青壮加紧修复城墙与房屋，全城工地施工大幅提速。",
            "正面：建造与升级提速 +45%；负面：劳役繁重，农夫与工匠颇有怨言。",
            PoliticalCost: 10, Cost(), Approval(-10, -8, +4, +6), MoraleImmediateDelta: -6, BuildSpeedMultiplier: 1.45),

        new PolisPolicySpecV2("free_market_charter", "economy", "自由商港宪章",
            "放宽港口与市集贸易限制，鼓励商队往来增收银币。",
            "正面：商人工会拥护、每日税收银币大增；负面：长老认为有失礼法，底层农夫略有微词。",
            PoliticalCost: 14, Cost((PolisResourceType.Silver, 15)), Approval(-4, +4, +14, -6), MoraleImmediateDelta: +1, DailyTaxBonus: 14),

        new PolisPolicySpecV2("heavy_war_tax", "economy", "战时重税令",
            "向各行会征收紧急军费，短期内迅速充实银库。",
            "正面：每日银币税收 +22；负面：全城各阶层普遍不满，若民心过低易引发抗议或罢工。",
            PoliticalCost: 12, Cost(), Approval(-12, -10, -8, +2), MoraleImmediateDelta: -10, DailyTaxBonus: 22),

        new PolisPolicySpecV2("citizen_hoplite_levy", "military", "公民重步征召",
            "为民兵配发铜盾长矛，强化城墙与街头守备战力。",
            "正面：城防战力大幅提升、长老赞赏；负面：耗费铜铁，农忙人手紧张惹怒农夫。",
            PoliticalCost: 15, Cost((PolisResourceType.Metal, 6), (PolisResourceType.Timber, 8)), Approval(-6, +2, 0, +9), MoraleImmediateDelta: -2, DailyDefenseBonus: 18),

        new PolisPolicySpecV2("night_curfew_watch", "law", "宵禁巡夜令",
            "入夜后收紧街巷巡逻与火烛盘查，严厉压制盗窃与纵火。",
            "正面：犯罪与暴乱风险降低 40%；负面：商人夜间生意受损、市民觉得生活受束缚。",
            PoliticalCost: 10, Cost((PolisResourceType.Timber, 8)), Approval(-4, -3, -8, +10), MoraleImmediateDelta: -4, CrimeSuppressionBonus: 0.40),

        new PolisPolicySpecV2("festival_of_athena", "civic", "雅典娜泛雅典节",
            "筹办盛大祭典与竞技欢宴，重振劫后城邦士气。",
            "正面：四大阶层民意全面回暖、平息街头躁动；负面：消耗可观粮食与银币。",
            PoliticalCost: 16, Cost((PolisResourceType.Food, 24), (PolisResourceType.Silver, 20)), Approval(+10, +10, +8, +12), MoraleImmediateDelta: +12),

        new PolisPolicySpecV2("artisan_standard_code", "economy", "工匠良造法典",
            "统一陶器、建材与兵器品控标准，奖励精湛手艺。",
            "正面：工匠与商人工会高度支持；负面：消耗工艺品并增加质检成本，长老持保守态度。",
            PoliticalCost: 14, Cost((PolisResourceType.Crafts, 6)), Approval(0, +13, +6, -4), MoraleImmediateDelta: +3, BuildSpeedMultiplier: 1.15),

        new PolisPolicySpecV2("debt_amnesty_law", "law", "解负安民法",
            "减免灾后困难平民债务，防止底层流离失所或铤而走险。",
            "正面：底层农夫欢呼雀跃、大幅降低暴乱；负面：放贷商人及世族长老利益受损，强烈反对。",
            PoliticalCost: 18, Cost((PolisResourceType.Silver, 25)), Approval(+16, +8, -10, -12), MoraleImmediateDelta: +9, CrimeSuppressionBonus: 0.25),

        new PolisPolicySpecV2("naval_trireme_fund", "military", "三列桨造舰专款",
            "拨付木铁专款扩建爱琴海舰队，保卫航路与港口。",
            "正面：海战战备提升、商人工会安心出海；负面：耗费大批木材铜铁，内陆农夫认为与己无关。",
            PoliticalCost: 16, Cost((PolisResourceType.Timber, 18), (PolisResourceType.Metal, 6)), Approval(-6, +4, +9, +4), MoraleImmediateDelta: 0, DailyDefenseBonus: 14),

        new PolisPolicySpecV2("grain_price_cap", "economy", "官定平价粮令",
            "由市政官限定集市最高粮价，保障穷人买得起面包。",
            "正面：农夫与底层市民民意上升；负面：商人工会利润大减，公开抱怨干涉市场。",
            PoliticalCost: 12, Cost(), Approval(+9, +4, -12, -2), MoraleImmediateDelta: +4),

        new PolisPolicySpecV2("fire_bucket_brigade", "law", "全城邻里救火制",
            "在各街区预置水桶与铜锣，一旦起火全城居民协同扑救。",
            "正面：居民自动灭火速度翻倍，极大降低建筑烧成焦骸风险；负面：需购置木桶器材。",
            PoliticalCost: 10, Cost((PolisResourceType.Timber, 10)), Approval(+5, +7, +4, +4), MoraleImmediateDelta: +3, FireSuppressionBonus: 0.95),
    };

    private static readonly Dictionary<string, PolisPolicySpecV2> ById = All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    public static PolisPolicySpecV2? Find(string? id) => string.IsNullOrWhiteSpace(id) ? null : ById.GetValueOrDefault(id.Trim());
}
