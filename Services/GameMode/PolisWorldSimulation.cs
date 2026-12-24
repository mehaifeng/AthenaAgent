using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>一次模拟推进的结果（含新存档状态、待推送的通知和是否跨天/完成建筑/推进主线）。</summary>
public sealed record PolisSimStepResult(
    PolisSaveDocument Doc,
    bool DayRolled,
    IReadOnlyList<string> Notices,
    IReadOnlyList<string> CompletedPlots,
    bool TriggerDirectorEvent,
    bool TriggerActEnding);

/// <summary>一次玩家动作的执行结果。</summary>
public sealed record PolisActionResult(
    bool Ok,
    PolisSaveDocument Doc,
    string Message,
    string? RumorTopic = null);

/// <summary>
/// 城邦确定性权威模拟内核（纯函数，无 UI / 无磁盘依赖）：
/// 掌管独立时钟、四季与气候演化、日常经济生产消耗、废墟清理与建造施工、外邦商船贸易、
/// 法令生效、世界物体交互、街头斗殴/海盗袭城冲突以及三幕主线进度判定。
/// </summary>
public static class PolisWorldSimulation
{
    /// <summary>现实 1 秒（1× 流速）对应游戏内 3 分钟（1 游戏日 = 8 分钟，夜晚清晰可见但不拖沓）。</summary>
    public const double GameHoursPerRealSecond = 3.0 / 60.0;
    public const int DaysPerSeason = 6;

    public static bool IsNightHour(double hour) => hour < 5.75 || hour >= 19.75;

    public static PolisSimStepResult AdvanceTime(PolisSaveDocument doc, double realSeconds, double timeScale)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (realSeconds <= 0 || timeScale <= 0)
            return new PolisSimStepResult(doc, false, Array.Empty<string>(), Array.Empty<string>(), false, false);

        var deltaHours = Math.Min(realSeconds, 5.0) * GameHoursPerRealSecond * Math.Clamp(timeScale, 0.25, 4.0);
        var notices = new List<string>();
        var completedPlots = new List<string>();

        // 1) 推进施工中的地块
        var plots = doc.Plots.ToList();
        var resources = doc.Resources;
        var story = doc.Story;
        for (var i = 0; i < plots.Count; i++)
        {
            var p = plots[i];
            if (p.Condition != PolisPlotCondition.UnderConstruction || !p.TargetKind.HasValue) continue;
            var spec = PolisBuildings.SpecOf(p.TargetKind.Value);
            var nextProgress = p.ConstructionProgress + deltaHours / Math.Max(1.0, spec.BuildHours);
            if (nextProgress >= 1.0)
            {
                var isUpgrade = p.Kind == p.TargetKind && p.Level >= 1 && !string.IsNullOrEmpty(p.CustomName);
                var nextLevel = isUpgrade ? Math.Min(PolisBuildings.MaxLevel, p.Level + 1) : 1;
                var name = string.IsNullOrWhiteSpace(p.CustomName) ? spec.ZhName : p.CustomName;
                plots[i] = p with
                {
                    Condition = PolisPlotCondition.Healthy,
                    Kind = p.TargetKind,
                    TargetKind = null,
                    Level = nextLevel,
                    ConstructionProgress = 0,
                    Health = 100,
                    CustomName = name
                };
                resources = (resources with
                {
                    Morale = resources.Morale + spec.MoraleBonus / 2,
                    Renown = resources.Renown + spec.RenownBonus,
                    Defense = resources.Defense + spec.DefenseBonus
                }).Clamp();
                completedPlots.Add(p.PlotId);
                notices.Add($"「{name}」已竣工落成（Lv.{nextLevel}）！");
                story = AppendChronicle(story, doc.Day, doc.Season, "新筑落成", $"「{name}」（{spec.ZhName} Lv.{nextLevel}）竣工启用。");
            }
            else
            {
                plots[i] = p with { ConstructionProgress = nextProgress };
            }
        }

        // 2) 推进时钟与跨天结算
        var nextHour = doc.HourOfDay + deltaHours;
        var dayRolled = false;
        var day = doc.Day;
        var season = doc.Season;
        var weather = doc.Weather;
        var ship = doc.MerchantShip;
        var conflicts = doc.Conflicts.ToList();
        var triggerDirector = false;
        var triggerEnding = false;

