// Phase 7 战略地图多视角（经济 / 资源 / 政治）与交互小地图坐标映射单测
import test from 'node:test';
import assert from 'node:assert/strict';
import * as THREE from '../../../../Assets/Polis/vendor/three.bundle.mjs';
import { createMapLensLayer, MAP_LENSES, LENS_META } from '../../../../Assets/Polis/src/ui/map-lens.mjs';
import { worldToMinimap, minimapToWorld } from '../../../../Assets/Polis/src/ui/minimap.mjs';
import { computeEconomySnapshot } from '../../../../Assets/Polis/src/ui/hud-v2-panels.mjs';
import { createDemoFloodedMapV2, createDemoPolicyCatalogV2 } from '../../../../Assets/Polis/src/world/demo-v2.mjs';

test('map-lens: economy, resource & politics lenses build distinct 3D overlays and toggle cleanly', () => {
  const root = new THREE.Group();
  const lens = createMapLensLayer(root);
  const mapV2 = createDemoFloodedMapV2();
  mapV2.buildings.push(
    { id: 'b_farm', type: 'farm', category: 'resource', name: '麦田农庄', x: 34, z: 0, width: 10, depth: 10, condition: 'standing', level: 1, workerSlots: 2, assignedWorkers: 2, storage: { food: 12 }, storageCap: 40 },
    { id: 'b_guard', type: 'guardPost', category: 'military', name: '治安岗哨', x: -8, z: -22, width: 6, depth: 6, condition: 'standing', level: 1, workerSlots: 2, assignedWorkers: 2, storage: {} },
    { id: 'b_tavern', type: 'tavern', category: 'entertainment', name: '葡萄酒馆', x: 8, z: -14, width: 7, depth: 6, condition: 'standing', level: 1, onFire: true, storage: {} },
  );
  const doc = {
    resources: { morale: 62 },
    mapV2,
    activeSiege: null,
  };

  assert.equal(lens.activeLens, 'normal');
  assert.equal(lens.root.visible, false);

  for (const mode of MAP_LENSES) {
    assert.ok(LENS_META[mode]?.label, `lens ${mode} has label`);
  }

  lens.setLens('economy', doc);
  assert.equal(lens.activeLens, 'economy');
  assert.equal(lens.root.visible, true);
  assert.ok(lens.root.children.length >= 4, 'economy lens adds warehouse rings, building pads & supply arcs');
  lens.step(1200);

  lens.setLens('resource', doc);
  assert.equal(lens.activeLens, 'resource');
  assert.ok(lens.root.children.length >= 20, 'resource lens highlights fertile belts, resource pillars & puddles');

  lens.setLens('politics', doc);
  assert.equal(lens.activeLens, 'politics');
  assert.ok(lens.root.children.length >= 8, 'politics lens highlights morale/security rings, fire & wall breaches');
  lens.step(2400);

  lens.setLens('normal', doc);
  assert.equal(lens.root.visible, false);
  assert.equal(lens.root.children.length, 0);
});

test('minimap: worldToMinimap and minimapToWorld round-trip accurately across the entire island & sea', () => {
  const samples = [
    [0, 0],
    [-82, -78],
    [84, -76],
    [-42, 55],
    [24, 90],
    [118, 125],
    [-118, -108],
  ];
  for (const [wx, wz] of samples) {
    const { px, py } = worldToMinimap(wx, wz, 196);
    assert.ok(px >= 0 && px <= 196 && py >= 0 && py <= 196);
    const back = minimapToWorld(px, py, 196);
    assert.ok(Math.abs(back.wx - wx) < 0.01, `wx mismatch for ${wx}: ${back.wx}`);
    assert.ok(Math.abs(back.wz - wz) < 0.01, `wz mismatch for ${wz}: ${back.wz}`);
  }
});

test('hud-v2-panels: computeEconomySnapshot matches physical warehouse stock, housing & 12-policy demo catalog', () => {
  const mapV2 = createDemoFloodedMapV2();
  const snap = computeEconomySnapshot({ mapV2 });
  assert.equal(snap.warehouses.length, 1);
  assert.equal(snap.totalCap, 260);
  assert.equal(snap.totalUsed, 95 + 65 + 45 + 14 + 10); // 仅计实体占容物资（不含银币），与 C# ResourceLedger.UsedPhysicalCargo 对齐
  assert.equal(snap.population, 6);
  assert.equal(snap.housingCap, 6);

  const policies = createDemoPolicyCatalogV2();
  assert.equal(policies.length, 12);
  for (const p of policies) {
    assert.ok(p.politicalCost >= 10);
    assert.ok(p.prosCons.includes('正面') && p.prosCons.includes('负面'));
    assert.ok(!p.title.includes('辩论') && !p.summary.includes('辩论'));
  }
});
