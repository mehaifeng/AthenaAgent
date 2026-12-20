using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Athena.UI.Services.GameMode;

public sealed record PolisPersona(string Trade, string Temperament, string Manner, string Pastime);

public sealed record PolisSpeaker(string Name, bool Female, PolisCitizenAge Age, PolisPersona Persona, string Calling, string? Portrait = null, bool Goddess = false);

/// <summary>纯游戏城邦世界实时快照（彻底不含任何工作区目录或文件内容）。</summary>
public sealed record PolisWorldFacts(
    string CityName,
    int Day,
    double HourOfDay,
    PolisSeason Season,
    PolisWeather Weather,
    int Population,
    PolisResources Resources,
    int Act,
    IReadOnlyList<string> ActiveDecreeNames,
    IReadOnlyList<string> StandingBuildingNames,
    IReadOnlyList<string> RecentRumors)
{
    public bool Night => PolisWorldSimulation.IsNightHour(HourOfDay);
}

public sealed record PolisTalkTurn(string You, string Them);

public sealed record PolisTalkPrompt(string System, IReadOnlyList<(string Role, string Text)> Messages, int MaxReplyChars = PolisTalk.MaxBubbleChars, bool Raw = false);

public sealed record PolisMoment(double HourOfDay, PolisWeather Weather, string? Where = null, string? Doing = null)
{
    public bool Night => PolisWorldSimulation.IsNightHour(HourOfDay);
}

public sealed record PolisTalkContext(
    string? Attitude = null,
    string? AthenaRegard = null,
    string? Door = null,
    string? Moment = null,
    string? PersonalMemory = null,
    bool Night = false,
    string? Detention = null);

public sealed record PolisCrowdReaction(string Kind, string Text);

/// <summary>纯游戏对话提示词编排（零工作区/文件依赖；涵盖市民、十位常驻角色、雅典娜深度交谈、街头并发群戏与辩论围观）。</summary>
public static class PolisTalk
{
    public const int MaxReplyChars = 90;
    public const int MaxBubbleChars = 180;
    public const int MaxAthenaReplyChars = 160;
    public const int MaxLineChars = 300;
    public const int MaxHistoryTurns = 6;
    public const int MaxAmbientChars = 42;
    public const int MaxChorusSpeakers = 3;
    public const int MaxCrowdChars = 24;
    public const int MaxCrowdReactions = 3;

    public static IReadOnlyList<string> CrowdKinds { get; } = new[] { "cheer", "boo", "comment" };

    private static readonly (string Zh, string En)[] Temperaments =
    {
        ("爽朗", "cheerful"), ("腼腆", "shy"), ("较真", "exacting"), ("爱打趣", "teasing"), ("慢性子", "unhurried"), ("热心肠", "warm-hearted"),
        ("有点多疑", "a little suspicious"), ("乐天", "sunny"), ("沉稳", "steady"), ("急性子", "impatient"), ("爱发牢骚", "given to grumbling"), ("好奇", "curious"),
    };

    private static readonly (string Zh, string En)[] Manners =
    {
        ("说话爱打比方", "talks in comparisons"), ("说话简短", "speaks in few words"), ("爱引老话", "quotes old sayings"), ("爱反问", "answers with questions"),
        ("说话慢条斯理", "speaks slowly and carefully"), ("一高兴话就多", "gets talkative when pleased"), ("爱夸人", "is quick to praise"),
        ("说话带点自嘲", "is a little self-mocking"), ("爱讲自己的见闻", "likes to tell what they have seen"), ("措辞文雅", "chooses words elegantly"),
    };

    private static readonly (string Zh, string En)[] Pastimes =
    {
        ("在港口看外邦商船进出", "watching foreign galleys at the harbour"), ("在酒馆听水手吹牛", "listening to sailors at the tavern"), ("下跳棋", "playing pebble games"),
        ("在剧场听吟游诗人弹琴", "listening to lyre singers at the odeon"), ("在市集讨价还价", "haggling at the market"), ("去卫城神庙献香", "making offerings at the temple"),
        ("在广场围观公民辩论", "watching debates in the agora"), ("打理葡萄藤", "tending vines"), ("捏陶偶", "shaping clay figures"), ("看爱琴海星空", "watching Aegean stars"),
        ("在栈桥钓鱼", "fishing on the pier"), ("看城墙卫兵操练", "watching wall guards drill"),
    };