        if (nextHour >= 24.0)
        {
            nextHour -= 24.0;
            day++;
            dayRolled = true;
            season = (PolisSeason)(((day - 1) / DaysPerSeason) % 4);
            weather = RollWeather(doc.Seed, day, season);

            // 每日建筑产出与消费
            var standing = plots.Where(p => p.IsStanding && p.Kind.HasValue).ToList();
            var pop = standing.Sum(PolisCitizens.HeadCount);
            var dSilver = 12;
            var dFood = season == PolisSeason.Winter ? 8 : 22; // 城北农田保底产出
            var dTimber = 6;
            var dStone = 4;
            var dCrafts = 0;
            var dMorale = 0;
            var dDefense = 10;

            foreach (var p in standing)
            {
                var spec = PolisBuildings.SpecOf(p.Kind!.Value);
                var mult = 1.0 + (p.Level - 1) * 0.45;
                if (p.Condition == PolisPlotCondition.Damaged) mult *= 0.5;
                dSilver += (int)Math.Round(spec.DailySilver * mult);
                dFood += (int)Math.Round(spec.DailyFood * mult);
                dTimber += (int)Math.Round(spec.DailyTimber * mult);
                dStone += (int)Math.Round(spec.DailyStone * mult);
                dCrafts += (int)Math.Round(spec.DailyCrafts * mult);
                dDefense += (int)Math.Round(spec.DefenseBonus * mult);
            }

            // 生效法令结算
            foreach (var decreeId in doc.ActiveDecrees)
            {
                if (PolisDecrees.Find(decreeId) is not { } dec) continue;
                dSilver += dec.DailySilverDelta;
                dFood += dec.DailyFoodDelta;
                dMorale += dec.MoraleDelta / 3;
                dDefense += dec.DefenseDelta;
            }

            // 市民粮食消耗
            var foodNeed = Math.Max(8, (int)Math.Ceiling(pop * 1.4));
            var nextFood = resources.Food + dFood - foodNeed;
            if (nextFood < 0)
            {
                dMorale -= 8;
                notices.Add($"第 {day} 日粮仓告急！城中出现饥色，民心下跌。");
                nextFood = 0;
            }
            else if (weather == PolisWeather.Rain)
            {
                nextFood += 6;
                notices.Add($"第 {day} 日降下地中海阵雨，城北麦田获得滋润。");
            }

            resources = (resources with
            {
                Silver = resources.Silver + dSilver,
                Food = nextFood,
                Timber = resources.Timber + dTimber,
                Stone = resources.Stone + dStone,
                Crafts = resources.Crafts + dCrafts,
                Morale = resources.Morale + dMorale,
                Defense = dDefense
            }).Clamp();

            // 外邦商船周期停靠（每 3 天靠岸停留 2 天）
            if (!ship.Docked && day % 3 == 0)
            {
                string[] origins = { "米利都商船", "科林斯商船", "罗德岛商船", "提洛斯商船" };
                var roll = (int)(PolisCitizens.SeedOf($"ship-{doc.Seed}-{day}") % 100);
                ship = new PolisMerchantShip(
                    Docked: true,
                    OriginName: origins[day % origins.Length],
                    ArrivedDay: day,
                    LeavesOnDay: day + 2,
                    CraftBuyPrice: 16 + (roll % 9),
                    FoodBuyPrice: 5 + (roll % 4),
                    TimberSellPrice: 6 + (roll % 4),
                    StoneSellPrice: 8 + (roll % 4));
                notices.Add($"「{ship.OriginName}」已靠泊港口！可前往栈桥以工艺品换取银币或采购建材。");
            }
            else if (ship.Docked && day >= ship.LeavesOnDay)
            {
                ship = ship with { Docked = false };
                notices.Add("外邦商船已起锚离港。");
            }

            // 清理过期已结束冲突，并在特定紧张度/幕次触发城防海盗劫掠
            conflicts = conflicts.Where(c => !c.Resolved || day - c.StartedDay <= 1).ToList();
            if (doc.Onboarding.Completed && !conflicts.Any(c => !c.Resolved && c.Kind == "raid"))
            {
                var raidDue = (day == 10 || day == 17 || (day > 20 && day % 7 == 0));
                if (raidDue)
                {
                    conflicts.Add(new PolisConflictIncident(
                        Id: $"raid_d{day}",
                        Kind: "raid",
                        Title: day >= 17 ? "黑帆海盗舰队突袭港口与北门！" : "爱琴海盗贼袭扰北城墙！",
                        X: 9,
                        Z: -49,
                        AggressorIds: new[] { $"raider_{day}_1", $"raider_{day}_2", $"raider_{day}_3" },
                        VictimIds: Array.Empty<string>(),
                        Severity: day >= 17 ? 3 : 2,
                        StartedDay: day,
                        GuardDispatched: false,
                        Cause: day >= 17
                            ? "黑帆海盗舰队觊觎城邦贸易银库，趁潮逼近北城门与港湾。"
                            : "北境海盗见城邦日渐兴盛，沿海岸线潜近北城墙试探城防。"));
                    notices.Add("瞭望哨发现北境异动：海盗正朝北城墙逼近，城墙哨兵即将拉响警报！");
                }
            }

            triggerDirector = doc.Onboarding.Completed && day >= 2;
        }

        // 3) 评估三幕主线推进
        var (nextStory, actNotices, endingNow) = EvaluateStoryProgress(doc with
        {
            Day = day,
            Season = season,
            Plots = plots,
            Resources = resources,
            Story = story
        });
        notices.AddRange(actNotices);
        triggerEnding = endingNow;

