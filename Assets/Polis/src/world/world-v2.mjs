// V2 洪灾开局 3D 世界构建器：
// 彻底取代旧固定 16 地块 + 预铺网格道路，渲染：
// - 多层次雕塑地形、卫城高台与斜坡、不规则海岸湾与 21 处自然资源节点；
// - 6 处洪灾积水洼地与残木淤泥；
// - 0 条初始道路（动态随 mapV2.roads 增删渲染）；
// - 长满藤蔓且带 3 处洪水缺口的古城墙环、3 座城门、6 座箭塔、2 座登城马道；
// - 破败的中央市政广场（无辩论台与讲台）、1 座受损临时救灾仓棚、2 间亮灯完好民宅与 7 处灾后可拆除废墟；
// - 自由坐标占用栅格（Dirty-Rect 增量刷新）与全图 A* 寻路，并支持增量 syncMapV2 实时更新。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit, m4, shadowed } from '../art/kit.mjs';
import { rng, hashSeed } from '../art/noise.mjs';
import { lampField, setLampField } from '../art/lamps.mjs';
import { buildCharacter, buildCitizen } from '../art/characters.mjs';
import { citizenLook } from '../art/citizens.mjs';
import { TERRAIN_V2, shoreZAt, terrainHeightAt, buildTerrainV2 } from './terrain-v2.mjs';
import { createFloodLayer } from './flood-v2.mjs';
import { createRoadLayer } from './roads-v2.mjs';
import { buildFortificationPiece } from '../art/fortifications.mjs';
import { createMultiLayerNavigator } from '../nav/pathfinder-3d.mjs';
import { computeCrowdAvoidance, CROWD_RVO } from '../nav/crowd-rvo.mjs';

