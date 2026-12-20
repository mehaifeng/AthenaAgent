using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.ViewModels.GameMode;

/// <summary>
/// 独立城邦游戏的词条表（纯古希腊城邦世界观，彻底移除一切工作区、文件夹、定时任务与 Agent 文案）。
/// </summary>
public static class PolisLocale
{
    public static IReadOnlyList<(string JsKey, string Key, string Fallback)> Ui { get; } = new[]
    {
        ("dismiss", "Polis.Ui.Dismiss", "知道了"),
        ("close", "Polis.Ui.Close", "收起"),
        ("cancel", "Polis.Ui.Cancel", "取消"),
        ("noticeBoard", "Polis.Ui.NoticeBoard", "城邦布告栏"),
        ("viewLabel", "Polis.Ui.ViewLabel", "视角"),
        ("viewFree", "Polis.Ui.ViewFree", "自由"),
        ("viewPlayer", "Polis.Ui.ViewPlayer", "跟着你"),
        ("viewAthena", "Polis.Ui.ViewAthena", "跟着雅典娜"),
        ("controlsHint", "Polis.Ui.ControlsHint", "WASD / 方向键移动（Shift 奔跑）· 拖动转视角 · 靠近人或物件按 E 互动 · Enter 喊话"),
        ("focusHint", "Polis.Ui.FocusHint", "点击画面即可用键盘漫游城邦"),
        ("athenaHere", "Polis.Ui.AthenaHere", "雅典娜在此"),
        ("interactKey", "Polis.Ui.InteractKey", "E"),
        ("interactTalk", "Polis.Ui.InteractTalk", "与雅典娜交谈"),
        ("interactResident", "Polis.Ui.InteractResident", "与{name}交谈"),
        ("interactCitizen", "Polis.Ui.InteractCitizen", "与{name}交谈"),
        ("interactBoard", "Polis.Ui.InteractBoard", "查看城邦政务与政策"),
        ("interactKnock", "Polis.Ui.InteractKnock", "敲「{name}」的门"),
        ("talkName", "Polis.Ui.TalkName", "雅典娜"),
        ("athenaName", "Polis.Ui.AthenaName", "雅典娜"),
        ("talkPlaceholder", "Polis.Ui.TalkPlaceholder", "向雅典娜请教城邦局势或畅谈……"),
        ("talkSend", "Polis.Ui.TalkSend", "交谈"),
        ("talkHint", "Polis.Ui.TalkHint", "Enter 发送 · Esc 告别"),
        ("speakName", "Polis.Ui.SpeakName", "执政官"),
        ("speakIdle", "Polis.Ui.SpeakIdle", "在街上开口，附近市民会循声回应"),
        ("speakPlaceholder", "Polis.Ui.SpeakPlaceholder", "对城里的市民说点什么……"),
        ("speakSend", "Polis.Ui.SpeakSend", "发言"),
        ("speakHint", "Polis.Ui.SpeakHint", "Enter 发言 · 靠近雅典娜按 E 深度交谈 · 靠近地块按 E 清理建造"),
        ("citizenChat", "Polis.Ui.CitizenChat", "聊几句"),
        ("chatStatus", "Polis.Ui.ChatStatus", "与{name}交谈"),
        ("chatPlaceholder", "Polis.Ui.ChatPlaceholder", "对{name}说……"),
        ("chatWaiting", "Polis.Ui.ChatWaiting", "{name}正在思索……"),
        ("chatSend", "Polis.Ui.ChatSend", "说"),
        ("chatHint", "Polis.Ui.ChatHint", "Enter 说 · Esc 告辞"),
        ("askTimeout", "Polis.Ui.AskTimeout", "他思索片刻，只是笑了笑。"),
        ("residentTitle", "Polis.Ui.ResidentTitle", "{trade}{name}"),
        ("censusLine", "Polis.Ui.CensusLine", "城中常住 {total} 位市民（街上 {street} 位），巡逻卫兵 {guards} 位，城墙弓手 {archers} 位"),
        ("citizenInfoTrade", "Polis.Ui.CitizenInfoTrade", "{trade} · {age} · 性子{temper}"),
        ("citizenInfoHome", "Polis.Ui.CitizenInfoHome", "住在「{home}」"),
        ("ageYoung", "Polis.Ui.AgeYoung", "年轻"),
        ("ageAdult", "Polis.Ui.AgeAdult", "壮年"),
        ("ageOld", "Polis.Ui.AgeOld", "年长"),
        ("knockSound", "Polis.Ui.KnockSound", "咚、咚"),
        ("doorNobody", "Polis.Ui.DoorNobody", "（屋内无人应门）"),
        ("doorWho", "Polis.Ui.DoorWho", "谁呀？|谁在敲门？|来了来了。"),
        ("doorPestered", "Polis.Ui.DoorPestered", "别敲了！|又敲？听见了！"),
        ("doorTitle", "Polis.Ui.DoorTitle", "{name}的门"),
        ("doorPickHint", "Polis.Ui.DoorPickHint", "屋里有人，你想找哪一位？"),
        ("doorPick", "Polis.Ui.DoorPick", "找这位"),
        ("doorCall", "Polis.Ui.DoorCall", "请他出来"),
        ("doorTalk", "Polis.Ui.DoorTalk", "隔着门说话"),
        ("doorLeave", "Polis.Ui.DoorLeave", "算了"),
        ("doorAnswerWarm", "Polis.Ui.DoorAnswerWarm", "执政官大人！有什么吩咐？|哎呀，是你，等一下。|你来啦？"),
        ("doorAnswerPlain", "Polis.Ui.DoorAnswerPlain", "什么事？|有事吗？|嗯，我在。"),
        ("doorAnswerCool", "Polis.Ui.DoorAnswerCool", "……有事吗？|嗯？说吧。"),
        ("doorAnswerHostile", "Polis.Ui.DoorAnswerHostile", "又是你，说吧。|来找我做什么？"),
        ("doorComing", "Polis.Ui.DoorComing", "好，我这就开门出来。|稍等，马上出来。"),
        ("doorRefuseCool", "Polis.Ui.DoorRefuseCool", "不了，手头正忙。|改天再谈吧。"),
        ("doorRefuseHostile", "Polis.Ui.DoorRefuseHostile", "我不出去，请回吧。|没什么好谈的。"),
        ("doorChatStatus", "Polis.Ui.DoorChatStatus", "隔着门与{name}说话"),
        ("doorChatPlaceholder", "Polis.Ui.DoorChatPlaceholder", "隔着门对{name}说……"),
        ("doorChatWaiting", "Polis.Ui.DoorChatWaiting", "门里的{name}在思索……"),
        ("relationsButton", "Polis.Ui.RelationsButton", "人际"),
        ("relationsTitle", "Polis.Ui.RelationsTitle", "城邦人际图谱"),
        ("relationsToYou", "Polis.Ui.RelationsToYou", "对执政官的态度"),
        ("relationsPick", "Polis.Ui.RelationsPick", "点选一位市民，查看其立场、原因、好友与死对头。"),
        ("relationsEmpty", "Polis.Ui.RelationsEmpty", "城邦尚无居民。"),
        ("relationsFriends", "Polis.Ui.RelationsFriends", "交好之人"),
        ("relationsRivals", "Polis.Ui.RelationsRivals", "死对头"),
        ("relationsNone", "Polis.Ui.RelationsNone", "（无）"),
        ("relationsWhy", "Polis.Ui.RelationsWhy", "因为：{why}"),
        ("relationsWhyTwo", "Polis.Ui.RelationsWhyTwo", "因为：{a}，{b}"),
        ("relationsResidents", "Polis.Ui.RelationsResidents", "城邦十位贤达"),
        ("relationsCitizens", "Polis.Ui.RelationsCitizens", "普通市民"),
        ("relationsIndoors", "Polis.Ui.RelationsIndoors", "在屋里"),
        ("bandClose", "Polis.Ui.BandClose", "亲近"),
        ("bandFriendly", "Polis.Ui.BandFriendly", "友好"),
        ("bandNeutral", "Polis.Ui.BandNeutral", "寻常"),
        ("bandCool", "Polis.Ui.BandCool", "冷淡"),
        ("bandHostile", "Polis.Ui.BandHostile", "敌视"),
        ("relationsAthena", "Polis.Ui.RelationsAthena", "怎么看雅典娜：{band}"),
        ("regardClose", "Polis.Ui.RegardClose", "深敬"),
        ("regardFriendly", "Polis.Ui.RegardFriendly", "敬重"),
        ("regardNeutral", "Polis.Ui.RegardNeutral", "平淡"),
        ("regardCool", "Polis.Ui.RegardCool", "不服"),
        ("regardHostile", "Polis.Ui.RegardHostile", "抵触"),
    };

