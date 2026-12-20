using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Services.GameMode;

/// <summary>
/// V2 严格物理守恒资源账本（所有城邦物资均实存于物理建筑仓库、工地备料或活体居民手持中）：
/// 恒等式：Total(r) == Σ Building.LocalStorage[r] + Σ Building.SiteMaterials[r] + Σ Citizen.Carrying(r)。
/// 任何开采、加工、搬运、消费与烧毁均显式记录净变动量，杜绝凭空产生或凭空消失。
/// </summary>
public static class ResourceLedger
{
    public static Dictionary<PolisResourceType, int> SnapshotTotals(PolisWorldMapV2 map)
    {
        var totals = new Dictionary<PolisResourceType, int>();
        foreach (var r in Enum.GetValues<PolisResourceType>())
            totals[r] = map.TotalStored(r);
        return totals;
    }

    public static int UsedPhysicalCargo(PolisBuildingEntity b)
        => b.LocalStorage.Where(kv => kv.Key != PolisResourceType.Silver).Sum(kv => kv.Value);

    public static int FreeCargoRoom(PolisBuildingEntity b, PolisResourceType res)
    {
        if (res == PolisResourceType.Silver) return int.MaxValue / 4;
        if (b.Type == PolisBuildingType.Granary && res != PolisResourceType.Food) return 0;
        var cap = PolisBuildingCatalog.SpecOf(b.Type).StorageCapacityAtLevel(Math.Max(1, b.Level));
        return Math.Max(0, cap - UsedPhysicalCargo(b));
    }

    /// <summary>物理开采/收获：先从自然节点扣减真实储量（农田/果园/渔港依土地与海域产出），再受建筑本地仓容限制装入。</summary>
    public static int HarvestToBuilding(
        List<PolisBuildingEntity> buildings,
        List<PolisResourceNode> nodes,
        int buildingIdx,
        PolisResourceType res,
        int requestedAmount,
        PolisResourceNodeKind? consumeNodeKind,
        Dictionary<PolisResourceType, int> netDelta)
    {
        if (requestedAmount <= 0 || buildingIdx < 0 || buildingIdx >= buildings.Count) return 0;
        var b = buildings[buildingIdx];
        if (!b.IsOperational) return 0;

        var room = FreeCargoRoom(b, res);
        var actual = Math.Min(requestedAmount, room);
        if (actual <= 0) return 0; // 本地仓满自动停产！

        if (consumeNodeKind is { } nk)
        {
            // 查找最近仍有剩余储量的自然节点并物理扣除
            var bestIdx = -1;
            var bestDist = double.PositiveInfinity;
            var maxRange = Math.Max(26.0, PolisBuildingCatalog.SpecOf(b.Type).RadiusAtLevel(Math.Max(1, b.Level)) + 12.0);
            for (var i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.Kind != nk || n.Remaining <= 0) continue;
                var d = Math.Sqrt((n.X - b.X) * (n.X - b.X) + (n.Z - b.Z) * (n.Z - b.Z));
                if (d <= maxRange && d < bestDist) { bestDist = d; bestIdx = i; }
            }
            if (bestIdx < 0) return 0; // 附近资源采空即停产！
            var node = nodes[bestIdx];
            actual = Math.Min(actual, node.Remaining);
            if (actual <= 0) return 0;
            nodes[bestIdx] = node with { Remaining = node.Remaining - actual };
        }

