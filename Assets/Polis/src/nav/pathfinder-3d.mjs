// Phase 2 统一双层立体寻路系统（Layer 0 地面 + Layer 1 城头 4.2m 栈道 + 实体登城马道 Off-Mesh 坡道平滑插值）。
// 纯逻辑、零 DOM/WebGL 依赖，供 Node 单测与 3D 城头多兵巡逻/增援共用。
import { TERRAIN_V2, terrainHeightAt } from '../world/terrain-v2.mjs';
import { createFootprintGridV2 } from './footprint-v2.mjs';

export const RAMPART_CELL_M = 1.0;

/**
 * 计算登城马道的精确几何起终点（与 fortifications.mjs 的局部坐标严格对齐）：
 * 本地 -X 端（-len/2）为地面出口（Layer 0），+X 端（+len/2）连向城墙内侧 -Z 方向接入 4.2m 栈道（Layer 1）。
 */
export function computeStairPortal(stair) {
  const len = stair.length ?? 8.0;
  const rad = ((stair.rotationDeg ?? 0) * Math.PI) / 180;
  const cos = Math.cos(rad);
  const sin = Math.sin(rad);
  // Three.js rotation.y: worldX = x*cos + z*sin, worldZ = -x*sin + z*cos
  const toWorld = (lx, lz) => ({
    x: stair.x + lx * cos + lz * sin,
    z: stair.z - lx * sin + lz * cos,
  });

  const bottom = toWorld(-len * 0.5 - 1.2, 0);
  const rampStart = toWorld(-len * 0.5, 0);
  const rampEnd = toWorld(len * 0.5, 0);
  const top = toWorld(len * 0.5 + 1.0, -3.2); // 汇入紧邻城墙中心线

  return {
    id: stair.id,
    bottom,
    rampStart,
    rampEnd,
    top,
    length: len,
    bottomY: terrainHeightAt(bottom.x, bottom.z),
    topY: terrainHeightAt(top.x, top.z) + TERRAIN_V2.RAMPART_Y,
  };
}

/**
 * 构建双层立体导航图：
 * - Layer 0：全城地面栅格（createFootprintGridV2，含自由建筑、道路速度权重、城门开关与墙体豁口）；
 * - Layer 1：所有非 Breached 城墙段 / 城门楼顶 / 箭塔 4.2m 贯通层（宽 2.8m，支持双人并排走）；
 * - Portals：每座非 Breached 登城马道自动建立 Layer 0 ↔ Layer 1 双向无瞬移坡道通道。
 */
