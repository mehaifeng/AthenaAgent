using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

public enum PolisSeason
{
    Spring = 0,
    Summer = 1,
    Autumn = 2,
    Winter = 3
}

public enum PolisWeather
{
    Clear = 0,
    Breezy = 1,
    Rain = 2,
    Fog = 3
}

/// <summary>城邦核心资源与治理指标。</summary>
public sealed record PolisResources(
    int Silver,
    int Food,
    int Timber,
    int Stone,
    int Crafts,
    int Morale,
    int Renown,
    int Defense)
{
    public static PolisResources Starter { get; } = new(
        Silver: 220,
        Food: 140,
        Timber: 65,
        Stone: 55,
        Crafts: 24,
        Morale: 62,
        Renown: 15,
        Defense: 22);

    public PolisResources Clamp() => this with
    {
        Silver = Math.Max(0, Silver),
        Food = Math.Max(0, Food),
        Timber = Math.Max(0, Timber),
        Stone = Math.Max(0, Stone),
        Crafts = Math.Max(0, Crafts),
        Morale = Math.Clamp(Morale, 0, 100),
        Renown = Math.Max(0, Renown),
        Defense = Math.Clamp(Defense, 0, 200)
    };
}

/// <summary>城邦法令定义。</summary>
public sealed record PolisDecreeSpec(
    string Id,
    string ZhTitle,
    string EnTitle,
    string ZhSummary,
    string EnSummary,
    string ZhDebateMotion,
    string EnDebateMotion,
    int DailySilverDelta,
    int DailyFoodDelta,
    int MoraleDelta,
    int DefenseDelta,
    PolisFaction FavoredFaction,
    PolisFaction OpposedFaction);

public static class PolisDecrees
{
    public static IReadOnlyList<PolisDecreeSpec> Catalog { get; } = new[]
    {
        new PolisDecreeSpec("grain_relief", "平抑粮价令", "Grain Relief Edict",
            "官仓补贴麦饼价格：民心 +8、农牧派好感上升，但每日国库支出 15 银币。",
            "Subsidizes bread prices: +8 morale and pleases farmers, costing 15 silver daily.",
            "城邦应当动用国库平抑粮价、让穷人吃饱，哪怕因此放缓工程与贸易积累。",
            "The polis should spend treasury silver to subsidize grain so none go hungry, even if it slows expansion.",
            DailySilverDelta: -15, DailyFoodDelta: 12, MoraleDelta: 8, DefenseDelta: 0,
            PolisFaction.Farmers, PolisFaction.Merchants),

        new PolisDecreeSpec("maritime_tariff", "海港通商特许", "Maritime Charter",
            "开放港口减免停泊规费：每日银币 +28、商贩满意，但工匠与长老担忧外货冲击。",
            "Opens the harbor with trade incentives: +28 silver daily and pleases merchants, worrying elders.",
            "城邦应当大开海港、以商立邦，让外邦船队带来财富与新风尚。",
            "The polis should throw open the harbor to foreign merchants and build its power upon sea trade.",
            DailySilverDelta: 28, DailyFoodDelta: 0, MoraleDelta: -2, DefenseDelta: -2,
            PolisFaction.Merchants, PolisFaction.Elders),

        new PolisDecreeSpec("militia_watch", "全城巡夜征召", "Night Watch Conscription",
            "加强街道巡逻与城墙守备：城防 +20、压制街头斗殴，但每日消耗粮食 10、民心微降。",
            "Strengthens street patrols and wall watch: +20 defense and fewer brawls, costing 10 food daily.",
            "乱世之中安全高于闲适，城邦应当征召青壮轮值巡夜、严防海盗与街头闹事。",
            "In uncertain times security outweighs comfort; citizens must serve on the watch to deter raiders and brawls.",
            DailySilverDelta: -6, DailyFoodDelta: -10, MoraleDelta: -4, DefenseDelta: 20,
            PolisFaction.Elders, PolisFaction.Artisans),

        new PolisDecreeSpec("civic_festival", "雅典娜节庆令", "Festival of Athena",
            "定期举行竖琴吟唱与橄榄献礼：民心 +12、声望提升，但每日开销 18 银币。",
            "Holds regular lyre recitals and offerings: +12 morale and renown, costing 18 silver daily.",
            "城邦不该只算账本，定期举办属于全体市民的节庆与辩论盛会才能凝聚人心。",
            "A city is more than ledgers; regular civic festivals unite citizens and honor Athena.",
            DailySilverDelta: -18, DailyFoodDelta: -4, MoraleDelta: 12, DefenseDelta: 0,
            PolisFaction.Artisans, PolisFaction.Merchants),

        new PolisDecreeSpec("artisan_guild", "工坊免税扶持", "Artisan Guild Charter",
            "鼓励陶坊织坊学徒与精工：每日额外工艺产出与声望，小幅增加城邦财政负担。",
            "Supports workshops and apprentices for extra daily crafts and prestige.",
            "手艺与精工是城邦安身立命之本，应当减免工坊税赋以扶持匠人。",
            "Fine craft is the true foundation of our polis; workshops deserve tax relief to flourish.",
            DailySilverDelta: -10, DailyFoodDelta: 0, MoraleDelta: 4, DefenseDelta: 2,
            PolisFaction.Artisans, PolisFaction.Farmers),

        new PolisDecreeSpec("emergency_levy", "紧急城建税", "Emergency Civic Levy",
            "临时增税充实国库：每日银币 +35，但显著降低民心并易诱发街头争执与抗议。",
            "Raises emergency silver (+35/day) at a sharp morale cost, risking street unrest.",
            "灾后重建刻不容缓，宁可暂时加税筹款修墙兴建，也不能坐视城邦虚弱。",
            "Rebuilding cannot wait; a temporary levy is necessary even if citizens grumble.",
            DailySilverDelta: 35, DailyFoodDelta: 0, MoraleDelta: -12, DefenseDelta: 4,
            PolisFaction.Elders, PolisFaction.Farmers),
    };

