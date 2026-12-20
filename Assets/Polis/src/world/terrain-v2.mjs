// V2 确定性多层次地势、海岸线、爱琴海与自然资源节点渲染（数学公式与 C# PolisTerrain.cs 逐项对齐）。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit, m4, shadowed } from '../art/kit.mjs';
import { rng, hashSeed } from '../art/noise.mjs';
import { oliveGeometries } from '../art/plants.mjs';

export const TERRAIN_V2 = Object.freeze({
  WORLD_MIN_X: -120,
  WORLD_MAX_X: 120,
  WORLD_LAND_MIN_Z: -110,
  WORLD_SEA_MAX_Z: 130,
  SEA_SURFACE_Y: -0.7,
  ACROPOLIS_Y: 3.2,
  ROAD_TILE_SIZE: 2.0,
  WALL_THICKNESS: 4.0,
  WALL_WALKWAY_WIDTH: 2.8,
  RAMPART_Y: 4.2,
});

function clamp(v, lo, hi) {
  return Math.max(lo, Math.min(hi, v));
}

function smoothStep(edge0, edge1, x) {
  const t = clamp((x - edge0) / (edge1 - edge0), 0, 1);
  return t * t * (3 - 2 * t);
}

function hillBump(x, z, hx, hz, rx, rz, h) {
  const dx = (x - hx) / rx;
  const dz = (z - hz) / rz;
  const d2 = dx * dx + dz * dz;
  return d2 >= 1 ? 0 : h * (1 - d2) * (1 - d2);
}

/** 不规则爱琴海港湾岸线 Z(x)：与 PolisTerrain.ShoreZAt 完全一致。 */
export function shoreZAt(x) {
  const baseBay = 50.0 + 4.2 * Math.cos(x * 0.036) - 2.4 * Math.sin(x * 0.062);
  const capeDx = (x + 42.0) / 14.0;
  const cape = 6.2 * Math.exp(-capeDx * capeDx);
  return clamp(baseBay + cape, 43.5, 60.5);
}

export function isWater(x, z) {
  return z > shoreZAt(x) + 0.2;
}

export function isCoastBand(x, z) {
  const shore = shoreZAt(x);
  return Math.abs(z - (shore - 4.0)) <= 6.5 && x >= TERRAIN_V2.WORLD_MIN_X + 10 && x <= TERRAIN_V2.WORLD_MAX_X - 10;
}

export function isFertileSoil(x, z) {
  if (isWater(x, z)) return false;
  if (terrainHeightAt(x, z) > 0.7) return false;
  const eastPlain = x >= 26 && x <= 96 && z >= -36 && z <= 36;
  const westPlain = x >= -96 && x <= -28 && z >= -32 && z <= 34;
  const northBelt = x >= -58 && x <= 58 && z >= -62 && z <= -40;
  return eastPlain || westPlain || northBelt;
}

/** 连续可微地形高度场（米）：与 C# PolisTerrain.HeightAt 逐公式一致。 */
export function terrainHeightAt(x, z) {
  const shore = shoreZAt(x);
  if (z > shore) {
    const depth = Math.min(4.2, (z - shore) * 0.22);
    return -0.25 - depth;
  }

  let y = 0.0;

  // 1. 北部卫城高地台地（+3.2m）+ 南侧 5m 可通行斜坡
  const acDx = Math.max(0.0, Math.abs(x) - 24.0);
  const acDzNorth = Math.max(0.0, -92.0 - z);
  const acDzSouth = Math.max(0.0, z - -66.0);
  const acDist = Math.hypot(acDx, acDzNorth, acDzSouth);
  let acPlateau = smoothStep(9.0, 0.0, acDist) * TERRAIN_V2.ACROPOLIS_Y;

  if (Math.abs(x) <= 4.5 && z >= -68.0 && z <= -53.0) {
    const rampT = clamp((-54.0 - z) / 12.0, 0.0, 1.0);
    const sideBlend = smoothStep(4.5, 2.5, Math.abs(x));
    const rampH = rampT * TERRAIN_V2.ACROPOLIS_Y * sideBlend;
    acPlateau = Math.max(acPlateau, rampH);
  }
  y = Math.max(y, acPlateau);

  // 2. 西北与东北山麓矿脉丘陵
  const nwHill = hillBump(x, z, -82, -78, 28, 22, 2.9);
  const neHill = hillBump(x, z, 84, -76, 28, 22, 3.1);
  const farNorth = smoothStep(-92.0, -110.0, z) * 2.2;
  y = Math.max(y, nwHill, neHill, farNorth);

  // 3. 海岸临水缓坡收边
  if (z > shore - 3.0) {
    const t = clamp((z - (shore - 3.0)) / 3.0, 0.0, 1.0);
    y = y * (1.0 - t) + -0.25 * t;
  }

  return y;
}