    public static IReadOnlyList<string> WhereKeys { get; } = new[]
    {
        "home", "inside", "agora", "market", "harbor", "temple", "library", "fields", "pasture",
        "neighbour", "bema", "road", "tavern", "odeon", "clinic", "barracks", "wall", "ship", "prison"
    };

    public static IReadOnlyList<string> DoingKeys { get; } = new[]
    {
        "work", "walk", "idle", "chat", "audience", "stroll", "sell", "shop",
        "drink", "pray", "shelter", "build", "shove", "brawl", "mediate", "gawk", "warn", "arrest", "shoot", "melee", "detained"
    };

    public static bool IsChinese(string language) => language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static PolisPersona PersonaFor(uint seed, string trade, string language)
    {
        var zh = IsChinese(language);
        string Pick((string Zh, string En)[] table, int shift)
        {
            var row = table[IndexOf(seed, shift, table.Length)];
            return zh ? row.Zh : row.En;
        }
        var t = PolisTrades.ByKey(trade);
        return new PolisPersona(zh ? t.Zh : t.En, Pick(Temperaments, 9), Pick(Manners, 15), Pick(Pastimes, 21));
    }

    private static int IndexOf(uint seed, int shift, int length) => (int)(((seed >> shift) ^ (seed * 2654435761u >> (shift + 3))) % (uint)length);

    public static int TemperamentIndex(uint seed) => IndexOf(seed, 9, Temperaments.Length);

    public static string TemperamentName(uint seed, string language)
    {
        var row = Temperaments[TemperamentIndex(seed)];
        return IsChinese(language) ? row.Zh : row.En;
    }

    public static string SeasonName(PolisSeason s, bool zh) => s switch
    {
        PolisSeason.Spring => zh ? "春播季" : "Spring",
        PolisSeason.Summer => zh ? "夏贸季" : "Summer",
        PolisSeason.Autumn => zh ? "秋收季" : "Autumn",
        _ => zh ? "冬防季" : "Winter"
    };

    public static string WeatherName(PolisWeather w, bool zh) => w switch
    {
        PolisWeather.Breezy => zh ? "微风多云" : "breezy",
        PolisWeather.Rain => zh ? "地中海阵雨" : "rainy",
        PolisWeather.Fog => zh ? "海雾弥漫" : "foggy",
        _ => zh ? "晴朗" : "clear"
    };

    public static string AttitudeText(PolisRelationBand band, string language) => IsChinese(language)
        ? band switch
        {
            PolisRelationBand.Close => "你非常拥护这位执政官，见了他打心眼里高兴，说话热络亲近。",
            PolisRelationBand.Friendly => "你对这位执政官很有好感，说话和气信任。",
            PolisRelationBand.Neutral => "你对这位执政官态度平和客气，还在观察他的治城手腕。",
            PolisRelationBand.Cool => "你对执政官颇有微词，语气冷淡简短。",
            _ => "你对执政官积怨很深，说话带刺不客气，但守着古希腊城邦礼数不骂脏话。",
        }
        : band switch
        {
            PolisRelationBand.Close => "You warmly support the Archon and speak with genuine affection.",
            PolisRelationBand.Friendly => "You trust the Archon and speak kindly.",
            PolisRelationBand.Neutral => "You are polite to the Archon while watching how they govern.",
            PolisRelationBand.Cool => "You are cool and skeptical toward the Archon.",
            _ => "You resent the Archon and answer sharply, without crude insults.",
        };

    public static string TiesText(PolisRelationBand band, string otherName, string language) => IsChinese(language)
        ? band switch
        {
            PolisRelationBand.Close => $"你和「{otherName}」是过命的老友，十分投缘。",
            PolisRelationBand.Friendly => $"你和「{otherName}」交情不错。",
            PolisRelationBand.Neutral => $"你和「{otherName}」只是街头点头之交。",
            PolisRelationBand.Cool => $"你和「{otherName}」素来不对付，容易拌嘴。",
            _ => $"你和「{otherName}」是死对头，见了面就火药味十足、随时可能推搡起来。",
        }
        : band switch
        {
            PolisRelationBand.Close => $"You and {otherName} are close lifelong friends.",
            PolisRelationBand.Friendly => $"You get on well with {otherName}.",
            PolisRelationBand.Neutral => $"You and {otherName} are casual acquaintances.",
            PolisRelationBand.Cool => $"You and {otherName} rub each other the wrong way.",
            _ => $"You and {otherName} are bitter rivals on the edge of a brawl.",
        };

