// Phase 6 战舰、攻城器械与 3D 战争表现层 Node 单元测试
import { test } from 'node:test';
import assert from 'node:assert/strict';
import * as THREE from '../../../../Assets/Polis/vendor/three.bundle.mjs';
import { buildWarshipMesh } from '../../../../Assets/Polis/src/art/ships.mjs';
import { buildBatteringRamMesh } from '../../../../Assets/Polis/src/art/siege.mjs';
import { createBattleLayerV2 } from '../../../../Assets/Polis/src/sim/battle-v2.mjs';
import { createParticleSystem } from '../../../../Assets/Polis/src/art/particles.mjs';

function mockMaterials() {
  const m = () => new THREE.MeshStandardMaterial();
  return new Proxy({ hairShades: [m(), m()], clothShades: [m(), m(), m(), m(), m()] }, { get: (t, k) => (t[k] ??= m()) });
}

test('ships & siege: War Trireme, Pirate Galley, Transport & Battering Ram build and animate cleanly', () => {
  const M = mockMaterials();
  const tri = buildWarshipMesh({ id: 't1', name: '雅典娜', side: 'polis', kind: 'trireme', x: 0, z: 75, yaw: 0, hp: 140, maxHp: 140, state: 'ramming' }, M);
  const pir = buildWarshipMesh({ id: 'p1', name: '黑礁号', side: 'pirate', kind: 'galley', x: 15, z: 92, yaw: Math.PI, hp: 90, maxHp: 105, onFire: true, state: 'engaging' }, M);
  const trn = buildWarshipMesh({ id: 'p2', name: '掠夺者', side: 'pirate', kind: 'transport', x: -18, z: 85, yaw: Math.PI, hp: 80, maxHp: 80, state: 'landing' }, M);
  assert.ok(tri.children.length >= 3 && pir.children.length >= 3 && trn.children.length >= 3, '三类战舰均包含船体与左右双排划桨组');
  tri.userData.stepOars(1500, 1.4);
  assert.ok(Number.isFinite(tri.userData.oarLeft.rotation.y), '划桨动画输出有限角度');

  const ram = buildBatteringRamMesh(M);
  assert.ok(ram.userData.ramBeam != null, '攻城锤具备独立悬吊冲撞原木');
  ram.userData.stepRam(800);
  assert.ok(Math.abs(ram.userData.ramBeam.position.z) <= 0.7, '攻城锤往复冲撞行程合理');
});

test('battle-v2: syncs live fleet + land siege rams/raiders and steps parabolic fire-arrow volleys cleanly', () => {
  const M = mockMaterials();
  const root = new THREE.Group();
  const particles = createParticleSystem(root);
  const battle = createBattleLayerV2(root, M, particles);

  battle.syncFleet([
    { id: 't1', name: '雅典娜', side: 'polis', kind: 'trireme', x: -8, z: 76, yaw: 0.2, hp: 130, maxHp: 140, state: 'engaging' },
    { id: 'p1', name: '黑礁号', side: 'pirate', kind: 'galley', x: 8, z: 88, yaw: Math.PI, hp: 70, maxHp: 105, onFire: true, state: 'engaging' },
  ]);
  const siege = { id: 's1', phase: 'breaching', entryX: 0, entryZ: -52, enemyRams: 1, enemyRaiders: 4, enemyArchers: 2, enemyArsonists: 1, resolved: false };
  battle.syncSiege(siege);
  assert.equal(battle.shipMeshes.size, 2, '海面实例化 2 艘交战战舰');

  for (let i = 0; i < 10; i++) battle.step(i * 250, 0.05, siege, [{ x: -20, y: 4.2, z: -52 }, { x: 20, y: 4.2, z: -52 }]);
  particles.dispose();
});