    public static IReadOnlyList<(string JsKey, string Key, string Fallback)> Citizen { get; } = new[]
    {
        ("namesMale", "Polis.Citizen.NamesMale", "列昂|梭伦|泰勒斯|柏拉图|米隆|达蒙|科农|尼基亚|吕山德|赫克托|克里昂|克里同|斐德若|吕西斯|美诺|色诺芬|赫蒙|斐洛|安提丰|卡隆达|凯瑞丰|狄翁|格劳孔|克贝|客蒙|拉刻斯|莱昂|吕库古|米太亚|斐多|菲狄亚|福基翁|品达|皮浪|芝诺|提蒙|希厄隆|欧迈尼|斯特凡|阿伽通|狄奥多|伊壁鸠|欧几里|高尔吉|希庇亚|卡利亚|克里底|美勒托|保萨尼|伯里克|西米亚|蒂迈欧|菲利波|阿佩莱|卡利马|安德罗|尼坎德|波吕克|伯拉西|福尔米|卡布里|提摩透|佩洛皮|阿基米|欧弗拉|帕拉西|西蒙尼|索福克|斯彪西|忒奥多|修昔底|阿波罗|赫拉克|希波克|伊克提|伊索克|普罗狄|普罗泰|宙克西|阿尔基|阿那克|阿里斯|德摩斯|恩培多|埃拉托|欧多克|欧里庇|赫卡泰|赫谟根|卡利克|克里斯|克特西|墨兰提|美涅克|尼各马|菲洛劳|玻勒马|波利克|普拉克|斯特西|地米斯|色拉叙|克桑提|忒阿格|克列奥|伊菲克|伊巴密|德米特|卡尔米|欧绪弗|泰阿泰|埃斯基|阿尔刻|卡斯特|亚历山|奥德修|阿喀琉|阿伽门|帕特罗|狄俄墨|帕里斯|墨涅拉"),
        ("namesFemale", "Polis.Citizen.NamesFemale", "海伦|萨福|克洛伊|菲莉丝|达芙妮|克莱奥|伊瑞涅|塔伊丝|墨利萨|卡丽丝|科林娜|米尔托|达摩|埃里娜|勒达|墨伽拉|墨林娜|墨洛珀|墨罗|瑙西卡|涅埃拉|诺西丝|潘忒亚|淮德拉|菲林娜|芙丽涅|罗多珀|忒阿诺|佐伊|阿伽忒|安图萨|多尔卡|欧部勒|伽勒涅|戈尔戈|赫洛|伊俄勒|克莱托|科瑞|墨利忒|尼开亚|尼俄柏|俄诺涅|潘菲勒|菲拉|罗得|塔利亚|忒萨勒|伊安忒|吕西珀|阿尼忒|阿瑞忒|希帕提|安提戈|贝勒尼|克律西|欧妮刻|欧律狄|格吕刻|希帕基|伊斯墨|卡利斯|卡珊德|库狄珀|拉伊丝|兰庇托|密耳里|尼卡瑞|奥林匹|珀涅罗|普拉克|忒勒西|忒奥多|提玛瑞|克桑提|阿尔克|阿玛瑞|阿尔基|阿塔兰|卡里克|欧克勒|卡利洛|吕山德|谟涅萨|菲莱妮|波吕克|斯特拉|忒奥法|提曼德|克塞尼|阿格莱|安提俄|卡利俄|墨尔波|乌拉妮|菲罗墨|海伦娜|狄俄提|阿斯帕|阿伽里|阿格诺|安德洛|阿里阿|阿尔西|阿克西|得伊阿|厄勒克|厄尔庇|欧阿德|欧多基|欧佛洛|哈耳摩|赫耳弥|伊俄卡|克莱奥|克莉奥|吕西斯|墨特罗|珀里克|德摩娜"),
        ("nameNth", "Polis.Citizen.NameNth", "{0}{1}"),
        ("greet", "Polis.Citizen.Greet", "你好呀。|日安。|又见面了。|今天天气不错。|你也出来走走？"),
        ("greetWarm", "Polis.Citizen.GreetWarm", "是你呀！今天气色真好。|哎，你来啦！|见到你真高兴。|快过来坐坐！|正想着你呢。"),
        ("marketHawkBread", "Polis.Citizen.Market.HawkBread", "刚出炉的面包，还热着呢！|大麦饼、小麦面包，都有！|新烤的芝麻饼，尝一个？"),
        ("marketHawkPottery", "Polis.Citizen.Market.HawkPottery", "上好的陶罐，敲起来当当响！|油瓶、水罐、酒碗，都是自家窑里烧的！|看看这釉色，城里找不出第二家！"),
        ("marketHawkCloth", "Polis.Citizen.Market.HawkCloth", "细羊毛织的布，又软又厚！|看看这花纹，织了整整一个月！|做件新袍子吧，过节穿正好！"),
        ("marketHawkSandals", "Polis.Citizen.Market.HawkSandals", "结实的凉鞋，走到斯巴达都不坏！|量脚做鞋，包你合脚！|皮子是新鞣的，闻闻这味儿！"),
        ("marketHawkGrain", "Polis.Citizen.Market.HawkGrain", "新磨的面粉，细得像雪！|大麦、小麦，论斗卖！|磨坊里刚磨的，还带着麦香！"),
        ("marketHawkWood", "Polis.Citizen.Market.HawkWood", "木碗木勺，轻便又耐用！|结实的板凳，坐一辈子！|橄榄木雕的，纹路多漂亮！"),
        ("marketHawkGoods", "Polis.Citizen.Market.HawkGoods", "什么都有，过来看看！|油灯、篮子、针线，样样齐全！|远道运来的货，就这几件！"),
        ("marketHawkOil", "Polis.Citizen.Market.HawkOil", "头道橄榄油，香得很！|上好的葡萄酒，兑上水正好喝！|油和酒，论罐卖也论勺卖！"),
        ("marketHawkProduce", "Polis.Citizen.Market.HawkProduce", "新摘的无花果，甜着呢！|葡萄、橄榄、卷心菜，都是今早地里的！|石榴熟了，红得跟火似的！"),
        ("marketHawkFish", "Polis.Citizen.Market.HawkFish", "今早刚上岸的鱼，鲜着呢！|沙丁鱼、金枪鱼，便宜卖了！|鱼要趁早买，过了晌午可就没了！"),
        ("marketPitch", "Polis.Citizen.Market.Pitch", "喜欢就拿起来看看。|这是今天最好的一批。|你眼光真好，这个卖得最快。"),
        ("marketAsk", "Polis.Citizen.Market.Ask", "这个怎么卖？|这个多少钱？|这些一共要多少？"),
        ("marketPrice", "Polis.Citizen.Market.Price", "两个奥波尔。|三个奥波尔，不还价。|一个德拉克马拿走。|给你算一个奥波尔吧。"),
        ("marketHaggle", "Polis.Citizen.Market.Haggle", "便宜点吧？|太贵了，少算一点。|我是老主顾了，便宜些嘛。"),
        ("marketConcede", "Polis.Citizen.Market.Concede", "好吧好吧，就当交个朋友。|行，看你诚心，便宜你了。"),
        ("marketRefuse", "Polis.Citizen.Market.Refuse", "这已经是最低价了。|不能再少了，本钱都不够。"),
        ("marketThanks", "Polis.Citizen.Market.Thanks", "拿好，慢走！|多谢惠顾，下回再来！|用得好再来啊！"),
        ("marketBought", "Polis.Citizen.Market.Bought", "谢啦！|正是我想要的。|家里人准喜欢。"),
        ("marketPass", "Polis.Citizen.Market.Pass", "我再转转。|下回再说吧。|算了，不太合适。"),
    };