/** 根据建筑类型、状态（6 态）与等级（1–3）构建清晰可读的程序化建筑体（P3 将进一步精制 22 类 6 态专属模型）。 */
export function buildV2BuildingMesh(b, M) {
  const g = new THREE.Group();
  g.name = `bld:${b.id}`;
  const kit = new Kit();
  const w = b.width ?? 6;
  const d = b.depth ?? 6;
  const lv = Math.max(1, b.level ?? 1);
  const cond = b.condition ?? 'standing';
  const r = rng(hashSeed(b.id));

  const sootMat = new THREE.MeshStandardMaterial({ color: 0x3b3530, roughness: 0.96 });
  const rubbleMat = M.stone ?? new THREE.MeshStandardMaterial({ color: 0x9c9282, roughness: 0.95 });
  const scaffoldMat = M.wood ?? new THREE.MeshStandardMaterial({ color: 0x86623d, roughness: 0.88 });
  const plaster = M.plasterShades?.[Math.floor(r() * M.plasterShades.length)] ?? M.plaster;
  const tile = M.tileShades?.[Math.floor(r() * M.tileShades.length)] ?? M.tile;

  // 1. 破败的中央市政广场（无任何辩论台与讲台！）
  if (b.type === 'agora') {
    const pad = Math.max(w, d);
    // 广场裂纹石板基座
    kit.box(M.pave, pad, 0.22, pad, 0, 0.11, 0);
    if (cond === 'ruin') {
      // 破败积水态：半塌东侧柱廊、倒伏石柱鼓、无辩论台
      for (let i = -2; i <= 2; i++) {
        const broken = i === 0 || i === 1;
        const ch = broken ? 1.3 + r() * 0.9 : 3.4;
        kit.cylinder(M.marble, 0.28, 0.32, ch, -pad * 0.42, 0.22 + ch * 0.5, i * 2.4, 10);
      }
      // 倒伏的柱身与枯萎藤蔓
      kit.cylinder(M.marble, 0.28, 0.3, 2.2, -3.2, 0.52, 1.5, 10, Math.PI * 0.5, 0, 0.5);
      kit.box(rubbleMat, 1.6, 0.45, 1.2, 4.2, 0.44, -3.5, 0.3);
      kit.box(M.ivy, 2.6, 0.35, 1.4, -pad * 0.42, 0.5, -2.4);
      // 破损中心水井底座
      kit.cylinder(M.stone, 1.45, 1.65, 0.72, 0, 0.58, 0, 14);
      kit.cylinder(new THREE.MeshStandardMaterial({ color: 0x3b6c6a, roughness: 0.2 }), 1.15, 1.15, 0.5, 0, 0.52, 0, 12);
    } else {
      // 修复后的市政广场：整洁四面低矮石柱廊 + 喷泉水池（严格无辩论台）
      for (let i = -2; i <= 2; i++) {
        kit.cylinder(M.marble, 0.26, 0.3, 3.6 + (lv - 1) * 0.5, -pad * 0.42, 2.0, i * 2.4, 12);
        kit.cylinder(M.marble, 0.26, 0.3, 3.6 + (lv - 1) * 0.5, pad * 0.42, 2.0, i * 2.4, 12);
      }
      kit.box(M.marble, 1.2, 0.45, pad * 0.88, -pad * 0.42, 4.0 + (lv - 1) * 0.5, 0);
      kit.box(M.marble, 1.2, 0.45, pad * 0.88, pad * 0.42, 4.0 + (lv - 1) * 0.5, 0);
      kit.box(tile, 1.6, 0.28, pad * 0.9, -pad * 0.42, 4.35 + (lv - 1) * 0.5, 0);
      kit.box(tile, 1.6, 0.28, pad * 0.9, pad * 0.42, 4.35 + (lv - 1) * 0.5, 0);
      kit.cylinder(M.marble, 1.6, 1.8, 0.9, 0, 0.65, 0, 16);
      kit.cylinder(new THREE.MeshStandardMaterial({ color: 0x4ca3ad, roughness: 0.15 }), 1.35, 1.35, 0.65, 0, 0.62, 0, 14);
      kit.light('lantern', 0, 2.2, 0);
    }
    const built = kit.build(g);
    built.userData.pickKind = 'building';
    built.userData.building = b;
    built.userData.height = 4.6;
    return built;
  }

  // 2. 灾后废弃废墟 / 火焚残骸态
  if (cond === 'ruin' || cond === 'burned') {
    const wallMat = cond === 'burned' ? sootMat : rubbleMat;
    kit.box(M.pave, w * 0.96, 0.2, d * 0.96, 0, 0.1, 0);
    // 残缺断墙（一高一低）
    kit.box(wallMat, w * 0.82, 1.35, 0.36, 0, 0.85, -d * 0.38);
    kit.box(wallMat, 0.36, 1.05, d * 0.55, -w * 0.38, 0.7, -d * 0.1);
    kit.box(wallMat, 0.36, 0.72, d * 0.45, w * 0.38, 0.55, d * 0.1);
    // 塌落木梁与散落瓦砾
    kit.box(cond === 'burned' ? sootMat : M.darkWood, w * 0.75, 0.18, 0.24, 0.1, 0.58, 0.2, 0.35, 0.18, 0.28);
    kit.box(cond === 'burned' ? sootMat : tile, w * 0.42, 0.18, d * 0.35, -0.5, 0.34, 0.45, 0.2, 0.22, -0.15);
    kit.box(rubbleMat, 1.1, 0.42, 0.9, w * 0.18, 0.32, -0.2, 0.4);
    if (cond === 'ruin') {
      // 湿苔与常春藤攀爬
      kit.box(M.ivy, w * 0.45, 0.55, 0.48, -w * 0.2, 1.15, -d * 0.36);
    } else {
      // 焦黑余烬红点
      kit.box(new THREE.MeshBasicMaterial({ color: 0xd94b20 }), 0.7, 0.12, 0.7, 0, 0.24, 0.1);
    }
    const built = kit.build(g);
    built.userData.pickKind = 'building';
    built.userData.building = b;
    built.userData.height = 2.0;
    return built;
  }

  // 3. 施工中 / 升级中脚手架态
  if (cond === 'construction' || cond === 'upgrading') {
    const prog = Math.max(0.08, Math.min(0.98, b.progress ?? 0.2));
    const fullH = (b.category === 'landmark' ? 4.8 : 3.2) + (Math.max(1, b.targetLevel ?? 1) - 1) * 1.0;
    const curH = Math.max(0.55, fullH * prog);
    kit.box(M.pave, w * 0.98, 0.24, d * 0.98, 0, 0.12, 0);
    kit.box(plaster, w * 0.84, curH, d * 0.84, 0, 0.24 + curH * 0.5, 0);
    // 四角原木脚手架立杆 + 横杆 + 堆放木石料堆
    const sx = w * 0.48;
    const sz = d * 0.48;
    for (const px of [-sx, sx]) {
      for (const pz of [-sz, sz]) {
        kit.cylinder(scaffoldMat, 0.09, 0.1, fullH + 0.6, px, (fullH + 0.6) * 0.5, pz, 6);
      }
    }
    kit.box(scaffoldMat, w * 0.98, 0.1, 0.12, 0, curH + 0.35, sz);
    kit.box(scaffoldMat, w * 0.98, 0.1, 0.12, 0, curH + 0.35, -sz);
    kit.box(M.darkWood, 1.4, 0.45, 0.7, w * 0.3, 0.42, d * 0.42);
    kit.box(M.stone, 1.1, 0.5, 0.9, -w * 0.3, 0.45, d * 0.4);
    const built = kit.build(g);
    built.userData.pickKind = 'building';
    built.userData.building = b;
    built.userData.height = fullH + 0.8;
    return built;
  }

  // 4. 完好 / 受损实体建筑（按大类 + 等级 1-3 清晰分化造型）
  const bodyH = (b.category === 'landmark' ? 4.4 : b.category === 'military' ? 3.5 : b.type === 'farm' || b.type === 'orchard' ? 1.8 : 2.9) + (lv - 1) * 1.1;
  const plinthH = 0.28 + (lv - 1) * 0.08;
  kit.box(M.pave, w * 0.98, plinthH, d * 0.98, 0, plinthH * 0.5, 0);

  if (b.type === 'farm' || b.type === 'orchard') {
    // 农庄/果园：大片田垄 + 一角农舍
    kit.box(M.soil, w * 0.9, 0.14, d * 0.9, 0, plinthH + 0.05, 0);
    for (let row = -2; row <= 2; row++) {
      kit.box(b.type === 'farm' ? M.wheat : M.greens, w * 0.78, b.type === 'farm' ? 0.55 : 0.75, 0.65, 0, plinthH + 0.35, row * 1.5);
    }
    kit.box(plaster, w * 0.34, 2.2, d * 0.34, -w * 0.28, plinthH + 1.1, -d * 0.28);
    kit.box(tile, w * 0.4, 0.45, d * 0.4, -w * 0.28, plinthH + 2.35, -d * 0.28);
  } else {
    const mainMat = b.category === 'military' ? M.vaultStone : b.category === 'landmark' ? M.marble : plaster;
    kit.box(mainMat, w * 0.86, bodyH, d * 0.84, 0, plinthH + bodyH * 0.5, 0);

    // 屋顶：不同大类呈现差异（仓储草木/双坡、民宅赤陶坡顶、军事平顶女儿墙、地标大理石三角山花）
    if (b.category === 'military') {
      kit.box(M.stone, w * 0.92, 0.42, d * 0.9, 0, plinthH + bodyH + 0.21, 0);
      // 城垛齿
      for (let mx = -w * 0.36; mx <= w * 0.36 + 0.01; mx += 1.4) {
        kit.box(M.stone, 0.65, 0.55, 0.42, mx, plinthH + bodyH + 0.62, d * 0.42);
        kit.box(M.stone, 0.65, 0.55, 0.42, mx, plinthH + bodyH + 0.62, -d * 0.42);
      }
      // 盾牌旗徽
      kit.box(M.accent, 0.55, 1.35, 0.08, 0, plinthH + bodyH * 0.62, d * 0.44);
    } else if (b.type === 'warehouse' || b.type === 'granary') {
      const roofM = cond === 'damaged' ? M.reed : tile;
      kit.box(roofM, w * 0.94, 0.48, d * 0.92, 0, plinthH + bodyH + 0.22, 0);
      // 仓库门口堆放真实货箱、粮袋与陶罐（视觉传达仓储功能）
      kit.box(M.wood, 1.1, 0.85, 0.9, -w * 0.26, plinthH + 0.42, d * 0.45);
      kit.cylinder(M.terracotta, 0.28, 0.32, 0.85, w * 0.28, plinthH + 0.42, d * 0.46, 8);
      if (cond === 'damaged') {
        // 受损救灾仓棚：屋顶补丁木板 + 倾斜支撑杆
        kit.box(M.darkWood, w * 0.42, 0.16, d * 0.38, w * 0.18, plinthH + bodyH + 0.52, 0.2, 0.18, 0.12, -0.08);
      }
    } else {
      // 双坡赤陶瓦顶（随等级加高/加柱廊）
      kit.box(tile, w * 0.96, 0.42, d * 0.96, 0, plinthH + bodyH + 0.18, 0);
      kit.box(tile, w * 0.72, 0.46, d * 0.72, 0, plinthH + bodyH + 0.58, 0);
      if (lv >= 2 || b.category === 'landmark' || b.type === 'villa') {
        // 前廊列柱
        const cols = Math.max(2, Math.floor(w / 2.2));
        for (let ci = 0; ci < cols; ci++) {
          const cx = -w * 0.34 + (cols === 1 ? 0 : (ci / (cols - 1)) * w * 0.68);
          kit.cylinder(M.marble, 0.18, 0.22, bodyH * 0.82, cx, plinthH + bodyH * 0.41, d * 0.44, 10);
        }
      }
    }

    // 正门与暖灯窗洞（朝 +Z）
    kit.box(M.darkWood, Math.min(1.6, w * 0.26), Math.min(2.1, bodyH * 0.68), 0.14, 0, plinthH + Math.min(1.05, bodyH * 0.34), d * 0.43);
    kit.box(M.windowLit, 0.85, 0.75, 0.12, -w * 0.24, plinthH + bodyH * 0.58, d * 0.43);
    kit.box(M.windowLit, 0.85, 0.75, 0.12, w * 0.24, plinthH + bodyH * 0.58, d * 0.43);
    kit.light('window', 0, plinthH + 1.5, d * 0.48, { nx: 0, nz: 1 });
  }

  if (cond === 'damaged') {
    // 受损裂缝与碎石
    kit.box(rubbleMat, 0.95, 0.38, 0.85, w * 0.36, plinthH + 0.19, d * 0.38, 0.3);
    kit.box(M.ivy, 1.4, 0.9, 0.24, -w * 0.32, plinthH + 0.9, d * 0.44);
  }

  const built = kit.build(g);
  built.userData.pickKind = 'building';
  built.userData.building = b;
  built.userData.height = plinthH + bodyH + 1.2;
  return built;
}

