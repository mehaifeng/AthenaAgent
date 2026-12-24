using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>V2 城内治安、火情与民意风险快照（供 HUD 警示、政治视角地图与 AI 顾问消费）。</summary>
public sealed record PolisDomesticOrderSnapshot(
    double UnrestRisk,         // 0..1 动乱风险
    double CrimeRate,          // 0..1 犯罪风险
    int ActiveFireCount,
    int ActiveRiotCount,
    int DetainedCount,
    int PrisonCapacity,
    int SecurityCoverage);

/// <summary>
/// V2 全自主城内治安、抗议罢工、暴乱破坏道路、纵火与自动救火引擎（100% 无需主角介入自运转）：
/// - 失火建筑每小时掉耐久并可能烧毁为 Burned 焦骸（实体仓货同时烧毁，守恒透明）；
/// - 城内非在押居民与巡逻守卫自动组成水桶救火队扑灭火情；
/// - 低民意/高饥饿诱发街头骚乱、破坏铺装道路变为狼藉道路（Wrecked = true）与偶发纵火；
/// - 治安岗哨与巡逻守卫自动介入警告并依法逮捕闹事者送入监牢，刑满自动释放返岗。
/// </summary>
public static class DomesticOrderEngine
{
    public static int ComputePrisonCapacity(PolisWorldMapV2 map)
    {
        var cap = 2; // 临时看守所保底收押 2 人
        foreach (var b in map.Buildings.Where(x => x.IsOperational))
        {
            if (b.Type == PolisBuildingType.Prison) cap += 6 * b.Level;
            else if (b.Type == PolisBuildingType.GuardPost) cap += 2 * b.Level;
        }
        return cap;
    }

    public static PolisDomesticOrderSnapshot Evaluate(PolisSaveDocument doc)
    {
        var map = doc.Map;
        var citizens = map.LivingCitizens;
        var avgMorale = citizens.Count > 0 ? citizens.Average(c => c.Morale) : doc.Resources.Morale;
        var avgHunger = citizens.Count > 0 ? citizens.Average(c => c.Hunger) : 0.0;

        var secPower = 10;
        foreach (var b in map.Buildings.Where(x => x.IsOperational))
            secPower += PolisBuildingCatalog.SpecOf(b.Type).SecurityPower * Math.Max(1, b.Level);
        var activeGuards = citizens.Count(c => c.DetainedUntilDay <= doc.Day && c.Role is "guard" or "archer");
        secPower += activeGuards * 8;

        var policyCrimeRed = PoliticsEngine.CombinedCrimeSuppressionBonus(doc.ActiveDecrees);
        var rawUnrest = Math.Clamp((55.0 - avgMorale) / 55.0, 0.0, 1.0) * 0.65
                        + Math.Clamp(avgHunger / 80.0, 0.0, 1.0) * 0.35;
        var secMitigation = Math.Clamp(secPower / 120.0 + policyCrimeRed, 0.0, 0.72);
        var unrest = Math.Clamp(rawUnrest * (1.0 - secMitigation * 0.6), 0.0, 1.0);
        var crime = Math.Clamp(unrest * 0.85 * (1.0 - secMitigation), 0.0, 1.0);

        var activeFires = map.Buildings.Count(b => b.OnFire);
        var activeRiots = doc.Conflicts.Count(c => !c.Resolved && c.Kind is "riot" or "brawl" or "shove" or "arson");
        var detained = citizens.Count(c => c.DetainedUntilDay > doc.Day);

        return new PolisDomesticOrderSnapshot(
            UnrestRisk: Math.Round(unrest, 3),
            CrimeRate: Math.Round(crime, 3),
            ActiveFireCount: activeFires,
            ActiveRiotCount: activeRiots,
            DetainedCount: detained,
            PrisonCapacity: ComputePrisonCapacity(map),
            SecurityCoverage: secPower);
    }

    /// <summary>点燃某座建筑（供纵火暴乱、海盗火箭或测试调用）。</summary>
    public static PolisSaveDocument IgniteBuilding(PolisSaveDocument doc, string buildingId, double initialIntensity = 0.55)
    {
        var buildings = doc.Map.Buildings.ToList();
        for (var i = 0; i < buildings.Count; i++)
        {
            var b = buildings[i];
            if (b.Id != buildingId) continue;
            if (b.Condition is PolisBuildingCondition.Ruin or PolisBuildingCondition.Burned) return doc;
            buildings[i] = b with { OnFire = true, FireIntensity = Math.Clamp(initialIntensity, 0.2, 1.0) };
            return doc with { Map = doc.Map with { Buildings = buildings } };
        }
        return doc;
    }

