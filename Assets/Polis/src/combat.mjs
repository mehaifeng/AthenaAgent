// 独立城邦战斗、城墙远程弓箭防卫与完整因果链街头冲突/执法演艺系统（纯前端 3D 编排）。
// 核心原则：
// 1. 全员走全图碰撞感知 A* 智能寻路 + 实时碰撞防穿模（moveWithCollision），绝不穿墙、绝不穿建筑或喷泉/讲台；
// 2. 步频按真实移动距离（walkDist）与实时移速（speed）严格同步，不滑步；
// 3. 街头冲突六阶段：汇聚起意（approach）→ 口角对峙（quarrel）→ 真实肢体推搡/斗殴（fighting）
//    → 巡逻目击或路人沿真实街巷跑向卫兵报信（messenger）→ 闻讯赶来举矛示警（warning）
//    → 若警告无效则由巡逻卫兵自主逮捕（无需执政官手动下令抓捕）并沿 A* 路径穿城门押送城北「城邦监牢」→ 换统一囚衣收容 → 期满换回常服走出监牢。
import * as THREE from '../vendor/three.bundle.mjs';

const ARROW_FLIGHT_MS = 650;
const RAID_CENTER = Object.freeze({ x: 9.0, z: -49.2 });
const QUARREL_MS = 3200;
const MESSENGER_DELAY_MS = 1800;
const REPORT_MS = 1100;
const WARN_GRACE_MS = 4500;
const COOLDOWN_MS = 2400;
const ENTER_YARD_MS = 1400;
const RAID_ARCHER_LOOKOUT_MS = 1600;
const RAID_GUARD_ALARM_MS = 2600;
const RAID_RETREAT_MS = 3000;

function yawToward(ax, az, bx, bz) {
  return Math.atan2(bx - ax, bz - az);
}

function polylineLength(pts) {
  let total = 0;
  for (let i = 1; i < pts.length; i++) total += Math.hypot(pts[i].x - pts[i - 1].x, pts[i].z - pts[i - 1].z);
  return total;
}

function pointAtDistance(pts, dist) {
  if (!pts || pts.length === 0) return { x: 0, z: 0, dir: 0 };
  if (pts.length === 1) return { x: pts[0].x, z: pts[0].z, dir: 0 };
  let left = Math.max(0, dist);
  for (let i = 1; i < pts.length; i++) {
    const a = pts[i - 1];
    const b = pts[i];
    const seg = Math.hypot(b.x - a.x, b.z - a.z);
    if (left <= seg || i === pts.length - 1) {
      const u = seg > 1e-5 ? Math.min(1, left / seg) : 1;
      return {
        x: a.x + (b.x - a.x) * u,
        z: a.z + (b.z - a.z) * u,
        dir: Math.atan2(b.x - a.x, b.z - a.z),
      };
    }
    left -= seg;
  }
  const last = pts[pts.length - 1];
  return { x: last.x, z: last.z, dir: 0 };
}

/**
 * 碰撞感知 A* 智能单步推进：自动绕行闭合城墙（穿过城门洞）、建筑、喷泉、雕塑与树干，
 * 并累加真实移动距离 walkDist 与实时移速 actualSpeed，确保脚步节奏与位移 1:1 匹配。
 */
function moveEntitySmart(entity, tx, tz, speed, dt, world, wall) {
  const nav = world?.navigator;
  const totalDist = Math.hypot(tx - entity.x, tz - entity.z);
  if (totalDist <= 0.12) {
    entity.actualSpeed = 0;
    return totalDist;
  }

  let wpX = tx;
  let wpZ = tz;
  if (nav) {
    const needReplan = !entity._path
      || entity._pathNavVer !== nav.version
      || !entity._pathGoal
      || Math.hypot(entity._pathGoal.x - tx, entity._pathGoal.z - tz) > 1.5
      || (wall - (entity._pathAt ?? -Infinity)) > 1400;
    if (needReplan) {
      const path = nav.findPath({ x: entity.x, z: entity.z }, { x: tx, z: tz });
      entity._path = path && path.length >= 2 ? path : [{ x: entity.x, z: entity.z }, { x: tx, z: tz }];
      entity._pathIdx = 1;
      entity._pathGoal = { x: tx, z: tz };
      entity._pathAt = wall;
      entity._pathNavVer = nav.version;
    }
    while (entity._pathIdx < entity._path.length - 1) {
      const curWp = entity._path[entity._pathIdx];
      if (Math.hypot(curWp.x - entity.x, curWp.z - entity.z) < 0.45) entity._pathIdx++;
      else break;
    }
    const wp = entity._path[Math.min(entity._pathIdx, entity._path.length - 1)];
    wpX = wp.x;
    wpZ = wp.z;

    const res = nav.moveWithCollision(entity, wpX, wpZ, speed, dt);
    if (res.moved > 0.002) {
      entity.yaw = Math.atan2(res.x - entity.x, res.z - entity.z);
      entity.x = res.x;
      entity.z = res.z;
      entity.walkDist = (entity.walkDist ?? 0) + res.moved;
      entity.actualSpeed = res.moved / Math.max(0.001, dt);
    } else {
      // 若局部被阻挡，立即强制下帧重算路径绕开
      entity._pathAt = -Infinity;
      entity.actualSpeed = 0;
    }
    return Math.hypot(tx - entity.x, tz - entity.z);
  }

  // 无导航网格（纯最小夹具）退回直接步进
  const step = Math.min(totalDist, speed * dt);
  const dx = tx - entity.x;
  const dz = tz - entity.z;
  entity.x += (dx / totalDist) * step;
  entity.z += (dz / totalDist) * step;
  entity.yaw = Math.atan2(dx, dz);
  entity.walkDist = (entity.walkDist ?? 0) + step;
  entity.actualSpeed = step / Math.max(0.001, dt);
  return totalDist - step;
}

function buildEscortRoute(startX, startZ, world) {
  const gate = world?.layout?.gate ?? RAID_CENTER;
  const prisonGate = world?.prison?.gatePoint ?? { x: gate.x + 13, z: gate.z - 8 };
  if (world?.navigator) {
    const smart = world.navigator.findPath({ x: startX, z: startZ }, prisonGate, { maxNodes: 14000 });
    if (smart && smart.length >= 2) return smart;
  }
  const pts = [{ x: startX, z: startZ }];
  if (world?.layout?.route) {
    const streetPath = world.layout.route(`pt:${startX.toFixed(1)},${startZ.toFixed(1)}`, 'gate');
    for (const p of streetPath) {
      const last = pts[pts.length - 1];
      if (Math.hypot(p.x - last.x, p.z - last.z) > 0.35) pts.push({ x: p.x, z: p.z });
    }
  } else {
    pts.push({ x: gate.x, z: gate.z });
  }
  const outsideGateZ = gate.z - 2.6;
  pts.push({ x: gate.x, z: outsideGateZ });
  pts.push({ x: prisonGate.x, z: Math.max(outsideGateZ, prisonGate.z + 0.6) });
  pts.push({ x: prisonGate.x, z: prisonGate.z });
  return pts;
}

function readCitizenPos(cit, fallbackX, fallbackZ) {
  const rp = cit?.figure?.root?.position;
  if (rp && cit?.figure?.root?.visible && Number.isFinite(rp.x) && Number.isFinite(rp.z)) {
    return { x: rp.x, z: rp.z, real: true };
  }
  if (cit?.pos && Number.isFinite(cit.pos.x) && Number.isFinite(cit.pos.z)) {
    return { x: cit.pos.x, z: cit.pos.z, real: true };
  }
  const home = cit?.plan?.home?.point;
  if (home && Number.isFinite(home.x) && Number.isFinite(home.z)) {
    return { x: home.x, z: home.z, real: false };
  }
  return { x: fallbackX, z: fallbackZ, real: false };
}

/**
 * 纯无状态快照计算接口（保留兼容单测与静态预览；真实运行时由 createCombatDirector 驱动完整六阶段因果演艺）。
 */