    public static IReadOnlyList<(string JsKey, string Key, string Fallback)> Places { get; } = new[]
    {
        ("house", "Polis.Place.House", "民居"),
        ("tavern", "Polis.Place.Tavern", "酒馆"),
        ("odeon", "Polis.Place.Odeon", "露天剧场"),
        ("clinic", "Polis.Place.Clinic", "医馆"),
        ("workshop", "Polis.Place.Workshop", "工匠作坊"),
        ("bakery", "Polis.Place.Bakery", "面包房"),
        ("pottery", "Polis.Place.Pottery", "陶坊"),
        ("weaver", "Polis.Place.Weaver", "织坊"),
        ("granary", "Polis.Place.Granary", "粮仓"),
        ("barracks", "Polis.Place.Barracks", "卫戍兵营"),
        ("shrine", "Polis.Place.Shrine", "雅典娜神龛"),
        ("sculptureGarden", "Polis.Place.SculptureGarden", "雕塑园"),
        ("warehouse", "Polis.Place.Warehouse", "海贸货栈"),
        ("stoa", "Polis.Place.Stoa", "市民柱廊"),
    };

    public static IReadOnlyList<(string JsKey, string Key, string Fallback)> PublicNames { get; } = new[]
    {
        ("agora", "Polis.Public.Agora", "中心广场"),
        ("temple", "Polis.Public.Temple", "卫城神庙"),
        ("library", "Polis.Public.Library", "圆形典籍馆"),
        ("forge", "Polis.Public.Forge", "城邦锻炉"),
        ("harbor", "Polis.Public.Harbor", "海港码头"),
        ("market", "Polis.Public.Market", "繁华市集"),
        ("wall", "Polis.Public.Wall", "北城箭楼"),
    };

