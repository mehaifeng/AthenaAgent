// V2 洪灾开局积水洼地、淤泥边岸与漂浮残木/倾倒陶罐渲染（支持随排水作业平滑干涸消退）。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit } from '../art/kit.mjs';
import { rng, hashSeed } from '../art/noise.mjs';
import { terrainHeightAt } from './terrain-v2.mjs';

export function createFloodLayer(M, mapV2) {
  const group = new THREE.Group();
  group.name = 'polis-flood-v2';

  const puddleMat = new THREE.MeshStandardMaterial({
    color: 0x3b6c6a,
    roughness: 0.16,
    metalness: 0.12,
    transparent: true,
    opacity: 0.78,
    depthWrite: false,
  });
  const mudRimMat = new THREE.MeshStandardMaterial({
    color: 0x5c4d3b,
    roughness: 0.94,
    transparent: true,
    opacity: 0.75,
    depthWrite: false,
  });

  const puddleEntries = new Map(); // id -> { root, waterMesh, rimMesh, debrisGroup, baseY, rx, rz, waterLevel }
  const floodDebrisGroup = new THREE.Group();
  floodDebrisGroup.name = 'flood-city-debris';
  group.add(floodDebrisGroup);

  // 灾后散落在破败广场周围的浮木、断柱、碎瓦与倒伏橄榄枝（随全城 FloodLevel 退去而逐步清理）
  function buildCityFloodDebris() {
    const kit = new Kit();
    const spots = [
      [-5.5, 4.2, 0.4], [6.2, 2.8, 1.1], [-11.0, -3.5, 2.1], [11.5, -5.2, 0.7],
      [-2.8, 12.6, 1.7], [4.4, 15.2, 2.6], [-18.5, 14.0, 0.9], [16.5, 16.5, 2.2],
      [-14.2, -1.8, 1.4], [8.8, -11.5, 0.3],
    ];
    for (let i = 0; i < spots.length; i++) {
      const [x, z, ry] = spots[i];
      const y = terrainHeightAt(x, z);
      // 漂木与折断木梁
      kit.box(M.darkWood, 2.1, 0.16, 0.24, x, y + 0.08, z, ry, 0, 0.04);
      kit.box(M.wood, 1.3, 0.12, 0.18, x + 0.55, y + 0.07, z + 0.4, ry + 0.65);
      // 倾倒陶罐与碎石块
      kit.cylinder(M.terracotta, 0.16, 0.22, 0.55, x - 0.6, y + 0.18, z - 0.35, 8, Math.PI * 0.46, 0, ry);
      kit.box(M.stone, 0.65, 0.28, 0.48, x + 0.35, y + 0.14, z - 0.55, ry + 0.3);
    }
    const built = kit.build();
    built.traverse((o) => { o.receiveShadow = true; });
    floodDebrisGroup.add(built);
  }
  buildCityFloodDebris();

  function buildPuddleVisual(p) {
    const root = new THREE.Group();
    root.name = `puddle:${p.id}`;
    const y = terrainHeightAt(p.x, p.z);
    root.position.set(p.x, y, p.z);
    root.userData.pickKind = 'flood-puddle';
    root.userData.puddle = p;

    // 湿润深褐淤泥边带（平滑有机轮廓，贴合局部最高地表避免穿模）
    const r = rng(hashSeed(p.id));
    const ph1 = r() * Math.PI * 2;
    const ph2 = r() * Math.PI * 2;
    const shapeFactor = (angle) => 0.88 + 0.08 * Math.sin(angle * 2 + ph1) + 0.05 * Math.cos(angle * 3 + ph2);

    const makeOrganicDisc = (rx, rz, yLift) => {
      const geo = new THREE.CircleGeometry(1, 36);
      geo.rotateX(-Math.PI / 2);
      const pos = geo.attributes.position;
      for (let i = 0; i < pos.count; i++) {
        const ux = pos.getX(i);
        const uz = pos.getZ(i);
        const f = i === 0 ? 1 : shapeFactor(Math.atan2(uz, ux));
        const lx = ux * rx * f;
        const lz = uz * rz * f;
        const localY = terrainHeightAt(p.x + lx, p.z + lz) - y + yLift;
        pos.setXYZ(i, lx, localY, lz);
      }
      geo.computeVertexNormals();
      return geo;
    };

    const rimMesh = new THREE.Mesh(makeOrganicDisc(p.rx * 1.18, p.rz * 1.18, 0.045), mudRimMat.clone());
    rimMesh.receiveShadow = true;
    rimMesh.renderOrder = 1;
    root.add(rimMesh);

    const waterMesh = new THREE.Mesh(makeOrganicDisc(p.rx, p.rz, 0.095), puddleMat.clone());
    waterMesh.receiveShadow = true;
    waterMesh.renderOrder = 2;
    waterMesh.userData.pickKind = 'flood-puddle';
    waterMesh.userData.puddle = p;
    root.add(waterMesh);

    // 漂浮木板、芦苇与倾倒陶罐
    const kit = new Kit();
    for (let k = 0; k < 4; k++) {
      const ang = (k / 4) * Math.PI * 2 + r();
      const dx = Math.cos(ang) * p.rx * 0.45;
      const dz = Math.sin(ang) * p.rz * 0.45;
      kit.box(M.darkWood, 1.5 + r() * 0.8, 0.12, 0.22, dx, 0.11, dz, r() * Math.PI);
    }
    kit.cylinder(M.terracotta, 0.18, 0.24, 0.55, p.rx * 0.22, 0.18, -p.rz * 0.15, 8, Math.PI * 0.44);
    const debrisGroup = kit.build();
    root.add(debrisGroup);

    group.add(root);
    return {
      root,
      waterMesh,
      rimMesh,
      debrisGroup,
      baseY: y,
      rx: p.rx,
      rz: p.rz,
      waterLevel: p.waterLevel ?? 1,
      phase: r() * Math.PI * 2,
    };
  }

  function syncFlood(puddles, floodLevel = 1.0) {
    const aliveIds = new Set();
    for (const p of puddles ?? []) {
      aliveIds.add(p.id);
      let entry = puddleEntries.get(p.id);
      if (!entry) {
        entry = buildPuddleVisual(p);
        puddleEntries.set(p.id, entry);
      }
      entry.waterLevel = p.waterLevel ?? 1.0;
      entry.root.userData.puddle = p;
      entry.waterMesh.userData.puddle = p;
      const lvl = Math.max(0, Math.min(1, entry.waterLevel));
      const scaleF = 0.45 + 0.55 * lvl;
      entry.waterMesh.scale.set(scaleF, 1, scaleF);
      entry.waterMesh.material.opacity = 0.22 + 0.62 * lvl;
      entry.rimMesh.material.opacity = 0.25 + 0.5 * lvl;
      entry.debrisGroup.visible = lvl > 0.25;
      entry.root.visible = lvl > 0.04;
    }

    for (const [id, entry] of [...puddleEntries.entries()]) {
      if (!aliveIds.has(id)) {
        group.remove(entry.root);
        puddleEntries.delete(id);
      }
    }

    floodDebrisGroup.visible = (floodLevel ?? 0) > 0.25;
  }

  function tickFlood(nowMs) {
    const t = nowMs * 0.0014;
    for (const entry of puddleEntries.values()) {
      if (!entry.root.visible) continue;
      entry.waterMesh.position.y = Math.sin(t + entry.phase) * 0.012;
      entry.debrisGroup.position.y = Math.sin(t * 1.15 + entry.phase) * 0.014;
    }
  }

  syncFlood(mapV2?.floodPuddles ?? [], mapV2?.floodLevel ?? 1.0);

  return {
    group,
    syncFlood,
    tickFlood,
  };
}
