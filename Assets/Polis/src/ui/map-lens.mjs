// Phase 7 战略地图 3D 多视角（实景 / 经济 / 资源 / 政治与治安）可视化叠加层。
// 挂载在 world-v2 根组内，不污染既有建筑与地形材质，支持一键切换并带实时物流光粒与热点脉冲动画。
import * as THREE from '../../vendor/three.bundle.mjs';
import { terrainHeightAt, isFertileSoil } from '../world/terrain-v2.mjs';

export const MAP_LENSES = Object.freeze(['normal', 'economy', 'resource', 'politics']);

export const LENS_META = Object.freeze({
  normal: {
    label: '实景',
    shortcut: '1',
    title: '实景视野',
    legend: [],
  },
  economy: {
    label: '经济',
    shortcut: '2',
    title: '经济与仓储视角',
    legend: [
      { color: '#2ecc71', text: '实体仓储枢纽（全城收运生效）' },
      { color: '#f39c12', text: '岗位缺人 / 施工搬料中' },
      { color: '#e74c3c', text: '仓库满载停产 / 受损建筑' },
      { color: '#f1c40f', text: '产区 → 仓库全城物流线' },
    ],
  },
  resource: {
    label: '资源',
    shortcut: '3',
    title: '自然资源与地力视角',
    legend: [
      { color: '#45b96b', text: '冲积肥沃农田（产粮 +35%）' },
      { color: '#1f8a4c', text: '森林林木储量节点' },
      { color: '#7e8fa3', text: '山麓石矿储量节点' },
      { color: '#d48b3b', text: '金属矿脉储量节点' },
      { color: '#27b8d4', text: '近海渔场 / 未排洪水洼地' },
    ],
  },
  politics: {
    label: '政治',
    shortcut: '4',
    title: '民心与城防治安视角',
    legend: [
      { color: '#27ae60', text: '文化娱乐与地标民心辐射' },
      { color: '#2e86de', text: '军事与岗哨枢纽（全城防卫生效）' },
      { color: '#e74c3c', text: '火警 / 城墙缺口 / 动荡热点' },
    ],
  },
});

const PRODUCER_TYPES = new Set(['farm', 'orchard', 'fishery', 'lumberCamp', 'quarry', 'ironMine', 'workshop', 'bakery']);
const STORAGE_TYPES = new Set(['warehouse', 'granary', 'market']);
const SECURITY_TYPES = new Set(['guardPost', 'barracks', 'archeryRange', 'armory', 'prison', 'shipyard']);
const MORALE_TYPES = new Set(['tavern', 'theater', 'gymnasium', 'bathhouse', 'councilHall', 'acropolisTemple', 'agora', 'oracleShrine']);

function sumRecordValues(rec) {
  if (!rec || typeof rec !== 'object') return 0;
  let total = 0;
  for (const [k, v] of Object.entries(rec)) {
    if (String(k).toLowerCase() === 'silver') continue;
    total += Number(v) || 0;
  }
  return total;
}

function makeFlatDisc(radius, color, opacity, yOffset = 0.16) {
  const geo = new THREE.CircleGeometry(radius, 36);
  geo.rotateX(-Math.PI / 2);
  const mat = new THREE.MeshBasicMaterial({
    color,
    transparent: true,
    opacity,
    depthWrite: false,
    side: THREE.DoubleSide,
  });
  const mesh = new THREE.Mesh(geo, mat);
  mesh.position.y = yOffset;
  mesh.renderOrder = 4;
  return mesh;
}

function makeFlatRing(innerR, outerR, color, opacity, yOffset = 0.2) {
  const geo = new THREE.RingGeometry(innerR, outerR, 48);
  geo.rotateX(-Math.PI / 2);
  const mat = new THREE.MeshBasicMaterial({
    color,
    transparent: true,
    opacity,
    depthWrite: false,
    side: THREE.DoubleSide,
  });
  const mesh = new THREE.Mesh(geo, mat);
  mesh.position.y = yOffset;
  mesh.renderOrder = 5;
  return mesh;
}

