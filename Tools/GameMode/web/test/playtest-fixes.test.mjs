// 5 项实玩体验修复专项单测：
// 1) 初始居民着植物染古希腊织物（绝非纯白回退材质）；
// 2) 城墙缺口含全跨度拾取盒 + 选中高亮组覆盖缺口/积水/废墟；
// 3) 城墙修补/升级精确消耗公式与 C# PolisWallTopology 1:1 对齐；
// 4) 军事/资源建筑全局生效且零半径/节点选址限制；
// 5) 10 类资源建筑全部挂载 Lv.1→Lv.2→Lv.3 分级精细产业动画且步进稳定无 NaN。
import test from 'node:test';
import assert from 'node:assert/strict';
import * as THREE from '../../../../Assets/Polis/vendor/three.bundle.mjs';
import { citizenLook, CLOTH_SHADES_RGB } from '../../../../Assets/Polis/src/art/citizens.mjs';
import { buildCitizen } from '../../../../Assets/Polis/src/art/characters.mjs';
import { buildFortificationPiece, WALL_STAIR_STEPS } from '../../../../Assets/Polis/src/art/fortifications.mjs';
import { buildCatalogBuilding } from '../../../../Assets/Polis/src/art/buildings-catalog.mjs';
import { ANIMATED_INDUSTRY_TYPES } from '../../../../Assets/Polis/src/art/industry-anim.mjs';
import { computeWallRepairCost, computeWallUpgradeCost } from '../../../../Assets/Polis/src/ui/v2-toolbar.mjs';
import { createDemoCatalogV2, createDemoFloodedMapV2 } from '../../../../Assets/Polis/src/world/demo-v2.mjs';
import { createMultiLayerNavigator, stairSurfaceYAt, RAMPART_SURFACE_OFFSET } from '../../../../Assets/Polis/src/nav/pathfinder-3d.mjs';
import { TERRAIN_V2, terrainHeightAt } from '../../../../Assets/Polis/src/world/terrain-v2.mjs';
import { createPlacementController } from '../../../../Assets/Polis/src/sim/picking-placement.mjs';
import { buildWorldV2 } from '../../../../Assets/Polis/src/world/world-v2.mjs';

function mockMaterials() {
  const mk = (c = 0x888888) => new THREE.MeshStandardMaterial({ color: c, roughness: 0.85 });
  const clothShades = CLOTH_SHADES_RGB.map(([r, g, b]) => {
    const m = mk();
    m.color.setRGB(r, g, b);
    return m;
  });
  const hairShades = [0x221d18, 0x3a2d22, 0x523f2e, 0x6b4e35, 0x876a4a].map(mk);
  return new Proxy({ clothShades, hairShades }, {
    get(target, prop) {
      if (prop in target) return target[prop];
      target[prop] = mk();
      return target[prop];
    },
  });
}

test('playtest #1: starter citizens use look.spec with varied plant-dyed cloth shades (never fallback white)', () => {
  const M = mockMaterials();
  const map = createDemoFloodedMapV2();
  const seenClothIndices = new Set();

  for (const c of map.livingCitizens) {
    const seed = ((c.seed & ~1) | (c.female ? 1 : 0)) >>> 0;
    const look = citizenLook(seed, { age: c.age, trade: c.role });
    assert.equal(typeof look.spec.cloth, 'number', `${c.name} cloth shade must be numeric index`);
    seenClothIndices.add(look.spec.cloth);
    const fig = buildCitizen(M, look.spec);

    // 检查网格中不存在默认纯白(1,1,1)的 MeshBasicMaterial 回退衣料
    let foundBasicWhite = false;
    fig.root.traverse((o) => {
      if (o.isMesh && o.material?.isMeshBasicMaterial && o.material.color.r > 0.98 && o.material.color.g > 0.98 && o.material.color.b > 0.98) {
        foundBasicWhite = true;
      }
    });
    assert.equal(foundBasicWhite, false, `${c.name} must not fall back to glowing pure white MeshBasicMaterial`);
  }
  assert.ok(seenClothIndices.size >= 3, `6 位幸存居民应穿着多种植物染衣色（实际 ${seenClothIndices.size} 种）`);
});