export function resolveStreetConflictRoles(conflicts, citizensMap) {
  const overrides = new Map();
  for (const c of conflicts ?? []) {
    if (c.resolved) continue;
    const kind = String(c.kind ?? '').toLowerCase();
    if (kind !== 'shove' && kind !== 'brawl') continue;

    const ax = Number(c.x) || 0;
    const az = Number(c.z) || 0;
    const actor = c.aggressorIds?.[0] ?? c.actorId;
    const victim = c.victimIds?.[0] ?? c.victimId;
    const escalated = kind === 'brawl';
    const arresting = Boolean(c.guardDispatched && escalated && Number(c.severity ?? 1) >= 3) || String(c.status ?? '').toLowerCase() === 'arresting';

    if (actor) {
      overrides.set(actor, {
        role: arresting ? 'arrested' : 'aggressor',
        action: arresting ? 'arrest' : escalated ? 'brawl' : 'shove',
        poseT: 360,
        style: arresting ? { restrained: true, moving: true } : {},
        x: ax - 0.56,
        z: az,
        faceX: ax + 0.56,
        faceZ: az,
        incidentId: c.id,
        bubble: arresting ? '放开我！我只是气不过……' : escalated ? '别以为我怕你！' : '让开，别挡我的路！',
      });
    }
    if (victim) {
      overrides.set(victim, {
        role: 'victim',
        action: escalated ? 'brawl' : 'hurt',
        poseT: 320,
        style: {},
        x: ax + 0.56,
        z: az,
        faceX: ax - 0.56,
        faceZ: az,
        incidentId: c.id,
        bubble: null,
      });
    }

    let mediators = 0;
    let gawkers = 0;
    for (const [id, cit] of citizensMap) {
      if (id === actor || id === victim || overrides.has(id)) continue;
      const px = cit.figure?.root?.position?.x ?? cit.pos?.x ?? cit.plan?.home?.point?.x ?? 999;
      const pz = cit.figure?.root?.position?.z ?? cit.pos?.z ?? cit.plan?.home?.point?.z ?? 999;
      const dist = Math.hypot(px - ax, pz - az);
      if (dist > 14) continue;
      if (mediators < 1 && !arresting) {
        mediators++;
        overrides.set(id, {
          role: 'mediator',
          action: 'mediate',
          style: {},
          x: ax,
          z: az + 1.35,
          faceX: ax,
          faceZ: az,
          incidentId: c.id,
          bubble: null,
        });
      } else if (gawkers < 2) {
        const angle = (gawkers - 0.5) * 0.85 + Math.PI * 0.55;
        gawkers++;
        overrides.set(id, {
          role: 'gawker',
          action: 'gawk',
          style: { seed: cit.data?.seed ?? gawkers },
          x: ax + Math.cos(angle) * 2.8,
          z: az + Math.sin(angle) * 2.8,
          faceX: ax,
          faceZ: az,
          incidentId: c.id,
          bubble: null,
        });
      }
    }
  }
  return overrides;
}