function clearGroup(grp) {
  while (grp.children.length > 0) {
    const ch = grp.children[0];
    grp.remove(ch);
    ch.traverse?.((o) => {
      if (o.geometry) o.geometry.dispose?.();
      if (o.material) {
        if (Array.isArray(o.material)) o.material.forEach((m) => m.dispose?.());
        else o.material.dispose?.();
      }
    });
  }
}

export function createMapLensLayer(parentRoot) {
  const root = new THREE.Group();
  root.name = 'polis-map-lens-v2';
  root.visible = false;
  parentRoot.add(root);

  let activeLens = 'normal';
  let lastWorld = null;
  let flowPulses = []; // { mesh, from, to, arcH, phase }
  let pulseRings = []; // { mesh, baseScale, phase }

  function rebuild(worldDoc) {
    clearGroup(root);
    flowPulses = [];
    pulseRings = [];
    lastWorld = worldDoc;

    if (activeLens === 'normal' || !worldDoc?.mapV2) {
      root.visible = false;
      return;
    }
    root.visible = true;
    const map = worldDoc.mapV2;
    const buildings = map.buildings ?? [];

    if (activeLens === 'economy') {
      buildEconomyOverlay(buildings);
    } else if (activeLens === 'resource') {
      buildResourceOverlay(map);
    } else if (activeLens === 'politics') {
      buildPoliticsOverlay(worldDoc, map);
    }
  }

  function buildEconomyOverlay(buildings) {
    const operationalStores = buildings.filter((b) =>
      STORAGE_TYPES.has(b.type) && (b.condition === 'standing' || b.condition === 'damaged'));

    // 1. 实体仓库枢纽高亮（全城收运生效，不再绘制误导性局部限制圈）
    for (const s of operationalStores) {
      const y = terrainHeightAt(s.x, s.z);
      const rad = Math.max(s.width ?? 8, s.depth ?? 7) * 0.95;
      const used = sumRecordValues(s.storage);
      const cap = Math.max(1, Number(s.storageCap) || 240);
      const full = used >= cap * 0.92;
      const col = full ? 0xe74c3c : 0x2ecc71;

      const disc = makeFlatDisc(rad, col, full ? 0.24 : 0.16, y + 0.16);
      disc.position.x = s.x;
      disc.position.z = s.z;
      root.add(disc);

      const ring = makeFlatRing(rad - 0.55, rad, col, 0.85, y + 0.22);
      ring.position.x = s.x;
      ring.position.z = s.z;
      root.add(ring);
    }

    // 2. 全城建筑在岗与满仓状态底框
    for (const b of buildings) {
      if (b.condition === 'ruin') continue;
      const y = terrainHeightAt(b.x, b.z);
      const r = Math.max(b.width ?? 6, b.depth ?? 6) * 0.68;
      let col = 0x2ecc71;
      const used = sumRecordValues(b.storage);
      const cap = Number(b.storageCap) || 0;
      if (b.condition === 'burned' || b.condition === 'damaged' || (cap > 0 && used >= cap * 0.95)) {
        col = 0xe74c3c;
      } else if (b.condition === 'construction' || b.condition === 'upgrading' || (Number(b.workerSlots) > 0 && Number(b.assignedWorkers ?? 0) < Number(b.workerSlots))) {
        col = 0xf39c12;
      }
      const pad = makeFlatDisc(r, col, 0.34, y + 0.24);
      pad.position.set(b.x, y + 0.24, b.z);
      root.add(pad);
    }

    // 3. 资源产区 → 最近仓库的 3D 实体物流弧线与流动光粒
    const producers = buildings.filter((b) => PRODUCER_TYPES.has(b.type) && b.condition === 'standing');
    for (let i = 0; i < producers.length && operationalStores.length > 0; i++) {
      const p = producers[i];
      let nearest = operationalStores[0];
      let bestD = Infinity;
      for (const s of operationalStores) {
        const d = Math.hypot(s.x - p.x, s.z - p.z);
        if (d < bestD) { bestD = d; nearest = s; }
      }
      const from = new THREE.Vector3(p.x, terrainHeightAt(p.x, p.z) + 1.8, p.z);
      const to = new THREE.Vector3(nearest.x, terrainHeightAt(nearest.x, nearest.z) + 2.0, nearest.z);
      const mid = from.clone().lerp(to, 0.5);
      const arcH = Math.min(9.5, 2.8 + bestD * 0.12);
      mid.y += arcH;

      const curve = new THREE.QuadraticBezierCurve3(from, mid, to);
      const pts = curve.getPoints(20);
      const lineGeo = new THREE.BufferGeometry().setFromPoints(pts);
      const lineMat = new THREE.LineBasicMaterial({ color: 0xf1c40f, transparent: true, opacity: 0.85 });
      const line = new THREE.Line(lineGeo, lineMat);
      line.renderOrder = 6;
      root.add(line);

      const bead = new THREE.Mesh(
        new THREE.SphereGeometry(0.45, 10, 8),
        new THREE.MeshBasicMaterial({ color: 0xffe066 }),
      );
      bead.renderOrder = 7;
      root.add(bead);
      flowPulses.push({ mesh: bead, curve, phase: (i * 0.23) % 1 });
    }
  }

  function buildResourceOverlay(map) {
    // 1. 三片肥沃冲积农田带网格标示（严格对齐 terrain-v2.mjs isFertileSoil）
    const fertileGeo = new THREE.PlaneGeometry(5.6, 5.6);
    fertileGeo.rotateX(-Math.PI / 2);
    const fertileMat = new THREE.MeshBasicMaterial({
      color: 0x45b96b,
      transparent: true,
      opacity: 0.22,
      depthWrite: false,
      side: THREE.DoubleSide,
    });
    for (let x = -94; x <= 94; x += 6) {
      for (let z = -60; z <= 36; z += 6) {
        if (!isFertileSoil(x, z)) continue;
        const tile = new THREE.Mesh(fertileGeo.clone(), fertileMat.clone());
        tile.position.set(x, terrainHeightAt(x, z) + 0.14, z);
        tile.renderOrder = 3;
        root.add(tile);
      }
    }
    fertileGeo.dispose();
    fertileMat.dispose();

    // 2. 自然资源节点储量光环与储量立柱
    const nodeColors = {
      forest: 0x1f8a4c,
      stonedeposit: 0x7e8fa3,
      metalvein: 0xd48b3b,
      fisheryshoal: 0x27b8d4,
    };
    for (const node of map.resourceNodes ?? []) {
      const kind = String(node.kind ?? '').toLowerCase();
      const col = nodeColors[kind] ?? 0x45b96b;
      const ratio = Math.max(0.05, Math.min(1, (Number(node.remaining) || 0) / Math.max(1, Number(node.maxCapacity) || 1)));
      const y = kind === 'fisheryshoal' ? -0.52 : terrainHeightAt(node.x, node.z);
      const rad = Number(node.radius) || 12;

      const disc = makeFlatDisc(rad, col, 0.16, y + 0.18);
      disc.position.x = node.x;
      disc.position.z = node.z;
      root.add(disc);

      const ring = makeFlatRing(rad - 0.65, rad, col, 0.84, y + 0.24);
      ring.position.x = node.x;
      ring.position.z = node.z;
      root.add(ring);

      // 储量立柱高度直观表示剩余储量比例
      const pillarH = 2.0 + ratio * 7.5;
      const pillar = new THREE.Mesh(
        new THREE.CylinderGeometry(0.45, 0.75, pillarH, 10),
        new THREE.MeshBasicMaterial({ color: col, transparent: true, opacity: 0.78 }),
      );
      pillar.position.set(node.x, y + pillarH * 0.5 + 0.2, node.z);
      pillar.renderOrder = 6;
      root.add(pillar);
    }

    // 3. 未疏通洪灾积水高亮
    for (const p of map.floodPuddles ?? []) {
      if ((Number(p.waterLevel) || 0) <= 0.05) continue;
      const rad = Math.max(p.rx ?? 6, p.rz ?? 5);
      const y = terrainHeightAt(p.x, p.z);
      const ring = makeFlatRing(rad - 0.45, rad + 0.25, 0x38bdf8, 0.85, y + 0.28);
      ring.position.set(p.x, y + 0.28, p.z);
      root.add(ring);
    }
  }

  function buildPoliticsOverlay(worldDoc, map) {
    const morale = Number(worldDoc?.resources?.morale ?? 58);
    const buildings = map.buildings ?? [];

    // 1. 治安巡防覆盖圈（岗哨 / 兵营 / 监牢）
    for (const b of buildings) {
      if (b.condition !== 'standing') continue;
      const y = terrainHeightAt(b.x, b.z);
      if (SECURITY_TYPES.has(b.type)) {
        // 军事与治安建筑全城生效，高亮本体枢纽徽环而非局部半径圈
        const rad = Math.max(b.width ?? 6, b.depth ?? 6) * 0.9;
        const disc = makeFlatDisc(rad, 0x2e86de, 0.24, y + 0.16);
        disc.position.set(b.x, y + 0.16, b.z);
        root.add(disc);
        const ring = makeFlatRing(rad - 0.55, rad, 0x2e86de, 0.88, y + 0.22);
        ring.position.set(b.x, y + 0.22, b.z);
        root.add(ring);
      } else if (MORALE_TYPES.has(b.type)) {
        const rad = b.type === 'acropolisTemple' ? 52 : b.type === 'theater' || b.type === 'councilHall' ? 42 : 28;
        const disc = makeFlatDisc(rad, 0x27ae60, 0.11, y + 0.18);
        disc.position.set(b.x, y + 0.18, b.z);
        root.add(disc);
        const ring = makeFlatRing(rad - 0.55, rad, 0x27ae60, 0.72, y + 0.24);
        ring.position.set(b.x, y + 0.24, b.z);
        root.add(ring);
      } else if (b.category === 'housing') {
        const col = morale >= 60 ? 0x2ecc71 : morale >= 40 ? 0xf39c12 : 0xe74c3c;
        const disc = makeFlatDisc(11, col, 0.22, y + 0.2);
        disc.position.set(b.x, y + 0.2, b.z);
        root.add(disc);
      }
    }

    // 2. 失火建筑、焦黑废墟与城墙缺口警戒脉冲环
    let pulseIdx = 0;
    const addAlertBeacon = (x, z, radius, color) => {
      const y = terrainHeightAt(x, z);
      const disc = makeFlatDisc(radius, color, 0.28, y + 0.3);
      disc.position.set(x, y + 0.3, z);
      root.add(disc);

      const ring = makeFlatRing(radius * 0.72, radius, color, 0.92, y + 0.34);
      ring.position.set(x, y + 0.34, z);
      root.add(ring);
      pulseRings.push({ mesh: ring, phase: pulseIdx++ * 0.9 });
    };

    for (const b of buildings) {
      if (b.onFire || b.condition === 'burned') {
        addAlertBeacon(b.x, b.z, 9.5, 0xe74c3c);
      }
    }
    for (const w of map.walls ?? []) {
      if (w.condition === 'breached') {
        addAlertBeacon(w.x, w.z, 11.5, 0xff4757);
      }
    }
    if (worldDoc.activeSiege && !worldDoc.activeSiege.resolved) {
      addAlertBeacon(worldDoc.activeSiege.entryX ?? 0, worldDoc.activeSiege.entryZ ?? -52, 16, 0xff2e4c);
    }
  }

  function setLens(nextLens, worldDoc = lastWorld) {
    const clean = MAP_LENSES.includes(nextLens) ? nextLens : 'normal';
    activeLens = clean;
    rebuild(worldDoc);
    return activeLens;
  }

  function syncWorld(worldDoc) {
    lastWorld = worldDoc;
    if (activeLens !== 'normal') rebuild(worldDoc);
  }

  function step(nowMs) {
    if (!root.visible) return;
    const t = nowMs / 1000;
    for (const p of flowPulses) {
      const u = (t * 0.36 + p.phase) % 1;
      p.curve.getPoint(u, p.mesh.position);
    }
    for (const r of pulseRings) {
      const s = 0.88 + 0.24 * Math.sin(t * 3.4 + r.phase);
      r.mesh.scale.set(s, 1, s);
    }
  }

  return {
    root,
    get activeLens() { return activeLens; },
    setLens,
    syncWorld,
    step,
  };
}
