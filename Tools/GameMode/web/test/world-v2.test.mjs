// Phase 1 V2 世界单元测试：地形高度场对齐、洪灾开局不变量、六重前端选址校验、Dirty-Rect 占用栅格与全图道路加权寻路。
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  TERRAIN_V2,
  shoreZAt,
  terrainHeightAt,
  isWater,
  isCoastBand,
  isFertileSoil,
  footprintHeightSpread,
  toRoadTile,
} from '../../../../Assets/Polis/src/world/terrain-v2.mjs';
import { createFootprintGridV2, SURFACE_COST } from '../../../../Assets/Polis/src/nav/footprint-v2.mjs';
import { validatePlacementClient } from '../../../../Assets/Polis/src/sim/picking-placement.mjs';
import { createDemoFloodedMapV2, createDemoCatalogV2 } from '../../../../Assets/Polis/src/world/demo-v2.mjs';

test('terrain-v2: Acropolis plateau (+3.2m), walkable ramp, irregular bay shoreline, and fertile plains', () => {
  assert.ok(Math.abs(terrainHeightAt(0, -80) - TERRAIN_V2.ACROPOLIS_Y) < 0.05, '北部卫城高台标高 +3.2m');
  assert.ok(terrainHeightAt(0, -60) > 1.0 && terrainHeightAt(0, -60) < 2.5, '卫城南侧坡道平滑衔接');
  assert.ok(terrainHeightAt(-82, -78) > 2.2, '西北矿脉丘陵隆起');
  assert.ok(terrainHeightAt(84, -76) > 2.2, '东北矿脉丘陵隆起');
  assert.ok(shoreZAt(-42) > shoreZAt(0), '西部灯塔岬角向南伸出');
  assert.equal(isWater(0, 75), true, '远海判定为水域');
  assert.equal(isWater(0, 0), false, '中城判定为陆地');
  assert.equal(isCoastBand(0, shoreZAt(0) - 4), true, '贴岸带允许建渔港与船坞');
  assert.equal(isFertileSoil(45, 0), true, '东郊冲积平原属于肥沃农耕带');
  assert.ok(footprintHeightSpread(0, 0, 10, 10) < 0.05, '中城盆地平坦');
});

test('demo-v2 starter world matches flooded disaster invariants', () => {
  const map = createDemoFloodedMapV2();
  assert.equal(map.roads.length, 0, '洪灾开局零初始道路');
  assert.equal(map.floodPuddles.length, 6, '开局 6 处积水洼地');
  assert.equal(map.livingCitizens.length, 6, '开局 6 位活体幸存居民');
  for (const c of map.livingCitizens) {
    assert.ok(c.name.length >= 1 && c.name.length <= 4, `居民名「${c.name}」必须 ≤ 4 字`);
  }
  assert.equal(map.buildings.filter((b) => b.type === 'cottage' && b.condition === 'standing').length, 2, '仅存 2 间完好民宅');
  assert.equal(map.buildings.filter((b) => b.id.startsWith('bld_ruin_') && b.condition === 'ruin').length, 7, '7 处可拆除灾后废墟');
  assert.equal(map.walls.filter((w) => w.condition === 'breached').length, 3, '城墙含 3 处洪水缺口');
});