        // 释放期满的拘留市民，并发出城北监牢刑满返城通告
        var releasedCount = doc.DetainedUntilDay.Count(kv => kv.Value <= day);
        var detained = doc.DetainedUntilDay.Where(kv => kv.Value > day).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        if (releasedCount > 0)
            notices.Add(releasedCount == 1
                ? "拘留期满：1 位市民已走出城北「城邦监牢」，重返城内生活。"
                : $"拘留期满：{releasedCount} 位市民已走出城北「城邦监牢」，重返城内生活。");

        // 3) 推进 V2 自由建造工地与升级进度，并在跨天时自然产出政治点数
        var politicalPower = doc.PoliticalPower;
        if (dayRolled)
        {
            var dailyPp = 6;
            foreach (var mb in doc.Map.Buildings.Where(b => b.IsOperational))
            {
                var pGain = PolisBuildingCatalog.SpecOf(mb.Type).PoliticalPowerPerDay;
                if (pGain > 0) dailyPp += pGain * mb.Level;
            }
            politicalPower = Math.Min(300, politicalPower + dailyPp);
        }

        var updated = doc with
        {
            Day = day,
            HourOfDay = nextHour,
            Season = season,
            Weather = weather,
            Plots = plots,
            Resources = resources,
            PoliticalPower = politicalPower,
            MerchantShip = ship,
            Conflicts = conflicts,
            Story = nextStory,
            DetainedUntilDay = detained
        };

        var (mapSteppedDoc, _, completedV2) = LogisticsAndLaborEngine.StepSimulation(
            updated,
            deltaHours,
            dayRolled,
            notices,
            prevHourOfDay: doc.HourOfDay);
        if (completedV2.Count > 0)
            completedPlots.AddRange(completedV2);

        if (dayRolled || mapSteppedDoc.Map.Buildings.Any(b => b.OnFire) || mapSteppedDoc.Conflicts.Any(c => !c.Resolved && c.Kind is "riot" or "arson"))
            mapSteppedDoc = DomesticOrderEngine.StepDomesticOrder(mapSteppedDoc, deltaHours, dayRolled, notices);

        // 4) 全自主陆地攻城战与爱琴海三列桨海战/两栖抢滩登陆步进（无需主角介入！）
        if (mapSteppedDoc.Fleet.Count > 0)
            mapSteppedDoc = NavalCombatEngine.StepNavalWarfare(mapSteppedDoc, deltaHours, notices);
        if (mapSteppedDoc.ActiveSiege is { Resolved: false })
            mapSteppedDoc = LandCombatEngine.StepLandSiege(mapSteppedDoc, deltaHours, notices);