        var dict = new Dictionary<PolisResourceType, int>(b.LocalStorage);
        dict[res] = dict.GetValueOrDefault(res, 0) + actual;
        buildings[buildingIdx] = b with { Storage = dict };
        netDelta[res] = netDelta.GetValueOrDefault(res, 0) + actual;
        return actual;
    }

    /// <summary>物理加工（如作坊将木材转化为工艺品、面包坊加工粮食）：严格先消耗真实库存再产出成品。</summary>
    public static int TransformInBuilding(
        List<PolisBuildingEntity> buildings,
        int buildingIdx,
        PolisResourceType inputRes,
        int inputPerBatch,
        PolisResourceType outputRes,
        int outputPerBatch,
        int maxBatches,
        Dictionary<PolisResourceType, int> netDelta)
    {
        if (maxBatches <= 0 || inputPerBatch <= 0 || outputPerBatch <= 0) return 0;
        var b = buildings[buildingIdx];
        if (!b.IsOperational) return 0;

        var totalProduced = 0;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var cur = buildings[buildingIdx];
            if (FreeCargoRoom(cur, outputRes) < outputPerBatch) break;

            // 优先用本建筑存货，否则从全城运转仓库调拨原料
            var haveLocal = cur.LocalStorage.GetValueOrDefault(inputRes, 0);
            if (haveLocal >= inputPerBatch)
            {
                var dict = new Dictionary<PolisResourceType, int>(cur.LocalStorage);
                dict[inputRes] = haveLocal - inputPerBatch;
                if (dict[inputRes] <= 0) dict.Remove(inputRes);
                dict[outputRes] = dict.GetValueOrDefault(outputRes, 0) + outputPerBatch;
                buildings[buildingIdx] = cur with { Storage = dict };
            }
            else
            {
                var cost = new Dictionary<PolisResourceType, int> { [inputRes] = inputPerBatch };
                if (!PolisMapMutations.TryTakeFromWarehouses(buildings, cost, out _)) break;
                cur = buildings[buildingIdx];
                var dict = new Dictionary<PolisResourceType, int>(cur.LocalStorage);
                dict[outputRes] = dict.GetValueOrDefault(outputRes, 0) + outputPerBatch;
                buildings[buildingIdx] = cur with { Storage = dict };
            }

            netDelta[inputRes] = netDelta.GetValueOrDefault(inputRes, 0) - inputPerBatch;
            netDelta[outputRes] = netDelta.GetValueOrDefault(outputRes, 0) + outputPerBatch;
            totalProduced += outputPerBatch;
        }
        return totalProduced;
    }

    /// <summary>严格守恒搬运：从建筑库存装到活体居民手持（全城总量零变动）。</summary>
    public static int LoadOntoCitizen(
        List<PolisBuildingEntity> buildings,
        List<PolisLivingCitizen> citizens,
        int buildingIdx,
        int citizenIdx,
        PolisResourceType res,
        int maxCarry)
    {
        if (maxCarry <= 0) return 0;
        var c = citizens[citizenIdx];
        if (c.CarryingAmount > 0) return 0;
        var b = buildings[buildingIdx];
        var have = b.LocalStorage.GetValueOrDefault(res, 0);
        var take = Math.Min(have, maxCarry);
        if (take <= 0) return 0;

        var dict = new Dictionary<PolisResourceType, int>(b.LocalStorage);
        dict[res] = have - take;
        if (dict[res] <= 0) dict.Remove(res);
        buildings[buildingIdx] = b with { Storage = dict };
        citizens[citizenIdx] = c with { CarryingResource = res, CarryingAmount = take };
        return take;
    }

    /// <summary>严格守恒卸货：从活体居民手持卸入目标仓库或工地备料（全城总量零变动）。</summary>
    public static int UnloadFromCitizen(
        List<PolisLivingCitizen> citizens,
        List<PolisBuildingEntity> buildings,
        int citizenIdx,
        int targetBuildingIdx,
        bool toSiteMaterials = false)
    {
        var c = citizens[citizenIdx];
        if (c.CarryingResource is not { } res || c.CarryingAmount <= 0) return 0;
        var b = buildings[targetBuildingIdx];

        if (toSiteMaterials)
        {
            var site = new Dictionary<PolisResourceType, int>(b.SiteMaterials);
            site[res] = site.GetValueOrDefault(res, 0) + c.CarryingAmount;
            buildings[targetBuildingIdx] = b with { DeliveredMaterials = site };
            var delivered = c.CarryingAmount;
            citizens[citizenIdx] = c with { CarryingResource = null, CarryingAmount = 0 };
            return delivered;
        }

        var room = FreeCargoRoom(b, res);
        var put = Math.Min(c.CarryingAmount, room);
        if (put <= 0) return 0;

        var dict = new Dictionary<PolisResourceType, int>(b.LocalStorage);
        dict[res] = dict.GetValueOrDefault(res, 0) + put;
        buildings[targetBuildingIdx] = b with { Storage = dict };
        var remain = c.CarryingAmount - put;
        citizens[citizenIdx] = remain > 0
            ? c with { CarryingAmount = remain }
            : c with { CarryingResource = null, CarryingAmount = 0 };
        return put;
    }

    /// <summary>物理消费（如居民吃粮或竣工消耗工地备料），显式记入净变动账本。</summary>
    public static int ConsumeFromAllOperational(
        List<PolisBuildingEntity> buildings,
        PolisResourceType res,
        int amount,
        Dictionary<PolisResourceType, int> netDelta)
    {
        if (amount <= 0) return 0;
        var left = amount;
        // 优先从粮仓/仓库/住宅扣减
        var order = buildings
            .Select((b, idx) => (Building: b, Index: idx, Qty: b.IsOperational ? b.LocalStorage.GetValueOrDefault(res, 0) : 0))
            .Where(x => x.Qty > 0)
            .OrderByDescending(x => x.Building.Type is PolisBuildingType.Granary or PolisBuildingType.Warehouse ? 2 : 1)
            .ThenByDescending(x => x.Qty)
            .ToList();

        foreach (var item in order)
        {
            if (left <= 0) break;
            var take = Math.Min(left, item.Qty);
            var dict = new Dictionary<PolisResourceType, int>(buildings[item.Index].LocalStorage);
            dict[res] = item.Qty - take;
            if (dict[res] <= 0) dict.Remove(res);
            buildings[item.Index] = buildings[item.Index] with { Storage = dict };
            left -= take;
        }

        var consumed = amount - left;
        if (consumed > 0)
            netDelta[res] = netDelta.GetValueOrDefault(res, 0) - consumed;
        return consumed;
    }

    /// <summary>硬不变量核验：逐资源比对前后快照与记账净变动，误差必须严格等于 0！</summary>
    public static bool VerifyConservation(
        IReadOnlyDictionary<PolisResourceType, int> before,
        IReadOnlyDictionary<PolisResourceType, int> after,
        IReadOnlyDictionary<PolisResourceType, int> expectedNetDelta,
        out string? error)
    {
        foreach (var res in Enum.GetValues<PolisResourceType>())
        {
            var b = before.GetValueOrDefault(res, 0);
            var a = after.GetValueOrDefault(res, 0);
            var d = expectedNetDelta.GetValueOrDefault(res, 0);
            if (a - b != d)
            {
                error = $"Conservation violated for {res}: before={b}, after={a}, actualDelta={a - b}, expectedDelta={d}";
                return false;
            }
        }
        error = null;
        return true;
    }
}
