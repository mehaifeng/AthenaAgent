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
import { TERRAIN_V2, shoreZAt, terrainHeightAt, toRoadTile, buildTerrainV2 } from './terrain-v2.mjs';
import { createFloodLayer } from './flood-v2.mjs';
import { createRoadLayer } from './roads-v2.mjs';
import { buildFortificationPiece } from '../art/fortifications.mjs';
import { buildCatalogBuilding } from '../art/buildings-catalog.mjs';
import { createParticleSystem } from '../art/particles.mjs';
import { createBattleLayerV2 } from '../sim/battle-v2.mjs';
import { createMapLensLayer } from '../ui/map-lens.mjs';
import { createMultiLayerNavigator, RAMPART_SURFACE_OFFSET } from '../nav/pathfinder-3d.mjs';
import { computeCrowdAvoidance, CROWD_RVO } from '../nav/crowd-rvo.mjs';

/** 根据建筑类型、6 态与 Lv.1–3 构建专属古希腊程序化建筑（委派给 Phase 3 buildings-catalog.mjs）。 */
export function buildV2BuildingMesh(b, M) {
  return buildCatalogBuilding(b, M);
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

  const particles = createParticleSystem(root);
  const battle = createBattleLayerV2(root, M, particles);
  const mapLens = createMapLensLayer(root);

  const nav3d = createMultiLayerNavigator(mapV2);
  const grid = nav3d.ground;
  const buildingMeshes = new Map(); // id -> { group, sig }
  const wallMeshes = new Map();     // id -> { group, sig }
  let roadTileMap = new Map();      // "gx,gz" -> road tile
  let currentMapRef = mapV2;

  /**
   * 精确地面/台基站立标高：综合自然地形、市政广场石砌台基（0.22m–0.44m）与铺设石板/夯土路面厚度，
   * 确保市民、雅典娜、执政官与地面守卫在广场及道路上行走时脚底始终稳踩石面，绝不没入地板！
   */
  function surfaceHeightAt(x, z) {
    let h = terrainHeightAt(x, z);
    const blds = currentMapRef?.buildings ?? [];
    for (const b of blds) {
      if (b.type !== 'agora') continue;
      const hw = (b.width ?? 14) * 0.49;
      const hd = (b.depth ?? 14) * 0.49;
      if (Math.abs(x - b.x) <= hw && Math.abs(z - b.z) <= hd) {
        const cond = b.condition ?? 'ruin';
        const plinthH = (cond === 'ruin' || cond === 'burned')
          ? 0.22
          : cond === 'construction'
            ? 0.28
            : 0.28 + (Math.max(1, Math.min(3, b.level ?? 1)) - 1) * 0.08;
        h = Math.max(h, terrainHeightAt(b.x, b.z) + plinthH);
      }
    }
    if (roadTileMap.size > 0) {
      const [rgx, rgz] = toRoadTile(x, z);
      const tile = roadTileMap.get(`${rgx},${rgz}`);
      if (tile && !tile.wrecked) {
        h = Math.max(h, terrainHeightAt(x, z) + (tile.kind === 'stone' ? 0.082 : 0.052));
      }
    }
    return h;
  }

  // 城头多兵驻防与登城增援编队（Layer 0 地面 + Layer 1 4.2m 城头双人并排 RVO 巡防）
  const garrisonRoot = new THREE.Group();
  garrisonRoot.name = 'polis-garrison-v2';
  root.add(garrisonRoot);
  const garrison = new Map();

  // 角色：雅典娜（战略守护顾问）与执政官化身（avatar 模式可见，strategy 战略镜头模式下默认隐藏）
  const athenaFigure = options.assets?.character ? options.assets.character('athena') : buildCharacter(M, 'athena');
  const athena = athenaFigure.root;
  athena.position.set(3.85, surfaceHeightAt(3.85, 0) + 0.015, 0);
  athena.userData.pickKind = 'athena';
  root.add(athena);

  const playerFigure = options.assets?.character ? options.assets.character('player') : buildCharacter(M, 'player');
  const player = playerFigure.root;
  player.position.set(0, surfaceHeightAt(0, 14) + 0.015, 14);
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
    particles,
    battle,
    mapLens,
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
    groundAt: (x, z) => surfaceHeightAt(x, z),
    surfaceHeightAt,
    pickRoots: () => [buildingsRoot, citizensRoot, garrisonRoot, battle.group, flood.group, wallsRoot, terrain.nodesRoot],
  };

  function homePosFor(homeId) {
    const cleanId = String(homeId ?? '').replace(/^b:/, '');
    const b = world.buildings.get(`b:${cleanId}`);
    if (b) return { x: b.x, z: b.z + (b.data.depth ?? 6) * 0.5 + 1.6 };
    return { x: -16, z: -8 };
  }

  function pickAutonomyWaypoint(cit) {
    const blds = world.mapV2?.buildings ?? [];
    // 若市民已受雇于某资源/加工工坊，优先留在自己工坊院前作业，绝不跑去全图找树找矿
    const workId = cit.data?.workId;
    if (workId) {
      const wb = blds.find((x) => x.id === workId && (x.condition === 'standing' || x.condition === 'damaged'));
      if (wb && Math.random() < 0.78) {
        return {
          x: wb.x + (Math.random() - 0.5) * Math.max(2.5, (wb.width ?? 6) * 0.5),
          z: wb.z + (wb.depth ?? 6) * 0.5 + 1.4 + Math.random() * 1.2,
          task: 'work',
        };
      }
    }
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
    const rawSeed = Number.isFinite(Number(data.seed)) ? (Number(data.seed) >>> 0) : hashSeed(data.id);
    const seed = data.female != null ? (((rawSeed & ~1) | (data.female ? 1 : 0)) >>> 0) : rawSeed;
    const look = citizenLook(seed, { age: data.age ?? 'adult', trade: data.trade ?? data.role ?? null });
    const figure = buildCitizen(M, look.spec);
    const home = homePosFor(data.home);
    const r = rng(seed);
    const idx = citizens.size;
    const ang = (idx * 2.15) + r() * 0.4;
    const rad = 2.6 + (idx % 3) * 1.4;
    const sx = home.x + Math.cos(ang) * rad;
    const sz = home.z + Math.sin(ang) * rad;
    const sy = surfaceHeightAt(sx, sz) + 0.015;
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
      activeTask: 'work',
      nudge: { x: 0, z: 0 },
      cargoMesh: null,
      cargoKind: null,
    };
    citizens.set(data.id, entry);
    return true;
  };

  function syncCitizenCargoVisual(cit, liveData) {
    const carryKind = liveData?.carryingAmount > 0 ? liveData.carryingResource : null;
    if (cit.cargoKind === carryKind) return;
    cit.cargoKind = carryKind;
    if (cit.cargoMesh) {
      cit.figure.root.remove(cit.cargoMesh);
      cit.cargoMesh = null;
    }
    if (!carryKind) return;
    let geo;
    let mat;
    if (carryKind === 'timber') {
      geo = new THREE.CylinderGeometry(0.08, 0.08, 1.05, 6);
      geo.rotateZ(Math.PI * 0.5);
      mat = M.wood;
    } else if (carryKind === 'stone' || carryKind === 'metal') {
      geo = new THREE.BoxGeometry(0.36, 0.28, 0.36);
      mat = carryKind === 'metal' ? M.bronze : M.marble;
    } else {
      geo = new THREE.SphereGeometry(0.24, 8, 6);
      geo.scale(1, 1.25, 0.85);
      mat = M.awning;
    }
    const cargo = new THREE.Mesh(geo, mat);
    cargo.position.set(0, 1.25, 0.38);
    cargo.castShadow = true;
    cit.figure.root.add(cargo);
    cit.cargoMesh = cargo;
  }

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
      const baseY = spec.layer === 1
        ? terrainHeightAt(spec.x, spec.z) + TERRAIN_V2.RAMPART_Y + RAMPART_SURFACE_OFFSET
        : surfaceHeightAt(spec.x, spec.z) + 0.015;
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
        pos.y = wp.onStair
          ? nav3d.elevationAt(pos.x, pos.z, wp.layer, wp.stairId)
          : wp.layer === 1
            ? terrainHeightAt(pos.x, pos.z) + TERRAIN_V2.RAMPART_Y + RAMPART_SURFACE_OFFSET
            : surfaceHeightAt(pos.x, pos.z) + 0.015;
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
        // 严格按当前坐标实时求解 18 级石阶踏面 / 4.37m 城头石板 / 广场台基标高（零滞后、零穿模！）
        pos.y = wp.onStair
          ? nav3d.elevationAt(pos.x, pos.z, wp.layer, wp.stairId)
          : wp.layer === 1
            ? terrainHeightAt(pos.x, pos.z) + TERRAIN_V2.RAMPART_Y + RAMPART_SURFACE_OFFSET
            : surfaceHeightAt(pos.x, pos.z) + 0.015;
        s.layer = wp.layer;
        s.walkDist += step;
        const targetYaw = Math.atan2(dx, dz);
        const dYaw = Math.atan2(Math.sin(targetYaw - s.yawNow), Math.cos(targetYaw - s.yawNow));
        s.yawNow += dYaw * Math.min(1, dt * 10);
        s.figure.root.rotation.y = s.yawNow;
      }

      s.figure.pose('walk', wall, { clock: wall, moving: true, distance: s.walkDist, speed });
      s.label.anchor.set(pos.x, pos.y + 2.1, pos.z);
      // 登城石马道窄通道内不施加侧向 RVO 推挤，避免贴墙穿入楼梯护墙
      if (!wp.onStair) {
        rvoAgents.push({ id: s.id, x: pos.x, z: pos.z, vx: s.vx, vz: s.vz, layer: s.layer, laneSign: s.laneSign });
      }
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
    const liveById = new Map((world.mapV2?.livingCitizens ?? []).map((c) => [c.id, c]));
    for (const cit of citizens.values()) {
      const rootObj = cit.figure?.root;
      if (!rootObj) continue;
      const liveData = liveById.get(cit.id) ?? cit.data;
      syncCitizenCargoVisual(cit, liveData);
      const pos = rootObj.position;
      if (wall < cit.waitUntil) {
        pos.y = surfaceHeightAt(pos.x, pos.z) + 0.015;
        const idleAction = cit.activeTask === 'build' ? 'build'
          : liveData?.role === 'woodcutter' ? 'chopWood'
          : liveData?.role === 'mason' || liveData?.role === 'miner' ? 'mineStone'
          : 'idle';
        cit.figure.pose(idleAction, wall, { clock: wall, seed: cit.data.seed ?? 1 });
        cit.label.anchor.set(pos.x, pos.y + 2.05, pos.z);
        continue;
      }

      if (!cit.path || cit.pathIdx >= cit.path.length) {
        const dest = pickAutonomyWaypoint(cit);
        cit.activeTask = dest.task ?? 'work';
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
      pos.y = surfaceHeightAt(pos.x, pos.z) + 0.015;
      const walkAction = cit.cargoKind === 'timber' ? 'carryTimber'
        : cit.cargoKind === 'stone' || cit.cargoKind === 'metal' ? 'carryStone'
        : cit.cargoKind ? 'carrySack'
        : 'walk';
      cit.figure.pose(walkAction, wall, { clock: wall, moving: true, distance: cit.walkDist, speed });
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
    particles.dispose();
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
    currentMapRef = nextMap;
    world.mapV2 = nextMap;
    roadTileMap = new Map();
    for (const r of nextMap.roads ?? []) roadTileMap.set(`${r.gx},${r.gz}`, r);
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
      const wt = String(w.type ?? '').toLowerCase().replace(/_/g, '');
      if (wt === 'watchtower') {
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
    // 同步全部建筑粒子发射点（明火/黑烟/炊烟/施工扬尘）
    const worldEmitters = [];
    for (const entry of buildingMeshes.values()) {
      const ems = entry.group.userData.emitters;
      if (!Array.isArray(ems) || ems.length === 0) continue;
      entry.group.updateMatrixWorld(true);
      const p = new THREE.Vector3();
      for (const em of ems) {
        p.set(em.lx ?? 0, em.ly ?? 1, em.lz ?? 0).applyMatrix4(entry.group.matrixWorld);
        worldEmitters.push({ x: p.x, y: p.y, z: p.z, kind: em.kind, rate: em.rate, radius: em.radius });
      }
    }
    particles.setEmitters(worldEmitters);

    // 城墙拓扑变动（修复缺口/关门/被轰塌）时让城防单位重新规划路线
    for (const s of garrison.values()) s.path = null;
    if (lampsDirty) rebakeLamps();
  }

  let lastParticleWall = null;
  let currentActiveSiege = null;
  world.syncMapV2 = syncMapV2;
  world.syncWarfare = (fleet = [], activeSiege = null) => {
    currentActiveSiege = activeSiege;
    battle.syncFleet(fleet);
    battle.syncSiege(activeSiege);
  };
  world.tick = (nowMs) => {
    flood.tickFlood(nowMs);
    const dtSec = lastParticleWall == null ? 0.016 : Math.min(0.08, Math.max(0.001, (nowMs - lastParticleWall) / 1000));
    lastParticleWall = nowMs;
    battle.step(nowMs, dtSec, currentActiveSiege, world.wallTowers);
    mapLens.step(nowMs);
    for (const entry of buildingMeshes.values()) {
      entry.group.userData.stepIndustry?.(nowMs, dtSec, particles, entry.group.position);
    }
    particles.step(dtSec);
  };

  syncMapV2(mapV2);
  rebakeLamps();
  return world;
}
