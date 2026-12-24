// 全城碰撞感知 A* 智能寻路与防穿模运动模块（纯逻辑，不碰 DOM，可直接单测）。
// 直接从世界占用栅格（occupancy）与可站地坪（floor）降采样建立 0.5m 导航网格：
// - 自动绕行闭合城墙（穿过城门洞）、建筑、喷泉、雕塑、讲台、街灯与树干，绝不走预设硬编码穿墙直线；
// - 八方向 A* 严格禁止对角切墙角，并做精确占用视线拉直（string-pulling），路线自然贴地且每点均 walkable；
// - 任何地块建造/升级/拆除后 rebuild() 即刻更新全城寻路图。
import { slide } from './controls.mjs';

const NAV_CELL = 0.5;
const DIRS = [
  [1, 0, 1], [-1, 0, 1], [0, 1, 1], [0, -1, 1],
  [1, 1, Math.SQRT2], [1, -1, Math.SQRT2], [-1, 1, Math.SQRT2], [-1, -1, Math.SQRT2],
];

class MinHeap {
  constructor() { this.items = []; }
  get size() { return this.items.length; }
  push(node, f) {
    const a = this.items;
    a.push([f, node]);
    let i = a.length - 1;
    while (i > 0) {
      const p = (i - 1) >> 1;
      if (a[p][0] <= a[i][0]) break;
      const tmp = a[p]; a[p] = a[i]; a[i] = tmp;
      i = p;
    }
  }
  pop() {
    const a = this.items;
    const top = a[0][1];
    const last = a.pop();
    if (a.length > 0) {
      a[0] = last;
      let i = 0;
      const n = a.length;
      for (;;) {
        const l = i * 2 + 1;
        const r = l + 1;
        let s = i;
        if (l < n && a[l][0] < a[s][0]) s = l;
        if (r < n && a[r][0] < a[s][0]) s = r;
        if (s === i) break;
        const tmp = a[i]; a[i] = a[s]; a[s] = tmp;
        i = s;
      }
    }
    return top;
  }
}