export function createMultiLayerNavigator(mapV2) {
  const ground = createFootprintGridV2(mapV2);
  const minX = ground.minX;
  const maxX = ground.maxX;
  const minZ = ground.minZ;
  const maxZ = ground.maxZ;
  const cols = ground.cols;
  const rows = ground.rows;

  // Layer 1 城头可通行掩码（1 = 可走城头栈道, 0 = 不可走）
  const rampartWalkable = new Uint8Array(cols * rows);
  // 每个城头格记录所属墙体方向（0 = 东西向墙, 1 = 南北向墙, 2 = 箭塔交叉口）
  const rampartAxis = new Uint8Array(cols * rows);
  let stairPortals = [];
  let rampartSegments = [];
  let version = 0;

  const idxOf = (cx, cz) => cz * cols + cx;
  const inGrid = (cx, cz) => cx >= 0 && cx < cols && cz >= 0 && cz < rows;
  const worldToCell = (x, z) => [
    Math.floor((x - minX) / RAMPART_CELL_M),
    Math.floor((z - minZ) / RAMPART_CELL_M),
  ];
  const cellCenter = (cx, cz) => [
    minX + (cx + 0.5) * RAMPART_CELL_M,
    minZ + (cz + 0.5) * RAMPART_CELL_M,
  ];

  function stampRampartRect(cxWorld, czWorld, halfW, halfD, axisTag) {
    const [c0, r0] = worldToCell(cxWorld - halfW, czWorld - halfD);
    const [c1, r1] = worldToCell(cxWorld + halfW, czWorld + halfD);
    for (let cz = Math.max(0, r0); cz <= Math.min(rows - 1, r1); cz++) {
      for (let cx = Math.max(0, c0); cx <= Math.min(cols - 1, c1); cx++) {
        const [wx, wz] = cellCenter(cx, cz);
        if (Math.abs(wx - cxWorld) <= halfW + 0.15 && Math.abs(wz - czWorld) <= halfD + 0.15) {
          const i = idxOf(cx, cz);
          rampartWalkable[i] = 1;
          rampartAxis[i] = axisTag;
        }
      }
    }
  }

  function rebuildAll(nextMap) {
    ground.rebuildAll(nextMap);
    rampartWalkable.fill(0);
    rampartAxis.fill(0);
    stairPortals = [];
    rampartSegments = [];

    for (const w of nextMap?.walls ?? []) {
      if (w.condition === 'breached') continue;

      if (w.type === 'wall_stair') {
        const portal = computeStairPortal(w);
        stairPortals.push(portal);
        // 在顶部接桥处也打上可走标记，确保无缝汇入城墙中心线
        stampRampartRect(portal.top.x, portal.top.z, 1.5, 1.5, 2);
        continue;
      }

      const rot = (((w.rotationDeg ?? 0) % 180) + 180) % 180 === 90;
      const len = w.length ?? 10;
      if (w.type === 'watch_tower') {
        // 6×6m 箭塔在 4.2m 处四向贯通
        stampRampartRect(w.x, w.z, 2.2, 2.2, 2);
        rampartSegments.push({ id: w.id, type: w.type, x: w.x, z: w.z, rot, len: 6 });
      } else {
        // 城墙段与城门楼顶统一 2.8m 净宽栈道（±1.25m 留出栏墙安全余量），两端延展 1.0m 保证与相邻塔/门零缝衔接
        const halfAlong = len * 0.5 + 1.0;
        const halfAcross = TERRAIN_V2.WALL_WALKWAY_WIDTH * 0.5 - 0.15;
        const hw = rot ? halfAcross : halfAlong;
        const hd = rot ? halfAlong : halfAcross;
        stampRampartRect(w.x, w.z, hw, hd, rot ? 1 : 0);
        rampartSegments.push({ id: w.id, type: w.type, x: w.x, z: w.z, rot, len });
      }
    }
    version++;
  }

  function isRampartWalkable(x, z) {
    const [cx, cz] = worldToCell(x, z);
    if (!inGrid(cx, cz)) return false;
    return rampartWalkable[idxOf(cx, cz)] === 1;
  }

  function rampartAxisAt(x, z) {
    const [cx, cz] = worldToCell(x, z);
    if (!inGrid(cx, cz)) return 2;
    return rampartAxis[idxOf(cx, cz)];
  }

  /** 将城头坐标钳制在合法 2.8m 栈道内，防止多人避让时掉下城墙或穿进垛口。 */
  function clampToRampart(x, z, fallback) {
    if (isRampartWalkable(x, z)) return { x, z };
    // 尝试朝 fallback 拉回半步
    if (fallback) {
      const mx = (x + fallback.x) * 0.5;
      const mz = (z + fallback.z) * 0.5;
      if (isRampartWalkable(mx, mz)) return { x: mx, z: mz };
      return { x: fallback.x, z: fallback.z };
    }
    return { x, z };
  }

  /** 纯 Layer 1（城头栈道）A* 寻路。 */
  function findRampartPath(from, to, maxExpansions = 3500) {
    const sRaw = worldToCell(from.x, from.z);
    const gRaw = worldToCell(to.x, to.z);
    const findNear = (cx0, cz0) => {
      if (inGrid(cx0, cz0) && rampartWalkable[idxOf(cx0, cz0)]) return [cx0, cz0];
      for (let rad = 1; rad <= 5; rad++) {
        for (let dz = -rad; dz <= rad; dz++) {
          for (let dx = -rad; dx <= rad; dx++) {
            const nx = cx0 + dx;
            const nz = cz0 + dz;
            if (inGrid(nx, nz) && rampartWalkable[idxOf(nx, nz)]) return [nx, nz];
          }
        }
      }
      return null;
    };
    const start = findNear(sRaw[0], sRaw[1]);
    const goal = findNear(gRaw[0], gRaw[1]);
    if (!start || !goal) return null;

    const total = cols * rows;
    const gScore = new Float32Array(total);
    gScore.fill(Infinity);
    const parent = new Int32Array(total);
    parent.fill(-1);
    const closed = new Uint8Array(total);

    const startIdx = idxOf(start[0], start[1]);
    const goalIdx = idxOf(goal[0], goal[1]);
    gScore[startIdx] = 0;

    const open = [startIdx];
    const openF = [Math.hypot(goal[0] - start[0], goal[1] - start[1])];
    const push = (id, f) => {
      let i = open.length;
      open.push(id);
      openF.push(f);
      while (i > 0) {
        const p = (i - 1) >> 1;
        if (openF[p] <= openF[i]) break;
        [open[p], open[i]] = [open[i], open[p]];
        [openF[p], openF[i]] = [openF[i], openF[p]];
        i = p;
      }
    };
    const pop = () => {
      const top = open[0];
      const lid = open.pop();
      const lf = openF.pop();
      if (open.length > 0) {
        open[0] = lid;
        openF[0] = lf;
        let i = 0;
        const n = open.length;
        while (true) {
          let s = i;
          const l = (i << 1) + 1;
          const r = l + 1;
          if (l < n && openF[l] < openF[s]) s = l;
          if (r < n && openF[r] < openF[s]) s = r;
          if (s === i) break;
          [open[i], open[s]] = [open[s], open[i]];
          [openF[i], openF[s]] = [openF[s], openF[i]];
          i = s;
        }
      }
      return top;
    };

    const dirs = [[1, 0, 1], [-1, 0, 1], [0, 1, 1], [0, -1, 1], [1, 1, 1.414], [1, -1, 1.414], [-1, 1, 1.414], [-1, -1, 1.414]];
    let exp = 0;
    let ok = false;
    while (open.length > 0 && exp < maxExpansions) {
      const cur = pop();
      if (closed[cur]) continue;
      closed[cur] = 1;
      if (cur === goalIdx) { ok = true; break; }
      exp++;
      const cx = cur % cols;
      const cz = (cur - cx) / cols;
      for (const [dx, dz, step] of dirs) {
        const nx = cx + dx;
        const nz = cz + dz;
        if (!inGrid(nx, nz)) continue;
        const ni = idxOf(nx, nz);
        if (closed[ni] || !rampartWalkable[ni]) continue;
        if (dx !== 0 && dz !== 0 && (!rampartWalkable[idxOf(cx + dx, cz)] || !rampartWalkable[idxOf(cx, cz + dz)])) continue;
        const ng = gScore[cur] + step;
        if (ng < gScore[ni]) {
          gScore[ni] = ng;
          parent[ni] = cur;
          push(ni, ng + Math.hypot(goal[0] - nx, goal[1] - nz));
        }
      }
    }
    if (!ok) return null;

    const pts = [];
    let cur = goalIdx;
    while (cur !== -1) {
      const cx = cur % cols;
      const cz = (cur - cx) / cols;
      const [wx, wz] = cellCenter(cx, cz);
      pts.push({ x: wx, z: wz, y: terrainHeightAt(wx, wz) + TERRAIN_V2.RAMPART_Y, layer: 1 });
      cur = parent[cur];
    }
    pts.reverse();
    return pts;
  }

  /** 将登城马道展开为 6 个平滑递升/递降的 3D 航点（彻底消除瞬移，脚踩每级石阶）。 */
  function expandStairWaypoints(portal, ascending) {
    const pts = [];
    const segs = 6;
    const startPt = ascending ? portal.bottom : portal.top;
    const midA = ascending ? portal.rampStart : portal.rampEnd;
    const midB = ascending ? portal.rampEnd : portal.rampStart;
    const endPt = ascending ? portal.top : portal.bottom;

    pts.push({ x: startPt.x, z: startPt.z, y: ascending ? portal.bottomY : portal.topY, layer: ascending ? 0 : 1, onStair: true, stairId: portal.id });
    for (let i = 0; i <= segs; i++) {
      const t = i / segs;
      const x = midA.x + (midB.x - midA.x) * t;
      const z = midA.z + (midB.z - midA.z) * t;
      const elev = ascending ? t * TERRAIN_V2.RAMPART_Y : (1 - t) * TERRAIN_V2.RAMPART_Y;
      pts.push({ x, z, y: terrainHeightAt(x, z) + elev, layer: t >= 0.5 === ascending ? 1 : 0, onStair: true, stairId: portal.id });
    }
    pts.push({ x: endPt.x, z: endPt.z, y: ascending ? portal.topY : portal.bottomY, layer: ascending ? 1 : 0, onStair: false });
    return pts;
  }

  function pathLength(pts) {
    let sum = 0;
    for (let i = 1; i < pts.length; i++) {
      sum += Math.hypot(pts[i].x - pts[i - 1].x, pts[i].z - pts[i - 1].z, (pts[i].y ?? 0) - (pts[i - 1].y ?? 0));
    }
    return sum;
  }

  /**
   * 统一 3D 多层 A* 寻路：
   * - from: { x, z, layer?: 0|1 }
   * - to:   { x, z, layer?: 0|1 }
   * 支持：地面→地面、城头→城头（遇墙体豁口自动下马道绕行再上另一马道！）、地面→城头（自动找最近连通马道登城）、城头→地面。
   */
  function findPath3D(from, to) {
    const fromLayer = from.layer ?? (isRampartWalkable(from.x, from.z) ? 1 : 0);
    const toLayer = to.layer ?? (isRampartWalkable(to.x, to.z) ? 1 : 0);

    // 情况 1：同在地面（Layer 0）
    if (fromLayer === 0 && toLayer === 0) {
      const gPts = ground.findPath(from, to);
      if (!gPts) return null;
      return gPts.map((p) => ({ x: p.x, z: p.z, y: terrainHeightAt(p.x, p.z), layer: 0 }));
    }

    // 情况 2：同在城头（Layer 1）—— 先试直连城头栈道；若被豁口截断则自动下马道走地面再上另一马道！
    if (fromLayer === 1 && toLayer === 1) {
      const direct = findRampartPath(from, to);
      if (direct) return direct;
      let best = null;
      let bestLen = Infinity;
      for (const sDown of stairPortals) {
        const p1 = findRampartPath(from, sDown.top);
        if (!p1) continue;
        for (const sUp of stairPortals) {
          if (sUp.id === sDown.id) continue;
          const p3 = findRampartPath(sUp.top, to);
          if (!p3) continue;
          const p2 = ground.findPath(sDown.bottom, sUp.bottom);
          if (!p2) continue;
          const merged = [
            ...p1,
            ...expandStairWaypoints(sDown, false),
            ...p2.map((p) => ({ x: p.x, z: p.z, y: terrainHeightAt(p.x, p.z), layer: 0 })),
            ...expandStairWaypoints(sUp, true),
            ...p3,
          ];
          const l = pathLength(merged);
          if (l < bestLen) { bestLen = l; best = merged; }
        }
      }
      return best;
    }

    // 情况 3：地面 (0) → 城头 (1)
    if (fromLayer === 0 && toLayer === 1) {
      let best = null;
      let bestLen = Infinity;
      for (const stair of stairPortals) {
        const legGround = ground.findPath(from, stair.bottom);
        if (!legGround) continue;
        const legRampart = findRampartPath(stair.top, to);
        if (!legRampart) continue;
        const merged = [
          ...legGround.map((p) => ({ x: p.x, z: p.z, y: terrainHeightAt(p.x, p.z), layer: 0 })),
          ...expandStairWaypoints(stair, true),
          ...legRampart,
        ];
        const l = pathLength(merged);
        if (l < bestLen) { bestLen = l; best = merged; }
      }
      return best;
    }

    // 情况 4：城头 (1) → 地面 (0)
    let best = null;
    let bestLen = Infinity;
    for (const stair of stairPortals) {
      const legRampart = findRampartPath(from, stair.top);
      if (!legRampart) continue;
      const legGround = ground.findPath(stair.bottom, to);
      if (!legGround) continue;
      const merged = [
        ...legRampart,
        ...expandStairWaypoints(stair, false),
        ...legGround.map((p) => ({ x: p.x, z: p.z, y: terrainHeightAt(p.x, p.z), layer: 0 })),
      ];
      const l = pathLength(merged);
      if (l < bestLen) { bestLen = l; best = merged; }
    }
    return best;
  }

  /** 返回所有连通可巡逻的城头据点坐标（用于多兵城头巡逻编队）。 */
  function getRampartAnchorPoints() {
    const out = [];
    for (const seg of rampartSegments) {
      if (isRampartWalkable(seg.x, seg.z)) {
        out.push({ id: seg.id, type: seg.type, x: seg.x, z: seg.z, y: terrainHeightAt(seg.x, seg.z) + TERRAIN_V2.RAMPART_Y, layer: 1 });
      }
    }
    return out;
  }

  if (mapV2) rebuildAll(mapV2);

  return {
    ground,
    get version() { return version; },
    get stairPortals() { return stairPortals; },
    rebuildAll,
    isRampartWalkable,
    rampartAxisAt,
    clampToRampart,
    findRampartPath,
    findPath3D,
    getRampartAnchorPoints,
  };
}