        return new PolisSimStepResult(mapSteppedDoc, dayRolled, notices, completedPlots, triggerDirector, triggerEnding);
    }

    public static PolisActionResult ClearRuin(PolisSaveDocument doc, string plotId)
    {
        var idx = FindPlotIndex(doc.Plots, plotId);
        if (idx < 0) return new PolisActionResult(false, doc, "未找到该地块。");
        var p = doc.Plots[idx];
        if (p.Condition != PolisPlotCondition.Ruin) return new PolisActionResult(false, doc, "此处不是可清理的废墟。");

        var plots = doc.Plots.ToList();
        plots[idx] = p with { Condition = PolisPlotCondition.Empty, Kind = null, TargetKind = null, CustomName = null, Health = 100 };
        var res = (doc.Resources with { Timber = doc.Resources.Timber + 18, Stone = doc.Resources.Stone + 16, Morale = doc.Resources.Morale + 2 }).Clamp();
        var updated = doc with
        {
            Plots = plots,
            Resources = res,
            Story = AppendChronicle(doc.Story, doc.Day, doc.Season, "清理废墟", "清理震后残垣，回收木材 18、石材 16，腾出城邦新地块。")
        };
        return new PolisActionResult(true, updated, "废墟清理完毕，回收了木材 18、石材 16！现在可以在此建造新建筑。", "清理了震后废墟");
    }

    public static PolisActionResult StartBuild(PolisSaveDocument doc, string plotId, PolisBuildingKind kind)
    {
        var idx = FindPlotIndex(doc.Plots, plotId);
        if (idx < 0) return new PolisActionResult(false, doc, "未找到该地块。");
        var p = doc.Plots[idx];
        if (p.Condition != PolisPlotCondition.Empty) return new PolisActionResult(false, doc, "只有已清理的空地才能动工兴建。");

        var spec = PolisBuildings.SpecOf(kind);
        var r = doc.Resources;
        if (r.Silver < spec.SilverCost || r.Timber < spec.TimberCost || r.Stone < spec.StoneCost)
            return new PolisActionResult(false, doc, $"资源不足：建造「{spec.ZhName}」需要银币 {spec.SilverCost}、木材 {spec.TimberCost}、石材 {spec.StoneCost}。");

        var plots = doc.Plots.ToList();
        plots[idx] = p with
        {
            Condition = PolisPlotCondition.UnderConstruction,
            TargetKind = kind,
            ConstructionProgress = 0.05,
            CustomName = spec.ZhName
        };
        var nextRes = (r with { Silver = r.Silver - spec.SilverCost, Timber = r.Timber - spec.TimberCost, Stone = r.Stone - spec.StoneCost }).Clamp();
        var factions = AdjustFaction(doc.Factions, spec.AffinityFaction, 5);
        var onboarding = doc.Onboarding;
        if (!onboarding.Completed && onboarding.Step == 1)
            onboarding = onboarding with { Step = 2 };

        var updated = doc with { Plots = plots, Resources = nextRes, Factions = factions, Onboarding = onboarding };
        return new PolisActionResult(true, updated, $"「{spec.ZhName}」已立起脚手架动工，城中匠人正在赶来施工！", $"城里动工兴建{spec.ZhName}");
    }

    public static PolisActionResult UpgradeBuilding(PolisSaveDocument doc, string plotId)
    {
        var idx = FindPlotIndex(doc.Plots, plotId);
        if (idx < 0) return new PolisActionResult(false, doc, "未找到该建筑。");
        var p = doc.Plots[idx];
        if (p.Condition != PolisPlotCondition.Healthy || !p.Kind.HasValue) return new PolisActionResult(false, doc, "当前建筑状态不可扩建升级。");
        if (p.Level >= PolisBuildings.MaxLevel) return new PolisActionResult(false, doc, "该建筑已升至最高等级。");

        var (sCost, tCost, stCost) = PolisBuildings.UpgradeCost(p.Kind.Value, p.Level);
        var r = doc.Resources;
        if (r.Silver < sCost || r.Timber < tCost || r.Stone < stCost)
            return new PolisActionResult(false, doc, $"升级需要银币 {sCost}、木材 {tCost}、石材 {stCost}。");

        var plots = doc.Plots.ToList();
        plots[idx] = p with { Condition = PolisPlotCondition.UnderConstruction, TargetKind = p.Kind, ConstructionProgress = 0.05 };
        var updated = doc with
        {
            Plots = plots,
            Resources = (r with { Silver = r.Silver - sCost, Timber = r.Timber - tCost, Stone = r.Stone - stCost }).Clamp()
        };
        return new PolisActionResult(true, updated, $"「{p.CustomName}」已开始扩建至 Lv.{p.Level + 1}！", $"扩建{p.CustomName}");
    }

    public static PolisActionResult RepairBuilding(PolisSaveDocument doc, string plotId)
    {
        var idx = FindPlotIndex(doc.Plots, plotId);
        if (idx < 0) return new PolisActionResult(false, doc, "未找到该建筑。");
        var p = doc.Plots[idx];
        if (p.Condition != PolisPlotCondition.Damaged || !p.Kind.HasValue) return new PolisActionResult(false, doc, "该建筑无需修缮。");

        var (sCost, tCost, stCost) = PolisBuildings.RepairCost(p.Kind.Value);
        var r = doc.Resources;
        if (r.Silver < sCost || r.Timber < tCost || r.Stone < stCost)
            return new PolisActionResult(false, doc, $"修缮需要银币 {sCost}、木材 {tCost}、石材 {stCost}。");

        var plots = doc.Plots.ToList();
        plots[idx] = p with { Condition = PolisPlotCondition.Healthy, Health = 100 };
        var updated = doc with
        {
            Plots = plots,
            Resources = (r with { Silver = r.Silver - sCost, Timber = r.Timber - tCost, Stone = r.Stone - stCost, Morale = r.Morale + 4 }).Clamp()
        };
        return new PolisActionResult(true, updated, $"「{p.CustomName}」修缮一新！", $"修缮了{p.CustomName}");
    }

    public static PolisActionResult TradeWithMerchantShip(PolisSaveDocument doc, string tradeAction)
    {
        var ship = doc.MerchantShip;
        if (!ship.Docked) return new PolisActionResult(false, doc, "港口此刻没有停靠的外邦商船。");
        var r = doc.Resources;
        return tradeAction switch
        {
            "sell_crafts" when r.Crafts >= 5 => new PolisActionResult(true,
                doc with { Resources = (r with { Crafts = r.Crafts - 5, Silver = r.Silver + 5 * ship.CraftBuyPrice, Renown = r.Renown + 2 }).Clamp() },
                $"向「{ship.OriginName}」售出 5 件工艺品，入账银币 {5 * ship.CraftBuyPrice}。", "与外邦商船做成一笔工艺买卖"),
            "buy_timber" when r.Silver >= 10 * ship.TimberSellPrice => new PolisActionResult(true,
                doc with { Resources = (r with { Silver = r.Silver - 10 * ship.TimberSellPrice, Timber = r.Timber + 10 }).Clamp() },
                $"购入 10 份爱琴海松木，花费银币 {10 * ship.TimberSellPrice}。"),
            "buy_stone" when r.Silver >= 10 * ship.StoneSellPrice => new PolisActionResult(true,
                doc with { Resources = (r with { Silver = r.Silver - 10 * ship.StoneSellPrice, Stone = r.Stone + 10 }).Clamp() },
                $"购入 10 份大理石材，花费银币 {10 * ship.StoneSellPrice}。"),
            "buy_food" when r.Silver >= 10 * ship.FoodBuyPrice => new PolisActionResult(true,
                doc with { Resources = (r with { Silver = r.Silver - 10 * ship.FoodBuyPrice, Food = r.Food + 20 }).Clamp() },
                $"向商船购入 20 份谷物橄榄，花费银币 {10 * ship.FoodBuyPrice}。"),
            _ => new PolisActionResult(false, doc, "资源或银币不足，无法完成这笔港口交易。")
        };
    }

    public static PolisActionResult InteractWorldProp(PolisSaveDocument doc, string propId)
    {
        // 检查是否是活动事件的物证线索
        var events = doc.Events.ToList();
        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            if (ev.Resolved) continue;
            var clues = ev.Clues.ToList();
            var ci = clues.FindIndex(c => string.Equals(c.Id, propId, StringComparison.Ordinal));
            if (ci >= 0)
            {
                if (clues[ci].Found) return new PolisActionResult(true, doc, $"已勘验过线索「{clues[ci].Title}」：{clues[ci].Description}");
                clues[ci] = clues[ci] with { Found = true };
                events[i] = ev with { Clues = clues };
                return new PolisActionResult(true, doc with { Events = events, Resources = (doc.Resources with { Renown = doc.Resources.Renown + 2 }).Clamp() },
                    $"发现关键线索「{clues[ci].Title}」：{clues[ci].Description}", $"查出了关于「{ev.Title}」的新线索");
            }
        }

        // 每日可互动城邦设施（水井/橄榄篮/神庙火盆/港口货箱）
        if (doc.PropCooldownDay.TryGetValue(propId, out var lastDay) && lastDay >= doc.Day)
            return new PolisActionResult(false, doc, "今天已经照料过此处设施，明日再来吧。");

        var cd = new Dictionary<string, int>(doc.PropCooldownDay, StringComparer.Ordinal) { [propId] = doc.Day };
        var r = doc.Resources;
        return propId switch
        {
            "world:well" => new PolisActionResult(true, doc with { PropCooldownDay = cd, Resources = (r with { Morale = r.Morale + 3, Food = r.Food + 6 }).Clamp() },
                "你亲手帮市民从广场水井打水清淤，街坊纷纷称赞（粮食 +6，民心 +3）。"),
            "world:olive_basket" => new PolisActionResult(true, doc with { PropCooldownDay = cd, Resources = (r with { Food = r.Food + 12, Silver = r.Silver + 10 }).Clamp() },
                "采收了城北新鲜橄榄与麦穗（粮食 +12，银币 +10）。"),
            "world:temple_brazier" => new PolisActionResult(true, doc with
            {
                PropCooldownDay = cd,
                Resources = (r with { Morale = r.Morale + 4, Renown = r.Renown + 3 }).Clamp(),
                Factions = AdjustFaction(doc.Factions, PolisFaction.Elders, 4)
            }, "你在卫城神庙点燃橄榄香火向雅典娜致意，城中倍感祥和（民心 +4，声望 +3）。", "执政官亲自赴神庙献香祈福"),
            "world:harbor_crates" => new PolisActionResult(true, doc with { PropCooldownDay = cd, Resources = (r with { Timber = r.Timber + 8, Crafts = r.Crafts + 4 }).Clamp() },
                "清点整理码头漂流与滞留货箱，收获木材 +8、工艺品 +4。"),
            _ => new PolisActionResult(false, doc, "此处暂无可执行的互动。")
        };
    }

    public static PolisActionResult ResolveEventOption(PolisSaveDocument doc, string eventId, string optionId)
    {
        var events = doc.Events.ToList();
        var idx = events.FindIndex(e => string.Equals(e.Id, eventId, StringComparison.Ordinal) && !e.Resolved);
        if (idx < 0) return new PolisActionResult(false, doc, "该事件已经处理完毕。");
        var ev = events[idx];
        var opt = ev.Options.FirstOrDefault(o => string.Equals(o.Id, optionId, StringComparison.Ordinal));
        if (opt == null) return new PolisActionResult(false, doc, "无效的处置选项。");

        var r = doc.Resources;
        var nextRes = (r with
        {
            Silver = r.Silver + opt.SilverDelta,
            Food = r.Food + opt.FoodDelta,
            Timber = r.Timber + opt.TimberDelta,
            Stone = r.Stone + opt.StoneDelta,
            Crafts = r.Crafts + opt.CraftsDelta,
            Morale = r.Morale + opt.MoraleDelta,
            Renown = r.Renown + opt.RenownDelta,
            Defense = r.Defense + opt.DefenseDelta
        }).Clamp();

        events[idx] = ev with { Resolved = true, ChosenOptionId = opt.Id };
        var story = AppendChronicle(doc.Story, doc.Day, doc.Season, ev.Title, $"{opt.Label}：{opt.OutcomeSummary}");
        return new PolisActionResult(true, doc with { Events = events, Resources = nextRes, Story = story },
            opt.OutcomeSummary, opt.RumorSeed ?? $"关于「{ev.Title}」，执政官选择了{opt.Label}");
    }

    public static PolisActionResult EnactDecree(PolisSaveDocument doc, string decreeId)
    {
        var spec = PolisDecrees.Find(decreeId);
        if (spec == null) return new PolisActionResult(false, doc, "未知的城邦政策。");
        if (doc.ActiveDecrees.Contains(spec.Id, StringComparer.OrdinalIgnoreCase))
            return new PolisActionResult(false, doc, $"《{spec.ZhTitle}》已在施行中。");

        var decrees = doc.ActiveDecrees.Append(spec.Id).ToList();
        var factions = new Dictionary<PolisFaction, int>(doc.Factions);
        factions = new Dictionary<PolisFaction, int>(AdjustFaction(factions, spec.FavoredFaction, 10));
        factions = new Dictionary<PolisFaction, int>(AdjustFaction(factions, spec.OpposedFaction, -6));
        var resources = (doc.Resources with { Morale = doc.Resources.Morale + spec.MoraleDelta / 2, Renown = doc.Resources.Renown + 5 }).Clamp();
        var story = AppendChronicle(doc.Story, doc.Day, doc.Season, $"颁布《{spec.ZhTitle}》", "执政官正式颁布新政，各阶层民意随之分化。");
        return new PolisActionResult(true, doc with { ActiveDecrees = decrees, Factions = factions, Resources = resources, LastPolicyDay = doc.Day, Story = story },
            $"已颁布《{spec.ZhTitle}》！", $"执政官颁布了新政策《{spec.ZhTitle}》");
    }

    public static PolisActionResult ResolveStreetConflict(PolisSaveDocument doc, string incidentId, string action, DateTimeOffset now)
    {
        var list = doc.Conflicts.ToList();
        var idx = list.FindIndex(c => string.Equals(c.Id, incidentId, StringComparison.Ordinal) && !c.Resolved);
        if (idx < 0) return new PolisActionResult(false, doc, "这场冲突已经平息。");

        var c = list[idx];
        var relations = doc.Relations;
        var detained = new Dictionary<string, int>(doc.DetainedUntilDay, StringComparer.Ordinal);
        var res = doc.Resources;

        if (c.Kind == "raid")
        {
            var victory = res.Defense >= (c.Severity >= 3 ? 36 : 22);
            list[idx] = c with { Resolved = true, Outcome = victory ? "repelled" : "damaged" };
            if (victory)
            {
                res = (res with { Morale = res.Morale + 8, Renown = res.Renown + 12, Silver = res.Silver + 45 }).Clamp();
                var story = AppendChronicle(doc.Story, doc.Day, doc.Season, "城防告捷", "城墙弓箭手与巡逻卫队协同击退来犯海盗，缴获战利品银币 45。");
                return new PolisActionResult(true, doc with { Conflicts = list, Resources = res, Story = story },
                    "在号角与城墙箭雨压制下，巡逻卫队击退了劫掠者！（民心 +8，声望 +12，缴获银币 +45）", "城墙弓手与卫兵联手击退了来犯海盗");
            }
            else
            {
                // 城防不足：随机一处建筑受损
                var plots = doc.Plots.ToList();
                var targetIdx = plots.FindIndex(p => p.Condition == PolisPlotCondition.Healthy && p.Kind != PolisBuildingKind.Barracks);
                if (targetIdx >= 0) plots[targetIdx] = plots[targetIdx] with { Condition = PolisPlotCondition.Damaged, Health = 45 };
                res = (res with { Silver = Math.Max(0, res.Silver - 35), Food = Math.Max(0, res.Food - 18), Morale = res.Morale - 10 }).Clamp();
                var story = AppendChronicle(doc.Story, doc.Day, doc.Season, "城防受损", "海盗突袭造成粮银损失与民房受损，亟待修缮并增建兵营。");
                return new PolisActionResult(true, doc with { Conflicts = list, Plots = plots, Resources = res, Story = story },
                    "敌寇虽已撤退，但城防薄弱导致损失了部分粮银并损坏了建筑。", "海盗突破了薄弱的城防");
            }
        }

        // 街头推搡 / 斗殴处置：劝架 vs 巡逻卫兵押送城北监牢
        if (string.Equals(action, "arrest", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var aggr in c.AggressorIds)
            {
                detained[aggr] = doc.Day + 2;
                relations = PolisRelations.RecordPlayerEvent(relations, aggr, PolisRelationEvent.Arrested, now);
            }
            foreach (var vic in c.VictimIds)
                relations = PolisRelations.RecordPlayerEvent(relations, vic, PolisRelationEvent.MediatedFight, now);
            list[idx] = c with { Resolved = true, GuardDispatched = true, Outcome = "arrested" };
            res = (res with { Morale = res.Morale + 2, Defense = res.Defense + 1 }).Clamp();
            return new PolisActionResult(true, doc with { Conflicts = list, Relations = relations, DetainedUntilDay = detained, Resources = res },
                "巡逻卫兵警告无效，已当场制服滋事者并沿街押送前往城北「城邦监牢」收容两日。", "巡逻卫兵警告无效后当众制伏闹事者，一路押送城北监牢");
        }
        else
        {
            foreach (var id in c.AggressorIds.Concat(c.VictimIds))
                relations = PolisRelations.RecordPlayerEvent(relations, id, PolisRelationEvent.MediatedFight, now);
            list[idx] = c with { Resolved = true, Outcome = "mediated" };
            res = (res with { Morale = res.Morale + 5, Renown = res.Renown + 2 }).Clamp();
            return new PolisActionResult(true, doc with { Conflicts = list, Relations = relations, Resources = res },
                "你与热心市民合力劝开了双方，化解了一场街头风波（民心 +5）。", "执政官亲自在街上劝解了一场斗殴");
        }
    }

    /// <summary>街头推搡/斗殴最小冷却间隔（游戏内至少间隔 2 日且现实时间至少间隔 120 秒）。</summary>
    public const int StreetConflictMinDayGap = 2;
    public static readonly TimeSpan StreetConflictMinRealCooldown = TimeSpan.FromSeconds(120);

    /// <summary>校验当前城邦阶段与冷却是否允许发生新的街头冲突（引导未完成、开局前 2 日或已有活动冲突一律禁止）。</summary>
    public static bool IsStreetConflictAllowed(PolisSaveDocument doc, int lastConflictDay, TimeSpan realElapsedSinceLast)
    {
        if (!doc.Onboarding.Completed || doc.Day < 3) return false;
        if (doc.Conflicts.Any(c => !c.Resolved && c.Kind is "brawl" or "shove")) return false;
        if (doc.Day - lastConflictDay < StreetConflictMinDayGap) return false;
        if (realElapsedSinceLast < StreetConflictMinRealCooldown) return false;
        return true;
    }

    /// <summary>校验一次街头冲突是否具备真实因果诱因（宿怨、民心低迷、深夜醉酒或极端负面流言/缺粮），无依据一律不触发。</summary>
    public static bool TryEvaluateStreetConflictCause(PolisSaveDocument doc, int rivalScore, string? mood, string? line, out string cause)
    {
        string? baseCause = null;
        if (rivalScore <= -22)
            baseCause = "积怨已久的死对头狭路相逢，旧账重提起了争执";
        else if (doc.Resources.Morale < 55)
            baseCause = "近日城邦民心焦躁，因市井琐事一言不合摩擦升级";
        else if (string.Equals(mood, "tipsy", StringComparison.OrdinalIgnoreCase) && doc.HourOfDay >= 19.0)
            baseCause = "夜色渐深、酒馆饮酒过量，醉后失态发生推搡";
        else if (doc.Resources.Food < 35 || doc.Rumors.TakeLast(2).Any(r => r.Sentiment <= -2))
            baseCause = "城中负面流言发酵、人心惶惶，街头口角迅速失控";

        if (baseCause == null)
        {
            cause = string.Empty;
            return false;
        }
        var cleanLine = string.IsNullOrWhiteSpace(line) ? null : line.Trim();
        cause = cleanLine != null ? $"{baseCause}（「{cleanLine}」）" : baseCause;
        return true;
    }

    private static (PolisStoryState Story, IReadOnlyList<string> Notices, bool TriggerEnding) EvaluateStoryProgress(PolisSaveDocument doc)
    {
        var story = doc.Story;
        var milestones = story.Milestones.ToHashSet(StringComparer.Ordinal);
        var notices = new List<string>();
        var builtCount = doc.Plots.Count(p => p.IsStanding);
        var clearedRuins = doc.Plots.Count(p => p.Condition == PolisPlotCondition.Ruin) < 3;
        var act = story.Act;
        var endingNow = false;

        if (clearedRuins && milestones.Add("m_cleared_ruin"))
            notices.Add("主线进展：已开始清理灾后废墟。");
        if (builtCount >= 8 && milestones.Add("m_eight_buildings"))
            notices.Add("主线进展：城邦建成 8 座功能建筑，初具气象！");
        if (doc.ActiveDecrees.Count >= 1 && milestones.Add("m_first_policy"))
            notices.Add("主线进展：城邦颁布了第一项施政政策。");
        if (doc.Resources.Renown >= 60 && milestones.Add("m_high_renown"))
            notices.Add("主线进展：城邦声名远播爱琴海。");

        // Act I → Act II
        if (act == 1 && (doc.Day >= 6 || (builtCount >= 8 && doc.ActiveDecrees.Count >= 1)))
        {
            act = 2;
            story = AppendChronicle(story, doc.Day, doc.Season, "第二幕·兴邦之路",
                "城邦走出灾后阴霾，但随着商船往来与人口增长，各阶层的利益分歧与外邦觊觎随之而来。");
            notices.Add("进入第二幕【兴邦之路】：商贸扩张与派系博弈全面展开！");
        }

        // Act II → Act III
        if (act == 2 && (doc.Day >= 14 || (builtCount >= 11 && doc.Resources.Renown >= 55)))
        {
            act = 3;
            story = AppendChronicle(story, doc.Day, doc.Season, "第三幕·雅典娜的试炼",
                "黑帆海盗逼近海湾，城内暗流涌动——最终的海陆城防与治理考验即将到来。");
            notices.Add("进入第三幕【雅典娜的试炼】：迎战危机、守卫城邦并见证命运！");
        }

        // Act III → Ending Chronicle Unlocked
        if (act == 3 && !story.EndingUnlocked && (doc.Day >= 20 || (builtCount >= 13 && doc.ActiveDecrees.Count >= 3 && doc.Resources.Morale >= 65)))
        {
            endingNow = true;
            story = story with { EndingUnlocked = true, Ethos = ComputeEthos(doc) };
            story = AppendChronicle(story, doc.Day, doc.Season, "定鼎纪元",
                $"历经风雨，「{doc.CityName}」确立了属于自己的城邦品格（{story.Ethos}），雅典娜邀你共阅《城邦编年史》。");
            notices.Add("三幕主线达成！已解锁专属《城邦编年史》，阅后可继续无尽沙盒治理。");
        }

        return (story with { Act = act, CompletedMilestones = milestones.ToList(), Ethos = ComputeEthos(doc) }, notices, endingNow);
    }

    public static string ComputeEthos(PolisSaveDocument doc)
    {
        var counts = doc.Plots.Where(p => p.IsStanding && p.Kind.HasValue).GroupBy(p => p.Kind!.Value).ToDictionary(g => g.Key, g => g.Count());
        int Score(params PolisBuildingKind[] kinds) => kinds.Sum(k => counts.GetValueOrDefault(k));
        var scores = new[]
        {
            ("Maritime", Score(PolisBuildingKind.Warehouse, PolisBuildingKind.Tavern, PolisBuildingKind.Stoa) * 10 + doc.Resources.Silver / 40),
            ("Wisdom", Score(PolisBuildingKind.Odeon, PolisBuildingKind.Shrine, PolisBuildingKind.SculptureGarden, PolisBuildingKind.Clinic) * 10 + doc.ActiveDecrees.Count * 8),
            ("Agrarian", Score(PolisBuildingKind.Bakery, PolisBuildingKind.Granary, PolisBuildingKind.House) * 10 + doc.Resources.Food / 30),
            ("Fortress", Score(PolisBuildingKind.Barracks, PolisBuildingKind.Workshop) * 12 + doc.Resources.Defense / 3)
        };
        var top = scores.OrderByDescending(x => x.Item2).First();
        return top.Item2 < 18 ? "Balanced" : top.Item1;
    }

    public static PolisStoryState AppendChronicle(PolisStoryState story, int day, PolisSeason season, string title, string detail)
    {
        var list = story.Entries.Append(new PolisChronicleEntry(day, season, title, detail)).TakeLast(60).ToList();
        return story with { Chronicle = list };
    }

    private static PolisWeather RollWeather(int seed, int day, PolisSeason season)
    {
        var r = (int)(PolisCitizens.SeedOf($"weather-{seed}-{day}") % 100);
        return season switch
        {
            PolisSeason.Summer => r < 68 ? PolisWeather.Clear : r < 90 ? PolisWeather.Breezy : PolisWeather.Rain,
            PolisSeason.Winter => r < 30 ? PolisWeather.Clear : r < 52 ? PolisWeather.Breezy : r < 82 ? PolisWeather.Rain : PolisWeather.Fog,
            PolisSeason.Autumn => r < 42 ? PolisWeather.Clear : r < 68 ? PolisWeather.Breezy : r < 86 ? PolisWeather.Rain : PolisWeather.Fog,
            _ => r < 52 ? PolisWeather.Clear : r < 74 ? PolisWeather.Breezy : r < 88 ? PolisWeather.Rain : PolisWeather.Fog
        };
    }

    private static IReadOnlyDictionary<PolisFaction, int> AdjustFaction(IReadOnlyDictionary<PolisFaction, int> src, PolisFaction faction, int delta)
    {
        var next = new Dictionary<PolisFaction, int>(src);
        next[faction] = Math.Clamp(next.GetValueOrDefault(faction, 0) + delta, -100, 100);
        return next;
    }

    private static int FindPlotIndex(IReadOnlyList<PolisPlotState> plots, string plotId)
    {
        for (var i = 0; i < plots.Count; i++)
            if (string.Equals(plots[i].PlotId, plotId, StringComparison.Ordinal)) return i;
        return -1;
    }
}