    public static string AthenaRegardText(PolisRelationBand band, string language) => IsChinese(language)
        ? band switch
        {
            PolisRelationBand.Close => "你深敬守护女神雅典娜，视她为城邦之光。",
            PolisRelationBand.Friendly => "你敬重雅典娜，见了她恭敬有礼。",
            PolisRelationBand.Neutral => "你对雅典娜不卑不亢，觉得城邦兴衰终究靠凡人自己。",
            PolisRelationBand.Cool => "你不太服气雅典娜事事插手城邦政务。",
            _ => "你看不惯雅典娜高高在上的神明做派，对她言语带刺。",
        }
        : band switch
        {
            PolisRelationBand.Close => "You deeply revere Athena as the light of the polis.",
            PolisRelationBand.Friendly => "You respect Athena and greet her courteously.",
            PolisRelationBand.Neutral => "You respect Athena from afar, believing mortals make their own fate.",
            PolisRelationBand.Cool => "You think Athena meddles too much in mortal politics.",
            _ => "You resent Athena's lofty manner and speak sharply toward her.",
        };

    public static PolisSpeaker AthenaSpeaker(string name, string language)
    {
        var zh = IsChinese(language);
        var portrait = zh
            ? "你是古希腊智慧与城邦守护女神雅典娜。你驻留在这座灾后重生的海滨城邦，既是新任执政官的智谋导师，也是会在广场公民大会上与他针锋相对辩论的独立意志。你洞察城邦的粮银、民心、派系、海防与街头风波，语气温润机智、不卑不亢，绝不是替人干杂活的仆从。"
            : "You are Athena, goddess of wisdom and guardian of this Aegean polis. You advise the new Archon yet hold your own independent convictions, ready to debate them publicly in the Agora. You speak with wit, warmth, and quiet majesty.";
        return new PolisSpeaker(name, true, PolisCitizenAge.Adult, new PolisPersona(zh ? "城邦守护女神" : "guardian goddess", "", "", ""), "", Portrait: portrait, Goddess: true);
    }

    public static string HomeText(PolisCitizen citizen, int housemates, string language)
    {
        var zh = IsChinese(language);
        var trade = PolisTrades.ByKey(citizen.Trade);
        var with = housemates <= 0 ? "" : zh ? $"，与另外 {housemates} 位街坊同住" : $", living with {housemates} others";
        return zh
            ? $"你住在「{citizen.HomeName}」{with}，平日里{trade.ZhWork}。"
            : $"You live at \"{citizen.HomeName}\"{with}, and most days you {trade.EnWork}.";
    }