export function footprintHeightSpread(cx, cz, width, depth) {
  const hw = width * 0.5;
  const hd = depth * 0.5;
  let minY = Infinity;
  let maxY = -Infinity;
  for (let ix = -1; ix <= 1; ix++) {
    for (let iz = -1; iz <= 1; iz++) {
      const h = terrainHeightAt(cx + ix * hw, cz + iz * hd);
      if (h < minY) minY = h;
      if (h > maxY) maxY = h;
    }
  }
  return maxY - minY;
}

export function snapToBuildGrid(v) {
  return Math.round(v);
}

export function toRoadTile(x, z) {
  return [Math.floor(x / TERRAIN_V2.ROAD_TILE_SIZE), Math.floor(z / TERRAIN_V2.ROAD_TILE_SIZE)];
}

export function roadTileCenter(gx, gz) {
  return [(gx + 0.5) * TERRAIN_V2.ROAD_TILE_SIZE, (gz + 0.5) * TERRAIN_V2.ROAD_TILE_SIZE];
}

/** 构建多层次雕塑地形网格、爱琴海、沙盘切面底座与可动态更新的自然资源节点。 */
export function buildTerrainV2(M, mapV2) {
  const group = new THREE.Group();
  group.name = 'polis-terrain-v2';

  const minX = TERRAIN_V2.WORLD_MIN_X;
  const maxX = TERRAIN_V2.WORLD_MAX_X;
  const minZ = TERRAIN_V2.WORLD_LAND_MIN_Z;
  const maxLandZ = 66;
  const maxSeaZ = TERRAIN_V2.WORLD_SEA_MAX_Z;
  const width = maxX - minX;
  const landD = maxLandZ - minZ;

  // 1. 高精度顶点着色陆地与近岸地形网格
  const segX = 120;
  const segZ = 88;
  const geom = new THREE.PlaneGeometry(width, landD, segX, segZ);
  geom.rotateX(-Math.PI / 2);

  const pos = geom.attributes.position;
  const colors = new Float32Array(pos.count * 3);
  const puddles = mapV2?.floodPuddles ?? [];

  const cBase = new THREE.Color(0xc8b288);    // 干暖地中海石灰土
  const cFertile = new THREE.Color(0x9eab72); // 肥沃冲积草坡
  const cAcro = new THREE.Color(0xd5ccb8);    // 卫城石灰岩高台
  const cHill = new THREE.Color(0xa69b86);    // 东西山麓岩丘
  const cSand = new THREE.Color(0xd8c499);    // 滨海浅滩细沙
  const cMud = new THREE.Color(0x6e5d47);     // 洪灾淤泥深褐
  const cSeabed = new THREE.Color(0x4b747a);  // 近岸海底
  const tmp = new THREE.Color();

  for (let i = 0; i < pos.count; i++) {
    const vx = pos.getX(i);
    const vz = pos.getZ(i) + (minZ + maxLandZ) * 0.5;
    pos.setZ(i, vz);
    const y = terrainHeightAt(vx, vz);
    pos.setY(i, y);

    const shore = shoreZAt(vx);
    tmp.copy(cBase);

    // 肥沃冲积绿带
    if (isFertileSoil(vx, vz)) tmp.lerp(cFertile, 0.55);

    // 高台与山麓岩色
    if (y > 0.35) {
      const isAcropolis = Math.abs(vx) < 34 && vz < -52 && vz > -98;
      tmp.lerp(isAcropolis ? cAcro : cHill, clamp((y - 0.35) / 2.4, 0, 0.85));
    }

    // 海岸细沙与水下滩涂
    if (vz > shore - 5.5 && vz <= shore + 0.5) {
      const sandT = clamp((vz - (shore - 5.5)) / 5.5, 0, 1);
      tmp.lerp(cSand, sandT * 0.78);
    } else if (vz > shore + 0.5) {
      tmp.lerp(cSeabed, clamp((vz - shore) / 6.0, 0.3, 1.0));
    }

    // 洪灾退潮后的中城淤泥痕（靠近积水洼地变湿暗）
    for (const p of puddles) {
      if ((p.waterLevel ?? 1) <= 0.05) continue;
      const dx = (vx - p.x) / ((p.rx ?? 6) * 1.45);
      const dz = (vz - p.z) / ((p.rz ?? 5) * 1.45);
      const d2 = dx * dx + dz * dz;
      if (d2 < 1.0) {
        tmp.lerp(cMud, (1 - d2) * 0.72 * (p.waterLevel ?? 1));
      }
    }

    // 微妙颗粒起伏，避免单调平板
    const grain = (Math.sin(vx * 0.37 + vz * 0.29) * Math.cos(vx * 0.19 - vz * 0.41)) * 0.035;
    colors[i * 3] = clamp(tmp.r + grain, 0, 1);
    colors[i * 3 + 1] = clamp(tmp.g + grain * 0.9, 0, 1);
    colors[i * 3 + 2] = clamp(tmp.b + grain * 0.7, 0, 1);
  }
  geom.setAttribute('color', new THREE.BufferAttribute(colors, 3));
  geom.computeVertexNormals();

  const terrainMat = new THREE.MeshStandardMaterial({
    map: M.earth?.map ?? null,
    vertexColors: true,
    roughness: 0.96,
    metalness: 0.0,
  });
  const terrainMesh = new THREE.Mesh(geom, terrainMat);
  terrainMesh.name = 'terrain-ground';
  terrainMesh.receiveShadow = true;
  terrainMesh.userData.pickKind = 'ground';
  group.add(terrainMesh);

  // 2. 卫城坡道实体石阶与矮石护墙（深度嵌入山体无悬空缝隙，起于北门外 z=-56.5）
  const acroRamp = new Kit();
  for (let s = 0; s < 11; s++) {
    const zStep = -56.5 - s * 1.0;
    const yStep = terrainHeightAt(0, zStep) + 0.06;
    acroRamp.box(M.stone, 5.0, 0.9, 1.08, 0, yStep - 0.45, zStep);
    acroRamp.box(M.pave, 4.7, 0.14, 1.02, 0, yStep, zStep);
  }
  acroRamp.box(M.stone, 0.45, 0.85, 11.2, -2.65, 1.85, -61.5, 0, -0.26, 0);
  acroRamp.box(M.stone, 0.45, 0.85, 11.2, 2.65, 1.85, -61.5, 0, -0.26, 0);
  const rampGroup = acroRamp.build();
  rampGroup.traverse((o) => { o.receiveShadow = true; });
  group.add(rampGroup);

  // 3. 爱琴海动态水面（覆盖全南岸湾与远海）
  const seaStartZ = 40;
  const seaD = maxSeaZ - seaStartZ;
  const seaMesh = new THREE.Mesh(
    new THREE.PlaneGeometry(width, seaD, 96, 56).rotateX(-Math.PI / 2),
    M.water,
  );
  seaMesh.name = 'aegean-sea';
  seaMesh.position.set(0, TERRAIN_V2.SEA_SURFACE_Y, seaStartZ + seaD * 0.5);
  seaMesh.receiveShadow = true;
  group.add(seaMesh);

  // 4. 沙盘切面底座（四壁厚重土层与深海切面）
  const plinth = new Kit();
  const baseH = 4.6;
  const totalD = maxSeaZ - minZ;
  plinth.box(M.plinthEarth, width, baseH, maxLandZ - minZ, 0, -2.5 - baseH * 0.5, (minZ + maxLandZ) * 0.5);
  plinth.box(M.plinthSea, width, baseH - 0.6, maxSeaZ - seaStartZ, 0, -2.1 - (baseH - 0.6) * 0.5, (seaStartZ + maxSeaZ) * 0.5);
  // 沙盘外框薄边
  plinth.box(M.plinthSea, 0.18, baseH, totalD, minX + 0.09, -2.2 - baseH * 0.5, (minZ + maxSeaZ) * 0.5);
  plinth.box(M.plinthSea, 0.18, baseH, totalD, maxX - 0.09, -2.2 - baseH * 0.5, (minZ + maxSeaZ) * 0.5);
  const plinthGroup = plinth.build();
  plinthGroup.traverse((o) => { o.castShadow = false; });
  group.add(plinthGroup);

  // 5. 城邦疆域边界虚线圈（淡淡暖金，随 TerritoryRadiusM 动态缩放）
  const borderPts = [];
  const segs = 96;
  for (let i = 0; i <= segs; i++) {
    const a = (i / segs) * Math.PI * 2;
    borderPts.push(new THREE.Vector3(Math.cos(a), 0, Math.sin(a)));
  }
  const borderGeom = new THREE.BufferGeometry().setFromPoints(borderPts);
  const borderMat = new THREE.LineDashedMaterial({
    color: 0xd9b36c,
    transparent: true,
    opacity: 0.42,
    dashSize: 2.8,
    gapSize: 2.0,
  });
  const borderLine = new THREE.Line(borderGeom, borderMat);
  borderLine.name = 'territory-ring';
  group.add(borderLine);

  function updateTerritoryRing(radius) {
    const r = radius ?? 74;
    const arr = borderGeom.attributes.position.array;
    for (let i = 0; i <= segs; i++) {
      const a = (i / segs) * Math.PI * 2;
      const rx = clamp(Math.cos(a) * r, minX + 2, maxX - 2);
      const rz = clamp(Math.sin(a) * r, minZ + 2, maxSeaZ - 8);
      const ry = Math.max(TERRAIN_V2.SEA_SURFACE_Y + 0.18, terrainHeightAt(rx, rz) + 0.18);
      arr[i * 3] = rx;
      arr[i * 3 + 1] = ry;
      arr[i * 3 + 2] = rz;
    }
    borderGeom.attributes.position.needsUpdate = true;
    borderLine.computeLineDistances();
  }
  updateTerritoryRing(mapV2?.territoryRadiusM ?? 74);

  // 6. 自然资源节点群组（真实可消耗：森林、石矿、铜铁矿、近海渔场）
  const nodesRoot = new THREE.Group();
  nodesRoot.name = 'resource-nodes-v2';
  group.add(nodesRoot);

  const rockMat = M.vaultStone ?? M.stone;
  const oreMat = new THREE.MeshStandardMaterial({ color: 0x62503e, roughness: 0.72, metalness: 0.35 });
  const oreVeinMat = M.bronze ?? new THREE.MeshStandardMaterial({ color: 0xb08046, roughness: 0.45, metalness: 0.5 });
  const fishRippleMat = new THREE.MeshBasicMaterial({ color: 0xd6f3f6, transparent: true, opacity: 0.55, side: THREE.DoubleSide });
  const oliveGeo = [oliveGeometries('grown', 1), oliveGeometries('ancient', 2)];

  function renderResourceNodes(nodes) {
    while (nodesRoot.children.length) nodesRoot.remove(nodesRoot.children[0]);
    if (!Array.isArray(nodes)) return;

    for (const node of nodes) {
      const ratio = node.maxCapacity > 0 ? clamp((node.remaining ?? 0) / node.maxCapacity, 0, 1) : 0;
      if (ratio <= 0.01) continue;
      const g = new THREE.Group();
      g.name = `node:${node.id}`;
      g.userData.pickKind = 'resource-node';
      g.userData.resourceNode = node;
      const r = rng(hashSeed(node.id));
      const baseY = terrainHeightAt(node.x, node.z);

      if (node.kind === 'forest') {
        const treeCount = Math.max(3, Math.round(14 * ratio));
        const kit = new Kit();
        for (let k = 0; k < treeCount; k++) {
          const ang = r() * Math.PI * 2;
          const dist = Math.sqrt(r()) * (node.radius * 0.72);
          const tx = node.x + Math.cos(ang) * dist;
          const tz = node.z + Math.sin(ang) * dist;
          if (isWater(tx, tz)) continue;
          const ty = terrainHeightAt(tx, tz);
          const scale = 0.78 + r() * 0.45;
          if (k % 3 === 0) {
            // 地中海柏树
            kit.cylinder(M.bark, 0.14 * scale, 0.22 * scale, 1.4 * scale, tx, ty + 0.7 * scale, tz, 6);
            kit.cylinder(M.cypress, 0.15 * scale, 0.95 * scale, 4.4 * scale, tx, ty + 3.2 * scale, tz, 7);
          } else {
            // 橄榄树与林木
            const variant = oliveGeo[k % oliveGeo.length];
            const matM = m4(tx, ty, tz, r() * Math.PI * 2, 0, 0, scale, scale, scale);
            kit.add(M.bark, variant.bark, matM);
            kit.add(M.olive, variant.leaves, matM);
          }
        }
        g.add(kit.build());
      } else if (node.kind === 'stonedeposit') {
        const rockCount = Math.max(2, Math.round(9 * ratio));
        const kit = new Kit();
        for (let k = 0; k < rockCount; k++) {
          const ang = r() * Math.PI * 2;
          const dist = Math.sqrt(r()) * (node.radius * 0.58);
          const rx = node.x + Math.cos(ang) * dist;
          const rz = node.z + Math.sin(ang) * dist;
          const ry = terrainHeightAt(rx, rz);
          const sx = 1.4 + r() * 2.2;
          const sy = 1.1 + r() * 1.9;
          const sz = 1.3 + r() * 2.0;
          kit.box(rockMat, sx, sy, sz, rx, ry + sy * 0.35, rz, r() * Math.PI, (r() - 0.5) * 0.2, (r() - 0.5) * 0.2);
        }
        g.add(kit.build());
      } else if (node.kind === 'metalvein') {
        const cragCount = Math.max(2, Math.round(7 * ratio));
        const kit = new Kit();
        for (let k = 0; k < cragCount; k++) {
          const ang = r() * Math.PI * 2;
          const dist = Math.sqrt(r()) * (node.radius * 0.52);
          const rx = node.x + Math.cos(ang) * dist;
          const rz = node.z + Math.sin(ang) * dist;
          const ry = terrainHeightAt(rx, rz);
          const sx = 1.3 + r() * 1.8;
          const sy = 1.2 + r() * 1.7;
          kit.box(oreMat, sx, sy, sx * 0.9, rx, ry + sy * 0.35, rz, r() * Math.PI, 0.12, -0.1);
          kit.box(oreVeinMat, sx * 0.55, sy * 0.28, sx * 0.65, rx + 0.15, ry + sy * 0.62, rz, r() * Math.PI);
        }
        g.add(kit.build());
      } else if (node.kind === 'fisheryshoal') {
        const ring = new THREE.Mesh(new THREE.RingGeometry(node.radius * 0.32, node.radius * 0.42, 24).rotateX(-Math.PI / 2), fishRippleMat);
        ring.position.set(node.x, TERRAIN_V2.SEA_SURFACE_Y + 0.08, node.z);
        g.add(ring);
        const kit = new Kit();
        // 渔标浮木与跳跃银鱼点缀
        for (let k = 0; k < 3; k++) {
          const a = (k / 3) * Math.PI * 2 + r();
          const fx = node.x + Math.cos(a) * 3.2;
          const fz = node.z + Math.sin(a) * 2.6;
          kit.cylinder(M.wood, 0.12, 0.14, 0.65, fx, TERRAIN_V2.SEA_SURFACE_Y + 0.12, fz, 6);
          kit.box(M.accent, 0.26, 0.2, 0.06, fx + 0.12, TERRAIN_V2.SEA_SURFACE_Y + 0.38, fz);
        }
        g.add(kit.build());
      }

      // 记录便于拾取的包围盒中心
      g.userData.pickCenter = new THREE.Vector3(node.x, Math.max(baseY, TERRAIN_V2.SEA_SURFACE_Y) + 1.0, node.z);
      nodesRoot.add(g);
    }
  }

  renderResourceNodes(mapV2?.resourceNodes ?? []);

  return {
    group,
    terrainMesh,
    seaMesh,
    nodesRoot,
    updateTerritoryRing,
    renderResourceNodes,
  };
}