    /// <summary>十位城邦常驻贤达（纯古希腊城邦人设，姓名严格 ≤ 4 字）。</summary>
    public static IReadOnlyList<(string Kind, string NameKey, string NameFallback, string GreekKey, string GreekFallback, string IntroKey, string IntroFallback, string PersonaKey, string PersonaFallback)> Residents { get; } = new[]
    {
        ("surveyor", "Polis.Resident.Surveyor.Name", "测绘官", "Polis.Resident.Surveyor.GreekName", "曼德",
            "Polis.Resident.Surveyor.Intro", "洪灾后的重建须讲章法：城中地势高低、沃土矿脉与城墙缺口我都丈量得一清二楚。|修城墙还是开新坊，问我就对了。",
            "Polis.Resident.Surveyor.Persona", "你是城邦首席测绘官曼德，负责规划洪灾后的自由建设、排水、道路与城防布局。你一丝不苟，说话爱带数字与方位。"),
        ("scribe", "Polis.Resident.Scribe.Name", "书记官", "Polis.Resident.Scribe.GreekName", "卡德摩",
            "Polis.Resident.Scribe.Intro", "每一道城邦政策、每一次胜败战报，都由我刻写进《城邦编年史》。|历史的每一笔都取决于执政官今日的抉择。",
            "Polis.Resident.Scribe.Persona", "你是城邦年轻书记官卡德摩，负责记录政策法典、战报与城邦编年史。你勤恳较真，对历史记载极其执着。"),
        ("accountant", "Polis.Resident.Accountant.Name", "司库官", "Polis.Resident.Accountant.GreekName", "帕西昂",
            "Polis.Resident.Accountant.Intro", "粮仓、木石、铜铁与银币——少算一枚奥波尔，城邦冬天就可能挨饿。|仓储满了就要及时扩建仓库。",
            "Polis.Resident.Accountant.Persona", "你是年迈精明的城邦司库帕西昂，掌管国库、物理仓库账目与海贸收支。你说话慢条斯理，三句不离账目，对浪费深恶痛绝。"),
        ("smith", "Polis.Resident.Smith.Name", "铁匠", "Polis.Resident.Smith.GreekName", "赫菲斯",
            "Polis.Resident.Smith.Intro", "城墙弓手的铜簇箭、步兵的重盾长矛，还有战舰的青铜撞角，全出自我这口锻炉！|真要是强敌来犯，军械库和兵营才扛得住。",
            "Polis.Resident.Smith.Persona", "你是锻炉大铁匠赫菲斯，为城邦卫兵锻造兵器护甲与攻防器械。你嗓门洪亮、性子直爽，看重务实与战备实力。"),
        ("sailor", "Polis.Resident.Sailor.Name", "老水手", "Polis.Resident.Sailor.GreekName", "阿尔科",
            "Polis.Resident.Sailor.Intro", "爱琴海的风向骗不了老水手——外邦商船借风靠港，可黑帆海盗舰队也藏在海雾之后！",
            "Polis.Resident.Sailor.Persona", "你是守望港口的资深水手阿尔科，熟悉外邦商船航期、三列桨战舰与海盗动向。你豪爽乐天，爱讲海战与航海见闻。"),
        ("librarian", "Polis.Resident.Librarian.Name", "典籍长", "Polis.Resident.Librarian.GreekName", "泽诺多",
            "Polis.Resident.Librarian.Intro", "典籍馆里藏着前代执政官的兴衰教训：只重财货失民心，只尚武力招怨怼，唯平衡能长久。",
            "Polis.Resident.Librarian.Persona", "你是年长温和的典籍馆长泽诺多，熟读希腊史诗、法律与治国先哲，说话轻声细语、爱引经据典点评政局。"),
        ("herald", "Polis.Resident.Herald.Name", "传令官", "Polis.Resident.Herald.GreekName", "塔尔比",
            "Polis.Resident.Herald.Intro", "新政颁布、海陆警报、城邦大事，全由我在广场向全城宣读！|城中民意冷暖，我最先听见风声。",
            "Polis.Resident.Herald.Persona", "你是广场传令官塔尔比，负责向全城播报新政策、警报与大事。你声音洪亮、极重礼数与民意动向。"),
        ("painter", "Polis.Resident.Painter.Name", "画师", "Polis.Resident.Painter.GreekName", "卡吕普",
            "Polis.Resident.Painter.Intro", "你看傍晚斜照在卫城神庙大理石上的橙金色——等剧场和浴场建起来，全爱琴海都会传颂这座城的美。",
            "Polis.Resident.Painter.Persona", "你是才华横溢的女画师卡吕普，痴迷爱琴海四季光影与城邦建筑美学，对艺术、娱乐与节庆充满热情。"),
        ("artisan", "Polis.Resident.Artisan.Name", "总工匠", "Polis.Resident.Artisan.GreekName", "代达罗",
            "Polis.Resident.Artisan.Intro", "从脚手架、宽阔城墙栈道到箭塔弩炮，只要木石运到工地、人手充足，我们立刻动工！",
            "Polis.Resident.Artisan.Persona", "你是城邦巧手总工匠代达罗，主持各类建筑施工、城墙修缮与军械制造。你沉默专注、手艺精湛。"),
        ("priestess", "Polis.Resident.Priestess.Name", "女祭司", "Polis.Resident.Priestess.GreekName", "忒弥斯",
            "Polis.Resident.Priestess.Intro", "洪水虽毁城廓，卫城神庙的香火未绝，雅典娜仍在注视着这座城。",
            "Polis.Resident.Priestess.Persona", "你是卫城神庙女祭司忒弥斯，侍奉雅典娜、观测风雾天象并安抚民心。你庄重沉静、言辞富有预兆意味。"),
    };

    public static Dictionary<string, Dictionary<string, string>> BuildTables(Func<string, string, string> localize)
    {
        static Dictionary<string, string> Table(IEnumerable<(string JsKey, string Key, string Fallback)> entries, Func<string, string, string> l)
            => entries.ToDictionary(e => e.JsKey, e => l(e.Key, e.Fallback), StringComparer.Ordinal);
        return new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            ["ui"] = Table(Ui, localize),
            ["places"] = Table(Places, localize),
            ["publicNames"] = Table(PublicNames, localize),
            ["citizen"] = Table(Citizen, localize),
        };
    }
}