export function createNavigator({ occupancy, floor, bounds, navCell = NAV_CELL }) {
  const x0 = Math.floor(bounds.minX / navCell) * navCell;
  const z0 = Math.floor(bounds.minZ / navCell) * navCell;
  const cols = Math.max(4, Math.ceil((bounds.maxX - x0) / navCell));
  const rows = Math.max(4, Math.ceil((bounds.maxZ - z0) / navCell));
  const blocked = new Uint8Array(cols * rows);
  const pathCache = new Map();
  let version = 0;

  // 复用 A* 搜索缓冲区，避免高频寻路产生 GC 抖动
  const gScore = new Float32Array(cols * rows);
  const cameFrom = new Int32Array(cols * rows);
  const stamp = new Int32Array(cols * rows);
  const closed = new Int32Array(cols * rows);
  let searchSeq = 0;

  const walkable = (p) => !!floor(p) && !occupancy.blocked(p.x, p.z);
  const cellCenterX = (i) => x0 + (i + 0.5) * navCell;
  const cellCenterZ = (j) => z0 + (j + 0.5) * navCell;
  const toI = (x) => Math.max(0, Math.min(cols - 1, Math.floor((x - x0) / navCell)));
  const toJ = (z) => Math.max(0, Math.min(rows - 1, Math.floor((z - z0) / navCell)));

  function rebuild() {
    const off = navCell * 0.42;
    for (let j = 0; j < rows; j++) {
      const cz = cellCenterZ(j);
      for (let i = 0; i < cols; i++) {
        const cx = cellCenterX(i);
        const ok = floor({ x: cx, z: cz })
          && !occupancy.blocked(cx, cz)
          && !occupancy.blocked(cx - off, cz - off)
          && !occupancy.blocked(cx + off, cz - off)
          && !occupancy.blocked(cx - off, cz + off)
          && !occupancy.blocked(cx + off, cz + off);
        blocked[j * cols + i] = ok ? 0 : 1;
      }
    }
    pathCache.clear();
    version++;
  }

  function hasLineOfSight(a, b, step = 0.08, pad = 0.06) {
    const dx = b.x - a.x;
    const dz = b.z - a.z;
    const dist = Math.hypot(dx, dz);
    if (dist <= 0.02) return walkable(b);
    const n = Math.max(2, Math.ceil(dist / step));
    const px = (-dz / dist) * pad;
    const pz = (dx / dist) * pad;
    for (let k = 0; k <= n; k++) {
      const u = k / n;
      const x = a.x + dx * u;
      const z = a.z + dz * u;
      if (!walkable({ x, z })) return false;
      if (pad > 0 && k > 0 && k < n) {
        if (!walkable({ x: x + px, z: z + pz }) || !walkable({ x: x - px, z: z - pz })) return false;
      }
    }
    return true;
  }

  function nearestPassableCell(x, z, maxRadius = 18) {
    const si = toI(x);
    const sj = toJ(z);
    if (!blocked[sj * cols + si]) return { i: si, j: sj };
    let best = null;
    let bestD2 = Infinity;
    for (let r = 1; r <= maxRadius; r++) {
      for (let dj = -r; dj <= r; dj++) {
        for (let di = -r; di <= r; di++) {
          if (Math.abs(di) !== r && Math.abs(dj) !== r) continue;
          const ni = si + di;
          const nj = sj + dj;
          if (ni < 0 || ni >= cols || nj < 0 || nj >= rows) continue;
          if (blocked[nj * cols + ni]) continue;
          const cx = cellCenterX(ni);
          const cz = cellCenterZ(nj);
          const d2 = (cx - x) * (cx - x) + (cz - z) * (cz - z);
          if (d2 < bestD2) {
            bestD2 = d2;
            best = { i: ni, j: nj };
          }
        }
      }
      if (best) return best;
    }
    return null;
  }

  function nearestWalkable(p, maxRadius = 6) {
    if (walkable(p)) return { x: p.x, z: p.z };
    const cell = nearestPassableCell(p.x, p.z, Math.ceil(maxRadius / navCell));
    return cell ? { x: cellCenterX(cell.i), z: cellCenterZ(cell.j) } : { x: p.x, z: p.z };
  }

  function smoothPath(raw) {
    if (raw.length <= 2) return raw;
    const out = [raw[0]];
    let anchor = 0;
    while (anchor < raw.length - 1) {
      let best = anchor + 1;
      for (let probe = raw.length - 1; probe > anchor + 1; probe--) {
        if (hasLineOfSight(raw[anchor], raw[probe], 0.08)) {
          best = probe;
          break;
        }
      }
      out.push(raw[best]);
      anchor = best;
    }
    return out;
  }

  function connectEndpoint(endPt, gridPt, isStart) {
    if (!walkable(endPt)) return [];
    if (hasLineOfSight(endPt, gridPt, 0.08)) return [endPt];
    const elbows = [
      { x: endPt.x, z: gridPt.z },
      { x: gridPt.x, z: endPt.z },
    ];
    for (const e of elbows) {
      if (walkable(e) && hasLineOfSight(endPt, e, 0.08) && hasLineOfSight(e, gridPt, 0.08)) {
        return isStart ? [endPt, e] : [e, endPt];
      }
    }
    return [];
  }

  function findPath(from, to, { maxNodes = 45000 } = {}) {
    if (!from || !to) return [];
    const a = { x: from.x, z: from.z };
    const b = { x: to.x, z: to.z };
    if (Math.hypot(b.x - a.x, b.z - a.z) < 0.15) return [b];
    if (walkable(a) && walkable(b) && hasLineOfSight(a, b, 0.08)) return [a, b];

    const cacheKey = `${Math.round(a.x * 2)},${Math.round(a.z * 2)}>${Math.round(b.x * 2)},${Math.round(b.z * 2)}`;
    const cached = pathCache.get(cacheKey);
    if (cached) {
      const copy = cached.map((p) => ({ x: p.x, z: p.z }));
      let startOk = !walkable(a) || Math.hypot(copy[0].x - a.x, copy[0].z - a.z) < 1e-4;
      if (!startOk) {
        if (copy.length > 1 && hasLineOfSight(a, copy[1], 0.08)) { copy[0] = a; startOk = true; }
        else if (hasLineOfSight(a, copy[0], 0.08)) { copy.unshift(a); startOk = true; }
      }
      let endOk = !walkable(b) || Math.hypot(copy[copy.length - 1].x - b.x, copy[copy.length - 1].z - b.z) < 1e-4;
      if (!endOk) {
        if (copy.length > 1 && hasLineOfSight(copy[copy.length - 2], b, 0.08)) { copy[copy.length - 1] = b; endOk = true; }
        else if (hasLineOfSight(copy[copy.length - 1], b, 0.08)) { copy.push(b); endOk = true; }
      }
      if (startOk && endOk) return copy;
    }

    const startCell = nearestPassableCell(a.x, a.z, 16);
    const goalCell = nearestPassableCell(b.x, b.z, 16);
    if (!startCell || !goalCell) return [a, b];

    const startIdx = startCell.j * cols + startCell.i;
    const goalIdx = goalCell.j * cols + goalCell.i;
    if (startIdx === goalIdx) {
      const mid = { x: cellCenterX(startCell.i), z: cellCenterZ(startCell.j) };
      return [walkable(a) ? a : mid, walkable(b) ? b : mid];
    }

    searchSeq++;
    if (searchSeq >= 2_000_000_000) {
      stamp.fill(0);
      closed.fill(0);
      searchSeq = 1;
    }

    const seq = searchSeq;
    const heap = new MinHeap();
    stamp[startIdx] = seq;
    gScore[startIdx] = 0;
    cameFrom[startIdx] = -1;
    const h = (i, j) => {
      const dx = Math.abs(i - goalCell.i);
      const dz = Math.abs(j - goalCell.j);
      return ((dx + dz) + (Math.SQRT2 - 2) * Math.min(dx, dz)) * 1.005;
    };
    heap.push(startIdx, h(startCell.i, startCell.j));

    let found = false;
    let expanded = 0;
    let closestIdx = startIdx;
    let closestH = h(startCell.i, startCell.j);

    while (heap.size > 0 && expanded < maxNodes) {
      const cur = heap.pop();
      if (closed[cur] === seq) continue;
      closed[cur] = seq;
      expanded++;

      if (cur === goalIdx) { found = true; break; }
      const ci = cur % cols;
      const cj = (cur - ci) / cols;
      const curH = h(ci, cj);
      if (curH < closestH) { closestH = curH; closestIdx = cur; }
      const curG = gScore[cur];

      for (const [di, dj, cost] of DIRS) {
        const ni = ci + di;
        const nj = cj + dj;
        if (ni < 0 || ni >= cols || nj < 0 || nj >= rows) continue;
        const nIdx = nj * cols + ni;
        if (blocked[nIdx] || closed[nIdx] === seq) continue;
        // 严格防对角切角：斜走必须保证相邻两个正交格均畅通，绝不擦穿墙角
        if (di !== 0 && dj !== 0) {
          if (blocked[cj * cols + ni] || blocked[nj * cols + ci]) continue;
        }
        const tentG = curG + cost;
        if (stamp[nIdx] !== seq || tentG < gScore[nIdx]) {
          stamp[nIdx] = seq;
          gScore[nIdx] = tentG;
          cameFrom[nIdx] = cur;
          heap.push(nIdx, tentG + h(ni, nj));
        }
      }
    }

    const endIdx = found ? goalIdx : closestIdx;
    const raw = [];
    let cur = endIdx;
    while (cur !== -1) {
      const ci = cur % cols;
      const cj = (cur - ci) / cols;
      raw.push({ x: cellCenterX(ci), z: cellCenterZ(cj) });
      cur = cameFrom[cur];
    }
    raw.reverse();

    if (raw.length > 0) {
      const head = connectEndpoint(a, raw[0], true);
      if (head.length > 0) raw.unshift(...head);
      if (found) {
        const tail = connectEndpoint(b, raw[raw.length - 1], false);
        if (tail.length > 0) raw.push(...tail);
      }
    } else {
      raw.push(a);
    }

    const smoothed = smoothPath(raw);
    if (found) {
      if (pathCache.size >= 512) pathCache.clear();
      pathCache.set(cacheKey, smoothed.map((p) => ({ x: p.x, z: p.z })));
    }
    return smoothed;
  }

  /** 带真实碰撞防护的单步移动：绝不穿墙、绝不穿建筑或实体物件。 */
  function moveWithCollision(pos, targetX, targetZ, speed, dt) {
    const dx = targetX - pos.x;
    const dz = targetZ - pos.z;
    const d = Math.hypot(dx, dz);
    if (d <= 0.04) return { x: pos.x, z: pos.z, moved: 0, remaining: d };
    const stepLen = Math.min(d, speed * dt);
    const next = slide(pos, { x: (dx / d) * stepLen, z: (dz / d) * stepLen }, walkable);
    const moved = Math.hypot(next.x - pos.x, next.z - pos.z);
    return { x: next.x, z: next.z, moved, remaining: Math.hypot(targetX - next.x, targetZ - next.z) };
  }

  rebuild();
  return {
    rebuild,
    walkable,
    hasLineOfSight,
    nearestWalkable,
    findPath,
    moveWithCollision,
    get version() { return version; },
    get cellSize() { return navCell; },
  };
}
