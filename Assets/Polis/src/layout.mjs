// 独立古希腊城邦的空间布局（纯逻辑，完全脱离工作区与跨岛海图）。
// 单位是米。格子 (x, z) 的中心在 (x·BLOCK, z·BLOCK)；街道在相邻地块之间（半格处）。z 向南增大，南边是爱琴海。
// 公共建筑固定环绕广场：(0,0) 广场、(-1,0) 图书馆、(1,0) 锻炉、(0,1) 港口、(-1,1) 市集、(0,-2) 卫城神庙。
// 16 块可规划城邦地块分布于内圈与东西两翼（x ∈ [-3..3], z ∈ [-2..1]），北侧为城防城墙、箭塔、牧场与农田。

export const BLOCK = 18;           // 一个街区：约 12.5 米的地块 + 5.5 米的街道
export const STREET = 5.5;
export const PLOT = BLOCK - STREET;
export const SPEED = 3.2;
export const ATHENA_STRIDE = 1.6;
export const PLAYER_SPEED = 6.2;

/** 码头石岸的外沿离码头大街中线多远（world.mjs 在这里砌岸；再往南是海）。 */
export const SHORE_OFFSET = STREET / 2 + 0.2;
export const MAP_MARGIN = 12;
export const OUTER_BELT = BLOCK + 18;
export const SEA_REACH = 56;
export const COUNTRY = 7.75;
export const COUNTRY_FIELDS = 3;

/** 港口的栈桥：码头正南、宽 3.2 米、伸出 14 米。 */
export const PIER = Object.freeze({ halfWidth: 1.55, length: 14 });
const WALL_MARGIN = 0.6;
const SOLID_PUBLIC = new Set(['temple', 'library', 'forge', 'market']);

/** 独立城邦默认公共地标网格坐标。 */
export const DEFAULT_PUBLIC_SITES = Object.freeze({
  agora: { x: 0, z: 0 },
  library: { x: -1, z: 0 },
  forge: { x: 1, z: 0 },
  harbor: { x: 0, z: 1 },
  market: { x: -1, z: 1 },
  temple: { x: 0, z: -2 },
});

export function facingFor() {
  return [0, 1];
}

export function yawFor([dx, dz]) {
  return Math.atan2(dx, dz);
}

/** 将独立世界数据包（world.plots）或传统夹具规范化为统一地块表。 */
export function normalizeCityPlots(doc) {
  if (Array.isArray(doc?.plots)) {
    return doc.plots.map((p) => {
      const isUpgrade = p.condition === 'underconstruction' && p.kind && (p.level ?? 0) >= 1;
      return {
        key: p.id,
        id: p.id,
        baseKind: p.kind ?? null,
        kind: p.condition === 'ruin'
          ? 'ruin'
          : p.condition === 'empty'
            ? 'empty'
            : p.condition === 'underconstruction'
              ? (isUpgrade ? 'upgrading' : 'underconstruction')
              : (p.kind ?? 'house'),
        targetKind: p.targetKind ?? p.kind ?? null,
        condition: p.condition ?? 'healthy',
        state: p.condition === 'damaged' ? 'damaged' : p.condition === 'underconstruction' ? (isUpgrade ? 'upgrading' : 'underconstruction') : p.condition === 'ruin' ? 'ruin' : 'bustling',
        level: p.level ?? 1,
        sizeClass: Math.max(1, Math.min(4, (p.level ?? 1) + 1)),
        progress: p.progress ?? 100,
        health: p.health ?? 100,
        label: p.name ?? p.id,
        plot: { x: p.x, z: p.z },
      };
    });
  }
  return (doc?.buildings ?? []).map((b) => ({
    ...b,
    id: b.key,
    condition: b.state === 'ruin' ? 'ruin' : 'healthy',
    level: b.level ?? Math.max(1, Math.min(3, b.sizeClass ?? 1)),
    progress: 100,
    health: 100,
  }));
}