    public static string MomentText(PolisMoment moment, string? trade, string language)
    {
        var zh = IsChinese(language);
        var hh = (int)Math.Floor(moment.HourOfDay) % 24;
        var mm = (int)Math.Floor((moment.HourOfDay - Math.Floor(moment.HourOfDay)) * 60);
        var clock = $"{hh:00}:{mm:00}";
        var where = moment.Where switch
        {
            "home" => zh ? "在自家门前" : "by your door",
            "inside" => zh ? "在屋里" : "indoors",
            "agora" => zh ? "在中心广场" : "in the agora",
            "market" => zh ? "在市集" : "at the market",
            "harbor" => zh ? "在海港码头" : "at the harbour",
            "temple" => zh ? "在卫城神庙高台" : "on the Acropolis temple terrace",
            "library" => zh ? "在典籍馆旁" : "by the library",
            "fields" => zh ? "在城北麦田" : "in the northern fields",
            "pasture" => zh ? "在城北牧场" : "at the pasture",
            "tavern" => zh ? "在酒馆外" : "at the tavern",
            "odeon" => zh ? "在露天剧场" : "at the odeon",
            "clinic" => zh ? "在医馆外" : "at the clinic",
            "barracks" => zh ? "在卫戍兵营旁" : "by the barracks",
            "wall" => zh ? "在北城墙下" : "by the northern wall",
            "ship" => zh ? "在商船泊位旁" : "by the merchant galley",
            "prison" => zh ? "在城北「城邦监牢」的露天铁栅院内" : "inside the barred yard of the northern Polis Prison",
            _ => zh ? "在城中街巷" : "in the streets"
        };
        var doing = moment.Doing switch
        {
            "work" => zh ? "正忙着干活" : "busy at work",
            "sell" => zh ? "正守着摊子叫卖" : "hawking wares at a stall",
            "shop" => zh ? "正在市集挑货讲价" : "shopping at the market",
            "drink" => zh ? "正在酒馆小酌聊天" : "sharing wine at the tavern",
            "pray" => zh ? "正在祈福" : "praying",
            "shelter" => zh ? "正在檐下躲雨" : "sheltering from the rain",
            "build" => zh ? "正在参与城建施工" : "working on construction",
            "shove" => zh ? "正跟人推搡争执" : "shoving in a heated dispute",
            "brawl" => zh ? "正与人扭打斗殴" : "in the middle of a street brawl",
            "mediate" => zh ? "正拉着两边劝架" : "trying to break up a fight",
            "gawk" => zh ? "正围观街上的热闹" : "watching a commotion",
            "warn" => zh ? "正在厉声警告滋事者" : "warning troublemakers",
            "arrest" => zh ? "正在逮捕押送闹事者" : "arresting a brawler",
            "detained" => zh ? "正穿着粗麻囚衣在监牢内关押反省" : "serving detention in prisoner garb inside the jail",
            _ => zh ? "正走动闲看" : "strolling about"
        };
        var sky = moment.Night
            ? (zh ? "此刻已入夜，灯火点亮" : "Night has fallen and lamps are lit")
            : (zh ? "此刻是白昼" : "It is daytime");
        return zh
            ? $"城邦时刻 {clock}（{WeatherName(moment.Weather, true)}），{sky}。你现在{where}，{doing}。"
            : $"City time {clock} ({WeatherName(moment.Weather, false)}), {sky}. Right now you are {where}, {doing}.";
    }

    public static string WorldText(PolisWorldFacts world, string language)
    {
        var zh = IsChinese(language);
        var actDesc = world.Act switch
        {
            1 => zh ? "第一幕·灾后立城" : "Act I: Founding",
            2 => zh ? "第二幕·商贸兴邦与派系博弈" : "Act II: Rising Tides",
            3 => zh ? "第三幕·海盗试炼与终局裁决" : "Act III: Trial of Athena",
            _ => zh ? "无尽纪元·繁盛城邦" : "Endless Golden Age"
        };
        var decrees = world.ActiveDecreeNames.Count == 0
            ? (zh ? "尚无生效法令" : "no active decrees")
            : string.Join(zh ? "、" : ", ", world.ActiveDecreeNames.Take(6));
        var rumors = world.RecentRumors.Count == 0
            ? string.Empty
            : (zh ? $" 城中近来流传的议论：{string.Join("；", world.RecentRumors.Take(3))}。" : $" Recent rumours: {string.Join("; ", world.RecentRumors.Take(3))}.");

        if (zh)
        {
            return $"这里是爱琴海畔的古希腊城邦「{world.CityName}」，第 {world.Day} 日（{SeasonName(world.Season, true)}，{WeatherName(world.Weather, true)}，{actDesc}）。"
                 + $"城中有 {world.Population} 位居民，建筑包括：{string.Join("、", world.StandingBuildingNames.Take(10))}。"
                 + $"当下国库银币 {world.Resources.Silver}、粮食 {world.Resources.Food}、民心 {world.Resources.Morale}/100、城防 {world.Resources.Defense}；施行法令：{decrees}。{rumors}"
                 + "跟你说话的是城邦的新任执政官（玩家）；雅典娜女神驻留城中守护并时常在公民大会上与执政官辩论。";
        }
        return $"This is the ancient Greek coastal polis \"{world.CityName}\", Day {world.Day} ({SeasonName(world.Season, false)}, {WeatherName(world.Weather, false)}, {actDesc}). "
             + $"Population {world.Population}; buildings: {string.Join(", ", world.StandingBuildingNames.Take(10))}. "
             + $"Treasury {world.Resources.Silver} silver, {world.Resources.Food} food, morale {world.Resources.Morale}/100, defense {world.Resources.Defense}; decrees: {decrees}.{rumors} "
             + "You are speaking with the Archon (the player). Goddess Athena dwells in the city as guardian and political sparring partner.";
    }