/** 渲染 V2 城墙环（委派给 Phase 2 模块化精制 fortifications.mjs，统一 4.0m 墙厚 / 2.8m 双人并排栈道 / 4.2m 标高）。 */
export function buildV2WallPieceMesh(w, M) {
  return buildFortificationPiece(w, M);
}

/** 构建完整的 V2 洪灾开局 3D 世界，并返回与 game.mjs 兼容且支持实时增量同步的 world 句柄。 */
export function buildWorldV2(scene, mapV2, M, options = {}) {
  const root = new THREE.Group();
  root.name = 'polis-world-v2';
  scene.add(root);

  const terrain = buildTerrainV2(M, mapV2);
  root.add(terrain.group);

  const flood = createFloodLayer(M, mapV2);
  root.add(flood.group);

  const roads = createRoadLayer(M, mapV2?.roads ?? []);
  root.add(roads.group);

  const wallsRoot = new THREE.Group();
  wallsRoot.name = 'polis-walls-v2';
  root.add(wallsRoot);

  const buildingsRoot = new THREE.Group();
  buildingsRoot.name = 'polis-buildings-v2';
  root.add(buildingsRoot);

  const nav3d = createMultiLayerNavigator(mapV2);
  const grid = nav3d.ground;
  const buildingMeshes = new Map(); // id -> { group, sig }
  const wallMeshes = new Map();     // id -> { group, sig }

  // 城头多兵驻防与登城增援编队（Layer 0 地面 + Layer 1 4.2m 城头双人并排 RVO 巡防）
  const garrisonRoot = new THREE.Group();
  garrisonRoot.name = 'polis-garrison-v2';
  root.add(garrisonRoot);
  const garrison = new Map();

  // 角色：雅典娜（战略守护顾问）与执政官化身（avatar 模式可见，strategy 战略镜头模式下默认隐藏）
  const athenaFigure = options.assets?.character ? options.assets.character('athena') : buildCharacter(M, 'athena');
  const athena = athenaFigure.root;
  athena.position.set(4.5, terrainHeightAt(4.5, 4.5) + 0.012, 4.5);
  athena.userData.pickKind = 'athena';
  root.add(athena);

  const playerFigure = options.assets?.character ? options.assets.character('player') : buildCharacter(M, 'player');
  const player = playerFigure.root;
  player.position.set(0, terrainHeightAt(0, 14) + 0.012, 14);
  player.visible = false; // 默认自由战略镜头，切到漫步模式（Tab）后显现
  root.add(player);

  // 海岸搁浅/系泊的灾后小木船（供水体着色器产生微澜）
  const boatKit = new Kit();
  boatKit.box(M.darkWood, 4.2, 0.72, 1.55, 0, 0.25, 0);
  boatKit.box(M.wood, 3.6, 0.14, 1.25, 0, 0.52, 0);
  boatKit.cylinder(M.wood, 0.06, 0.08, 3.0, 0.2, 1.8, 0, 6);
  const boat = boatKit.build();
  const boatZ = shoreZAt(14) + 3.2;
  const boatHome = { x: 14, y: TERRAIN_V2.SEA_SURFACE_Y + 0.05, z: boatZ };
  boat.position.set(boatHome.x, boatHome.y, boatHome.z);
  boat.rotation.y = 0.25;
  root.add(boat);

  // 活体居民群组（严格源于 mapV2.livingCitizens / street）
  const citizensRoot = new THREE.Group();
  citizensRoot.name = 'polis-citizens-v2';
  root.add(citizensRoot);
  const citizens = new Map();
  let pendingCitizens = [];

  const world = {
    isV2: true,
    root,
    terrain,
    flood,
    roads,
    wallsRoot,
    buildingsRoot,
    citizensRoot,
    garrisonRoot,
    nav3d,
    grid,
    garrison,
    athena,
    athenaFigure,
    player,
    playerFigure,
    boat,
    boatHome,
    merchantShip: null,
    merchantShipHome: { x: -16, y: TERRAIN_V2.SEA_SURFACE_Y + 0.05, z: shoreZAt(-16) + 5.5 },
    waterShores: [[TERRAIN_V2.WORLD_MIN_X, TERRAIN_V2.WORLD_LAND_MIN_Z, TERRAIN_V2.WORLD_MAX_X, 50.5]],
    waterCircles: [[-42, 53, 14]],
    buildings: new Map(),
    vacant: new Map(),
    citizens,
    labels: [],
    residents: new Map(),
    wallTowers: [],
    interactiveProps: [],
    clueProps: new Map(),
    doors: new Map(),
    cityGates: new Map(),
    assets: options.assets ?? null,
    mapRect: {
      minX: TERRAIN_V2.WORLD_MIN_X,
      maxX: TERRAIN_V2.WORLD_MAX_X,
      minZ: TERRAIN_V2.WORLD_LAND_MIN_Z,
      maxZ: TERRAIN_V2.WORLD_SEA_MAX_Z,
    },
    groundAt: (x, z) => terrainHeightAt(x, z),
    pickRoots: () => [buildingsRoot, citizensRoot, garrisonRoot, flood.group, wallsRoot, terrain.nodesRoot],
  };

  function homePosFor(homeId) {
    const cleanId = String(homeId ?? '').replace(/^b:/, '');
    const b = world.buildings.get(`b:${cleanId}`);
    if (b) return { x: b.x, z: b.z + (b.data.depth ?? 6) * 0.5 + 1.6 };
    return { x: -16, z: -8 };
  }

  function pickAutonomyWaypoint(cit) {
    const blds = world.mapV2?.buildings ?? [];
    const pool = [];
    // 优先前往工地、救灾仓棚、广场或自己住处
    for (const b of blds) {
      if (b.condition === 'construction' || b.condition === 'upgrading') {
        pool.push({ x: b.x, z: b.z + (b.depth ?? 6) * 0.5 + 1.8, task: 'build' });
        pool.push({ x: b.x, z: b.z + (b.depth ?? 6) * 0.5 + 1.8, task: 'build' });
      } else if (b.type === 'warehouse' || b.type === 'granary' || b.type === 'agora') {
        pool.push({ x: b.x + (Math.random() - 0.5) * 4, z: b.z + (b.depth ?? 6) * 0.5 + 2.0, task: 'work' });
      }
    }
    const home = homePosFor(cit.data.home);
    pool.push({ x: home.x + (Math.random() - 0.5) * 3, z: home.z + (Math.random() - 0.5) * 2, task: 'rest' });
    return pool[Math.floor(Math.random() * pool.length)] ?? home;
  }

  world.setCitizens = (list = []) => {
    const incomingIds = new Set(list.map((c) => c.id));
    for (const [id, entry] of [...citizens.entries()]) {
      if (!incomingIds.has(id)) {
        if (entry.figure?.root) citizensRoot.remove(entry.figure.root);
        citizens.delete(id);
      }
    }
    pendingCitizens = [];
    for (const c of list) {
      if (citizens.has(c.id)) {
        citizens.get(c.id).data = c;
      } else {
        pendingCitizens.push(c);
      }
    }
  };

  world.buildNextCitizen = () => {
    if (pendingCitizens.length === 0) return false;
    const data = pendingCitizens.shift();
    const look = citizenLook(data);
    const figure = buildCitizen(M, look);
    const home = homePosFor(data.home);
    const seed = data.seed ?? hashSeed(data.id);
    const r = rng(seed);
    const idx = citizens.size;
    const ang = (idx * 2.15) + r() * 0.4;
    const rad = 2.6 + (idx % 3) * 1.4;
    const sx = home.x + Math.cos(ang) * rad;
    const sz = home.z + Math.sin(ang) * rad;
    const sy = terrainHeightAt(sx, sz) + 0.012;
    figure.root.position.set(sx, sy, sz);
    figure.root.userData.pickKind = 'citizen';
    figure.root.userData.citizenId = data.id;
    figure.root.userData.citizen = data;
    citizensRoot.add(figure.root);

    const label = {
      text: String(data.name ?? data.id).slice(0, 4),
      kind: 'citizen',
      key: `citizen:${data.id}`,
      anchor: new THREE.Vector3(sx, sy + 2.05, sz),
    };
    const entry = {
      id: data.id,
      data,
      look,
      figure,
      label,
      path: null,
      pathIdx: 0,
      waitUntil: 0,
      walkDist: 0,
      yawNow: r() * Math.PI * 2,
      aiMood: data.mood ?? 'calm',
      aiGoal: data.goal ?? 'work',
      aiTarget: 'agora',
      nudge: { x: 0, z: 0 },
    };
    citizens.set(data.id, entry);
    return true;
  };

  // 初始化城头多兵驻防编队（6 名 ≤4 字守军：北墙 4 名双排来回并排巡防 + 东墙 1 名 + 1 名地面卫兵经登城马道增援北城楼）
  const STARTER_GARRISON = [
    { id: 'gar_1', name: '列奥尼', role: 'guard', layer: 1, laneSign: -1, x: -18, z: -52.6, patrolA: { x: -18, z: -52, layer: 1 }, patrolB: { x: 46, z: -52, layer: 1 } },
    { id: 'gar_2', name: '菲洛克', role: 'archer', layer: 1, laneSign: 1, x: -16, z: -51.4, patrolA: { x: -18, z: -52, layer: 1 }, patrolB: { x: 46, z: -52, layer: 1 } },
    { id: 'gar_3', name: '透克罗', role: 'archer', layer: 1, laneSign: 1, x: 24, z: -51.4, patrolA: { x: 46, z: -52, layer: 1 }, patrolB: { x: -18, z: -52, layer: 1 } },
    { id: 'gar_4', name: '狄奥多', role: 'guard', layer: 1, laneSign: -1, x: 26, z: -52.6, patrolA: { x: 46, z: -52, layer: 1 }, patrolB: { x: -18, z: -52, layer: 1 } },
    { id: 'gar_5', name: '欧律托', role: 'archer', layer: 1, laneSign: -1, x: 56, z: 12, patrolA: { x: 56, z: -8, layer: 1 }, patrolB: { x: 56, z: 34, layer: 1 } },
    { id: 'gar_6', name: '阿尔喀', role: 'guard', layer: 0, laneSign: 1, x: -18, z: -46, patrolA: { x: -18, z: -46, layer: 0 }, patrolB: { x: 20, z: -52, layer: 1 } },
  ];

  function ensureGarrisonBuilt() {
    if (garrison.size > 0) return;
    for (const spec of STARTER_GARRISON) {
      const fig = buildCharacter(M, spec.role === 'archer' ? 'archer' : 'guard');
      const baseY = terrainHeightAt(spec.x, spec.z) + (spec.layer === 1 ? TERRAIN_V2.RAMPART_Y : 0) + 0.012;
      fig.root.position.set(spec.x, baseY, spec.z);
      fig.root.userData.pickKind = 'garrison';
      fig.root.userData.soldier = spec;
      garrisonRoot.add(fig.root);
      garrison.set(spec.id, {
        ...spec,
        figure: fig,
        path: null,
        pathIdx: 0,
        goingToB: true,
        waitUntil: 0,
        walkDist: 0,
        yawNow: 0,
        vx: 0,
        vz: 0,
        label: { text: spec.name, kind: 'citizen', key: `garrison:${spec.id}`, anchor: new THREE.Vector3(spec.x, baseY + 2.1, spec.z) },
      });
    }
  }
  ensureGarrisonBuilt();

  /** 步进所有城头与登城马道士兵（Layer 0 ↔ 马道平滑升坡 ↔ Layer 1 双人并排 RVO 巡防）。 */
  world.stepGarrison = (wall, dt) => {
    const rvoAgents = [];
    for (const s of garrison.values()) {
      const pos = s.figure.root.position;
      if (wall < s.waitUntil) {
        s.vx = 0;
        s.vz = 0;
        s.figure.pose('idle', wall, { clock: wall });
        s.label.anchor.set(pos.x, pos.y + 2.1, pos.z);
        rvoAgents.push({ id: s.id, x: pos.x, z: pos.z, vx: 0, vz: 0, layer: s.layer, laneSign: s.laneSign });
        continue;
      }

      if (!s.path || s.pathIdx >= s.path.length) {
        const target = s.goingToB ? s.patrolB : s.patrolA;
        const found = nav3d.findPath3D({ x: pos.x, z: pos.z, layer: s.layer }, target);
        if (found && found.length > 0) {
          s.path = found;
          s.pathIdx = 0;
        } else {
          s.goingToB = !s.goingToB;
          s.waitUntil = wall + 1200;
          continue;
        }
      }

      const wp = s.path[s.pathIdx];
      // 在 2.8m 城头直道上按双人并排车道施加 ±0.65m 侧向偏移
      let targetX = wp.x;
      let targetZ = wp.z;
      if (wp.layer === 1 && !wp.onStair) {
        const axis = nav3d.rampartAxisAt(wp.x, wp.z);
        if (axis === 0) targetZ += s.laneSign * CROWD_RVO.rampartLaneOffset;
        else if (axis === 1) targetX += s.laneSign * CROWD_RVO.rampartLaneOffset;
        const safe = nav3d.clampToRampart(targetX, targetZ, wp);
        targetX = safe.x;
        targetZ = safe.z;
      }

      const dx = targetX - pos.x;
      const dz = targetZ - pos.z;
      const dist = Math.hypot(dx, dz);
      const speed = wp.onStair ? 1.55 : 1.95;

      if (dist <= speed * dt + 0.16) {
        pos.x = targetX;
        pos.z = targetZ;
        pos.y = wp.y + 0.012;
        s.layer = wp.layer;
        s.pathIdx++;
        if (s.pathIdx >= s.path.length) {
          s.path = null;
          s.goingToB = !s.goingToB;
          s.waitUntil = wall + 1400;
        }
      } else {
        const step = speed * dt;
        const vx = (dx / dist) * speed;
        const vz = (dz / dist) * speed;
        s.vx = vx;
        s.vz = vz;
        pos.x += (dx / dist) * step;
        pos.z += (dz / dist) * step;
        // 登城马道上按进度线性平滑插值高度（零瞬移！）
        const targetY = wp.y + 0.012;
        pos.y += (targetY - pos.y) * Math.min(1, dt * 8);
        s.layer = wp.layer;
        s.walkDist += step;
        const targetYaw = Math.atan2(dx, dz);
        const dYaw = Math.atan2(Math.sin(targetYaw - s.yawNow), Math.cos(targetYaw - s.yawNow));
        s.yawNow += dYaw * Math.min(1, dt * 10);
        s.figure.root.rotation.y = s.yawNow;
      }

      s.figure.pose('walk', wall, { clock: wall, moving: true, distance: s.walkDist, speed });
      s.label.anchor.set(pos.x, pos.y + 2.1, pos.z);
      rvoAgents.push({ id: s.id, x: pos.x, z: pos.z, vx: s.vx, vz: s.vz, layer: s.layer, laneSign: s.laneSign });
    }

    // 执行城头与地面双层 RVO 避让，确保并排交汇不穿模且永不跌落城墙
    const shifts = computeCrowdAvoidance(rvoAgents, dt, nav3d);
    for (const [id, sh] of shifts) {
      const s = garrison.get(id);
      if (!s) continue;
      s.figure.root.position.x += sh.dx;
      s.figure.root.position.z += sh.dz;
      s.label.anchor.x = s.figure.root.position.x;
      s.label.anchor.z = s.figure.root.position.z;
    }
  };

  /** V2 活体市民全自主活动步进（不依赖主角，自动沿真实地形与道路寻路前往工地/仓库/广场/民宅）。 */
  world.stepV2Citizens = (wall, dt) => {
    world.stepGarrison(wall, dt);
    for (const cit of citizens.values()) {
      const rootObj = cit.figure?.root;
      if (!rootObj) continue;
      const pos = rootObj.position;
      if (wall < cit.waitUntil) {
        cit.figure.pose('idle', wall, { clock: wall, seed: cit.data.seed ?? 1 });
        cit.label.anchor.set(pos.x, pos.y + 2.05, pos.z);
        continue;
      }

      if (!cit.path || cit.pathIdx >= cit.path.length) {
        const dest = pickAutonomyWaypoint(cit);
        const found = grid.findPath({ x: pos.x, z: pos.z }, dest, 1800);
        if (found && found.length > 0) {
          cit.path = found;
          cit.pathIdx = 0;
        } else {
          cit.waitUntil = wall + 2500 + Math.random() * 2500;
          continue;
        }
      }

      const wp = cit.path[cit.pathIdx];
      const dx = wp.x - pos.x;
      const dz = wp.z - pos.z;
      const dist = Math.hypot(dx, dz);
      const surfCost = grid.moveCostAt(pos.x, pos.z);
      const speed = 1.65 / Math.max(0.65, Math.min(1.85, surfCost));

      if (dist <= speed * dt + 0.15) {
        pos.x = wp.x;
        pos.z = wp.z;
        cit.pathIdx++;
        if (cit.pathIdx >= cit.path.length) {
          cit.path = null;
          cit.waitUntil = wall + 2200 + Math.random() * 3800;
        }
      } else {
        const step = speed * dt;
        pos.x += (dx / dist) * step;
        pos.z += (dz / dist) * step;
        cit.walkDist += step;
        const targetYaw = Math.atan2(dx, dz);
        const dYaw = Math.atan2(Math.sin(targetYaw - cit.yawNow), Math.cos(targetYaw - cit.yawNow));
        cit.yawNow += dYaw * Math.min(1, dt * 8);
        rootObj.rotation.y = cit.yawNow;
      }
      pos.y = terrainHeightAt(pos.x, pos.z) + 0.012;
      cit.figure.pose('walk', wall, { clock: wall, moving: true, distance: cit.walkDist, speed });
      cit.label.anchor.set(pos.x, pos.y + 2.05, pos.z);
    }
  };

  // 与 game.mjs 兼容的轻量桩方法（避免调用旧世界专属接口时报错）
  world.setResidents = () => {};
  world.setMerchantShipDocked = () => {};
  world.setBoard = () => {};
  world.syncClues = () => {};
  world.setBeacon = () => {};
  world.setDoorOpen = () => {};
  world.setStallOpen = () => {};
  world.stepSheep = () => {};
  world.syncPlots = () => {};
  world.dispose = () => {
    scene.remove(root);
  };

  function rebakeLamps() {
    root.updateMatrixWorld(true);
    const lights = [];
    const p = new THREE.Vector3();
    root.traverse((o) => {
      if (!o.visible || !o.userData?.lights) return;
      for (const l of o.userData.lights) {
        p.set(l.x, l.y, l.z).applyMatrix4(o.matrixWorld);
        lights.push({ x: p.x, y: p.y, z: p.z, nx: l.nx ?? 0, nz: l.nz ?? 0, power: l.power ?? 1.2, radius: l.radius ?? 8 });
      }
    });
    const fieldBounds = {
      minX: TERRAIN_V2.WORLD_MIN_X,
      maxX: TERRAIN_V2.WORLD_MAX_X,
      minZ: TERRAIN_V2.WORLD_LAND_MIN_Z,
      maxZ: TERRAIN_V2.WORLD_SEA_MAX_Z,
    };
    setLampField(lampField(lights, fieldBounds));
  }

  function syncMapV2(nextMap) {
    if (!nextMap) return;
    world.mapV2 = nextMap;
    terrain.updateTerritoryRing(nextMap.territoryRadiusM ?? 74);
    flood.syncFlood(nextMap.floodPuddles ?? [], nextMap.floodLevel ?? 0);
    roads.syncRoads(nextMap.roads ?? []);

    // 增量同步城墙构件
    const seenWalls = new Set();
    world.wallTowers = [];
    for (const w of nextMap.walls ?? []) {
      seenWalls.add(w.id);
      const sig = `${w.type}:${w.condition}:${w.level}:${w.gateClosed ? 1 : 0}:${w.x}:${w.z}:${w.rotationDeg}:${w.length}`;
      const existing = wallMeshes.get(w.id);
      if (!existing || existing.sig !== sig) {
        if (existing) wallsRoot.remove(existing.group);
        const mesh = buildV2WallPieceMesh(w, M);
        const wy = terrainHeightAt(w.x, w.z);
        mesh.position.set(w.x, wy, w.z);
        mesh.rotation.y = ((w.rotationDeg ?? 0) * Math.PI) / 180;
        wallsRoot.add(mesh);
        wallMeshes.set(w.id, { group: mesh, sig });
      }
      if (w.type === 'watch_tower') {
        world.wallTowers.push({ id: w.id, x: w.x, y: terrainHeightAt(w.x, w.z) + TERRAIN_V2.RAMPART_Y, z: w.z });
      }
    }
    for (const [id, entry] of [...wallMeshes.entries()]) {
      if (!seenWalls.has(id)) {
        wallsRoot.remove(entry.group);
        wallMeshes.delete(id);
      }
    }

    // 增量同步建筑实体（6 态 + 等级 + 进度）
    const seenBuildings = new Set();
    let lampsDirty = false;
    world.labels = [];
    world.buildings.clear();

    for (const b of nextMap.buildings ?? []) {
      seenBuildings.add(b.id);
      const progBucket = b.condition === 'construction' || b.condition === 'upgrading' ? Math.floor((b.progress ?? 0) * 10) : 0;
      const sig = `${b.type}:${b.condition}:${b.level}:${b.targetLevel}:${progBucket}:${b.onFire ? 1 : 0}:${b.x}:${b.z}:${b.rotationDeg}`;
      let entry = buildingMeshes.get(b.id);
      if (!entry || entry.sig !== sig) {
        if (entry) buildingsRoot.remove(entry.group);
        const mesh = buildV2BuildingMesh(b, M);
        const by = terrainHeightAt(b.x, b.z);
        mesh.position.set(b.x, by, b.z);
        mesh.rotation.y = ((b.rotationDeg ?? 0) * Math.PI) / 180;
        buildingsRoot.add(mesh);
        entry = { group: mesh, sig };
        buildingMeshes.set(b.id, entry);
        lampsDirty = true;
      } else {
        entry.group.userData.building = b;
      }

      const by = terrainHeightAt(b.x, b.z);
      const h = entry.group.userData.height ?? 3.6;
      world.buildings.set(`b:${b.id}`, {
        id: b.id,
        data: b,
        group: entry.group,
        x: b.x,
        z: b.z,
        y: by,
        height: h,
      });

      // 建筑名称标签标记 proximityOnly（由 overlay/game 仅在靠近或鼠标悬停时渐显！）
      world.labels.push({
        text: b.name,
        kind: b.condition === 'ruin' || b.condition === 'burned' ? 'ruin' : 'building',
        key: b.id,
        proximityOnly: true,
        anchor: new THREE.Vector3(b.x, by + h + 0.65, b.z),
      });
    }
    for (const [id, entry] of [...buildingMeshes.entries()]) {
      if (!seenBuildings.has(id)) {
        buildingsRoot.remove(entry.group);
        buildingMeshes.delete(id);
        lampsDirty = true;
      }
    }

    nav3d.rebuildAll(nextMap);
    // 城墙拓扑变动（修复缺口/关门/被轰塌）时让城防单位重新规划路线
    for (const s of garrison.values()) s.path = null;
    if (lampsDirty) rebakeLamps();
  }

  world.syncMapV2 = syncMapV2;
  world.tick = (nowMs) => {
    flood.tickFlood(nowMs);
  };

  syncMapV2(mapV2);
  rebakeLamps();
  return world;
}