    /// <summary>
    /// 推进全自主火情/居民自动救火、骚乱破路、卫兵自动逮捕与期满释放（纯函数，零主角依赖）。
    /// </summary>
    public static PolisSaveDocument StepDomesticOrder(PolisSaveDocument doc, double deltaHours, bool dayRolled, List<string> notices)
    {
        if (deltaHours <= 0) return doc;
        var buildings = doc.Map.Buildings.ToList();
        var roads = doc.Map.Roads.ToList();
        var citizens = doc.Map.LivingCitizens.ToList();
        var conflicts = doc.Conflicts.ToList();
        var changed = false;

        // 1) 推进所有失火建筑 + 全自主居民/守卫灭火（邻里救火令使灭火效率翻倍！）
        var availableFirefighters = citizens.Count(c => c.DetainedUntilDay <= doc.Day && c.Health > 30);
        var firePolicyBonus = 1.0 + PoliticsEngine.CombinedFireSuppressionBonus(doc.ActiveDecrees);
        var guardPostBonus = buildings.Count(b => b.IsOperational && b.Type == PolisBuildingType.GuardPost) * 0.25;
        var suppressPerHour = availableFirefighters > 0
            ? (0.12 + Math.Min(8, availableFirefighters) * 0.065) * firePolicyBonus * (1.0 + guardPostBonus)
            : -0.08; // 无人扑救时火势越烧越旺，绝不会凭空熄灭！

        for (var i = 0; i < buildings.Count; i++)
        {
            var b = buildings[i];
            if (!b.OnFire) continue;
            changed = true;

            // 火焰消耗建筑耐久
            var dmg = (int)Math.Ceiling(b.FireIntensity * 16.0 * deltaHours);
            var nextHp = Math.Max(0, b.Health - dmg);
            // 居民自动奔赴灭火降低火势
            var nextIntensity = b.FireIntensity - suppressPerHour * deltaHours;

            if (nextHp <= 0)
            {
                // 彻底焚毁为 Burned 焦骸（实体仓货一并付之一炬）
                buildings[i] = b with
                {
                    Condition = PolisBuildingCondition.Burned,
                    Health = 0,
                    OnFire = false,
                    FireIntensity = 0.0,
                    Storage = null,
                    DeliveredMaterials = null
                };
                notices.Add($"火情失控！「{b.CustomName}」已化作火焚焦骸，残垣冒出浓烟。");
            }
            else if (nextIntensity <= 0.02)
            {
                // 居民成功扑灭！
                var nextCond = nextHp < 70 && b.Condition == PolisBuildingCondition.Standing
                    ? PolisBuildingCondition.Damaged
                    : b.Condition;
                buildings[i] = b with
                {
                    Condition = nextCond,
                    Health = nextHp,
                    OnFire = false,
                    FireIntensity = 0.0
                };
                notices.Add($"全城居民与守卫齐心提水灭火，成功保住了「{b.CustomName}」！(剩余耐久 {nextHp}%)");
            }
            else
            {
                buildings[i] = b with
                {
                    Health = nextHp,
                    FireIntensity = Math.Clamp(nextIntensity, 0.05, 1.0)
                };
            }
        }

        // 2) 全自主巡逻卫兵镇压/逮捕进行中的骚乱与斗殴（绝不等待主角介入！）
        var prisonCap = ComputePrisonCapacity(doc.Map);
        var detainedCount = citizens.Count(c => c.DetainedUntilDay > doc.Day);
        var activeGuards = Math.Max(1, citizens.Count(c => c.DetainedUntilDay <= doc.Day && c.Role is "guard" or "archer"));

        for (var ci = 0; ci < conflicts.Count; ci++)
        {
            var cf = conflicts[ci];
            if (cf.Resolved || cf.Kind == "raid") continue;

            // 暴乱期间可能破坏邻近铺装道路变为狼藉道路（Wrecked = true）
            if (cf.Kind == "riot" && roads.Count > 0)
            {
                for (var ri = 0; ri < roads.Count; ri++)
                {
                    if (roads[ri].Wrecked) continue;
                    var (rx, rz) = PolisTerrain.RoadTileCenter(roads[ri].GX, roads[ri].GZ);
                    if (Math.Sqrt((rx - cf.X) * (rx - cf.X) + (rz - cf.Z) * (rz - cf.Z)) <= 10.0)
                    {
                        roads[ri] = roads[ri] with { Wrecked = true };
                        changed = true;
                        break;
                    }
                }
            }

            // 巡逻守卫自动警告并依法逮捕领头闹事者（只要持续超过半小时或有守卫即自动结案，绝不卡死）
            if (activeGuards > 0)
            {
                var arrestedNames = new List<string>();
                foreach (var aid in cf.AggressorIds)
                {
                    var idx = citizens.FindIndex(c => c.Id == aid);
                    if (idx < 0 || citizens[idx].DetainedUntilDay > doc.Day) continue;
                    if (detainedCount < prisonCap)
                    {
                        citizens[idx] = citizens[idx] with
                        {
                            DetainedUntilDay = doc.Day + 2,
                            WorkplaceBuildingId = null,
                            Mood = "worried"
                        };
                        detainedCount++;
                        arrestedNames.Add(citizens[idx].Name);
                    }
                }
                conflicts[ci] = cf with { Resolved = true, GuardDispatched = true };
                changed = true;
                notices.Add(arrestedNames.Count > 0
                    ? $"巡逻卫兵自动平息「{cf.Title}」，将 {string.Join("、", arrestedNames)} 押入城邦监牢收押 2 日。"
                    : $"巡逻卫兵赶到现场驱散人群，自动平息了「{cf.Title}」。");
            }
        }

        // 3) 跨日检查动乱触发（第 3 日起若民心极低 < 35 且未压制，可能自发爆发抗议/骚乱与纵火）+ 刑满自动释放
        if (dayRolled)
        {
            for (var i = 0; i < citizens.Count; i++)
            {
                if (citizens[i].DetainedUntilDay > 0 && citizens[i].DetainedUntilDay <= doc.Day)
                {
                    citizens[i] = citizens[i] with { DetainedUntilDay = 0, Mood = "calm" };
                    changed = true;
                    notices.Add($"居民「{citizens[i].Name}」刑满获释，已走出城邦监牢重返劳作。");
                }
            }

            var snap = Evaluate(doc);
            if (doc.Day >= 3 && snap.UnrestRisk >= 0.55 && !conflicts.Any(c => !c.Resolved && c.Kind == "riot"))
            {
                var angryCit = citizens.FirstOrDefault(c => c.DetainedUntilDay <= doc.Day && c.Morale < 38);
                if (angryCit != null)
                {
                    var home = buildings.FirstOrDefault(b => b.Id == angryCit.HomeBuildingId) ?? buildings.FirstOrDefault();
                    var rx = home?.X ?? 0;
                    var rz = home?.Z ?? 0;
                    conflicts.Add(new PolisConflictIncident(
                        Id: $"riot_{doc.Day}_{Guid.NewGuid().ToString("N")[..4]}",
                        Kind: "riot",
                        Title: $"{angryCit.Name}率众抗议暴乱",
                        X: rx,
                        Z: rz,
                        AggressorIds: new[] { angryCit.Id },
                        VictimIds: Array.Empty<string>(),
                        Severity: 2,
                        StartedDay: doc.Day,
                        GuardDispatched: false,
                        Cause: "民心低迷与苛政饥荒"));
                    // 严重动乱可能破坏一格道路并引发火情
                    if (snap.UnrestRisk >= 0.72)
                    {
                        var targetIdx = buildings.FindIndex(b => b.IsOperational && b.Type != PolisBuildingType.Agora);
                        if (targetIdx >= 0)
                            buildings[targetIdx] = buildings[targetIdx] with { OnFire = true, FireIntensity = 0.55 };
                    }
                    changed = true;
                    notices.Add($"民怨沸腾！{angryCit.Name}在街头掀起骚乱，治安守卫正自动赶往处置！");
                }
            }
        }

        if (!changed) return doc;
        var nextMap = doc.Map with { Buildings = buildings, Roads = roads, LivingCitizens = citizens };
        return doc with
        {
            Map = nextMap,
            Conflicts = conflicts,
            Resources = PolisMapMutations.ComputeResourcesFromMap(nextMap, doc.Resources.Morale, doc.Resources.Renown, doc.Resources.Defense)
        };
    }
}