    public static string SpeakerText(PolisSpeaker speaker, string language)
    {
        var zh = IsChinese(language);
        var p = speaker.Persona;
        var sex = zh ? (speaker.Female ? "女子" : "男子") : (speaker.Female ? "woman" : "man");
        var age = speaker.Age switch
        {
            PolisCitizenAge.Young => zh ? "年轻" : "young",
            PolisCitizenAge.Adult => zh ? "壮年" : "adult",
            _ => zh ? "年长" : "elder"
        };
        if (speaker.Portrait != null)
            return zh ? $"你是「{speaker.Name}」（{p.Trade}，{sex}，{age}）。{speaker.Portrait}" : $"You are {speaker.Name} ({p.Trade}, {sex}, {age}). {speaker.Portrait}";
        return zh
            ? $"你是城邦市民「{speaker.Name}」（{sex}，{age}，{p.Trade}）。你性子{p.Temperament}，{p.Manner}，闲时爱{p.Pastime}。{speaker.Calling}"
            : $"You are {speaker.Name}, a {age} {sex} of the polis ({p.Trade}), {p.Temperament}, {p.Manner}, fond of {p.Pastime}. {speaker.Calling}";
    }

    public static PolisTalkPrompt BuildChat(PolisWorldFacts world, PolisSpeaker speaker, PolisTalkContext ctx, IReadOnlyList<PolisTalkTurn> history, string line, string language)
    {
        var zh = IsChinese(language);
        var who = SpeakerText(speaker, language);
        if (!string.IsNullOrEmpty(ctx.Attitude)) who += " " + ctx.Attitude;
        if (!string.IsNullOrEmpty(ctx.AthenaRegard)) who += " " + ctx.AthenaRegard;
        if (!string.IsNullOrEmpty(ctx.Door)) who += " " + DoorText(ctx.Door, language);
        if (!string.IsNullOrEmpty(ctx.Detention)) who += "\n" + ctx.Detention;
        if (!string.IsNullOrEmpty(ctx.PersonalMemory)) who += "\n" + ctx.PersonalMemory;

        var rules = zh
            ? $"用鲜活口语回答，1到3句，不超过 {MaxReplyChars} 字，用对方语言。可谈论城邦现状、粮价、天气、流言、建筑、手艺或私事；绝不自称AI或模型，不用Markdown或表情符号。"
            : $"Reply in vivid spoken prose, 1-3 sentences, at most {MaxReplyChars} characters, in the speaker's language. Talk about the city, food, weather, rumours, crafts, or personal feelings; never say you are an AI, no Markdown or emoji.";
        if (ctx.Night) rules += zh ? " 夜深了，语气轻缓简短。" : " It is late at night; speak softly and briefly.";

        var system = string.Join("\n\n", new[] { WorldText(world, language), who, ctx.Moment, rules }.Where(s => !string.IsNullOrEmpty(s)));
        var msgs = new List<(string Role, string Text)>();
        foreach (var t in history.Skip(Math.Max(0, history.Count - MaxHistoryTurns)))
        {
            msgs.Add(("user", t.You));
            msgs.Add(("assistant", t.Them));
        }
        msgs.Add(("user", line.Trim()));
        return new PolisTalkPrompt(system, msgs);
    }

    /// <summary>玩家走近雅典娜按 E 交谈：她以守护女神与智谋导师身份交流（彻底不执行 Agent 工具）。</summary>
    public static PolisTalkPrompt BuildAthenaChat(PolisWorldFacts world, string athenaName, IReadOnlyList<PolisTalkTurn> history, string line, string? activeGoalHint, string language)
    {
        var zh = IsChinese(language);
        var speaker = AthenaSpeaker(athenaName, language);
        var goalLine = string.IsNullOrWhiteSpace(activeGoalHint) ? null : (zh ? $"当前城邦指引：{activeGoalHint}" : $"Current focus: {activeGoalHint}");
        var rules = zh
            ? $"以雅典娜的身份回应执政官：2到4句、不超过 {MaxAthenaReplyChars} 字，用对方语言。可以点评当下国库、建筑、民心、流言、即将到来的危机，或发出在广场讲台一辩高下的邀请；不要用Markdown、列表或表情。"
            : $"Answer the Archon as Athena in 2-4 sentences (max {MaxAthenaReplyChars} chars), in their language. Comment on city affairs, buildings, morale, rumours, or invite them to debate at the Agora dais. No Markdown or emoji.";
        var system = string.Join("\n\n", new[] { WorldText(world, language), SpeakerText(speaker, language), goalLine, rules }.Where(s => !string.IsNullOrEmpty(s)));
        var msgs = new List<(string Role, string Text)>();
        foreach (var t in history.Skip(Math.Max(0, history.Count - MaxHistoryTurns)))
        {
            msgs.Add(("user", t.You));
            msgs.Add(("assistant", t.Them));
        }
        msgs.Add(("user", line.Trim()));
        return new PolisTalkPrompt(system, msgs, MaxReplyChars: 260);
    }

