// V2 动态自由铺设道路网格（2m×2m 栅格：开局零道路；支持夯土路、石板路与劫掠/暴乱后的狼藉破坏态）。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit } from '../art/kit.mjs';
import { rng, hashSeed } from '../art/noise.mjs';
import { TERRAIN_V2, terrainHeightAt, roadTileCenter } from './terrain-v2.mjs';

export function createRoadLayer(M, initialRoads = []) {
  const group = new THREE.Group();
  group.name = 'polis-roads-v2';

  const dirtMat = new THREE.MeshStandardMaterial({
    map: M.earth?.map ?? null,
    color: 0xb7996e,
    roughness: 0.98,
  });
  const wreckedMat = new THREE.MeshStandardMaterial({
    color: 0x4b433c,
    roughness: 0.98,
  });
  const curbMat = M.stone ?? new THREE.MeshStandardMaterial({ color: 0xa49b87, roughness: 0.92 });

  let lastSignature = '';

  function syncRoads(roadTiles = []) {
    const sig = roadTiles
      .map((t) => `${t.gx},${t.gz}:${t.kind}:${t.wrecked ? 1 : 0}`)
      .sort()
      .join('|');
    if (sig === lastSignature) return;
    lastSignature = sig;

    while (group.children.length) group.remove(group.children[0]);
    if (!roadTiles.length) return;

    const tileMap = new Map();
    for (const t of roadTiles) tileMap.set(`${t.gx},${t.gz}`, t);

    const tileSize = TERRAIN_V2.ROAD_TILE_SIZE;
    const kit = new Kit();

    for (const t of roadTiles) {
      const [cx, cz] = roadTileCenter(t.gx, t.gz);
      const y = terrainHeightAt(cx, cz);
      const r = rng(hashSeed(`road:${t.gx}:${t.gz}`));

      if (t.wrecked) {
        // 狼藉道路：焦黑泥痕 + 翻起碎石板与散落焦木
        kit.box(wreckedMat, tileSize * 0.96, 0.06, tileSize * 0.96, cx, y + 0.03, cz);
        kit.box(curbMat, 0.65, 0.14, 0.5, cx - 0.35, y + 0.08, cz + 0.25, r() * 1.4, 0.15, -0.12);
        kit.box(curbMat, 0.55, 0.12, 0.45, cx + 0.4, y + 0.07, cz - 0.3, r() * 1.4, -0.12, 0.18);
        kit.box(M.darkWood, 0.9, 0.09, 0.14, cx + 0.05, y + 0.09, cz + 0.05, r() * Math.PI);
        continue;
      }

      if (t.kind === 'stone') {
        kit.box(M.street ?? M.pave, tileSize * 0.98, 0.08, tileSize * 0.98, cx, y + 0.04, cz);
        // 边缘路缘石：哪侧没有相邻道路，哪侧加石牙
        const hasN = tileMap.has(`${t.gx},${t.gz - 1}`);
        const hasS = tileMap.has(`${t.gx},${t.gz + 1}`);
        const hasW = tileMap.has(`${t.gx - 1},${t.gz}`);
        const hasE = tileMap.has(`${t.gx + 1},${t.gz}`);
        if (!hasN) kit.box(curbMat, tileSize, 0.13, 0.16, cx, y + 0.065, cz - tileSize * 0.46);
        if (!hasS) kit.box(curbMat, tileSize, 0.13, 0.16, cx, y + 0.065, cz + tileSize * 0.46);
        if (!hasW) kit.box(curbMat, 0.16, 0.13, tileSize, cx - tileSize * 0.46, y + 0.065, cz);
        if (!hasE) kit.box(curbMat, 0.16, 0.13, tileSize, cx + tileSize * 0.46, y + 0.065, cz);
      } else {
        // 夯土路：略收边、柔和融入地形
        kit.box(dirtMat, tileSize * 0.92, 0.05, tileSize * 0.92, cx, y + 0.025, cz);
      }
    }

    const built = kit.build();
    built.traverse((o) => {
      o.castShadow = false;
      o.receiveShadow = true;
    });
    group.add(built);
  }

  syncRoads(initialRoads);
  return { group, syncRoads };
}