export function createLayout(doc = {}) {
  const seaZ = doc.seaStartsAtZ ?? 2;
  const plots = new Map();
  let ring = 2;
  const normalized = normalizeCityPlots(doc);
  for (const b of normalized) {
    plots.set(`b:${b.key}`, place(b.plot.x, b.plot.z, facingFor(b.plot.x, b.plot.z), b));
    ring = Math.max(ring, Math.abs(b.plot.x), Math.abs(b.plot.z));
  }
  for (const v of doc.vacant ?? []) ring = Math.max(ring, Math.abs(v.plot.x), Math.abs(v.plot.z));

  const publicSites = { ...DEFAULT_PUBLIC_SITES, ...(doc.publicSites ?? {}) };
  for (const [name, plot] of Object.entries(publicSites)) {
    if (!plot || plot.z >= seaZ) continue;
    plots.set(name, place(plot.x, plot.z, facingFor(plot.x, plot.z), null));
  }

  // 街道网格的范围与闭合环城城墙几何（除南侧沿海码头外，西、北、东三面全闭合围城，北/西/东三处均设可开关城门）
  const iMin = -ring - 1, iMax = ring;
  const jMin = -ring - 1, jMax = seaZ - 1;
  const quayZ = (jMax + 0.5) * BLOCK;
  const shoreZ = quayZ + SHORE_OFFSET;
  const northWallZ = (jMin + 0.5) * BLOCK - 4.2;
  const wallMinX = (iMin + 0.5) * BLOCK - STREET / 2 - 1.4;
  const wallMaxX = (iMax + 0.5) * BLOCK + STREET / 2 + 1.4;
  const northRampartZ = northWallZ;
  const gateX = 0.5 * BLOCK;
  const sideGateZ = -0.5 * BLOCK; // 与城内主要东西大街（z = -9）正对，出西门直通城西成片农田与牧场
  const gate = { x: gateX, z: northWallZ };
  const gates = [
    { id: 'north', x: gateX, z: northWallZ, yaw: 0, axis: 'x', label: '城门' },
    { id: 'west', x: wallMinX, z: sideGateZ, yaw: Math.PI / 2, axis: 'z', label: '西城门' },
    { id: 'east', x: wallMaxX, z: sideGateZ, yaw: -Math.PI / 2, axis: 'z', label: '东城门' },
  ];
  const wallPerimeter = {
    minX: wallMinX,
    maxX: wallMaxX,
    northZ: northWallZ,
    southZ: shoreZ + 0.6,
    gateX,
    westGateZ: sideGateZ,
    eastGateZ: sideGateZ,
    gateHalfWidth: 2.0,
  };
  const wallTowers = [
    { id: 'wall_west', x: -16, z: northWallZ, yaw: 0 },
    { id: 'wall_east', x: 26, z: northWallZ, yaw: 0 },
  ];
  const cornerTowers = [
    { id: 'corner_nw', x: wallMinX, z: northWallZ, yaw: 0 },
    { id: 'corner_ne', x: wallMaxX, z: northWallZ, yaw: 0 },
    { id: 'wall_west_mid', x: wallMinX, z: 9, yaw: Math.PI / 2 },
    { id: 'wall_east_mid', x: wallMaxX, z: 9, yaw: -Math.PI / 2 },
    { id: 'corner_sw', x: wallMinX, z: shoreZ - 0.5, yaw: Math.PI / 2 },
    { id: 'corner_se', x: wallMaxX, z: shoreZ - 0.5, yaw: -Math.PI / 2 },
  ];
  // 城墙顶部巡逻道路线段（供城墙卫兵沿北/西/东三面城墙走道巡逻，并可经箭塔底部门上下城楼）
  const rampartRoutes = [
    {
      id: 'rampart_north_west',
      towerId: 'wall_west',
      y: 3.76,
      points: [
        { x: wallMinX + 2.6, z: northWallZ + 0.08 },
        { x: -16, z: northWallZ + 0.08 },
        { x: gateX - 4.6, z: northWallZ + 0.08 },
      ],
    },
    {
      id: 'rampart_north_east',
      towerId: 'wall_east',
      y: 3.76,
      points: [
        { x: gateX + 4.6, z: northWallZ + 0.08 },
        { x: 26, z: northWallZ + 0.08 },
        { x: wallMaxX - 2.6, z: northWallZ + 0.08 },
      ],
    },
    {
      id: 'rampart_west',
      towerId: 'wall_west_mid',
      y: 3.76,
      points: [
        { x: wallMinX + 0.08, z: northWallZ + 3.0 },
        { x: wallMinX + 0.08, z: sideGateZ - 4.5 },
        { x: wallMinX + 0.08, z: sideGateZ + 4.5 },
        { x: wallMinX + 0.08, z: 9 },
        { x: wallMinX + 0.08, z: shoreZ - 3.2 },
      ],
    },
    {
      id: 'rampart_east',
      towerId: 'wall_east_mid',
      y: 3.76,
      points: [
        { x: wallMaxX - 0.08, z: northWallZ + 3.0 },
        { x: wallMaxX - 0.08, z: sideGateZ - 4.5 },
        { x: wallMaxX - 0.08, z: sideGateZ + 4.5 },
        { x: wallMaxX - 0.08, z: 9 },
        { x: wallMaxX - 0.08, z: shoreZ - 3.2 },
      ],
    },
  ];

  // 城北主农田、牧场（保持原有 layout.country 结构兼容农夫/牧人日程）
  const countryZ = -ring - 1;
  const countryCenterZ = northWallZ - PLOT / 2 - 4.2;
  const country = [];
  for (let x = -ring; x <= ring && country.length < 1 + COUNTRY_FIELDS; x++) {
    if (Math.abs(x * BLOCK - gateX) < 12) continue;
    const site = place(x, countryZ, [0, 1], null);
    site.cz = countryCenterZ;
    site.country = country.length === 0 ? 'pasture' : 'field';
    site.stand = { x: site.cx, z: site.cz + PLOT / 2 - 1.2 };
    if (site.country === 'pasture') plots.set('pasture', site);
    else { site.field = country.length - 1; plots.set(`fields:${site.field}`, site); }
    country.push(site);
  }

  // 扩展外圈城郊：北门外与西门外连续成片的作物耕地、额外畜牧场，以及零星务农/畜牧配套建筑（农舍、谷仓、牧人石屋）
  const outerFields = [
    // 北城门外西侧连续第二排耕地（紧接第一排农田，形成连片麦田与葡萄园）
    { cx: -36, cz: countryCenterZ - 12.4, crop: 'wheat' },
    { cx: -23.5, cz: countryCenterZ - 12.4, crop: 'vines' },
    { cx: -11, cz: countryCenterZ - 12.4, crop: 'greens' },
    { cx: -4.8, cz: countryCenterZ, crop: 'wheat' },
    // 西城门外（z = -9 乡道南北两侧）连续成片耕地
    { cx: wallMinX - 11.4, cz: sideGateZ - 10.6, crop: 'wheat' },
    { cx: wallMinX - 11.4, cz: sideGateZ - 23.0, crop: 'vines' },
    { cx: wallMinX - 11.4, cz: sideGateZ + 10.6, crop: 'greens' },
    { cx: wallMinX - 11.4, cz: sideGateZ + 23.0, crop: 'wheat' },
    { cx: wallMinX - 23.8, cz: sideGateZ - 10.6, crop: 'greens' },
    { cx: wallMinX - 23.8, cz: sideGateZ + 10.6, crop: 'vines' },
  ];
  const outerPastures = [
    { cx: wallMinX - 23.8, cz: sideGateZ - 23.4 },
    { cx: wallMinX - 23.8, cz: sideGateZ + 23.4 },
  ];
  const farmBuildings = [
    // 北城郊农牧配套建筑（农舍、谷仓、牧人石屋）
    { kind: 'farmhouse', x: -3.5, z: countryCenterZ - 19.6, yaw: 0.08, label: '北郊农舍' },
    { kind: 'barn', x: -17.5, z: countryCenterZ - 20.2, yaw: -0.1, label: '城北谷仓' },
    { kind: 'shepherdHut', x: -46.5, z: countryCenterZ - 8.5, yaw: 0.45, label: '北牧场草屋' },
    // 西城郊农牧配套建筑（沿西门乡道与牧场零星分布）
    { kind: 'farmhouse', x: wallMinX - 17.6, z: sideGateZ - 3.6, yaw: Math.PI / 2, label: '西郊农舍' },
    { kind: 'barn', x: wallMinX - 14.5, z: sideGateZ - 33.8, yaw: 0.15, label: '西田农具棚' },
    { kind: 'shepherdHut', x: wallMinX - 15.2, z: sideGateZ + 33.2, yaw: -Math.PI / 3, label: '西牧场石屋' },
  ];

  // 城邦监牢设在北城门外东翼防务带（完全脱离居民区，且与闭合城墙、农田均无重叠）
  const prisonPoint = { x: Math.max(22, Math.min(wallMaxX - 11, 28)), z: countryCenterZ - 0.6 };
  const harborPoint = { x: 0, z: quayZ + 11 };
  const lighthousePoint = { x: -16, z: quayZ + 10.5 };
  const lighthouseCauseway = {
    x: lighthousePoint.x,
    halfWidth: 1.45,
    minZ: shoreZ - 0.5,
    maxZ: lighthousePoint.z - 2.6,
    y: 0.1,
  };
  const merchantShipPoint = { x: -4.8, z: quayZ + 9.2 };

  function place(x, z, facing, building) {
    const cx = x * BLOCK, cz = z * BLOCK;
    const reach = PLOT / 2 + 0.8;
    return { x, z, cx, cz, facing, yaw: yawFor(facing), building, stand: { x: cx + facing[0] * reach, z: cz + facing[1] * reach } };
  }

  const wanderSpots = [];
  for (let k = 0; k < 6; k++) {
    const a = (k / 6) * Math.PI * 2 + 0.4;
    wanderSpots.push({ x: Math.cos(a) * 2.6, z: Math.sin(a) * 2.6 });
  }

  function sitePoint(site) {
    if (site === 'agora') return { x: 0, z: 0 };
    if (site === 'harbor') return { ...harborPoint };
    if (site === 'gate' || site === 'gate_north') return { ...gate };
    if (site === 'gate_west') return { x: wallMinX, z: sideGateZ };
    if (site === 'gate_east') return { x: wallMaxX, z: sideGateZ };
    if (site === 'prison') return { x: prisonPoint.x + 1.4, z: prisonPoint.z + 4.8 };
    if (site === 'wall_west') return { x: wallTowers[0].x, z: wallTowers[0].z };
    if (site === 'wall_east') return { x: wallTowers[1].x, z: wallTowers[1].z };
    if (site.startsWith('agora:')) return { ...wanderSpots[Number(site.slice(6)) % wanderSpots.length] };
    if (site === 'fields') return plots.has('fields:0') ? { ...plots.get('fields:0').stand } : { x: 0, z: northWallZ };
    if (site.startsWith('pt:')) {
      const [x, z] = site.slice(3).split(',').map(Number);
      return { x, z };
    }
    const plot = plots.get(site);
    if (!plot) {
      // 按建筑类型寻找最近的一座（供 AI NPC 自主规划去往 tavern / odeon / barracks / clinic / shrine 等）
      for (const [, p] of plots) {
        if (p.building?.kind === site && p.building?.condition !== 'ruin' && p.building?.condition !== 'empty') return { ...p.stand };
      }
      return { x: 0, z: 0 };
    }
    return { ...plot.stand };
  }

  function hasSite(site) {
    if (site === 'agora' || site === 'harbor' || site === 'gate' || site === 'gate_north' || site === 'gate_west' || site === 'gate_east' || site === 'prison' || site === 'wall_west' || site === 'wall_east') return true;
    if (site.startsWith('agora:') || site.startsWith('pt:')) return true;
    if (site === 'fields') return plots.has('fields:0');
    if (plots.has(site)) return true;
    for (const [, p] of plots) if (p.building?.kind === site) return true;
    return false;
  }

  // —— 街道图 ——
  const nodeKey = (i, j) => `${i},${j}`;
  const X = (i) => (i + 0.5) * BLOCK;
  const Z = (j) => (j + 0.5) * BLOCK;

  function baseGraph() {
    const g = new Map();
    const add = (a, b, pa, pb) => {
      const d = Math.hypot(pa.x - pb.x, pa.z - pb.z);
      if (!g.has(a)) g.set(a, { p: pa, edges: [] });
      if (!g.has(b)) g.set(b, { p: pb, edges: [] });
      g.get(a).edges.push([b, d]);
      g.get(b).edges.push([a, d]);
    };
    for (let i = iMin; i <= iMax; i++) {
      for (let j = jMin; j <= jMax; j++) {
        if (i < iMax) add(nodeKey(i, j), nodeKey(i + 1, j), { x: X(i), z: Z(j) }, { x: X(i + 1), z: Z(j) });
        if (j < jMax) add(nodeKey(i, j), nodeKey(i, j + 1), { x: X(i), z: Z(j) }, { x: X(i), z: Z(j + 1) });
      }
    }
    return g;
  }
  const graph = baseGraph();

  function attach(p) {
    const fi = Math.min(Math.max(p.x / BLOCK - 0.5, iMin), iMax);
    const fj = Math.min(Math.max(p.z / BLOCK - 0.5, jMin), jMax);
    const ci = Math.round(fi), cj = Math.round(fj);
    const hx = Math.min(Math.max(p.x, X(iMin)), X(iMax));
    const h = { x: hx, z: Z(cj) };
    const v = { x: X(ci), z: Math.min(Math.max(p.z, Z(jMin)), Z(jMax)) };
    const dh = Math.hypot(p.x - h.x, p.z - h.z), dv = Math.hypot(p.x - v.x, p.z - v.z);
    if (dh <= dv) {
      const i0 = Math.min(Math.floor(hx / BLOCK - 0.5), iMax - 1);
      return { point: h, ends: [nodeKey(i0, cj), nodeKey(i0 + 1, cj)] };
    }
    const j0 = Math.min(Math.floor(v.z / BLOCK - 0.5), jMax - 1);
    return { point: v, ends: [nodeKey(ci, j0), nodeKey(ci, j0 + 1)] };
  }

  function entries(site, p) {
    if (site === 'agora' || site.startsWith('agora:')) {
      return [[-1, -1], [0, -1], [-1, 0], [0, 0]].map(([i, j]) => ({ via: [], node: nodeKey(i, j) }));
    }
    if (site === 'harbor') {
      const a = attach({ x: 0, z: quayZ });
      return a.ends.map((node) => ({ via: [a.point], node }));
    }
    if (site === 'gate') {
      const top = { x: X(0), z: Z(jMin) };
      return [{ via: [top], node: nodeKey(0, jMin) }];
    }
    const a = attach(p);
    return a.ends.map((node) => ({ via: [a.point], node }));
  }

  let navigator = null;

  function route(from, to) {
    if (from === 'fields') from = 'fields:0';
    if (to === 'fields') to = 'fields:0';
    const a = sitePoint(from), b = sitePoint(to);
    if (from === to) return [a];
    if (navigator) {
      const smart = navigator.findPath(a, b);
      if (smart && smart.length >= 2) return dedupe(smart);
    }
    const nearAgora = (s) => s === 'agora' || s.startsWith('agora:');
    if (nearAgora(from) && nearAgora(to)) return [a, b];
    const starts = entries(from, a);
    const goals = entries(to, b);
    const dist = new Map(), prev = new Map(), done = new Set();
    const pq = [];
    for (const s of starts) {
      const pts = [a, ...s.via, graph.get(s.node).p];
      const d = polyLength(pts);
      if (!dist.has(s.node) || d < dist.get(s.node)) {
        dist.set(s.node, d);
        prev.set(s.node, { start: pts });
        pq.push([d, s.node]);
      }
    }
    const goalTail = new Map(goals.map((g) => [g.node, [graph.get(g.node).p, ...g.via.slice().reverse(), b]]));
    let best = null;
    while (pq.length) {
      pq.sort((x, y) => x[0] - y[0]);
      const [d, n] = pq.shift();
      if (done.has(n)) continue;
      done.add(n);
      if (goalTail.has(n)) {
        const total = d + polyLength(goalTail.get(n));
        if (!best || total < best.total) best = { total, node: n };
      }
      for (const [m, w] of graph.get(n).edges) {
        const nd = d + w;
        if (!dist.has(m) || nd < dist.get(m)) {
          dist.set(m, nd);
          prev.set(m, { from: n });
          pq.push([nd, m]);
        }
      }
    }
    if (!best) return [a, b];
    const chain = [];
    let n = best.node;
    for (;;) {
      chain.push(graph.get(n).p);
      const pr = prev.get(n);
      if (pr.start) { chain.push(...pr.start.slice(0, -1).reverse()); break; }
      n = pr.from;
    }
    chain.reverse();
    const tail = goalTail.get(best.node).slice(1);
    return dedupe([...chain, ...tail]);
  }

  function travelMs(from, to, speed = SPEED) {
    return (polyLength(route(from, to)) / speed) * 1000;
  }

  // 向西、北、东三面再扩大整整一圈外围郊野带（供城外成片农田、牧场、农牧建筑与边缘茂密树林使用）
  const walkBounds = {
    minX: wallMinX - OUTER_BELT,
    maxX: wallMaxX + OUTER_BELT,
    minZ: northWallZ - OUTER_BELT,
  };

  function floor(p) {
    if (!p || !Number.isFinite(p.x) || !Number.isFinite(p.z)) return false;
    if (p.x < walkBounds.minX || p.x > walkBounds.maxX || p.z < walkBounds.minZ) return false;
    if (p.z <= shoreZ) return true;
    // 港口栈桥
    if (Math.abs(p.x - harborPoint.x) <= PIER.halfWidth && p.z <= quayZ + PIER.length) return true;
    // 灯塔连陆石引桥与灯塔礁石平台外环
    if (Math.abs(p.x - lighthouseCauseway.x) <= lighthouseCauseway.halfWidth && p.z <= lighthouseCauseway.maxZ + 0.6) return true;
    if (Math.hypot(p.x - lighthousePoint.x, p.z - lighthousePoint.z) <= 3.55) return true;
    return false;
  }

  function plotObstacles(p) {
    for (const [key, plot] of plots) {
      const lx = p.x - plot.cx, lz = p.z - plot.cz;
      if (Math.abs(lx) > PLOT / 2 || Math.abs(lz) > PLOT / 2) continue;
      if (key.startsWith('b:') && plot.building?.condition === 'empty') continue;
      const solid = key.startsWith('b:') || SOLID_PUBLIC.has(key);
      if (solid && Math.abs(lx) < PLOT / 2 - WALL_MARGIN && Math.abs(lz) < PLOT / 2 - WALL_MARGIN) return true;
    }
    return false;
  }
  let obstacles = plotObstacles;

  function walkable(p) {
    return floor(p) && !obstacles(p);
  }

  function setObstacles(fn) {
    obstacles = typeof fn === 'function' ? fn : plotObstacles;
  }

  function setNavigator(nav) {
    navigator = nav ?? null;
  }

  function addBuildingPlot(b) {
    if (Math.abs(b.plot.x) > ring || Math.abs(b.plot.z) > ring || b.plot.z >= seaZ) return false;
    plots.set(`b:${b.key}`, place(b.plot.x, b.plot.z, facingFor(b.plot.x, b.plot.z), b));
    return true;
  }

  return {
    plots, ring, gate, gates, northWallZ, northRampartZ, wallPerimeter, wallTowers, cornerTowers, rampartRoutes,
    prisonPoint, harborPoint, lighthousePoint, lighthouseCauseway, merchantShipPoint,
    quayZ, seaZ, shoreZ, wanderSpots, country, outerFields, outerPastures, farmBuildings,
    quayRange: { minX: X(iMin), maxX: X(iMax) },
    mapRect: {
      minX: walkBounds.minX - MAP_MARGIN, maxX: walkBounds.maxX + MAP_MARGIN,
      minZ: walkBounds.minZ - MAP_MARGIN, maxZ: quayZ + SEA_REACH,
    },
    bounds: { minX: X(iMin) - BLOCK / 2, maxX: X(iMax) + BLOCK / 2, minZ: Z(jMin) - BLOCK / 2, maxZ: quayZ + 30 },
    sitePoint, hasSite, route, travelMs, walkable, floor, setObstacles, setNavigator, plotObstacles, addBuildingPlot,
    get obstacles() { return obstacles; },
    get navigator() { return navigator; },
  };
}