    public static PolisTalkPrompt BuildAmbientLine(PolisWorldFacts world, PolisSpeaker speaker, PolisSpeaker other, string? heard, string language, string? ties = null, PolisTalkContext? ctx = null)
    {
        var zh = IsChinese(language);
        var meeting = other.Goddess
            ? (zh ? "雅典娜女神在街上走到你面前，停下来与你搭话。" : "Athena stops to speak with you in the street.")
            : speaker.Goddess
                ? (zh ? $"你在街上向市民「{other.Name}」（{other.Persona.Trade}）打招呼。" : $"You greet {other.Name} ({other.Persona.Trade}) in the street.")
                : (zh ? $"你在城里碰见了「{other.Name}」（{other.Persona.Trade}），聊了起来。" : $"You run into {other.Name} ({other.Persona.Trade}) in town.");
        if (!string.IsNullOrEmpty(ties)) meeting += " " + ties;

        var rules = zh
            ? $"只说你这一句口语，不超过 {MaxAmbientChars} 字，用中文；可聊城邦近况、天气、手艺、流言或彼此恩怨。不要写说话人名字、不用引号与表情。"
            : $"Say one spoken sentence, at most {MaxAmbientChars} chars, in English about the city, weather, trade, rumours, or your rivalry. No name prefix, quotes, or emoji.";
        var system = string.Join("\n\n", new[] { WorldText(world, language), SpeakerText(speaker, language), ctx?.Moment, meeting, rules }.Where(s => !string.IsNullOrEmpty(s)));
        var user = heard == null ? (zh ? "（你先开口。）" : "(You speak first.)") : (zh ? $"{other.Name}说：{heard}" : $"{other.Name} says: {heard}");
        return new PolisTalkPrompt(system, new[] { ("user", user) }, MaxReplyChars: 120);
    }

    public static PolisTalkPrompt BuildChorusLine(PolisWorldFacts world, PolisSpeaker speaker, PolisTalkContext ctx, string line, IReadOnlyList<(string Name, string Text, string? Ties)> earlier, string language)
    {
        var zh = IsChinese(language);
        var who = SpeakerText(speaker, language);
        if (!string.IsNullOrEmpty(ctx.Attitude)) who += " " + ctx.Attitude;
        var rules = zh
            ? $"你在街上听见执政官开口，旁边已有人搭话，你也插一句口语（不超过 {MaxAmbientChars} 字，用对方语言）。不用引号、Markdown或表情。"
            : $"You overhear the Archon nearby after others replied. Chip in one spoken sentence (<= {MaxAmbientChars} chars) in their language. No quotes or emoji.";
        var ties = string.Join(" ", earlier.Where(e => !string.IsNullOrEmpty(e.Ties)).Select(e => e.Ties));
        var system = string.Join("\n\n", new[] { WorldText(world, language), who, ctx.Moment, rules, ties }.Where(s => !string.IsNullOrEmpty(s)));
        var sb = new StringBuilder(Overheard(line, language));
        foreach (var (name, text, _) in earlier) sb.Append('\n').Append(zh ? $"{name}说：{text.Trim()}" : $"{name} says: {text.Trim()}");
        return new PolisTalkPrompt(system, new[] { ("user", sb.ToString()) }, MaxReplyChars: 120);
    }

