// Phase 3 全目录 28 类核心建筑 × 6 种状态 × Lv.1–3 阶梯演进 + GPU 粒子池单测
import { test } from 'node:test';
import assert from 'node:assert/strict';
import * as THREE from '../../../../Assets/Polis/vendor/three.bundle.mjs';
import {
  ALL_CATALOG_BUILDING_TYPES,
  BUILDING_STATES_V2,
  buildCatalogBuilding,
} from '../../../../Assets/Polis/src/art/buildings-catalog.mjs';
import { createParticleSystem } from '../../../../Assets/Polis/src/art/particles.mjs';

function mockMaterials() {
  const m = () => new THREE.MeshStandardMaterial();
  return new Proxy(
    {
      plasterShades: [m(), m(), m()],
      tileShades: [m(), m(), m()],
    },
    { get: (t, k) => (t[k] ??= m()) },
  );
}

test('buildings-catalog: all 28 V2 building types build cleanly across all 6 states and levels 1-3', () => {
  assert.equal(ALL_CATALOG_BUILDING_TYPES.length, 28, '包含五大类全部 28 种核心建筑');
  assert.equal(BUILDING_STATES_V2.length, 6, '覆盖 6 种建筑状态');
  const M = mockMaterials();

  for (const type of ALL_CATALOG_BUILDING_TYPES) {
    for (const condition of BUILDING_STATES_V2) {
      for (const level of condition === 'standing' ? [1, 2, 3] : [1]) {
        const b = {
          id: `t_${type}_${condition}_${level}`,
          type,
          category: type === 'agora' || type === 'acropolisTemple' || type === 'councilHall' || type === 'tradePort' || type === 'lighthouse' || type === 'library'
            ? 'landmark'
            : type === 'cottage' || type === 'villa'
              ? 'housing'
              : type === 'tavern' || type === 'theater' || type === 'bathhouse' || type === 'gymnasium'
                ? 'entertainment'
                : type === 'barracks' || type === 'archeryRange' || type === 'armory' || type === 'shipyard' || type === 'guardPost' || type === 'prison'
                  ? 'military'
                  : 'resource',
          width: 8,
          depth: 8,
          condition,
          level,
          targetLevel: Math.min(3, level + 1),
          progress: 0.55,
          onFire: condition === 'standing' && type === 'tavern' && level === 1,
          storage: { food: 90, timber: 40, stone: 30, metal: 12 },
        };
        const mesh = buildCatalogBuilding(b, M);
        assert.ok(mesh && mesh.children.length > 0, `${type} (${condition} Lv.${level}) 应成功生成 3D 网格`);
        assert.ok(mesh.userData.height > 1.0, `${type} 具有合理建筑高度`);
        if (condition === 'burned') {
          assert.ok(mesh.userData.emitters.some((e) => e.kind === 'smoke'), `${type} 火焚态附带黑烟粒子发射点`);
        }
        if (condition === 'construction' || condition === 'upgrading') {
          assert.ok(mesh.userData.emitters.some((e) => e.kind === 'dust'), `${type} 施工/升级态附带施工扬尘发射点`);
        }
      }
    }
  }

  // 验证升级形态演化：Lv.3 民宅与灯塔明显高于 Lv.1
  const cot1 = buildCatalogBuilding({ id: 'c1', type: 'cottage', category: 'housing', width: 6, depth: 6, condition: 'standing', level: 1 }, M);
  const cot3 = buildCatalogBuilding({ id: 'c3', type: 'cottage', category: 'housing', width: 6, depth: 6, condition: 'standing', level: 3 }, M);
  assert.ok(cot3.userData.height > cot1.userData.height + 1.5, '民宅升级至 Lv.3 高度与层次明显跃升');

  const lh1 = buildCatalogBuilding({ id: 'l1', type: 'lighthouse', category: 'landmark', width: 7, depth: 7, condition: 'standing', level: 1 }, M);
  const lh3 = buildCatalogBuilding({ id: 'l3', type: 'lighthouse', category: 'landmark', width: 7, depth: 7, condition: 'standing', level: 3 }, M);
  assert.ok(lh3.userData.height > lh1.userData.height + 2.5, '海港灯塔升级至 Lv.3 明显增高');
});

test('particles: single InstancedMesh handles fire, smoke, dust, waterSplash and splinter cleanly', () => {
  const scene = new THREE.Scene();
  const sys = createParticleSystem(scene);
  sys.setEmitters([
    { x: 0, y: 2, z: 0, kind: 'fire', rate: 10, radius: 0.5 },
    { x: 5, y: 2, z: 0, kind: 'smoke', rate: 10, radius: 0.5 },
  ]);
  sys.burst('waterSplash', -3, 1, 0, 8);
  sys.burst('splinter', 2, 1, 2, 6);
  const active = sys.step(0.05);
  assert.ok(active >= 14, `粒子池成功激活并步进粒子（实际 ${active} 个）`);
  sys.dispose();
  assert.equal(scene.children.length, 0, '粒子池 dispose 后无残留网格');
});
