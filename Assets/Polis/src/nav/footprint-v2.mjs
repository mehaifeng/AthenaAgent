// V2 自由坐标占用栅格、动态道路速度加权、增量 Dirty-Rect 刷新与全图 Layer 0 A* 寻路器（纯逻辑，零 DOM/WebGL 依赖）。
import { TERRAIN_V2, isWater, terrainHeightAt, toRoadTile } from '../world/terrain-v2.mjs';

export const CELL_SIZE_V2 = 1.0;

export const SURFACE_COST = Object.freeze({
  stoneRoad: 0.65,
  dirtRoad: 0.82,
  ground: 1.0,
  wreckedRoad: 1.65,
  puddle: 1.85,
});

/**
 * 构建覆盖全城（X∈[-120,120], Z∈[-110,64]）的自由坐标地面导航网格。
 * 支持任意坐标 + 90° 旋转建筑、城墙（含轰塌豁口通车与城门开关）、积水减速与道路提速，以及 Dirty-Rect 局部增量更新。
 */
export function createFootprintGridV2(mapV2 = null) {
  const minX = TERRAIN_V2.WORLD_MIN_X;
  const maxX = TERRAIN_V2.WORLD_MAX_X;
  const minZ = TERRAIN_V2.WORLD_LAND_MIN_Z;
  const maxZ = 64;
  const cols = Math.ceil((maxX - minX) / CELL_SIZE_V2);
  const rows = Math.ceil((maxZ - minZ) / CELL_SIZE_V2);

  // 0 = 可通行, 1 = 阻挡
  const blocked = new Uint8Array(cols * rows);
  // 移动代价（Float32）
  const cost = new Float32Array(cols * rows);
  cost.fill(SURFACE_COST.ground);

  let currentMap = mapV2;
  let roadLookup = new Map();
  let version = 0;

  const idxOf = (cx, cz) => cz * cols + cx;
  const inGrid = (cx, cz) => cx >= 0 && cx < cols && cz >= 0 && cz < rows;
  const worldToCell = (x, z) => [
    Math.floor((x - minX) / CELL_SIZE_V2),
    Math.floor((z - minZ) / CELL_SIZE_V2),
  ];
  const cellCenter = (cx, cz) => [
    minX + (cx + 0.5) * CELL_SIZE_V2,
    minZ + (cz + 0.5) * CELL_SIZE_V2,
  ];

  function rebuildRoadLookup(roads) {
    roadLookup = new Map();
    for (const r of roads ?? []) {
      roadLookup.set(`${r.gx},${r.gz}`, r);
    }
  }

  function evaluateCell(cx, cz, map) {
    const [wx, wz] = cellCenter(cx, cz);
    const i = idxOf(cx, cz);

    // 1. 水域与过陡崖坡阻挡
    if (isWater(wx, wz)) {
      blocked[i] = 1;
      cost[i] = 999;
      return;
    }
    const hC = terrainHeightAt(wx, wz);
    const hE = terrainHeightAt(wx + 1.0, wz);
    const hN = terrainHeightAt(wx, wz + 1.0);
    if (Math.max(Math.abs(hC - hE), Math.abs(hC - hN)) > 0.72) {
      blocked[i] = 1;
      cost[i] = 999;
      return;
    }

    // 2. 建筑实心占地（市政广场保留开阔石地步行穿越，但精准阻挡中心喷泉/干井、断柱与柱廊防止穿模！）
    for (const b of map?.buildings ?? []) {
      if (b.type === 'agora') {
        const pad = Math.max(b.width ?? 14, b.depth ?? 14);
        const dxA = wx - b.x;
        const dzA = wz - b.z;
        // 中心喷泉池 / 干涸石井（半径 2.05m + 0.35m 行人半径）
        if (dxA * dxA + dzA * dzA <= 2.4 * 2.4) {
          blocked[i] = 1;
          cost[i] = 999;
          return;
        }
        // 东西两侧柱廊（废墟态仅西侧断柱 + 倒伏柱鼓）
        if (b.condition === 'ruin' || b.condition === 'burned') {
          if (dxA >= -pad * 0.48 && dxA <= -pad * 0.34 && Math.abs(dzA) <= pad * 0.46) {
            blocked[i] = 1;
            cost[i] = 999;
            return;
          }
          // 倒伏柱鼓 (-3.2, 1.5)
          if (Math.hypot(dxA - (-3.2), dzA - 1.5) <= 1.45) {
            blocked[i] = 1;
            cost[i] = 999;
            return;
          }
        } else if (b.condition === 'standing' || b.condition === 'upgrading' || b.condition === 'damaged') {
          if (Math.abs(dxA) >= pad * 0.35 && Math.abs(dxA) <= pad * 0.49 && Math.abs(dzA) <= pad * 0.46) {
            blocked[i] = 1;
            cost[i] = 999;
            return;
          }
        }
        continue;
      }
      const rot = (((b.rotationDeg ?? 0) % 180) + 180) % 180 === 90;
      const hw = (rot ? b.depth : b.width) * 0.5 - 0.15;
      const hd = (rot ? b.width : b.depth) * 0.5 - 0.15;
      if (Math.abs(wx - b.x) <= hw && Math.abs(wz - b.z) <= hd) {
        blocked[i] = 1;
        cost[i] = 999;
        return;
      }
    }

    // 3. 城墙拓扑阻挡（Breached 豁口完全打通地面；WallGate 开门时放行 3.6m 门洞，关门时封死）
    for (const w of map?.walls ?? []) {
      if (w.condition === 'breached') continue;
      if (w.type === 'wall_stair') continue; // 登城马道底部可踩踏上行
      const rot = (((w.rotationDeg ?? 0) % 180) + 180) % 180 === 90;
      const len = w.length ?? 6;
      const thick = w.type === 'watch_tower' ? 6.0 : TERRAIN_V2.WALL_THICKNESS;
      const hw = (rot ? thick : len) * 0.5;
      const hd = (rot ? len : thick) * 0.5;

      if (Math.abs(wx - w.x) <= hw && Math.abs(wz - w.z) <= hd) {
        if (w.type === 'wall_gate' && !w.gateClosed) {
          // 门洞中央 3.6m 通畅放行
          const along = rot ? Math.abs(wz - w.z) : Math.abs(wx - w.x);
          if (along <= 1.85) continue;
        }
        blocked[i] = 1;
        cost[i] = 999;
        return;
      }
    }

    // 4. 可通行：计算路面与积水代价
    blocked[i] = 0;
    let c = SURFACE_COST.ground;
    const [rgx, rgz] = toRoadTile(wx, wz);
    const road = roadLookup.get(`${rgx},${rgz}`);
    if (road) {
      c = road.wrecked
        ? SURFACE_COST.wreckedRoad
        : road.kind === 'stone'
          ? SURFACE_COST.stoneRoad
          : SURFACE_COST.dirtRoad;
    }

    // 深积水洼地减缓步行速度
    for (const p of map?.floodPuddles ?? []) {
      if ((p.waterLevel ?? 1) <= 0.15) continue;
      const dx = (wx - p.x) / (p.rx ?? 6);
      const dz = (wz - p.z) / (p.rz ?? 5);
      if (dx * dx + dz * dz < 1.0) {
        c = Math.max(c, SURFACE_COST.puddle);
        break;
      }
    }
    cost[i] = c;
  }

  function rebuildAll(nextMap) {
    currentMap = nextMap;
    rebuildRoadLookup(nextMap?.roads);
    for (let cz = 0; cz < rows; cz++) {
      for (let cx = 0; cx < cols; cx++) {
        evaluateCell(cx, cz, nextMap);
      }
    }
    version++;
  }

  /** Dirty-Rect 增量局部刷新（建造/拆除/铺路/轰塌时仅重算受影响矩形区域）。 */
  function updateDirtyRect(nextMap, rectMinX, rectMinZ, rectMaxX, rectMaxZ) {
    currentMap = nextMap;
    rebuildRoadLookup(nextMap?.roads);
    const [c0, r0] = worldToCell(rectMinX - 2, rectMinZ - 2);
    const [c1, r1] = worldToCell(rectMaxX + 2, rectMaxZ + 2);
    const x0 = Math.max(0, c0);
    const z0 = Math.max(0, r0);
    const x1 = Math.min(cols - 1, c1);
    const z1 = Math.min(rows - 1, r1);
    let touched = 0;
    for (let cz = z0; cz <= z1; cz++) {
      for (let cx = x0; cx <= x1; cx++) {
        evaluateCell(cx, cz, nextMap);
        touched++;
      }
    }
    version++;
    return touched;
  }

  function isBlocked(x, z) {
    const [cx, cz] = worldToCell(x, z);
    if (!inGrid(cx, cz)) return true;
    return blocked[idxOf(cx, cz)] === 1;
  }

  function moveCostAt(x, z) {
    const [cx, cz] = worldToCell(x, z);
    if (!inGrid(cx, cz)) return 999;
    return cost[idxOf(cx, cz)];
  }

  function nearestWalkableCell(cx, cz, maxR = 8) {
    if (inGrid(cx, cz) && blocked[idxOf(cx, cz)] === 0) return [cx, cz];
    for (let rad = 1; rad <= maxR; rad++) {
      for (let dz = -rad; dz <= rad; dz++) {
        for (let dx = -rad; dx <= rad; dx++) {
          if (Math.abs(dx) !== rad && Math.abs(dz) !== rad) continue;
          const nx = cx + dx;
          const nz = cz + dz;
          if (inGrid(nx, nz) && blocked[idxOf(nx, nz)] === 0) return [nx, nz];
        }
      }
    }
    return null;
  }

  /** 8 邻域道路加权 A* 寻路，返回世界坐标航点列表（含平滑抽稀）。 */
  function findPath(from, to, maxExpansions = 4500) {
    const sRaw = worldToCell(from.x, from.z);
    const gRaw = worldToCell(to.x, to.z);
    const start = nearestWalkableCell(sRaw[0], sRaw[1]);
    const goal = nearestWalkableCell(gRaw[0], gRaw[1]);
    if (!start || !goal) return null;
    if (start[0] === goal[0] && start[1] === goal[1]) {
      return [{ x: to.x, z: to.z }];
    }

    const total = cols * rows;
    const gScore = new Float32Array(total);
    gScore.fill(Infinity);
    const parent = new Int32Array(total);
    parent.fill(-1);
    const closed = new Uint8Array(total);

    const startIdx = idxOf(start[0], start[1]);
    const goalIdx = idxOf(goal[0], goal[1]);
    gScore[startIdx] = 0;

    // 轻量二叉最小堆
    const heapIdx = [startIdx];
    const heapF = [Math.hypot(goal[0] - start[0], goal[1] - start[1]) * SURFACE_COST.stoneRoad];

    const push = (id, f) => {
      let i = heapIdx.length;
      heapIdx.push(id);
      heapF.push(f);
      while (i > 0) {
        const p = (i - 1) >> 1;
        if (heapF[p] <= heapF[i]) break;
        [heapIdx[p], heapIdx[i]] = [heapIdx[i], heapIdx[p]];
        [heapF[p], heapF[i]] = [heapF[i], heapF[p]];
        i = p;
      }
    };
    const pop = () => {
      const top = heapIdx[0];
      const lastId = heapIdx.pop();
      const lastF = heapF.pop();
      if (heapIdx.length > 0) {
        heapIdx[0] = lastId;
        heapF[0] = lastF;
        let i = 0;
        const n = heapIdx.length;
        while (true) {
          let s = i;
          const l = (i << 1) + 1;
          const r = l + 1;
          if (l < n && heapF[l] < heapF[s]) s = l;
          if (r < n && heapF[r] < heapF[s]) s = r;
          if (s === i) break;
          [heapIdx[i], heapIdx[s]] = [heapIdx[s], heapIdx[i]];
          [heapF[i], heapF[s]] = [heapF[s], heapF[i]];
          i = s;
        }
      }
      return top;
    };

    const dirs = [
      [1, 0, 1], [-1, 0, 1], [0, 1, 1], [0, -1, 1],
      [1, 1, 1.414], [1, -1, 1.414], [-1, 1, 1.414], [-1, -1, 1.414],
    ];

    let expansions = 0;
    let found = false;

    while (heapIdx.length > 0 && expansions < maxExpansions) {
      const cur = pop();
      if (closed[cur]) continue;
      closed[cur] = 1;
      if (cur === goalIdx) {
        found = true;
        break;
      }
      expansions++;

      const cx = cur % cols;
      const cz = (cur - cx) / cols;
      const curG = gScore[cur];

      for (let d = 0; d < 8; d++) {
        const [dx, dz, stepLen] = dirs[d];
        const nx = cx + dx;
        const nz = cz + dz;
        if (!inGrid(nx, nz)) continue;
        const ni = idxOf(nx, nz);
        if (closed[ni] || blocked[ni]) continue;
        // 禁止斜穿墙角
        if (dx !== 0 && dz !== 0 && (blocked[idxOf(cx + dx, cz)] || blocked[idxOf(cx, cz + dz)])) continue;

        const nextG = curG + stepLen * cost[ni];
        if (nextG < gScore[ni]) {
          gScore[ni] = nextG;
          parent[ni] = cur;
          const h = Math.hypot(goal[0] - nx, goal[1] - nz) * SURFACE_COST.stoneRoad;
          push(ni, nextG + h);
        }
      }
    }

    if (!found) return null;

    const rawPts = [];
    let cur = goalIdx;
    while (cur !== -1) {
      const cx = cur % cols;
      const cz = (cur - cx) / cols;
      const [wx, wz] = cellCenter(cx, cz);
      rawPts.push({ x: wx, z: wz });
      cur = parent[cur];
    }
    rawPts.reverse();

    // 简单共线抽稀，保持航点整洁
    if (rawPts.length <= 2) return rawPts;
    const out = [rawPts[0]];
    for (let i = 1; i < rawPts.length - 1; i++) {
      const prev = out[out.length - 1];
      const p = rawPts[i];
      const next = rawPts[i + 1];
      const cross = (p.x - prev.x) * (next.z - p.z) - (p.z - prev.z) * (next.x - p.x);
      if (Math.abs(cross) > 0.05) out.push(p);
    }
    out.push(rawPts[rawPts.length - 1]);
    return out;
  }

  if (mapV2) rebuildAll(mapV2);

  return {
    cols,
    rows,
    minX,
    maxX,
    minZ,
    maxZ,
    get version() { return version; },
    rebuildAll,
    updateDirtyRect,
    isBlocked,
    moveCostAt,
    findPath,
  };
}