test('validatePlacementClient enforces all 6 free-build placement rules', () => {
  const map = createDemoFloodedMapV2();
  const catalog = createDemoCatalogV2();
  const byType = Object.fromEntries(catalog.map((s) => [s.type, s]));

  assert.equal(validatePlacementClient(map, byType.cottage, 0, 72, 0, 24).reasonCode, 'in_water');
  assert.equal(validatePlacementClient(map, byType.fishery, 0, -20, 0, 24).reasonCode, 'requires_coast');
  assert.equal(validatePlacementClient(map, byType.cottage, -24, 22, 0, 24).reasonCode, 'flooded_ground');
  assert.equal(validatePlacementClient(map, byType.cottage, -16, -12, 0, 24).reasonCode, 'overlap_building');
  // 资源与军事建筑全局生效，不再以资源节点距离或半径限制修建
  assert.equal(validatePlacementClient(map, byType.lumberCamp, -8, -32, 0, 24).allowed, true, '伐木营可远离林地自由建造');
  assert.equal(validatePlacementClient(map, byType.quarry, 34, -22, 0, 24).allowed, true, '采石场可远离石矿自由建造');
  assert.equal(validatePlacementClient(map, byType.ironMine, 36, 4, 0, 24).allowed, true, '铜铁矿冶可远离矿脉自由建造');
  assert.equal(validatePlacementClient(map, byType.guardPost, -34, -26, 0, 24).allowed, true, '治安岗哨全局生效可自由建造');
  assert.equal(validatePlacementClient(map, byType.cottage, -95, -20, 0, 24).reasonCode, 'outside_territory');

  const okCottage = validatePlacementClient(map, byType.cottage, -24, -28, 90, 24);
  assert.equal(okCottage.allowed, true, `合法干地应允许建民宅（实际：${okCottage.reasonZh}）`);

  const okFarm = validatePlacementClient(map, byType.farm, 40, -10, 0, 24);
  assert.equal(okFarm.allowed, true, `东郊冲积带应允许建农庄（实际：${okFarm.reasonZh}）`);
  assert.ok(okFarm.bonuses.some((b) => b.includes('肥沃')), '肥沃农耕带应返回丰产加成提示');

  const okFishery = validatePlacementClient(map, byType.fishery, -10, shoreZAt(-10) - 4, 0, 24);
  assert.equal(okFishery.allowed, true, `南部海岸带应允许建渔港（实际：${okFishery.reasonZh}）`);
});

test('footprint-v2: arbitrary buildings, wall breaches, open/closed gates, road costs, Dirty-Rect & A* pathing', () => {
  const map = createDemoFloodedMapV2();
  const grid = createFootprintGridV2(map);

  // 完好民宅内部阻挡，市政广场中心干井阻挡防止穿模，广场开阔石地可步行穿越
  assert.equal(grid.isBlocked(-16, -12), true, '民宅占地阻挡通行');
  assert.equal(grid.isBlocked(0, 0), true, '广场中心石井阻挡通行防止穿模');
  assert.equal(grid.isBlocked(3.5, 0), false, '破败市政广场开阔石地可通行');

  // 洪水缺口可通行，完整城墙段阻挡，开启的北门中央可通行
  assert.equal(grid.isBlocked(-38, -52), false, '西北城墙洪水缺口完全可通行');
  assert.equal(grid.isBlocked(38, -52), true, '完好北墙段阻挡地面通行');
  assert.equal(grid.isBlocked(0, -52), false, '敞开的北门门洞可通行');

  // 关闭北门后通过 Dirty-Rect 增量局部刷新即刻阻挡
  const northGate = map.walls.find((w) => w.id === 'wall_gate_n');
  northGate.gateClosed = true;
  const touched = grid.updateDirtyRect(map, -6, -56, 6, -48);
  assert.ok(touched > 0 && touched < 600, `Dirty-Rect 仅重算局部格（实际 ${touched} 格）`);
  assert.equal(grid.isBlocked(0, -52), true, '关门后门洞即刻阻挡');

  // 动态道路速度加权：石板路 < 夯土路 < 裸地 < 狼藉路 < 洪灾洼地
  const [rgx, rgz] = toRoadTile(3.5, 0.5);
  map.roads.push({ gx: rgx, gz: rgz, kind: 'stone', wrecked: false });
  grid.updateDirtyRect(map, 0, -4, 8, 4);
  assert.ok(Math.abs(grid.moveCostAt(3.5, 0.5) - SURFACE_COST.stoneRoad) < 1e-4, '石板路代价最低（速度最快）');
  assert.ok(Math.abs(grid.moveCostAt(-24, 22) - SURFACE_COST.puddle) < 1e-4, '未排干积水洼地移动变慢');

  // 全图 A* 寻路：从幸存民宅门口绕过障碍走到临时救灾仓棚门口
  const path = grid.findPath({ x: -16, z: -7 }, { x: 12, z: 19 });
  assert.ok(Array.isArray(path) && path.length >= 2, '寻路成功连通民宅与救灾仓棚');
  for (const pt of path) {
    assert.equal(grid.isBlocked(pt.x, pt.z), false, `路径点 (${pt.x}, ${pt.z}) 不得穿模进障碍物`);
  }
});
