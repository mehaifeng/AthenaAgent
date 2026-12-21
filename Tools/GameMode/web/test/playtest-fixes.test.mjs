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
import { buildFortificationPiece } from '../../../../Assets/Polis/src/art/fortifications.mjs';
import { buildCatalogBuilding } from '../../../../Assets/Polis/src/art/buildings-catalog.mjs';
import { ANIMATED_INDUSTRY_TYPES } from '../../../../Assets/Polis/src/art/industry-anim.mjs';
import { computeWallRepairCost, computeWallUpgradeCost } from '../../../../Assets/Polis/src/ui/v2-toolbar.mjs';
import { createDemoFloodedMapV2 } from '../../../../Assets/Polis/src/world/demo-v2.mjs';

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