export function createCombatDirector(scene, assets, M, options = {}) {
  const root = new THREE.Group();
  root.name = 'polis-combat';
  scene.add(root);

  const onFeedEntry = typeof options.onFeedEntry === 'function' ? options.onFeedEntry : null;
  const onAutoArrest = typeof options.onAutoArrest === 'function' ? options.onAutoArrest : null;
  const guards = new Map();
  const raiders = new Map();
  const arrows = [];
  const streetDramas = new Map();
  const finishedIncidents = new Set();
  const raidDramas = new Map();
  const prisonSlots = new Map();
  const wasDetained = new Set();
  const releases = new Map();

  const _prevPos = new THREE.Vector3();
  const _lookPos = new THREE.Vector3();
  // 巡逻路径点全部落在城内宽阔主街口
  const patrolWaypoints = [
    { x: -9, z: 9 },
    { x: 9, z: 9 },
    { x: 9, z: -9 },
    { x: -9, z: -9 },
    { x: -9, z: -27 },
    { x: 9, z: -27 },
  ];

  function emitFeed(text, kind = 'street', speaker = null) {
    if (text && onFeedEntry) onFeedEntry(text, kind, speaker);
  }

  function buildArrowMesh() {
    const g = new THREE.Group();
    const shaft = new THREE.Mesh(new THREE.CylinderGeometry(0.014, 0.014, 0.72, 5).rotateX(Math.PI / 2), M.wood);
    const tip = new THREE.Mesh(new THREE.ConeGeometry(0.032, 0.12, 4).rotateX(Math.PI / 2), M.bronze);
    tip.position.z = 0.4;
    const fletch = new THREE.Mesh(new THREE.BoxGeometry(0.09, 0.01, 0.14), M.accent);
    fletch.position.z = -0.32;
    fletch.userData.accent = true;
    g.add(shaft, tip, fletch);
    return g;
  }

  function spawnArrow(from, to, wall) {
    const mesh = buildArrowMesh();
    mesh.position.copy(from);
    root.add(mesh);
    arrows.push({ mesh, from: from.clone(), to: to.clone(), start: wall, end: wall + ARROW_FLIGHT_MS });
  }

  function syncGuards(guardList, world) {
    const want = new Map((guardList ?? []).map((g) => [g.id, g]));
    for (const [id, entry] of guards) {
      if (want.has(id)) continue;
      root.remove(entry.figure.root);
      guards.delete(id);
    }
    const allTowers = world?.allWallTowers?.length ? world.allWallTowers : (world?.wallTowers ?? []);
    const rampartRoutes = world?.layout?.rampartRoutes ?? [];
    let archerIdx = 0;
    for (const [id, data] of want) {
      if (guards.has(id)) continue;
      const isArcher = data.role === 'wall_archer';
      const figure = assets.figure(isArcher ? 'figure.archer' : 'figure.guard');
      let hx = Number(data.x) || 0;
      let hz = Number(data.z) || 0;
      let hy = 0.012;
      let assignedRoute = null;
      let assignedTower = null;
      if (isArcher && rampartRoutes.length) {
        const idx = archerIdx++;
        assignedRoute = rampartRoutes[idx % rampartRoutes.length];
        assignedTower = allTowers.find((t) => t.id === assignedRoute.towerId) ?? allTowers[idx % Math.max(1, allTowers.length)] ?? null;
        const startPt = assignedRoute.points[Math.min(1, assignedRoute.points.length - 1)] ?? assignedRoute.points[0];
        hx = startPt.x;
        hz = startPt.z;
        hy = assignedRoute.y ?? assignedTower?.deckY ?? 3.76;
      } else if (isArcher && allTowers.length) {
        const west = data.station === 'wall_west';
        const tw = allTowers.find((t) => t.id === (west ? 'wall_west' : 'wall_east')) ?? allTowers[0];
        assignedTower = tw;
        hx = tw.x;
        hz = tw.z;
        hy = tw.deckY ?? 3.84;
      } else if (!isArcher && world?.navigator) {
        const safe = world.navigator.nearestWalkable({ x: hx, z: hz });
        hx = safe.x;
        hz = safe.z;
      }
      figure.root.position.set(hx, hy, hz);
      root.add(figure.root);
      guards.set(id, {
        id,
        name: data.name ?? (isArcher ? '城墙守卫' : '巡逻卫兵'),
        role: data.role,
        station: data.station,
        seed: data.seed ?? 1,
        figure,
        home: { x: hx, y: hy, z: hz },
        pos: { x: hx, y: hy, z: hz, walkDist: 0, actualSpeed: 0 },
        yaw: isArcher ? Math.PI : 0,
        action: 'idle',
        actionStart: 0,
        bubble: null,
        lastShot: -Infinity,
        patrolIndex: Math.abs(data.seed ?? 1) % patrolWaypoints.length,
        rampartRoute: assignedRoute,
        rampartTower: assignedTower,
        rampartMode: 'patrol', // 'patrol' | 'to_tower_top' | 'descending' | 'ground_rounds' | 'to_tower_door' | 'ascending'
        rampartIdx: 0,
        rampartDir: 1,
        rampartPauseUntil: 0,
        rampartLaps: 0,
        rampartStairUntil: 0,
        groundGoal: null,
        assignedDramaId: null,
        listeningTo: null,
      });
    }
  }

  function findNearestPatrolGuard(x, z, excludeBusy = true) {
    let best = null;
    let bestDist = Infinity;
    for (const g of guards.values()) {
      if (g.role === 'wall_archer') continue;
      if (excludeBusy && g.assignedDramaId) continue;
      const d = Math.hypot(g.pos.x - x, g.pos.z - z);
      if (d < bestDist) {
        bestDist = d;
        best = g;
      }
    }
    if (!best && excludeBusy) return findNearestPatrolGuard(x, z, false);
    return best ? { guard: best, dist: bestDist } : null;
  }

  function assignPrisonSlot(citizenId, yardCount) {
    if (prisonSlots.has(citizenId)) return prisonSlots.get(citizenId) % Math.max(1, yardCount);
    const used = new Set(prisonSlots.values());
    for (let i = 0; i < yardCount; i++) {
      if (!used.has(i)) {
        prisonSlots.set(citizenId, i);
        return i;
      }
    }
    const slot = prisonSlots.size % Math.max(1, yardCount);
    prisonSlots.set(citizenId, slot);
    return slot;
  }

  function pickNearbyCitizen(citizensMap, usedIds, cx, cz, maxDist = 20) {
    let best = null;
    let bestDist = maxDist;
    for (const [id, cit] of citizensMap) {
      if (usedIds.has(id) || cit.data?.detained || (!cit.figure && !cit.pos)) continue;
      const p = readCitizenPos(cit, 999, 999);
      const d = Math.hypot(p.x - cx, p.z - cz);
      if (d < bestDist) {
        bestDist = d;
        best = {
          id,
          name: cit.data?.name ?? id,
          x: p.x,
          z: p.z,
          yaw: cit.figure?.root?.rotation?.y ?? 0,
          seed: cit.data?.seed ?? 1,
          walkDist: cit.walkDist ?? 0,
          actualSpeed: 0,
        };
      }
    }
    return best;
  }

  function createStreetDrama(c, citizensMap, world, wall) {
    const aggrId = c.aggressorIds?.[0] ?? c.actorId ?? null;
    const victimId = c.victimIds?.[0] ?? c.victimId ?? null;
    const aggrCit = aggrId ? citizensMap.get(aggrId) : null;
    const vicCit = victimId ? citizensMap.get(victimId) : null;
    const fx = Number(c.x) || 0;
    const fz = Number(c.z) || 0;

    const aPos = readCitizenPos(aggrCit, fx - 1.8, fz);
    const vPos = readCitizenPos(vicCit, fx + 1.8, fz);

    let spotX = fx;
    let spotZ = fz;
    if (aPos.real && vPos.real && Math.hypot(aPos.x - vPos.x, aPos.z - vPos.z) <= 22) {
      const mx = (aPos.x + vPos.x) / 2;
      const mz = (aPos.z + vPos.z) / 2;
      if (!world?.layout?.walkable || world.layout.walkable({ x: mx, z: mz })) {
        spotX = mx;
        spotZ = mz;
      }
    }
    if (world?.navigator) {
      const safe = world.navigator.nearestWalkable({ x: spotX, z: spotZ });
      spotX = safe.x;
      spotZ = safe.z;
    }

    const used = new Set([aggrId, victimId].filter(Boolean));
    const mediator = pickNearbyCitizen(citizensMap, used, spotX, spotZ, 18);
    if (mediator) used.add(mediator.id);
    const gawkers = [];
    for (let i = 0; i < 2; i++) {
      const g = pickNearbyCitizen(citizensMap, used, spotX, spotZ, 18);
      if (!g) break;
      used.add(g.id);
      const angle = (i === 0 ? 0.65 : 2.35);
      const rawGoal = { x: spotX + Math.cos(angle) * 2.9, z: spotZ + Math.sin(angle) * 2.9 };
      const goal = world?.navigator ? world.navigator.nearestWalkable(rawGoal, 3) : rawGoal;
      gawkers.push({ ...g, goalX: goal.x, goalZ: goal.z });
    }

    const aName = aggrCit?.data?.name ?? '市民甲';
    const vName = vicCit?.data?.name ?? '市民乙';
    const drama = {
      id: c.id,
      kind: String(c.kind ?? 'shove').toLowerCase() === 'brawl' ? 'brawl' : 'shove',
      cause: c.cause || '',
      spot: { x: spotX, z: spotZ },
      baseAngle: 0,
      phase: 'approach', // approach | quarrel | fighting | cooldown | escorting | entering_yard
      phaseStart: wall,
      fightStart: 0,
      aggr: aggrId ? { id: aggrId, name: aName, x: aPos.x, z: aPos.z, yaw: yawToward(aPos.x, aPos.z, spotX, spotZ), seed: aggrCit?.data?.seed ?? 1, walkDist: aggrCit?.walkDist ?? 0, actualSpeed: 0 } : null,
      victim: victimId ? { id: victimId, name: vName, x: vPos.x, z: vPos.z, yaw: yawToward(vPos.x, vPos.z, spotX, spotZ), seed: vicCit?.data?.seed ?? 2, walkDist: vicCit?.walkDist ?? 0, actualSpeed: 0 } : null,
      mediator,
      messenger: null,
      gawkers,
      alertedGuardId: null,
      alertMethod: null,
      guardArrivedAt: 0,
      autoArrestFired: false,
      escortRoute: null,
      escortTotalLen: 0,
      escortDist: 0,
      escortStage: null,
      yardSlot: 0,
      yardPoint: null,
      fedFight: false,
      fedEscort: false,
    };
    if (drama.cause) emitFeed(`${aName}与${vName}因${drama.cause}在街上碰面起了争执。`, 'street', '街巷纠纷');
    else emitFeed(`${aName}与${vName}在街头正面碰上，气氛剑拔弩张。`, 'street', '街巷纠纷');
    return drama;
  }

  function startEscort(drama, world, wall) {
    if (drama.phase === 'escorting' || drama.phase === 'entering_yard') return;
    drama.phase = 'escorting';
    drama.phaseStart = wall;
    drama.escortStage = 'approaching_suspect';
    drama.messenger = null;
    drama.gawkers = [];
    drama.mediator = null;

    let guard = drama.alertedGuardId ? guards.get(drama.alertedGuardId) : null;
    if (!guard && drama.aggr) {
      const picked = findNearestPatrolGuard(drama.aggr.x, drama.aggr.z, true);
      guard = picked?.guard ?? null;
    }
    if (guard) {
      drama.alertedGuardId = guard.id;
      guard.assignedDramaId = drama.id;
      guard.listeningTo = null;
    }
    if (drama.aggr) {
      drama.escortRoute = buildEscortRoute(drama.aggr.x, drama.aggr.z, world);
      drama.escortTotalLen = Math.max(0.5, polylineLength(drama.escortRoute));
      drama.escortDist = 0;
      const yardCount = world?.prison?.yardPoints?.length ?? 4;
      drama.yardSlot = assignPrisonSlot(drama.aggr.id, yardCount);
      drama.yardPoint = world?.prison?.yardPoints?.[drama.yardSlot] ?? null;
    }
  }

  function cleanupDrama(drama) {
    if (drama.alertedGuardId) {
      const g = guards.get(drama.alertedGuardId);
      if (g && g.assignedDramaId === drama.id) {
        g.assignedDramaId = null;
        g.listeningTo = null;
      }
    }
    finishedIncidents.add(drama.id);
    streetDramas.delete(drama.id);
  }

  function syncRaiders(activeRaid, resolvedRaid, wall, world) {
    const gatePos = world?.layout?.gate ?? RAID_CENTER;
    if (activeRaid) {
      let rd = raidDramas.get(activeRaid.id);
      if (!rd) {
        rd = { id: activeRaid.id, startedAt: wall, archerAlerted: false, guardAlerted: false, retreating: false, retreatStart: 0 };
        raidDramas.set(activeRaid.id, rd);
        emitFeed('城墙哨塔发现黑帆海盗自北境潜近，瞭望弓兵正在辨识敌情！', 'warn', '城防哨塔');
      }
      const count = 4;
      for (let i = 0; i < count; i++) {
        const id = `${activeRaid.id}:raider_${i}`;
        if (raiders.has(id)) continue;
        const figure = assets.figure('figure.raider');
        const sx = gatePos.x + (i - 1.5) * 2.2;
        const sz = gatePos.z - 12.0 - (i % 2) * 2.2;
        figure.root.position.set(sx, 0.012, sz);
        root.add(figure.root);
        raiders.set(id, {
          id,
          raidId: activeRaid.id,
          name: `海盗劫掠者 #${i + 1}`,
          figure,
          pos: { x: sx, y: 0.012, z: sz, walkDist: 0, actualSpeed: 0 },
          target: { x: gatePos.x + (i - 1.5) * 1.1, z: gatePos.z + 2.6 },
          yaw: 0,
          state: 'charge',
          stateStart: wall,
          hits: 0,
        });
      }
      return rd;
    }

    if (raiders.size > 0) {
      const firstRaider = raiders.values().next().value;
      const rd = firstRaider ? raidDramas.get(firstRaider.raidId) : null;
      if (rd && !rd.retreating) {
        rd.retreating = true;
        rd.retreatStart = wall;
        emitFeed(resolvedRaid?.outcome === 'repelled'
          ? '海盗在箭雨与卫队合击下阵脚大乱，正狼狈向北溃逃！'
          : '海盗劫掠后仓皇撤离城门。', 'street', '北城防务');
        for (const r of raiders.values()) {
          if (r.state !== 'fall') {
            r.state = 'retreat';
            r.stateStart = wall;
            r.target = { x: gatePos.x + (r.pos.x >= gatePos.x ? 2.0 : -2.0), z: gatePos.z - 18 };
          }
        }
      }
      if (!rd || wall - rd.retreatStart >= RAID_RETREAT_MS) {
        for (const r of raiders.values()) root.remove(r.figure.root);
        raiders.clear();
        if (rd) raidDramas.delete(rd.id);
      }
      return rd;
    }
    return null;
  }

  function step({ wall, dtMs, conflicts, world, getTier = null, streetCitizens = null }) {
    const dt = Math.min(0.1, Math.max(0.001, dtMs / 1000));
    const citizensMap = streetCitizens ?? world?.citizens ?? new Map();
    const list = conflicts ?? [];
    const byId = new Map(list.map((c) => [c.id, c]));
    const active = list.filter((c) => !c.resolved);
    const activeRaid = active.find((c) => String(c.kind ?? '').toLowerCase() === 'raid') ?? null;
    const resolvedRaid = list.find((c) => c.resolved && String(c.kind ?? '').toLowerCase() === 'raid') ?? null;

    // 1. 同步街头冲突剧目生命周期
    for (const c of active) {
      const kind = String(c.kind ?? '').toLowerCase();
      if (kind !== 'shove' && kind !== 'brawl') continue;
      if (!streetDramas.has(c.id) && !finishedIncidents.has(c.id)) {
        streetDramas.set(c.id, createStreetDrama(c, citizensMap, world, wall));
      }
    }
    for (const [id, drama] of [...streetDramas.entries()]) {
      const latest = byId.get(id);
      if (latest && latest.resolved) {
        const outcome = String(latest.outcome ?? '').toLowerCase();
        if (outcome === 'arrested' || (drama.aggr && citizensMap.get(drama.aggr.id)?.data?.detained)) {
          startEscort(drama, world, wall);
        } else if (drama.phase !== 'cooldown' && drama.phase !== 'escorting' && drama.phase !== 'entering_yard') {
          drama.phase = 'cooldown';
          drama.phaseStart = wall;
          drama.messenger = null;
          emitFeed(`${drama.aggr?.name ?? '双方'}听从劝解停手，街头风波平息。`, 'street', '街巷调停');
        }
      } else if (!latest) {
        if (drama.aggr && citizensMap.get(drama.aggr.id)?.data?.detained) {
          startEscort(drama, world, wall);
        } else if (drama.phase !== 'cooldown' && drama.phase !== 'escorting' && drama.phase !== 'entering_yard') {
          drama.phase = 'cooldown';
          drama.phaseStart = wall;
        }
      }
    }

    // 2. 推进街头冲突剧目 & 生成市民覆盖
    const streetOverrides = new Map();
    const activeEscortIds = new Set();

    for (const drama of [...streetDramas.values()]) {
      const a = drama.aggr;
      const v = drama.victim;
      const elapsed = wall - drama.phaseStart;

      // 阶段 1：汇聚起意（走 A* 路径避障靠拢，绝不穿墙）
      if (drama.phase === 'approach') {
        const axGoal = drama.spot.x - 0.65;
        const vxGoal = drama.spot.x + 0.65;
        let aRem = 0;
        let vRem = 0;
        if (a) aRem = moveEntitySmart(a, axGoal, drama.spot.z, 3.0, dt, world, wall);
        if (v) vRem = moveEntitySmart(v, vxGoal, drama.spot.z, 3.0, dt, world, wall);
        if ((aRem < 0.35 && vRem < 0.35) || elapsed > 5500) {
          drama.phase = 'quarrel';
          drama.phaseStart = wall;
        }
        if (a) {
          const moving = a.actualSpeed > 0.15;
          streetOverrides.set(a.id, {
            role: 'aggressor', action: moving ? (a.actualSpeed > 2.6 ? 'run' : 'walk') : 'protest', poseT: elapsed,
            style: moving ? { distance: a.walkDist, speed: a.actualSpeed, seed: a.seed } : { seed: a.seed },
            x: a.x, z: a.z, faceX: v ? v.x : drama.spot.x, faceZ: v ? v.z : drama.spot.z,
            incidentId: drama.id, bubble: '站住！把话说清楚！',
          });
        }
        if (v) {
          const moving = v.actualSpeed > 0.15;
          streetOverrides.set(v.id, {
            role: 'victim', action: moving ? 'walk' : 'talk', poseT: elapsed,
            style: moving ? { distance: v.walkDist, speed: v.actualSpeed, seed: v.seed } : { speaker: true, seed: v.seed },
            x: v.x, z: v.z, faceX: a ? a.x : drama.spot.x, faceZ: a ? a.z : drama.spot.z,
            incidentId: drama.id, bubble: null,
          });
        }
        continue;
      }

      // 阶段 2：口角对峙
      if (drama.phase === 'quarrel') {
        if (elapsed >= QUARREL_MS) {
          drama.phase = 'fighting';
          drama.phaseStart = wall;
          drama.fightStart = wall;
          if (!drama.fedFight) {
            drama.fedFight = true;
            emitFeed(`${a?.name ?? '市民'}与${v?.name ?? '市民'}口角激化，当街${drama.kind === 'brawl' ? '挥拳扭打' : '推搡'}起来！`, 'warn', '街头冲突');
          }
        }
        const turnA = Math.floor(elapsed / 1600) % 2 === 0;
        if (a) {
          streetOverrides.set(a.id, {
            role: 'aggressor', action: 'protest', poseT: elapsed, style: { seed: a.seed },
            x: a.x, z: a.z, faceX: v ? v.x : drama.spot.x, faceZ: v ? v.z : drama.spot.z,
            incidentId: drama.id, bubble: turnA ? '少装糊涂，今天必须给个交代！' : null,
          });
        }
        if (v) {
          streetOverrides.set(v.id, {
            role: 'victim', action: 'talk', poseT: elapsed, style: { speaker: !turnA, seed: v.seed },
            x: v.x, z: v.z, faceX: a ? a.x : drama.spot.x, faceZ: a ? a.z : drama.spot.z,
            incidentId: drama.id, bubble: !turnA ? '你讲不讲理？别血口喷人！' : null,
          });
        }
        continue;
      }

      // 阶段 3：真实肢体推搡与斗殴 + 劝架/围观 + 报信 + 卫兵警告无效后自主逮捕
      if (drama.phase === 'fighting') {
        const fightElapsed = Math.max(0, wall - drama.fightStart);
        const talkSlot = Math.floor(fightElapsed / 2800) % 4;
        const guard = drama.alertedGuardId ? guards.get(drama.alertedGuardId) : null;
        const guardWarned = !!(guard && drama.guardArrivedAt > 0);

        // 卫兵警告超时仍不停手 → 卫兵自主依法逮捕并押送（无需执政官手动下令）
        if (guardWarned && !drama.autoArrestFired && wall - drama.guardArrivedAt >= WARN_GRACE_MS) {
          drama.autoArrestFired = true;
          emitFeed(`巡逻卫兵「${guard.name}」警告无效，「${a?.name ?? '滋事者'}」仍拒不停手，卫兵当场依法逮捕并押往城北监牢！`, 'warn', guard.name);
          onAutoArrest?.(drama.id);
          startEscort(drama, world, wall);
          continue;
        }

        // 严格保持双人最小安全体距（>= 0.84m），手臂挥拳/推搡清晰可见且躯干绝不穿模
        if (a && v) {
          let ax = drama.spot.x;
          let az = drama.spot.z;
          let vx = drama.spot.x;
          let vz = drama.spot.z;
          let aAction = 'brawl';
          let aPoseT = fightElapsed;
          let vAction = 'brawl';
          let vPoseT = fightElapsed + 420;

          if (drama.kind === 'shove') {
            const period = 1700;
            const ph = fightElapsed % period;
            const halfGap = 0.62;
            const lunge = ph < 950 ? 0.22 * Math.sin((ph / 950) * Math.PI) : 0;
            const recoil = ph >= 260 && ph < 960 ? 0.34 * Math.sin(((ph - 260) / 700) * Math.PI) : 0;
            ax = drama.spot.x - halfGap + lunge;
            vx = drama.spot.x + halfGap + recoil;
            az = drama.spot.z;
            vz = drama.spot.z;
            if (ph < 950) { aAction = 'shove'; aPoseT = ph; }
            else { aAction = 'protest'; aPoseT = ph; }
            if (ph >= 260 && ph < 960) { vAction = 'hurt'; vPoseT = ph - 260; }
            else { vAction = 'protest'; vPoseT = ph; }
          } else {
            const theta = drama.baseAngle + 0.24 * Math.sin(fightElapsed / 1450);
            const ux = Math.cos(theta);
            const uz = Math.sin(theta);
            const exMs = fightElapsed % 2400;
            const halfGap = 0.54;
            let aPush = 0;
            let vPush = 0;
            if (exMs >= 680 && exMs < 1360) {
              const k = Math.sin(((exMs - 680) / 680) * Math.PI);
              aPush = 0.12 * k;
              vPush = 0.26 * k;
              aAction = 'brawl'; aPoseT = fightElapsed;
              vAction = 'hurt'; vPoseT = exMs - 680;
            } else if (exMs >= 1720) {
              const k = Math.sin(((exMs - 1720) / 680) * Math.PI);
              vPush = -0.12 * k;
              aPush = -0.26 * k;
              vAction = 'brawl'; vPoseT = fightElapsed + 360;
              aAction = 'hurt'; aPoseT = exMs - 1720;
            } else {
              aAction = 'brawl'; aPoseT = fightElapsed;
              vAction = 'brawl'; vPoseT = fightElapsed + 480;
            }
            ax = drama.spot.x - ux * halfGap + ux * aPush;
            az = drama.spot.z - uz * halfGap + uz * aPush;
            vx = drama.spot.x + ux * halfGap + ux * vPush;
            vz = drama.spot.z + uz * halfGap + uz * vPush;
          }

          // 若位移点不慎落入障碍则保持在上一安全可站位，杜绝穿进墙体/喷泉
          if (!world?.layout?.walkable || world.layout.walkable({ x: ax, z: az })) { a.x = ax; a.z = az; }
          if (!world?.layout?.walkable || world.layout.walkable({ x: vx, z: vz })) { v.x = vx; v.z = vz; }

          streetOverrides.set(a.id, {
            role: 'aggressor', action: aAction, poseT: aPoseT, style: { seed: a.seed },
            x: a.x, z: a.z, faceX: v.x, faceZ: v.z, incidentId: drama.id,
            bubble: guardWarned && wall - drama.guardArrivedAt > 2400
              ? '少管闲事！我非教训他不可！'
              : (!guardWarned && talkSlot === 0) ? (drama.kind === 'brawl' ? '看招，别以为我怕你！' : '滚开，别挡我的路！') : null,
          });
          streetOverrides.set(v.id, {
            role: 'victim', action: vAction, poseT: vPoseT, style: { seed: v.seed },
            x: v.x, z: v.z, faceX: a.x, faceZ: a.z, incidentId: drama.id,
            bubble: (!guardWarned && talkSlot === 1) ? (drama.kind === 'brawl' ? '你先动的手！' : '喂！你凭什么推人！') : null,
          });
        }

        if (drama.mediator) {
          const med = drama.mediator;
          const rem = moveEntitySmart(med, drama.spot.x, drama.spot.z + 1.5, 2.7, dt, world, wall);
          const moving = rem > 0.22 && med.actualSpeed > 0.15;
          streetOverrides.set(med.id, {
            role: 'mediator', action: moving ? 'walk' : 'mediate', poseT: fightElapsed,
            style: moving ? { distance: med.walkDist, speed: med.actualSpeed, seed: med.seed } : { seed: med.seed },
            x: med.x, z: med.z, faceX: drama.spot.x, faceZ: drama.spot.z, incidentId: drama.id,
            bubble: (!guardWarned && !moving && talkSlot === 2) ? '两位快住手，同城邻里别伤和气！' : null,
          });
        }

        for (const gk of drama.gawkers) {
          const rem = moveEntitySmart(gk, gk.goalX, gk.goalZ, 2.3, dt, world, wall);
          const moving = rem > 0.22 && gk.actualSpeed > 0.15;
          streetOverrides.set(gk.id, {
            role: 'gawker', action: moving ? 'walk' : 'gawk', poseT: fightElapsed,
            style: moving ? { distance: gk.walkDist, speed: gk.actualSpeed, seed: gk.seed } : { seed: gk.seed },
            x: gk.x, z: gk.z, faceX: drama.spot.x, faceZ: drama.spot.z, incidentId: drama.id,
            bubble: null,
          });
        }

        // 真实目击与路人沿 A* 街巷跑去通知巡逻卫兵
        if (!drama.alertedGuardId) {
          const nearby = findNearestPatrolGuard(drama.spot.x, drama.spot.z, true);
          if (nearby && nearby.dist <= 14.0 && drama.messenger?.state !== 'reporting') {
            drama.alertedGuardId = nearby.guard.id;
            drama.alertMethod = 'witnessed';
            drama.messenger = null;
            nearby.guard.listeningTo = null;
            nearby.guard.assignedDramaId = drama.id;
            emitFeed(`巡逻卫兵「${nearby.guard.name}」在附近巡街时目击斗殴，正持矛赶往现场！`, 'street', nearby.guard.name);
          } else if (fightElapsed >= MESSENGER_DELAY_MS && nearby) {
            if (!drama.messenger) {
              const used = new Set([a?.id, v?.id, drama.mediator?.id, ...drama.gawkers.map((g) => g.id)].filter(Boolean));
              const runner = pickNearbyCitizen(citizensMap, used, drama.spot.x, drama.spot.z, 22)
                ?? (drama.gawkers.length > 0 ? drama.gawkers.pop() : null);
              if (runner) {
                drama.messenger = {
                  ...runner,
                  state: 'running_to_guard',
                  targetGuardId: nearby.guard.id,
                  reportStart: 0,
                };
                emitFeed(`路人「${runner.name}」目睹当街斗殴，正飞奔去通知巡逻卫兵！`, 'street', runner.name);
              }
            }
            const ms = drama.messenger;
            const tg = ms ? guards.get(ms.targetGuardId) : null;
            if (ms && tg) {
              if (ms.state === 'running_to_guard') {
                const rem = moveEntitySmart(ms, tg.pos.x, tg.pos.z, 4.3, dt, world, wall);
                const moving = ms.actualSpeed > 0.15;
                streetOverrides.set(ms.id, {
                  role: 'messenger', action: moving ? 'run' : 'idle', poseT: wall,
                  style: moving ? { distance: ms.walkDist, speed: ms.actualSpeed, seed: ms.seed } : { seed: ms.seed },
                  x: ms.x, z: ms.z, faceX: tg.pos.x, faceZ: tg.pos.z, incidentId: drama.id,
                  bubble: talkSlot === 3 ? '不好了！快去找巡逻卫兵！' : null,
                });
                if (rem <= 1.75) {
                  ms.state = 'reporting';
                  ms.reportStart = wall;
                  tg.listeningTo = { x: ms.x, z: ms.z };
                }
              } else if (ms.state === 'reporting') {
                const repElapsed = wall - ms.reportStart;
                streetOverrides.set(ms.id, {
                  role: 'messenger', action: 'wave', poseT: repElapsed % 1600, style: { seed: ms.seed },
                  x: ms.x, z: ms.z, faceX: tg.pos.x, faceZ: tg.pos.z, incidentId: drama.id,
                  bubble: '卫兵大哥，街上有人打起来了！',
                });
                if (repElapsed >= REPORT_MS) {
                  ms.state = 'done';
                  tg.listeningTo = null;
                  drama.alertedGuardId = tg.id;
                  drama.alertMethod = 'messenger';
                  tg.assignedDramaId = drama.id;
                  emitFeed(`巡逻卫兵「${tg.name}」接到「${ms.name}」报信，立刻持矛奔赴现场！`, 'street', tg.name);
                }
              }
            } else if (fightElapsed >= 10_000) {
              drama.alertedGuardId = nearby.guard.id;
              drama.alertMethod = 'overheard';
              nearby.guard.assignedDramaId = drama.id;
              emitFeed(`巡逻卫兵「${nearby.guard.name}」循着街巷喧哗声快步赶来查看！`, 'street', nearby.guard.name);
            }
          }
        }
        continue;
      }

      // 阶段 4A：劝架冷静收场
      if (drama.phase === 'cooldown') {
        if (elapsed >= COOLDOWN_MS) { cleanupDrama(drama); continue; }
        if (a) {
          streetOverrides.set(a.id, {
            role: 'aggressor', action: 'idle', poseT: elapsed, style: { seed: a.seed },
            x: a.x, z: a.z, faceX: v ? v.x : drama.spot.x, faceZ: v ? v.z : drama.spot.z,
            incidentId: drama.id, bubble: elapsed < 1800 ? '算了，看在执政官份上不跟你计较……' : null,
          });
        }
        if (v) {
          streetOverrides.set(v.id, {
            role: 'victim', action: 'idle', poseT: elapsed, style: { seed: v.seed },
            x: v.x, z: v.z, faceX: a ? a.x : drama.spot.x, faceZ: a ? a.z : drama.spot.z,
            incidentId: drama.id, bubble: null,
          });
        }
        continue;
      }

      // 阶段 4B：卫兵沿 A* 路径穿过城门押送至城北「城邦监牢」
      if (drama.phase === 'escorting') {
        if (!a) { cleanupDrama(drama); continue; }
        activeEscortIds.add(a.id);
        const guard = drama.alertedGuardId ? guards.get(drama.alertedGuardId) : null;

        if (drama.escortStage === 'approaching_suspect') {
          const gd = guard ? Math.hypot(guard.pos.x - a.x, guard.pos.z - a.z) : 0;
          if (!guard || gd <= 1.85 || elapsed > 6000) {
            drama.escortStage = 'marching_to_prison';
            drama.phaseStart = wall;
            if (!drama.fedEscort) {
              drama.fedEscort = true;
              emitFeed(`巡逻卫兵${guard ? `「${guard.name}」` : ''}已控制「${a.name}」，正沿街穿过城门押送前往城北「城邦监牢」。`, 'street', guard?.name ?? '城邦卫队');
            }
          }
          streetOverrides.set(a.id, {
            role: 'arrested', action: 'arrest', poseT: wall, style: { restrained: true, moving: false, seed: a.seed },
            x: a.x, z: a.z, faceX: guard ? guard.pos.x : drama.spot.x, faceZ: guard ? guard.pos.z : drama.spot.z,
            incidentId: drama.id, bubble: '别推我，我自己走……',
          });
        } else if (drama.escortStage === 'marching_to_prison') {
          const stepDist = 2.35 * dt;
          const prevDist = drama.escortDist;
          drama.escortDist = Math.min(drama.escortTotalLen, drama.escortDist + stepDist);
          const moved = drama.escortDist - prevDist;
          a.walkDist = (a.walkDist ?? 0) + moved;
          const pt = pointAtDistance(drama.escortRoute, drama.escortDist);
          a.x = pt.x;
          a.z = pt.z;
          a.yaw = pt.dir;
          const lookAhead = pointAtDistance(drama.escortRoute, Math.min(drama.escortTotalLen, drama.escortDist + 1.0));
          streetOverrides.set(a.id, {
            role: 'arrested', action: 'arrest', poseT: wall,
            style: { restrained: true, moving: moved > 0.002, distance: a.walkDist, speed: moved / dt, seed: a.seed },
            x: a.x, z: a.z, faceX: lookAhead.x, faceZ: lookAhead.z,
            incidentId: drama.id, bubble: (wall % 7000) < 2200 ? '唉，早知就不该动手……' : null,
          });
          if (drama.escortDist >= drama.escortTotalLen - 0.15) {
            drama.phase = 'entering_yard';
            drama.phaseStart = wall;
          }
        }
        if (v && elapsed < 2200) {
          streetOverrides.set(v.id, {
            role: 'victim', action: elapsed < 700 ? 'hurt' : 'idle', poseT: elapsed, style: { seed: v.seed },
            x: v.x, z: v.z, faceX: a.x, faceZ: a.z, incidentId: drama.id, bubble: null,
          });
        }
        continue;
      }

      // 阶段 4C：押抵监牢大门，换上统一囚衣步入露天铁栅拘留院
      if (drama.phase === 'entering_yard') {
        if (!a) { cleanupDrama(drama); continue; }
        activeEscortIds.add(a.id);
        const yp = drama.yardPoint ?? world?.prison?.gatePoint ?? { x: a.x, z: a.z };
        const dx = yp.x - a.x;
        const dz = yp.z - a.z;
        const rem = Math.hypot(dx, dz);
        const step = Math.min(rem, 1.9 * dt);
        if (rem > 0.05) {
          a.x += (dx / rem) * step;
          a.z += (dz / rem) * step;
          a.walkDist = (a.walkDist ?? 0) + step;
        }
        streetOverrides.set(a.id, {
          role: 'imprisoned', inPrison: true, action: 'arrest', poseT: wall,
          style: { restrained: true, moving: step > 0.002, distance: a.walkDist, speed: step / dt, seed: a.seed },
          x: a.x, z: a.z, y: yp.y ?? 0.28, faceX: yp.x, faceZ: yp.z + 2.0,
          incidentId: drama.id, bubble: null,
        });
        if (rem <= 0.15 || elapsed >= ENTER_YARD_MS) {
          emitFeed(`「${a.name}」已换上囚衣收押入城北「城邦监牢」拘留反省。`, 'street', '城邦监牢');
          cleanupDrama(drama);
        }
      }
    }

    // 3. 监牢内可见收容（统一穿囚衣）+ 期满换回常服走出监牢穿城门返城
    const yardPoints = world?.prison?.yardPoints ?? [];
    for (const [cid, cit] of citizensMap) {
      const detained = !!cit.data?.detained;
      if (detained) {
        wasDetained.add(cid);
        releases.delete(cid);
        if (!activeEscortIds.has(cid) && yardPoints.length > 0) {
          const slot = assignPrisonSlot(cid, yardPoints.length);
          const yp = yardPoints[slot % yardPoints.length];
          const pacePeriod = 8400;
          const ph = ((wall + (cit.data?.seed ?? 1) * 521) % pacePeriod);
          const pacing = ph < 3200;
          const nextX = yp.x + (pacing ? Math.sin((ph / 3200) * Math.PI * 2) * 0.42 : 0);
          const prevX = cit._prisonPrevX ?? nextX;
          const moved = Math.abs(nextX - prevX);
          cit._prisonPrevX = nextX;
          cit._prisonWalkDist = (cit._prisonWalkDist ?? 0) + moved;
          const faceX = pacing ? yp.x + Math.cos((ph / 3200) * Math.PI * 2) : yp.x;
          const faceZ = pacing ? yp.z : yp.z + 2.4;
          streetOverrides.set(cid, {
            role: 'imprisoned',
            inPrison: true,
            action: 'arrest',
            poseT: wall,
            style: { restrained: true, moving: pacing && moved > 0.001, distance: cit._prisonWalkDist, speed: moved / dt, seed: cit.data?.seed ?? 1 },
            x: nextX,
            z: yp.z,
            y: yp.y,
            faceX,
            faceZ,
            incidentId: null,
            bubble: null,
          });
        }
      } else if (wasDetained.has(cid)) {
        wasDetained.delete(cid);
        prisonSlots.delete(cid);
        if (world?.prison?.gatePoint && !streetOverrides.has(cid)) {
          const gate = world?.layout?.gate ?? RAID_CENTER;
          const pg = world.prison.gatePoint;
          const targetInTown = { x: gate.x, z: gate.z + 4.2 };
          const route = world?.navigator
            ? world.navigator.findPath(pg, targetInTown, { maxNodes: 8000 })
            : [pg, { x: pg.x, z: Math.max(gate.z - 2.6, pg.z + 0.6) }, { x: gate.x, z: gate.z - 2.6 }, targetInTown];
          releases.set(cid, {
            id: cid,
            name: cit.data?.name ?? cid,
            route: route && route.length >= 2 ? route : [pg, targetInTown],
            totalLen: Math.max(0.5, polylineLength(route && route.length >= 2 ? route : [pg, targetInTown])),
            dist: 0,
            walkDist: 0,
            startWall: wall,
          });
          emitFeed(`「${cit.data?.name ?? cid}」拘留期满，已换回常服走出城北「城邦监牢」返城。`, 'street', '城邦监牢');
        }
      }
    }

    for (const [cid, rel] of [...releases.entries()]) {
      if (streetOverrides.has(cid)) { releases.delete(cid); continue; }
      const prev = rel.dist;
      rel.dist = Math.min(rel.totalLen, rel.dist + 2.3 * dt);
      const moved = rel.dist - prev;
      rel.walkDist += moved;
      const pt = pointAtDistance(rel.route, rel.dist);
      const ahead = pointAtDistance(rel.route, Math.min(rel.totalLen, rel.dist + 1.0));
      streetOverrides.set(cid, {
        role: 'released',
        inPrison: false,
        action: 'walk',
        poseT: wall,
        style: { moving: moved > 0.002, distance: rel.walkDist, speed: moved / dt },
        x: pt.x,
        z: pt.z,
        faceX: ahead.x,
        faceZ: ahead.z,
        incidentId: null,
        bubble: rel.dist < 4.5 ? '终于获释了，今后定当安分守己。' : null,
      });
      if (rel.dist >= rel.totalLen - 0.15) releases.delete(cid);
    }

    // 4. 推进海盗袭击者（碰撞安全步进 + 步频同步）
    const activeRaidDrama = syncRaiders(activeRaid, resolvedRaid, wall, world);
    const archerAlerted = !!(activeRaidDrama && !activeRaidDrama.retreating && wall - activeRaidDrama.startedAt >= RAID_ARCHER_LOOKOUT_MS);
    const guardRaidAlerted = !!(activeRaidDrama && !activeRaidDrama.retreating && wall - activeRaidDrama.startedAt >= RAID_GUARD_ALARM_MS);
    if (activeRaidDrama && archerAlerted && !activeRaidDrama.archerAlerted) {
      activeRaidDrama.archerAlerted = true;
      emitFeed('城墙哨塔拉响号角：弓箭手就位放箭，警讯正传往城内巡逻卫队！', 'warn', '城墙弓箭手');
    }
    if (activeRaidDrama && guardRaidAlerted && !activeRaidDrama.guardAlerted) {
      activeRaidDrama.guardAlerted = true;
      emitFeed('城内巡逻卫队闻警集结，正沿街驰援城门！', 'warn', '巡逻卫队');
    }

    const livingRaiders = [];
    for (const r of raiders.values()) {
      const rTier = getTier ? getTier(r.id, r.pos.x, r.pos.z) : 'B';
      const rVisible = rTier !== 'C';
      const rCloth = rTier === 'A';
      r.figure.root.visible = rVisible;
      if (rVisible) r.figure.setDetail?.(rCloth);
      if (r.state === 'fall') {
        if (rVisible) r.figure.pose('fall', wall - r.stateStart, { clock: wall, cloth: rCloth });
        continue;
      }
      if (r.state === 'retreat') {
        moveEntitySmart(r.pos, r.target.x, r.target.z, 4.4, dt, world, wall);
        r.yaw = r.pos.yaw ?? r.yaw;
        r.figure.root.position.set(r.pos.x, r.pos.y, r.pos.z);
        r.figure.root.rotation.y = r.yaw;
        if (rVisible) r.figure.pose(r.pos.actualSpeed > 0.15 ? 'run' : 'idle', wall, { clock: wall, distance: r.pos.walkDist, speed: r.pos.actualSpeed, cloth: rCloth });
        continue;
      }
      livingRaiders.push(r);
      if (r.state === 'hurt') {
        if (wall - r.stateStart > 700) {
          r.state = r.hits >= 3 ? 'fall' : 'melee';
          r.stateStart = wall;
        }
        if (rVisible) r.figure.pose('hurt', Math.max(0, wall - r.stateStart), { clock: wall, cloth: rCloth });
        continue;
      }
      const rem = moveEntitySmart(r.pos, r.target.x, r.target.z, 3.4, dt, world, wall);
      if (rem > 1.2 && r.pos.actualSpeed > 0.15) {
        r.yaw = r.pos.yaw ?? r.yaw;
        r.figure.root.position.set(r.pos.x, r.pos.y, r.pos.z);
        r.figure.root.rotation.y = r.yaw;
        if (rVisible) r.figure.pose('run', wall, { clock: wall, distance: r.pos.walkDist, speed: r.pos.actualSpeed, cloth: rCloth });
      } else {
        r.state = 'melee';
        r.yaw = yawToward(r.pos.x, r.pos.z, r.target.x, r.target.z + 3);
        r.figure.root.rotation.y = r.yaw;
        if (rVisible) r.figure.pose('meleeAttack', wall - r.stateStart, { clock: wall, weapon: 'sword', cloth: rCloth });
      }
    }

    // 5. 推进巡逻卫兵与城墙弓箭手（全 A* 避障 + 真实步频同步）
    const speechOut = [];
    let raidGuardSpoke = false;
    let archerSpoke = false;

    for (const g of guards.values()) {
      g.bubble = null;
      const gTier = getTier ? getTier(g.id, g.pos.x, g.pos.z) : 'B';
      const gVisible = gTier !== 'C';
      const gCloth = gTier === 'A';
      g.figure.root.visible = gVisible;
      if (gVisible) g.figure.setDetail?.(gCloth);

      if (g.role === 'wall_archer') {
        if (activeRaid && livingRaiders.length > 0) {
          // 战时立即在城楼/城墙垛口就位迎敌放箭
          const battleY = g.rampartTower?.deckY ?? g.home.y;
          if (g.pos.y < 2.0) {
            g.pos.x = g.rampartTower?.x ?? g.home.x;
            g.pos.z = g.rampartTower?.z ?? g.home.z;
            g.pos.y = battleY;
            g.rampartMode = 'patrol';
          }
          g.figure.root.visible = gVisible;
          g.figure.root.position.set(g.pos.x, g.pos.y, g.pos.z);
          const target = livingRaiders[Math.abs(g.seed) % livingRaiders.length];
          g.yaw = yawToward(g.pos.x, g.pos.z, target.pos.x, target.pos.z);
          g.figure.root.rotation.y = g.yaw;
          if (!archerAlerted) {
            if (gVisible) g.figure.pose('warn', wall, { clock: wall, cloth: gCloth });
            if (gVisible && !archerSpoke) { g.bubble = '城外发现敌情！准备迎敌！'; archerSpoke = true; }
          } else {
            if (gVisible) g.figure.pose('rangedAttack', wall + g.seed * 73, { clock: wall, cloth: gCloth });
            if (wall - g.lastShot > 1800) {
              g.lastShot = wall;
              spawnArrow(
                new THREE.Vector3(g.pos.x, g.pos.y + 1.45, g.pos.z),
                new THREE.Vector3(target.pos.x, 1.15, target.pos.z),
                wall,
              );
              target.hits++;
              target.state = 'hurt';
              target.stateStart = wall + ARROW_FLIGHT_MS * 0.7;
            }
            if (gVisible && !archerSpoke) { g.bubble = '放箭！守住城门！'; archerSpoke = true; }
          }
        } else {
          // 和平期城墙卫兵：沿城墙顶部巡逻走道往返巡哨，并周期性经箭塔内部石阶与底部门上下城楼换岗巡查
          const route = g.rampartRoute;
          const tw = g.rampartTower;
          const rampartY = route?.y ?? tw?.deckY ?? g.home.y;
          const moveRampartToward = (tx, tz, speed) => {
            const dx = tx - g.pos.x;
            const dz = tz - g.pos.z;
            const rem = Math.hypot(dx, dz);
            if (rem <= 0.14) { g.pos.actualSpeed = 0; return 0; }
            const step = Math.min(rem, speed * dt);
            g.pos.x += (dx / rem) * step;
            g.pos.z += (dz / rem) * step;
            g.pos.y = rampartY;
            g.pos.walkDist = (g.pos.walkDist ?? 0) + step;
            g.pos.actualSpeed = step / Math.max(0.001, dt);
            g.yaw = Math.atan2(dx, dz);
            return rem - step;
          };

          let rampartPose = 'idle';
          let rampartVisible = gVisible;

          if (route?.points?.length >= 2) {
            if (g.rampartMode === 'descending') {
              // 在箭塔内部沿石阶下楼（短暂隐身于塔内，然后自塔底石门走出）
              rampartVisible = false;
              if (wall >= g.rampartStairUntil && tw?.doorPoint) {
                const safeDoor = world?.navigator ? world.navigator.nearestWalkable(tw.doorPoint) : tw.doorPoint;
                g.pos.x = safeDoor.x;
                g.pos.z = safeDoor.z;
                g.pos.y = (world?.groundAt?.(safeDoor.x, safeDoor.z) ?? 0) + 0.012;
                const cityDirX = safeDoor.x - tw.x;
                const cityDirZ = safeDoor.z - tw.z;
                const len = Math.hypot(cityDirX, cityDirZ) || 1;
                const roamPt = { x: safeDoor.x + (cityDirX / len) * 6.0, z: safeDoor.z + (cityDirZ / len) * 6.0 };
                g.groundGoal = world?.navigator ? world.navigator.nearestWalkable(roamPt) : roamPt;
                g.rampartMode = 'ground_rounds';
              }
            } else if (g.rampartMode === 'ascending') {
              // 经箭塔底部门进入并沿内部石阶登上城楼
              rampartVisible = false;
              if (wall >= g.rampartStairUntil && tw) {
                g.pos.x = tw.x;
                g.pos.z = tw.z;
                g.pos.y = rampartY;
                g.rampartLaps = 0;
                g.rampartMode = 'patrol';
              }
            } else if (g.rampartMode === 'ground_rounds' && tw?.doorPoint) {
              const goal = g.groundGoal ?? tw.doorPoint;
              const rem = moveEntitySmart(g.pos, goal.x, goal.z, 2.0, dt, world, wall);
              g.pos.y = (world?.groundAt?.(g.pos.x, g.pos.z) ?? 0) + 0.012;
              g.yaw = g.pos.yaw ?? g.yaw;
              rampartPose = g.pos.actualSpeed > 0.12 ? 'walk' : 'idle';
              if (rem <= 0.65) {
                if (wall > g.rampartPauseUntil) {
                  if (g.rampartPauseUntil === 0) g.rampartPauseUntil = wall + 2600;
                  else {
                    g.rampartPauseUntil = 0;
                    g.rampartMode = 'to_tower_door';
                  }
                }
              }
            } else if (g.rampartMode === 'to_tower_door' && tw?.doorPoint) {
              const safeDoor = world?.navigator ? world.navigator.nearestWalkable(tw.doorPoint) : tw.doorPoint;
              const rem = moveEntitySmart(g.pos, safeDoor.x, safeDoor.z, 2.1, dt, world, wall);
              g.pos.y = (world?.groundAt?.(g.pos.x, g.pos.z) ?? 0) + 0.012;
              g.yaw = g.pos.yaw ?? g.yaw;
              rampartPose = g.pos.actualSpeed > 0.12 ? 'walk' : 'idle';
              if (rem <= 0.85) {
                g.rampartMode = 'ascending';
                g.rampartStairUntil = wall + 2200;
              }
            } else if (g.rampartMode === 'to_tower_top' && tw) {
              const rem = moveRampartToward(tw.x, tw.z, 2.05);
              rampartPose = rem > 0.14 ? 'walk' : 'idle';
              if (rem <= 0.25) {
                g.rampartMode = 'descending';
                g.rampartStairUntil = wall + 2200;
              }
            } else {
              // 沿城墙顶部巡逻走道往返巡逻，偶在箭塔与垛口停步瞭望
              const pts = route.points;
              const wp = pts[Math.max(0, Math.min(pts.length - 1, g.rampartIdx))];
              if (wall < g.rampartPauseUntil) {
                g.pos.actualSpeed = 0;
                rampartPose = 'idle';
              } else {
                const rem = moveRampartToward(wp.x, wp.z, 1.85);
                rampartPose = rem > 0.14 ? 'walk' : 'idle';
                if (rem <= 0.16) {
                  g.rampartPauseUntil = wall + 1800 + (Math.abs(g.seed) % 4) * 350;
                  const next = g.rampartIdx + g.rampartDir;
                  if (next >= pts.length || next < 0) {
                    g.rampartDir *= -1;
                    g.rampartIdx = Math.max(0, Math.min(pts.length - 1, g.rampartIdx + g.rampartDir));
                    g.rampartLaps++;
                    if (tw && g.rampartLaps >= 2) {
                      g.rampartMode = 'to_tower_top';
                    }
                  } else {
                    g.rampartIdx = next;
                  }
                }
              }
            }
          } else {
            g.pos.x = g.home.x;
            g.pos.y = g.home.y;
            g.pos.z = g.home.z;
            g.yaw = Math.PI + Math.sin((wall + g.seed * 31) / 3600) * 0.45;
          }

          g.figure.root.visible = rampartVisible;
          g.figure.root.position.set(g.pos.x, g.pos.y, g.pos.z);
          g.figure.root.rotation.y = g.yaw;
          if (rampartVisible) {
            g.figure.pose(rampartPose, wall, {
              clock: wall,
              seed: g.seed,
              distance: rampartPose === 'walk' ? g.pos.walkDist : undefined,
              speed: rampartPose === 'walk' ? g.pos.actualSpeed : undefined,
              cloth: gCloth,
            });
          }
        }
      } else {
        let poseAction = 'walk';
        let poseT = wall;
        let poseStyle = { clock: wall, carry: { side: 'R', grip: 'staff', prop: 'spear' }, cloth: gCloth };
        const drama = g.assignedDramaId ? streetDramas.get(g.assignedDramaId) : null;
        if (g.assignedDramaId && !drama) g.assignedDramaId = null;

        if (activeRaid && guardRaidAlerted && livingRaiders.length > 0 && (!drama || drama.phase !== 'escorting')) {
          const target = livingRaiders[Math.abs(g.seed) % livingRaiders.length];
          const tx = target.pos.x;
          const tz = target.pos.z + 1.45;
          const rem = moveEntitySmart(g.pos, tx, tz, 4.7, dt, world, wall);
          if (rem > 1.35 && g.pos.actualSpeed > 0.15) {
            g.yaw = g.pos.yaw ?? g.yaw;
            poseAction = 'run';
            poseStyle = { ...poseStyle, distance: g.pos.walkDist, speed: g.pos.actualSpeed };
          } else {
            g.yaw = yawToward(g.pos.x, g.pos.z, target.pos.x, target.pos.z);
            const beatMs = (wall + g.seed * 53) % 6800;
            if (beatMs >= 6100) {
              poseAction = 'hurt';
              poseT = beatMs - 6100;
              poseStyle = { clock: wall, cloth: gCloth };
            } else {
              poseAction = 'meleeAttack';
              poseT = wall;
              poseStyle = { clock: wall, weapon: 'spear', cloth: gCloth };
            }
            if (gVisible && !raidGuardSpoke) {
              g.bubble = beatMs >= 6100 ? '呃——顶住！' : '雅典娜卫队在此，退下！';
              raidGuardSpoke = true;
            }
          }
        } else if (g.listeningTo) {
          g.yaw = yawToward(g.pos.x, g.pos.z, g.listeningTo.x, g.listeningTo.z);
          poseAction = 'talk';
          poseStyle = { clock: wall, speaker: false, carry: { side: 'R', grip: 'staff', prop: 'spear' }, cloth: gCloth };
          if (gVisible) g.bubble = '什么？我这就赶去！';
        } else if (drama && drama.phase === 'escorting' && drama.aggr) {
          if (drama.escortStage === 'approaching_suspect') {
            const tx = drama.aggr.x + 1.1;
            const tz = drama.aggr.z + 0.8;
            const rem = moveEntitySmart(g.pos, tx, tz, 4.6, dt, world, wall);
            if (rem > 0.45 && g.pos.actualSpeed > 0.15) {
              g.yaw = g.pos.yaw ?? g.yaw;
              poseAction = 'run';
              poseStyle = { ...poseStyle, distance: g.pos.walkDist, speed: g.pos.actualSpeed };
            } else {
              g.yaw = yawToward(g.pos.x, g.pos.z, drama.aggr.x, drama.aggr.z);
              poseAction = 'arrest';
              poseStyle = { clock: wall, restrained: false, moving: false, cloth: gCloth };
            }
            if (gVisible) g.bubble = '屡劝不听，依法逮捕！';
          } else {
            const behindDist = Math.max(0, drama.escortDist - 1.25);
            const gp = pointAtDistance(drama.escortRoute, behindDist);
            const moved = Math.hypot(gp.x - g.pos.x, gp.z - g.pos.z);
            g.pos.x = gp.x;
            g.pos.z = gp.z;
            g.pos.walkDist = (g.pos.walkDist ?? 0) + moved;
            g.yaw = yawToward(g.pos.x, g.pos.z, drama.aggr.x, drama.aggr.z);
            poseAction = 'arrest';
            poseStyle = { clock: wall, restrained: false, moving: moved > 0.002, distance: g.pos.walkDist, speed: moved / dt, cloth: gCloth };
            if (gVisible && ((wall + 3500) % 7000) < 2200) g.bubble = '老实跟我走，送你去城北监牢！';
          }
        } else if (drama && drama.phase === 'entering_yard') {
          const pg = world?.prison?.gatePoint ?? { x: g.pos.x, z: g.pos.z };
          g.yaw = yawToward(g.pos.x, g.pos.z, pg.x, pg.z - 2.5);
          poseAction = 'warn';
          poseStyle = { clock: wall, cloth: gCloth };
          if (gVisible) g.bubble = '进去反省两日，莫再滋事！';
        } else if (drama && drama.phase === 'fighting') {
          const sx = drama.spot.x + 1.55;
          const sz = drama.spot.z + 1.15;
          const rem = moveEntitySmart(g.pos, sx, sz, 4.4, dt, world, wall);
          if (rem > 1.1 && g.pos.actualSpeed > 0.15) {
            g.yaw = g.pos.yaw ?? g.yaw;
            poseAction = 'run';
            poseStyle = { ...poseStyle, distance: g.pos.walkDist, speed: g.pos.actualSpeed };
            if (gVisible) g.bubble = '住手！城邦卫队来了！';
          } else {
            if (!drama.guardArrivedAt) drama.guardArrivedAt = wall;
            g.yaw = yawToward(g.pos.x, g.pos.z, drama.spot.x, drama.spot.z);
            poseAction = 'warn';
            poseStyle = { clock: wall, cloth: gCloth };
            if (gVisible) g.bubble = '立刻住手！再动武便依法押送监牢！';
          }
        } else {
          // 平时按 A* 路径在城内巡逻
          const wp = patrolWaypoints[g.patrolIndex % patrolWaypoints.length];
          const rem = moveEntitySmart(g.pos, wp.x, wp.z, 1.85, dt, world, wall);
          if (rem < 1.2) {
            g.patrolIndex = (g.patrolIndex + 1) % patrolWaypoints.length;
          }
          g.yaw = g.pos.yaw ?? g.yaw;
          poseAction = g.pos.actualSpeed > 0.15 ? 'walk' : 'idle';
          poseStyle = { ...poseStyle, distance: g.pos.walkDist, speed: g.pos.actualSpeed };
        }

        g.figure.root.position.set(g.pos.x, world?.groundAt?.(g.pos.x, g.pos.z) ?? 0.012, g.pos.z);
        g.figure.root.rotation.y = g.yaw;
        if (gVisible) g.figure.pose(poseAction, poseT, poseStyle);
      }

      if (g.bubble) {
        speechOut.push({
          id: g.id,
          name: g.name,
          text: g.bubble,
          anchor: new THREE.Vector3(g.figure.root.position.x, g.figure.root.position.y + 2.15, g.figure.root.position.z),
        });
      }
    }

    // 6. 推进空中飞行的 3D 抛物线羽箭
    for (let i = arrows.length - 1; i >= 0; i--) {
      const a = arrows[i];
      const f = (wall - a.start) / Math.max(1, a.end - a.start);
      if (f >= 1) {
        root.remove(a.mesh);
        arrows.splice(i, 1);
        continue;
      }
      _prevPos.copy(a.mesh.position);
      a.mesh.position.lerpVectors(a.from, a.to, f);
      a.mesh.position.y += Math.sin(f * Math.PI) * 3.6;
      _lookPos.copy(a.mesh.position).sub(_prevPos).add(a.mesh.position);
      a.mesh.lookAt(_lookPos);
    }

    return {
      guards,
      raiders,
      speechOut,
      streetOverrides,
      streetDramas,
      activeRaid,
      activeStreet: active.find((c) => ['shove', 'brawl'].includes(String(c.kind ?? '').toLowerCase())) ?? null,
    };
  }

  function getConflictPosition(incidentId) {
    const d = streetDramas.get(incidentId);
    return d ? { x: d.spot.x, z: d.spot.z } : null;
  }

  function dispose() {
    scene.remove(root);
    guards.clear();
    raiders.clear();
    streetDramas.clear();
    finishedIncidents.clear();
    raidDramas.clear();
    prisonSlots.clear();
    wasDetained.clear();
    releases.clear();
    arrows.length = 0;
  }

  return { syncGuards, step, getConflictPosition, dispose, guards, raiders, arrows, streetDramas };
}
