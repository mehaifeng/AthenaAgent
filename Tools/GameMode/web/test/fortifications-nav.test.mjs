// Phase 2 城防资产 + 双层立体寻路 + 城头双人并排 RVO 单测
import { test } from 'node:test';
import assert from 'node:assert/strict';
import * as THREE from '../../../../Assets/Polis/vendor/three.bundle.mjs';
import { WALL_SPEC, buildFortificationPiece } from '../../../../Assets/Polis/src/art/fortifications.mjs';
import { createMultiLayerNavigator } from '../../../../Assets/Polis/src/nav/pathfinder-3d.mjs';
import { computeCrowdAvoidance } from '../../../../Assets/Polis/src/nav/crowd-rvo.mjs';
import { createDemoFloodedMapV2 } from '../../../../Assets/Polis/src/world/demo-v2.mjs';
import { TERRAIN_V2 } from '../../../../Assets/Polis/src/world/terrain-v2.mjs';

function mockMaterials() {
  const m = () => new THREE.MeshStandardMaterial();
  return new Proxy({}, { get: (t, k) => (t[k] ??= m()) });
}

test('fortifications: all 4 wall piece types x 4 conditions x Lv1-3 build cleanly with 4.0m thick / 2.8m walkway / 4.2m elevation', () => {
  assert.equal(WALL_SPEC.thickness, 4.0);
  assert.equal(WALL_SPEC.walkwayWidth, 2.8);
  assert.equal(WALL_SPEC.rampartY, 4.2);
  const M = mockMaterials();
  for (const type of ['wall_segment', 'wall_gate', 'watch_tower', 'wall_stair']) {
    for (const condition of ['overgrown', 'intact', 'damaged', 'breached']) {
      for (const level of [1, 2, 3]) {
        const mesh = buildFortificationPiece({ id: `${type}_${condition}_${level}`, type, condition, level, length: 12, gateClosed: level === 2 }, M);
        assert.ok(mesh && mesh.children.length > 0, `${type} (${condition} Lv.${level}) 应生成有效 3D 网格`);
      }
    }
  }
});

test('pathfinder-3d: Ground -> stone stair ramp (smooth Y) -> 4.2m rampart -> through gate roof & watchtower -> dynamic gate & breach updates', () => {
  const map = createDemoFloodedMapV2();
  const nav = createMultiLayerNavigator(map);
  assert.equal(nav.stairPortals.length, 3, '识别全部 3 座实体登城石马道');

  // 1. 地面士兵经北马道登城，穿过北门楼顶与北箭塔到达东北箭塔（全程无瞬移！）
  const pathUp = nav.findPath3D({ x: -18, z: -46, layer: 0 }, { x: 46, z: -52, layer: 1 });
  assert.ok(Array.isArray(pathUp) && pathUp.length >= 12, '地面→城头应规划出完整多层路径');
  assert.equal(pathUp[0].layer, 0, '起点在地面 Layer 0');
  assert.equal(pathUp[pathUp.length - 1].layer, 1, '终点在城头 Layer 1');
  assert.ok(pathUp.some((p) => p.onStair), '路径必须经过实体登城马道而非瞬移');
  // 验证任意相邻两点高度差不超过 1.0m（杜绝瞬移！）
  for (let i = 1; i < pathUp.length; i++) {
    assert.ok(Math.abs(pathUp[i].y - pathUp[i - 1].y) <= 1.05, `马道升坡点 ${i} 高度平滑无瞬移（dy=${Math.abs(pathUp[i].y - pathUp[i - 1].y).toFixed(2)}）`);
  }
  assert.ok(Math.abs(pathUp[pathUp.length - 1].y - TERRAIN_V2.RAMPART_Y) < 0.3, '抵达城头标高约 4.2m');

  // 2. 城门关闭只封锁底层门洞（Layer 0），4.2m 城头栈道（Layer 1）依然畅通无阻
  const gate = map.walls.find((w) => w.id === 'wall_gate_n');
  gate.gateClosed = true;
  nav.rebuildAll(map);
  assert.equal(nav.ground.isBlocked(0, -52), true, '关闭北门后底层门洞阻挡');
  assert.equal(nav.isRampartWalkable(0, -52), true, '关闭北门后城门楼顶 4.2m 栈道依然贯通');
  assert.ok(nav.findRampartPath({ x: -14, z: -52 }, { x: 14, z: -52 }) != null, '城头巡逻队可穿过关闭城门的顶部');

  // 3. 西北豁口 wall_seg_n1 截断西北角城头栈道；一旦修复缺口，西北塔↔北门城头立即可达
  assert.equal(nav.findRampartPath({ x: -56, z: -52 }, { x: 0, z: -52 }), null, '洪水缺口截断 Layer 1 城头直连');
  map.walls.find((w) => w.id === 'wall_seg_n1').condition = 'intact';
  nav.rebuildAll(map);
  assert.ok(nav.findRampartPath({ x: -56, z: -52 }, { x: 0, z: -52 }) != null, '堵复缺口后西北箭塔至北门城头恢复贯通');
});

test('crowd-rvo: opposing soldiers on 2.8m rampart separate smoothly into side-by-side lanes without falling off wall', () => {
  const map = createDemoFloodedMapV2();
  const nav = createMultiLayerNavigator(map);

  const agents = [
    { id: 's1', x: 8.0, z: -52.0, vx: 1.8, vz: 0, layer: 1, laneSign: 1 },
    { id: 's2', x: 8.5, z: -52.0, vx: -1.8, vz: 0, layer: 1, laneSign: -1 },
  ];
  for (let step = 0; step < 30; step++) {
    const shifts = computeCrowdAvoidance(agents, 0.05, nav);
    for (const a of agents) {
      const sh = shifts.get(a.id);
      if (sh) { a.x += sh.dx; a.z += sh.dz; }
      assert.equal(nav.isRampartWalkable(a.x, a.z), true, `士兵 ${a.id} 避让后必须留在合法 2.8m 栈道内`);
    }
  }
  const finalDist = Math.hypot(agents[0].x - agents[1].x, agents[0].z - agents[1].z);
  assert.ok(finalDist >= 0.85, `迎面士兵自动分道保持安全间距（实际 ${finalDist.toFixed(2)}m）`);
});