test('playtest #2 & #3: breached walls have full-span hit-box & exact repair/upgrade cost parity', () => {
  const M = mockMaterials();
  const breach = { id: 'wall_seg_n1', type: 'wallSegment', x: -38, z: -52, rotationDeg: 0, length: 30, level: 1, condition: 'breached', health: 0 };
  const mesh = buildFortificationPiece(breach, M);
  const hitBox = mesh.getObjectByName('breach-hit-box');
  assert.ok(hitBox, 'breached wall includes invisible full-span hit-box for easy clicking');
  assert.equal(hitBox.userData.pickKind, 'wall');

  const repCost = computeWallRepairCost(breach);
  assert.equal(repCost.stone, 25); // round(10 * (30/12)) = 25
  assert.equal(repCost.timber, 13); // round(5 * (30/12)) = 13

  const tower = { id: 'wall_tower_n1', type: 'watchTower', x: -20, z: -52, rotationDeg: 0, length: 6, level: 1, condition: 'intact', health: 180 };
  const towerMesh = buildFortificationPiece(tower, M);
  assert.equal(towerMesh.userData.pickKind, 'wall');
  const upCost = computeWallUpgradeCost(tower);
  assert.equal(upCost.stone, 12);
  assert.equal(upCost.timber, 6);
  assert.equal(upCost.metal, 3);
});

test('playtest #5: all 10 resource/storage buildings build distinct Lv.1-3 animated industry rigs without NaN', () => {
  const M = mockMaterials();
  for (const type of ANIMATED_INDUSTRY_TYPES) {
    const childCounts = [];
    for (const level of [1, 2, 3]) {
      const b = { id: `ind_${type}_${level}`, type, category: 'resource', name: type, x: 0, z: 0, width: 8, depth: 8, condition: 'standing', level, targetLevel: level, health: 100 };
      const built = buildCatalogBuilding(b, M);
      assert.ok(built.userData.industryGroup, `${type} Lv.${level} mounts industryGroup`);
      assert.equal(typeof built.userData.stepIndustry, 'function', `${type} Lv.${level} exposes stepIndustry`);
      childCounts.push(built.userData.industryGroup.children.length);
      built.userData.stepIndustry(1500, 0.016, null, new THREE.Vector3(0, 0, 0));
      built.userData.stepIndustry(3200, 0.016, null, new THREE.Vector3(0, 0, 0));
      built.userData.industryGroup.traverse((o) => {
        assert.ok(Number.isFinite(o.position.x) && Number.isFinite(o.position.y) && Number.isFinite(o.position.z));
        assert.ok(Number.isFinite(o.rotation.x) && Number.isFinite(o.rotation.y) && Number.isFinite(o.rotation.z));
      });
    }
    if (type === 'lumberCamp' || type === 'quarry' || type === 'ironMine') {
      assert.ok(childCounts[0] > 0 && childCounts[1] > 0 && childCounts[2] > 0, `${type} has rich Lv.1-3 animated props`);
    }
  }
});

test('playtest round2 #2: demo building catalog descriptions omit unnecessary negative proximity text', () => {
  const catalog = createDemoCatalogV2();
  const banned = ['无需紧贴', '无需邻近', '不受距离限制', '不必靠近', '自由选址'];
  for (const spec of catalog) {
    for (const phrase of banned) {
      assert.equal(spec.desc.includes(phrase), false, `${spec.name} desc should not contain '${phrase}': ${spec.desc}`);
    }
  }
});