    public static PolisDecreeSpec? Find(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : Catalog.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>场景中可检查的动态事件线索（由 AI 导演或主线生成）。</summary>
public sealed record PolisClue(
    string Id,
    string Title,
    string Description,
    double X,
    double Z,
    bool Found);

/// <summary>一个动态事件的可选处置分支。</summary>
public sealed record PolisEventOption(
    string Id,
    string Label,
    string OutcomeSummary,
    int SilverDelta = 0,
    int FoodDelta = 0,
    int TimberDelta = 0,
    int StoneDelta = 0,
    int CraftsDelta = 0,
    int MoraleDelta = 0,
    int RenownDelta = 0,
    int DefenseDelta = 0,
    string? RumorSeed = null);

/// <summary>AI 导演或主线生成的城邦事件/请愿/悬疑案件。</summary>
public sealed record PolisWorldEvent(
    string Id,
    string Category,      // petition | mystery | crisis | festival | trade | story
    string Title,
    string Summary,
    int CreatedDay,
    string? InvolvedCitizenId,
    IReadOnlyList<PolisClue> Clues,
    IReadOnlyList<PolisEventOption> Options,
    bool Resolved = false,
    string? ChosenOptionId = null);

/// <summary>城中传播的一条流言（高并发快模型演化并驱动市民态度）。</summary>
public sealed record PolisRumor(
    string Id,
    string Topic,
    string Text,
    int Sentiment,        // -2..+2
    int CreatedDay,
    int SpreadCount,
    IReadOnlyList<string> KnownByIds);

/// <summary>街头敌对冲突或城防劫掠事件。</summary>
public sealed record PolisConflictIncident(
    string Id,
    string Kind,          // "brawl" | "shove" | "raid"
    string Title,
    double X,
    double Z,
    IReadOnlyList<string> AggressorIds,
    IReadOnlyList<string> VictimIds,
    int Severity,         // 1..3
    int StartedDay,
    bool GuardDispatched = false,
    bool Resolved = false,
    string? Outcome = null,
    string? Cause = null);

/// <summary>停靠港口的定期外邦商船。</summary>
public sealed record PolisMerchantShip(
    bool Docked,
    string OriginName,
    int ArrivedDay,
    int LeavesOnDay,
    int CraftBuyPrice,    // 商船收购工艺品单价（银币）
    int FoodBuyPrice,
    int TimberSellPrice,  // 商船出售木材单价（银币）
    int StoneSellPrice);

/// <summary>新手序幕与 4 步情境微引导进度。</summary>
public sealed record PolisOnboardingState(
    bool IntroCompleted = false,
    int Step = 0,         // 0=FindAthena, 1=ClearAndBuild, 2=TalkCitizen, 3=FirstDebate, 4=Done
    bool Completed = false);

/// <summary>一条城邦编年史大事记。</summary>
public sealed record PolisChronicleEntry(
    int Day,
    PolisSeason Season,
    string Title,
    string Detail);

/// <summary>三幕主线与终局编年史进度。</summary>
public sealed record PolisStoryState(
    int Act = 1,                  // 1=立城, 2=兴邦, 3=定鼎, 4=无尽沙盒
    IReadOnlyList<string>? CompletedMilestones = null,
    bool EndingUnlocked = false,
    bool EndlessMode = false,
    string Ethos = "Balanced",    // Maritime | Wisdom | Agrarian | Fortress | Balanced
    IReadOnlyList<PolisChronicleEntry>? Chronicle = null,
    string? FinalChronicleNarrative = null)
{
    public IReadOnlyList<string> Milestones => CompletedMilestones ?? Array.Empty<string>();
    public IReadOnlyList<PolisChronicleEntry> Entries => Chronicle ?? Array.Empty<PolisChronicleEntry>();
}

/// <summary>一位市民的持久个人短期记忆与当前 AI 意图（随存档保留）。</summary>
public sealed record PolisCitizenMemory(
    string CitizenId,
    string Mood,
    string CurrentGoal,
    string? TargetSite,
    string? LastIntentLine,
    IReadOnlyList<string> RecentNotes);
