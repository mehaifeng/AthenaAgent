// Phase 6 实时 3D 海陆战争表现层（严格同步 C# fleet 与 activeSiege，驱动战舰航行/火帆/撞角/箭矢弹道与陆地攻城锤/敌军阵列）。
import * as THREE from '../../vendor/three.bundle.mjs';
import { buildWarshipMesh } from '../art/ships.mjs';
import { buildBatteringRamMesh } from '../art/siege.mjs';
import { buildCharacter } from '../art/characters.mjs';
import { swellHeight } from '../art/water.mjs';
import { TERRAIN_V2, terrainHeightAt } from '../world/terrain-v2.mjs';

export function createBattleLayerV2(root, M, particles) {
  const group = new THREE.Group();
  group.name = 'polis-battle-v2';
  root.add(group);

  const shipMeshes = new Map(); // id -> { mesh, data }
  const siegeGroup = new THREE.Group();
  siegeGroup.name = 'polis-siege-units-v2';
  group.add(siegeGroup);

  // 实时抛物线火箭/弩矢弹道池
  const projGroup = new THREE.Group();
  group.add(projGroup);
  const projectiles = [];
  const arrowGeo = new THREE.BoxGeometry(0.1, 0.1, 1.25);
  const arrowMat = new THREE.MeshBasicMaterial({ color: 0xffb24c });

  let lastSiegeKey = '';
  let siegeRams = [];
  let siegeRaiders = [];
  let nextVolleyAt = 0;

  function spawnProjectile(from, to, arcH = 5.5, duration = 0.85) {
    if (projectiles.length >= 36) return;
    const mesh = new THREE.Mesh(arrowGeo, arrowMat);
    mesh.position.set(from.x, from.y, from.z);
    projGroup.add(mesh);
    projectiles.push({ mesh, from: { ...from }, to: { ...to }, arcH, age: 0, duration });
  }

  function syncFleet(fleet = []) {
    const alive = new Set();
    for (const s of fleet) {
      alive.add(s.id);
      let entry = shipMeshes.get(s.id);
      if (!entry) {
        const mesh = buildWarshipMesh(s, M);
        mesh.position.set(s.x, TERRAIN_V2.SEA_SURFACE_Y, s.z);
        mesh.rotation.y = s.yaw ?? 0;
        group.add(mesh);
        entry = { mesh, data: s };
        shipMeshes.set(s.id, entry);
      } else {
        entry.data = s;
        entry.mesh.userData.warship = s;
      }
    }
    for (const [id, entry] of [...shipMeshes.entries()]) {
      if (!alive.has(id)) {
        group.remove(entry.mesh);
        shipMeshes.delete(id);
      }
    }
  }

  function syncSiege(activeSiege) {
    const key = activeSiege && !activeSiege.resolved
      ? `${activeSiege.id}:${activeSiege.phase}:${activeSiege.enemyRams}:${activeSiege.enemyRaiders}:${activeSiege.enemyArchers}`
      : '';
    if (key === lastSiegeKey) return;
    lastSiegeKey = key;

    while (siegeGroup.children.length) siegeGroup.remove(siegeGroup.children[0]);
    siegeRams = [];
    siegeRaiders = [];
    if (!activeSiege || activeSiege.resolved) return;

    const ex = activeSiege.entryX ?? 0;
    const ez = activeSiege.entryZ ?? -52;
    // 攻城方位于城墙外侧（北墙向北 -Z 偏 8m）
    const outDirZ = ez < -30 ? -1 : 0;
    const outDirX = ex < -40 ? -1 : ex > 40 ? 1 : 0;
    const distOut = activeSiege.phase === 'approaching' ? 14 : activeSiege.phase === 'breaching' ? 6.5 : -4.5;

    const ramCount = Math.min(2, activeSiege.enemyRams ?? 0);
    const avoidAcropolisRamp = (x, z) => {
      if (Math.abs(x) < 7.2 && z < -53.5 && z > -70.5) {
        return x >= 0 ? 11.5 : -11.5;
      }
      return x;
    };
    for (let i = 0; i < ramCount; i++) {
      const ram = buildBatteringRamMesh(M);
      let rx = ex + outDirX * distOut + (i - (ramCount - 1) * 0.5) * 5.2;
      const rz = ez + outDirZ * distOut;
      rx = avoidAcropolisRamp(rx, rz);
      ram.position.set(rx, terrainHeightAt(rx, rz), rz);
      const aimX = outDirZ !== 0 ? rx : ex;
      const aimZ = outDirX !== 0 ? rz : ez;
      ram.rotation.y = Math.atan2(aimX - rx, aimZ - rz);
      siegeGroup.add(ram);
      siegeRams.push(ram);
    }

    const totalVisualEnemies = Math.min(8, (activeSiege.enemyRaiders ?? 0) + (activeSiege.enemyArchers ?? 0) + (activeSiege.enemyArsonists ?? 0));
    const raiderClothOverride = M.raiderCloth ? { cloth: 'raiderCloth' } : {};
    for (let i = 0; i < totalVisualEnemies; i++) {
      const fig = buildCharacter(M, 'raider', raiderClothOverride);
      const spread = (i - (totalVisualEnemies - 1) * 0.5) * 2.3;
      const baseAnchorX = siegeRams.length > 0 ? siegeRams[0].position.x : ex;
      let rx = baseAnchorX + outDirX * (distOut + 3.6) + (outDirZ !== 0 ? spread : 0);
      const rz = ez + outDirZ * (distOut + 3.6) + (outDirX !== 0 ? spread : 0);
      rx = avoidAcropolisRamp(rx, rz);
      fig.root.position.set(rx, terrainHeightAt(rx, rz) + 0.012, rz);
      fig.root.rotation.y = Math.atan2((outDirZ !== 0 ? rx : ex) - rx, (outDirX !== 0 ? rz : ez) - rz);
      siegeGroup.add(fig.root);
      siegeRaiders.push({ fig, idx: i, rx, rz });
    }
  }

  function step(nowMs, dtSec, activeSiege, wallTowers = []) {
    const tSec = nowMs / 1000;

    // 1) 动态战舰海浪起伏、划桨与火箭齐射
    const polisShips = [];
    const pirateShips = [];
    for (const entry of shipMeshes.values()) {
      const { mesh, data } = entry;
      const lerpK = Math.min(1, dtSec * 3.0);
      mesh.position.x += (data.x - mesh.position.x) * lerpK;
      mesh.position.z += (data.z - mesh.position.z) * lerpK;
      const swell = swellHeight(mesh.position.x, mesh.position.z, tSec);
      mesh.position.y = TERRAIN_V2.SEA_SURFACE_Y + 0.1 + swell * 0.48;
      mesh.rotation.y = data.yaw ?? 0;
      mesh.rotation.z = Math.sin(tSec * 1.4 + mesh.position.x * 0.1) * 0.055;
      mesh.userData.stepOars?.(nowMs, data.state === 'ramming' ? 1.6 : 1.0);
      if (data.onFire && particles && Math.random() < dtSec * 5) {
        particles.spawn('fire', mesh.position.x, mesh.position.y + 2.2, mesh.position.z, 0.9);
        particles.spawn('smoke', mesh.position.x, mesh.position.y + 3.0, mesh.position.z, 1.1);
      }
      if (data.side === 'polis') polisShips.push(mesh.position);
      else pirateShips.push(mesh.position);
    }

    // 2) 陆地攻城锤往复冲撞 + 敌军进攻姿势
    for (const ram of siegeRams) {
      ram.userData.stepRam?.(nowMs);
      if (particles && activeSiege?.phase === 'breaching' && Math.random() < dtSec * 3) {
        particles.burst('splinter', ram.position.x, ram.position.y + 1.5, ram.position.z, 3, 0.8);
      }
    }
    for (const r of siegeRaiders) {
      const action = activeSiege?.phase === 'breaching' && r.idx < 2 ? 'ramOperate'
        : r.idx % 3 === 0 ? 'throwTorch'
        : 'meleeAttack';
      r.fig.pose(action, nowMs + r.idx * 170, { clock: nowMs, seed: r.idx + 11 });
    }

    // 3) 周期生成海战火箭齐射 & 城头箭塔弩箭弹道
    if (nowMs >= nextVolleyAt) {
      nextVolleyAt = nowMs + 620;
      if (polisShips.length > 0 && pirateShips.length > 0) {
        const a = polisShips[Math.floor(Math.random() * polisShips.length)];
        const b = pirateShips[Math.floor(Math.random() * pirateShips.length)];
        if (Math.hypot(a.x - b.x, a.z - b.z) < 55) {
          spawnProjectile({ x: a.x, y: a.y + 2.0, z: a.z }, { x: b.x, y: b.y + 1.5, z: b.z }, 5.2, 0.78);
          spawnProjectile({ x: b.x, y: b.y + 2.0, z: b.z }, { x: a.x, y: a.y + 1.5, z: a.z }, 4.8, 0.82);
        }
      }
      if (activeSiege && !activeSiege.resolved && siegeRaiders.length > 0 && wallTowers.length > 0) {
        const target = siegeRaiders[Math.floor(Math.random() * siegeRaiders.length)];
        const tower = wallTowers.reduce((best, t) => (Math.hypot(t.x - target.rx, t.z - target.rz) < Math.hypot(best.x - target.rx, best.z - target.rz) ? t : best), wallTowers[0]);
        spawnProjectile({ x: tower.x, y: tower.y + 3.0, z: tower.z }, { x: target.rx, y: 1.0, z: target.rz }, 4.2, 0.65);
      }
    }

    // 4) 推进抛物线弹道
    for (let i = projectiles.length - 1; i >= 0; i--) {
      const p = projectiles[i];
      p.age += dtSec;
      const u = p.age / p.duration;
      if (u >= 1) {
        projGroup.remove(p.mesh);
        if (particles && p.to.y < 0.2) particles.burst('waterSplash', p.to.x, TERRAIN_V2.SEA_SURFACE_Y + 0.2, p.to.z, 3, 0.5);
        projectiles.splice(i, 1);
        continue;
      }
      const x = p.from.x + (p.to.x - p.from.x) * u;
      const z = p.from.z + (p.to.z - p.from.z) * u;
      const y = p.from.y + (p.to.y - p.from.y) * u + 4 * p.arcH * u * (1 - u);
      const nx = p.from.x + (p.to.x - p.from.x) * Math.min(1, u + 0.05);
      const nz = p.from.z + (p.to.z - p.from.z) * Math.min(1, u + 0.05);
      const ny = p.from.y + (p.to.y - p.from.y) * Math.min(1, u + 0.05) + 4 * p.arcH * Math.min(1, u + 0.05) * (1 - Math.min(1, u + 0.05));
      p.mesh.position.set(x, y, z);
      p.mesh.lookAt(nx, ny, nz);
    }
  }

  return {
    group,
    shipMeshes,
    syncFleet,
    syncSiege,
    step,
  };
}