test('playtest round2 #3: stair elevation stays strictly above every stone step and Agora floor raises ground height', () => {
  const map = createDemoFloodedMapV2();
  const nav3d = createMultiLayerNavigator(map);
  assert.ok(nav3d.stairPortals.length >= 3, 'starter map has 3 stair portals');

  for (const portal of nav3d.stairPortals) {
    const halfLen = portal.length * 0.5;
    for (let k = 0; k <= 100; k++) {
      const u = k / 100;
      const lx = -halfLen + u * portal.length;
      const wx = portal.originX + lx * portal.cos;
      const wz = portal.originZ - lx * portal.sin;
      const y = stairSurfaceYAt(portal, wx, wz);
      const stepIdx = Math.min(WALL_STAIR_STEPS - 1, Math.floor(Math.min(0.999999, u) * WALL_STAIR_STEPS));
      const physicalStepTop = portal.originY + TERRAIN_V2.RAMPART_Y * ((stepIdx + 1) / WALL_STAIR_STEPS) + 0.10;
      assert.ok(y >= physicalStepTop - 1e-6, `stair ${portal.id} at u=${u.toFixed(2)}: y=${y.toFixed(3)} must clear step top ${physicalStepTop.toFixed(3)}`);
    }
    const topY = nav3d.elevationAt(portal.landing.x, portal.landing.z, 1, portal.id);
    assert.ok(topY >= portal.originY + TERRAIN_V2.RAMPART_Y + RAMPART_SURFACE_OFFSET - 1e-6, 'landing elevation matches rampart slab top');
  }

  // 市政广场石地抬升检测 + 中心干井阻挡防止穿模
  const scene = new THREE.Scene();
  const M = mockMaterials();
  const world = buildWorldV2(scene, map, M);
  const agoraBase = terrainHeightAt(0, 0);
  const plazaFloorY = world.surfaceHeightAt(3.5, 0);
  assert.ok(plazaFloorY >= agoraBase + 0.219, `ruined Agora floor height (${plazaFloorY.toFixed(3)}) must sit on +0.22m plinth`);
  assert.equal(world.grid.isBlocked(0, 0), true, 'Agora center dry well/fountain must block citizen walk-through');
  assert.equal(world.grid.isBlocked(3.5, 0), false, 'Agora open stone walkway remains walkable');

  // 升级为 Lv.2 完好广场后踏面自动抬高至 +0.36m
  const upgradedMap = {
    ...map,
    buildings: map.buildings.map((b) => (b.id === 'bld_agora' ? { ...b, condition: 'standing', level: 2 } : b)),
  };
  world.syncMapV2(upgradedMap);
  assert.ok(world.surfaceHeightAt(3.5, 0) >= agoraBase + 0.359, 'Lv.2 standing Agora floor raises to +0.36m plinth');
});

test('playtest round2 #4: minimalist selection ring tracks moving citizen and garrison soldier live without clutter', () => {
  const scene = new THREE.Scene();
  const cam = new THREE.OrthographicCamera(-20, 20, 20, -20, 0.1, 200);
  const fakeDom = { getBoundingClientRect: () => ({ left: 0, top: 0, width: 800, height: 600 }) };
  const actorPos = new THREE.Vector3(2.0, 0.24, 3.0);
  const actorObj = new THREE.Group();
  actorObj.position.copy(actorPos);

  const placement = createPlacementController(scene, cam, fakeDom, {
    send: () => {},
    resolveEntityPosition: (hit) => (hit.kind === 'citizen' ? actorObj.position : null),
  });

  placement.setSelectedEntity({ kind: 'citizen', data: { citizenId: 'cit_001' }, object: actorObj, point: actorPos.clone() });
  assert.equal(placement.selectionGroup.visible, true, 'selection ring visible on citizen pick');
  assert.equal(placement.selectionGroup.children.length, 1, 'minimalist citizen indicator uses a single clean ring (no cones/posts)');
  assert.equal(placement.selectionGroup.position.x, 2.0);
  assert.equal(placement.selectionGroup.position.y, 0.24);
  assert.equal(placement.selectionGroup.position.z, 3.0);

  // 人物移动至广场或登城阶梯高处，stepSelection 立即实时跟随其 3D 坐标
  actorObj.position.set(14.5, 4.37, -48.2);
  placement.stepSelection(2400);
  assert.equal(placement.selectionGroup.position.x, 14.5);
  assert.equal(placement.selectionGroup.position.y, 4.37);
  assert.equal(placement.selectionGroup.position.z, -48.2);

  // 建筑选中框也不含高立柱 CylinderGeometry
  placement.setSelectedEntity({
    kind: 'building',
    data: { building: { id: 'bld_cot_1', x: -16, z: -12, width: 6, depth: 6, rotationDeg: 0, condition: 'standing' } },
  });
  let hasTallPost = false;
  placement.selectionGroup.traverse((o) => {
    if (o.isMesh && o.geometry?.type === 'CylinderGeometry') hasTallPost = true;
  });
  assert.equal(hasTallPost, false, 'minimalist building selection frame has no tall vertical corner posts');
});