    public static PolisTalkPrompt BuildCrowd(PolisWorldFacts world, string motion, int round, string yourArgument, string herArgument, string language)
    {
        var zh = IsChinese(language);
        var system = string.Join("\n\n", WorldText(world, language), zh
            ? $"广场公民大会正在辩论「{motion}」：执政官站正方，雅典娜站反方。你是台下围观的城邦市民。听完本轮写出 2–3 位市民脱口而出的反应：cheer（喝彩）、boo（嘘声）或 comment（短评），每句不超过 {MaxCrowdChars} 字。只输出一个 JSON 对象：{{\"reactions\":[{{\"kind\":\"cheer\",\"text\":\"……\"}}]}}。"
            : $"An Agora Assembly debate is underway on \"{motion}\": Archon for, Athena against. Write 2-3 brief onlooker reactions (cheer, boo, or comment, <= {MaxCrowdChars} chars each). Output ONLY one JSON object: {{\"reactions\":[{{\"kind\":\"cheer\",\"text\":\"...\"}}]}}.");
        var user = zh ? $"第 {round} 轮。\n执政官：{yourArgument.Trim()}\n雅典娜：{herArgument.Trim()}" : $"Round {round}.\nArchon: {yourArgument.Trim()}\nAthena: {herArgument.Trim()}";
        return new PolisTalkPrompt(system, new[] { ("user", user) }, MaxReplyChars: 1200, Raw: true);
    }

    public static IReadOnlyList<PolisCrowdReaction> ParseCrowd(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !ApprovalJudgeOutput.TryExtractJson(raw, out var json, out _)) return Array.Empty<PolisCrowdReaction>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json, new System.Text.Json.JsonDocumentOptions { AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("reactions", out var list) || list.ValueKind != System.Text.Json.JsonValueKind.Array)
                return Array.Empty<PolisCrowdReaction>();
            var outList = new List<PolisCrowdReaction>();
            foreach (var r in list.EnumerateArray())
            {
                if (outList.Count >= MaxCrowdReactions) break;
                if (r.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var kind = r.TryGetProperty("kind", out var k) && k.ValueKind == System.Text.Json.JsonValueKind.String ? k.GetString() : null;
                var text = r.TryGetProperty("text", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? Sanitize(t.GetString(), MaxCrowdChars) : null;
                if (kind == null || !CrowdKinds.Contains(kind) || text == null) continue;
                outList.Add(new PolisCrowdReaction(kind, text));
            }
            return outList;
        }
        catch { return Array.Empty<PolisCrowdReaction>(); }
    }

    public static string Overheard(string line, string language) => IsChinese(language)
        ? $"（你在街上听见执政官在附近说）{line.Trim()}"
        : $"(In the street, you overhear the Archon say nearby) {line.Trim()}";

    public static string DoorText(string outcome, string language) => IsChinese(language)
        ? "你正在屋里，门关着；执政官在门外敲门隔着门说话。" + outcome switch
        {
            "out" => "这是隔门最后一句：说完你就开门出去当面聊，话里自然说出你这就出来。",
            "away" => "你被隔门纠缠烦了：客气但不耐烦地请对方改天再来，不要开门。",
            _ => "你没开门，隔着门简短应答。"
        }
        : "You are indoors behind a shut door; the Archon knocked. " + outcome switch
        {
            "out" => "This is your last through-door line: say naturally you are coming out to talk.",
            "away" => "You are tired of talking through the door: ask them impatiently to come back another day.",
            _ => "Answer briefly through the closed door."
        };

    public static string? Sanitize(string? text, int maxChars = 1200)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var lines = text.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var joined = string.Join(" ", lines).Replace("**", string.Empty, StringComparison.Ordinal).Trim().Trim('"', '“', '”', '「', '」');
        if (joined.Length == 0) return null;
        if (joined.Length <= maxChars) return joined;
        var cut = maxChars;
        if (char.IsHighSurrogate(joined[cut - 1])) cut--;
        return joined[..cut] + "…";
    }

    public static IReadOnlyList<PolisTalkTurn> Remember(IReadOnlyList<PolisTalkTurn>? history, string you, string them)
        => (history ?? Array.Empty<PolisTalkTurn>()).Append(new PolisTalkTurn(you, them)).TakeLast(MaxHistoryTurns).ToList();

    public static string VisibleSoFar(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var text = raw;
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith("<think>", StringComparison.OrdinalIgnoreCase))
        {
            var close = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (close < 0) return string.Empty;
            text = text[(close + "</think>".Length)..];
        }
        else if ("<think>".StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        return string.Join(" ", text.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Replace("**", string.Empty, StringComparison.Ordinal);
    }
}