export function polyLength(pts) {
  let d = 0;
  for (let k = 1; k < pts.length; k++) d += Math.hypot(pts[k].x - pts[k - 1].x, pts[k].z - pts[k - 1].z);
  return d;
}

function dedupe(pts) {
  const out = [];
  for (const p of pts) {
    const last = out[out.length - 1];
    if (!last || Math.hypot(last.x - p.x, last.z - p.z) > 1e-6) out.push(p);
  }
  return out;
}

export function pointAlong(pts, f) {
  if (pts.length === 1) return { x: pts[0].x, z: pts[0].z, dir: 0 };
  const total = polyLength(pts);
  let want = Math.min(1, Math.max(0, f)) * total;
  for (let k = 1; k < pts.length; k++) {
    const a = pts[k - 1], b = pts[k];
    const seg = Math.hypot(b.x - a.x, b.z - a.z);
    if (want <= seg || k === pts.length - 1) {
      const u = seg > 0 ? Math.min(1, want / seg) : 1;
      return { x: a.x + (b.x - a.x) * u, z: a.z + (b.z - a.z) * u, dir: Math.atan2(b.x - a.x, b.z - a.z) };
    }
    want -= seg;
  }
  const last = pts[pts.length - 1];
  return { x: last.x, z: last.z, dir: 0 };
}
