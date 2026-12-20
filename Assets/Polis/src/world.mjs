// 独立古希腊城邦的 3D 世界构建器：地面、爱琴海、街道、卫城神庙、公共地标、北城墙与箭塔、
// 港口灯塔、异邦商船、可交互环境物件、事件线索标、16 块可动态清理/建造/升级/修复的城邦地块、居民与羊群。
// 彻底移除会话展馆（彩绘柱廊/书库/金库）、会话橄榄林与工作区文件夹绑定。
import * as THREE from '../vendor/three.bundle.mjs';
import { groundPlane, Kit, m4, lampPost } from './art/kit.mjs';
import { rng, hashSeed } from './art/noise.mjs';
import { RESIDENT_ROLES, buildCitizen } from './art/characters.mjs';
import { citizenLook } from './art/citizens.mjs';
import { BOAT_MOORING, BOAT_CLEAT } from './art/civic.mjs';
import { BLOCK, STREET, PLOT, normalizeCityPlots } from './layout.mjs';
import { buildSheep, sheepAt, FIELD_CROPS } from './art/countryside.mjs';
import { createOccupancy, footprintOf } from './footprint.mjs';
import { createNavigator } from './pathfinding.mjs';
import { oliveGeometries } from './art/plants.mjs';
import { lampField, setLampField } from './art/lamps.mjs';
import { DOOR, usableSill, findDoorstep, planApproach, insidePoint } from './doors.mjs';

export const PUBLIC_NAMES = Object.freeze({
  agora: '公民广场', temple: '雅典娜神庙', library: '智慧图书馆', forge: '赫菲斯托斯锻炉',
  harbor: '爱琴海港', market: '市集', gate: '城门', lighthouse: '港口灯塔', prison: '城邦监牢',
});

export const PLINTH_DEPTH = 2.4;
export const TEMPLE_SCALE = Object.freeze({ city: 0.66, sanctuary: 0.9 });

export function buildWorld(scene, city, layout, M, options) {
  const assets = options.assets;
  if (!assets) throw new Error('world: an asset library is required');
  const names = { ...PUBLIC_NAMES, ...(options.names ?? {}) };
  const root = new THREE.Group();
  root.name = 'polis-world';
  scene.add(root);

  const world = {
    root,
    layout,
    buildings: new Map(),
    vacant: new Map(),
    labels: [],
    residents: new Map(),
    wallTowers: [],
    interactiveProps: [],
    clueProps: new Map(),
    assets,
  };
  const add = (o) => { root.add(o); return o; };

  // —— 占用栅格与全图碰撞感知 A* 寻路器（覆盖整张地图含环城城墙、城北监牢与牧场） ——
  const mapBounds = layout.mapRect;
  const occupancy = createOccupancy({
    minX: mapBounds.minX,
    maxX: mapBounds.maxX,
    minZ: mapBounds.minZ,
    maxZ: mapBounds.maxZ,
  });
  world.occupancy = occupancy;
  const navigator = createNavigator({ occupancy, floor: layout.floor, bounds: mapBounds });
  world.navigator = navigator;

  world.rebuildOccupancy = () => {
    root.updateMatrixWorld(true);
    occupancy.clear();
    const inst = new THREE.Matrix4();
    const m = new THREE.Matrix4();
    const walk = (o) => {
      if (o.visible === false) return;
      if (o.userData.asset) occupancy.stamp(assets.footprint(o), o.matrixWorld);
      else if (o.userData.footprint) occupancy.stamp(o.userData.footprint, o.matrixWorld);
      if (o.userData.instancedFootprint && o.isInstancedMesh) {
        for (let k = 0; k < o.count; k++) {
          o.getMatrixAt(k, inst);
          occupancy.stamp(o.userData.instancedFootprint, m.multiplyMatrices(o.matrixWorld, inst));
        }
      }
      for (const child of o.children) walk(child);
    };
    walk(root);
    layout.setObstacles(obstacles);
    navigator.rebuild();
    layout.setNavigator(navigator);
    for (const d of world.doors?.values() ?? []) d.plan = undefined;
    for (const resident of world.residents.values()) settleResident(resident);
    return occupancy.stamped;
  };
  world.cityGates = new Map();
  const isClosedGateAt = (x, z) => {
    for (const g of world.cityGates.values()) {
      if (!g.manualClosed && !g.raidLocked) continue;
      if (g.axis === 'x') {
        if (Math.abs(x - g.x) <= 2.15 && Math.abs(z - g.z) <= 0.95) return true;
      } else if (Math.abs(z - g.z) <= 2.15 && Math.abs(x - g.x) <= 0.95) {
        return true;
      }
    }
    return false;
  };
  const obstacles = (p) => occupancy.blocked(p.x, p.z) || isClosedGateAt(p.x, p.z);

  function settleResident(resident) {
    const { role, spot } = resident;
    const station = stationFor(role);
    if (station) {
      resident.figure.root.position.set(station.stand.x, station.stand.y + 0.012, station.stand.z);
      resident.label.anchor.set(station.stand.x, station.stand.y + (resident.figure.root.userData.height ?? 1.75) + 0.55, station.stand.z);
      resident.home = { x: station.stand.x, z: station.stand.z, y: station.stand.y + 0.012, yaw: station.yaw };
      resident.out = { x: station.stand.x, z: station.stand.z };
      resident.station = station;
      return;
    }
    const at = role.fixed ? { x: spot.x, z: spot.z } : nearestWalkable(spot, layout.walkable);
    const y = world.groundAt(at.x, at.z) + 0.012;
    resident.figure.root.position.set(at.x, y, at.z);
    resident.label.anchor.x = at.x;
    resident.label.anchor.z = at.z;
    resident.home = { x: at.x, z: at.z, y, yaw: role.facing };
    resident.out = role.fixed ? { x: at.x, z: at.z } : findOuting(resident.home, layout.walkable, 2.4, world.groundAt);
  }

  function stationFor(role) {
    if (!role?.station) return null;
    const host = role.station.in === 'forge'
      ? world.forge
      : role.station.in === 'harbor'
        ? world.harbor
        : role.station.in === 'agora'
          ? world.agora
          : null;
    const st = host?.userData.stations?.[role.station.key];
    if (!st) return null;
    host.updateMatrixWorld(true);
    return {
      stand: st.stand.clone().applyMatrix4(host.matrixWorld),
      at: st.at.clone().applyMatrix4(host.matrixWorld),
      yaw: (st.yaw ?? 0) + host.rotation.y,
      rope: st.rope ?? null,
    };
  }
  world.stationFor = stationFor;

  const floors = [];
  world.addFloors = (host) => {
    host.updateMatrixWorld(true);
    for (const f of host.userData.floors ?? []) {
      const box = new THREE.Box3();
      for (const x of [f.minX, f.maxX]) {
        for (const z of [f.minZ, f.maxZ]) {
          box.expandByPoint(new THREE.Vector3(x, 0, z).applyMatrix4(host.matrixWorld));
        }
      }
      floors.push({ minX: box.min.x, maxX: box.max.x, minZ: box.min.z, maxZ: box.max.z, y: f.y });
    }
  };
  world.groundAt = (x, z) => {
    let y = 0;
    for (const f of floors) if (x >= f.minX && x <= f.maxX && z >= f.minZ && z <= f.maxZ && f.y > y) y = f.y;
    return y;
  };

  world.setLayout = (next) => {
    layout = next;
    world.layout = next;
    layout.setObstacles(obstacles);
    layout.setNavigator(navigator);
  };

  // —— 地面、爱琴海与沙盘底座 ——
  const shoreZ = layout.shoreZ;
  const map = layout.mapRect;
  const mapW = map.maxX - map.minX;
  const mapCX = (map.minX + map.maxX) / 2;
  const landD = shoreZ - map.minZ;
  const seaD = map.maxZ - shoreZ;
  world.mapRect = map;

  const land = new THREE.Mesh(groundPlane(mapW, landD, 15), M.earth);
  land.position.set(mapCX, 0, map.minZ + landD / 2);
  land.receiveShadow = true;
  add(land);

  const sea = new THREE.Mesh(
    new THREE.PlaneGeometry(mapW, seaD, Math.ceil(mapW / 1.7), Math.ceil(seaD / 1.7)).rotateX(-Math.PI / 2),
    M.water,
  );
  sea.position.set(mapCX, -0.7, shoreZ + seaD / 2);
  sea.receiveShadow = true;
  add(sea);

  const quay = new Kit();
  quay.box(M.stone, mapW, 1.2, 1.6, mapCX, -0.55, shoreZ + 0.6);
  add(quay.build());

  const plinth = new Kit();
  const base = PLINTH_DEPTH;
  plinth.box(M.plinthEarth, mapW, base, landD, mapCX, -0.02 - base / 2, map.minZ + landD / 2);
  plinth.box(M.plinthSea, mapW, base - 0.8, seaD, mapCX, -0.82 - (base - 0.8) / 2, shoreZ + seaD / 2);
  const rim = base - 0.68;
  const rimY = -0.68 - rim / 2;
  const t = 0.06;
  plinth.box(M.plinthSea, t, rim, seaD, map.minX + t / 2, rimY, shoreZ + seaD / 2);
  plinth.box(M.plinthSea, t, rim, seaD, map.maxX - t / 2, rimY, shoreZ + seaD / 2);
  plinth.box(M.plinthSea, mapW, rim, t, mapCX, rimY, map.maxZ - t / 2);
  const plinthGroup = plinth.build();
  plinthGroup.traverse((o) => { o.castShadow = false; });
  add(plinthGroup);
  const insideMap = (x, z, pad = 0) => x >= map.minX + pad && x <= map.maxX - pad && z >= map.minZ + pad && z <= map.maxZ - pad;

  // —— 街道与中心广场铺地 ——
  const b = layout.bounds;
  const streets = new Kit();
  const iMin = Math.round(b.minX / BLOCK);
  const iMax = Math.round(b.maxX / BLOCK);
  for (let j = Math.round(b.minZ / BLOCK); (j + 0.5) * BLOCK <= layout.quayZ + 0.01; j++) {
    const z = (j + 0.5) * BLOCK;
    const isQuay = Math.abs(z - layout.quayZ) < 0.01;
    const width = isQuay ? STREET + 1.6 : STREET;
    streets.add(M.street, groundPlane(b.maxX - b.minX, width, 4), m4((b.minX + b.maxX) / 2, 0.012, z));
  }
  for (let i = iMin; i < iMax; i++) {
    const x = (i + 0.5) * BLOCK;
    streets.add(M.street, groundPlane(STREET, layout.quayZ - b.minZ, 4), m4(x, 0.013, (layout.quayZ + b.minZ) / 2));
  }
  streets.add(M.pave, groundPlane(BLOCK - 0.2, BLOCK - 0.2, 4), m4(0, 0.016, 0));
  const streetGroup = streets.build();
  streetGroup.traverse((o) => { o.castShadow = false; });
  add(streetGroup);

  const placeAt = (group, plot, yOffset = 0) => {
    group.position.set(plot.cx, yOffset, plot.cz);
    group.rotation.y = plot.yaw;
    return add(group);
  };
  const labelAt = (text, plot, height, kind, key = null) => {
    const label = { text, kind, key, anchor: new THREE.Vector3(plot.cx, height + 0.8, plot.cz) };
    world.labels.push(label);
    return label;
  };
  const pub = (name) => layout.plots.get(name);

  // —— 卫城台基 + 雅典娜神庙 ——
  const acropolisBase = placeAt(assets.object('civic.acropolisBase'), pub('temple'));
  world.addFloors(acropolisBase);
  const temple = assets.object('civic.temple', { nx: 6, nz: 7 });
  const templeScale = TEMPLE_SCALE.city;
  temple.scale.setScalar(templeScale);
  placeAt(temple, pub('temple'), 1.3);
  labelAt(names.temple, pub('temple'), 1.3 + (temple.userData.height ?? 9) * templeScale, 'public', 'temple');
  world.temple = temple;

  // —— 圆形图书馆、锻炉、市集、广场 ——
  const tholos = placeAt(assets.object('civic.tholos'), pub('library'));
  labelAt(names.library, pub('library'), tholos.userData.height, 'public', 'library');

  const forge = placeAt(assets.object('civic.forge'), pub('forge'));
  labelAt(names.forge, pub('forge'), forge.userData.height, 'public', 'forge');
  world.forge = forge;
  world.addFloors(forge);

  const market = placeAt(assets.object('civic.market', { stalls: 10 }), pub('market'));
  labelAt(names.market, pub('market'), market.userData.height, 'public', 'market');
  world.market = market;
  world.stallsOpen = new Set();
  world.setStallOpen = (index, open) => {
    const st = market.userData.stalls?.[index];
    if (!st) return;
    st.wares.visible = !!open;
    st.cover.visible = !open;
    if (open) world.stallsOpen.add(index); else world.stallsOpen.delete(index);
  };

  const agora = placeAt(assets.object('civic.agora'), pub('agora'));
  agora.rotation.y = 0;
  // 广场画师的写生画架（位于广场西南侧，避让双讲台辩论台与围观陪审团）
  const easel = assets.object('prop.easel');
  easel.position.set(-4.8, 0, 4.1);
  easel.rotation.y = 0.65;
  agora.add(easel);
  if (easel.userData.panel) {
    const c = easel.userData.panel.centre;
    const at = new THREE.Vector3(c[0], c[1], c[2]).applyAxisAngle(new THREE.Vector3(0, 1, 0), easel.rotation.y).add(easel.position);
    const face = easel.rotation.y + Math.PI;
    const fwd = new THREE.Vector3(Math.sin(face), 0, Math.cos(face));
    const right = new THREE.Vector3(-Math.cos(face), 0, Math.sin(face));
    const stand = at.clone().addScaledVector(fwd, -0.53).addScaledVector(right, -0.08);
    stand.y = 0;
    agora.userData.stations = { ...(agora.userData.stations ?? {}), paint: { at, stand, yaw: face } };
  }
  labelAt(names.agora, { cx: 0, cz: -4.2 }, 3.4, 'public', 'agora');
  world.agora = agora;
  world.addFloors(agora);

  // —— 港口、本土商船、法罗斯灯塔与动态异邦商船 ——
  const harbor = assets.object('civic.harbor', { quayLocalZ: layout.quayZ, pierLength: 14, plotCenterZ: pub('harbor').cz });
  add(harbor);
  world.harbor = harbor;
  world.addFloors(harbor);
  world.labels.push({ text: names.harbor, kind: 'public', key: 'harbor', anchor: new THREE.Vector3(0, 2.6, layout.quayZ + 6) });

  const boat = assets.object('civic.boat');
  world.boatHome = new THREE.Vector3(BOAT_MOORING[0], BOAT_MOORING[1], layout.quayZ + BOAT_MOORING[2]);
  boat.position.copy(world.boatHome);
  add(boat);
  world.boat = boat;
  const cleat = new THREE.Vector3(...BOAT_CLEAT);
  world.boatCleat = (out) => { boat.updateMatrixWorld(); return out.copy(cleat).applyMatrix4(boat.matrixWorld); };
  world.boatMoored = () => Math.hypot(boat.position.x - world.boatHome.x, boat.position.z - world.boatHome.z) < 0.3;

  // 港口灯塔（西侧海岬）与连陆石砌引桥（直通海岸码头石岸，玩家可沿引桥走到灯塔脚下）
  const lighthouse = assets.object('civic.lighthouse');
  lighthouse.position.set(layout.lighthousePoint.x, -0.4, layout.lighthousePoint.z);
  add(lighthouse);
  world.lighthouse = lighthouse;
  world.labels.push({ text: names.lighthouse, kind: 'public', key: 'lighthouse', anchor: new THREE.Vector3(layout.lighthousePoint.x, 14.2, layout.lighthousePoint.z) });

  if (layout.lighthouseCauseway) {
    const cw = layout.lighthouseCauseway;
    const len = Math.max(2, cw.maxZ - cw.minZ);
    const midZ = (cw.minZ + cw.maxZ) / 2;
    const bridgeKit = new Kit();
    // 桥身石墩基础（伸入海底）、铺石桥面（y = 0.1m 与栈桥齐平）与矮石路缘（高 0.24m 不挡行走）
    bridgeKit.box(M.stone, cw.halfWidth * 2 + 0.2, 1.25, len + 0.8, cw.x, -0.52, midZ);
    bridgeKit.add(M.pave, groundPlane(cw.halfWidth * 2 - 0.16, len + 0.4, 3), m4(cw.x, cw.y + 0.012, midZ));
    for (const sx of [-1, 1]) {
      bridgeKit.box(M.marble, 0.22, 0.24, len + 0.4, cw.x + sx * (cw.halfWidth - 0.08), cw.y + 0.12, midZ);
      for (let bz = cw.minZ + 1.0; bz <= cw.maxZ - 0.4; bz += 2.6) {
        bridgeKit.cylinder(M.stone, 0.13, 0.16, 0.34, cw.x + sx * (cw.halfWidth - 0.06), cw.y + 0.17, bz, 8);
      }
    }
    const bridgeGroup = bridgeKit.build();
    bridgeGroup.userData.floors = [
      { minX: cw.x - cw.halfWidth, maxX: cw.x + cw.halfWidth, minZ: cw.minZ - 0.5, maxZ: cw.maxZ + 0.8, y: cw.y },
    ];
    add(bridgeGroup);
    world.addFloors(bridgeGroup);
    world.lighthouseCauseway = bridgeGroup;
  }

  // 异邦商船（栈桥西侧，随 world.merchantShip.docked 动态停靠/离港）
  const merchantShip = assets.object('civic.merchantShip');
  world.merchantShipHome = new THREE.Vector3(layout.merchantShipPoint.x, -0.05, layout.merchantShipPoint.z);
  merchantShip.position.copy(world.merchantShipHome);
  merchantShip.visible = false;
  add(merchantShip);
  world.merchantShip = merchantShip;
  const shipLabel = { text: '异邦商船', kind: 'public', key: 'merchantShip', anchor: new THREE.Vector3(layout.merchantShipPoint.x, 7.6, layout.merchantShipPoint.z), hidden: true };
  world.labels.push(shipLabel);
  world.setMerchantShipDocked = (docked, shipName = '异邦商船') => {
    merchantShip.visible = !!docked;
    shipLabel.hidden = !docked;
    shipLabel.text = shipName || '异邦商船';
  };

  // —— 闭合环城城墙（除南侧沿海码头外西/北/东三面全封闭无缝衔接）+ 北/西/东三座可开关城门 + 无外梯底部门箭塔与角楼 ——
  const wp = layout.wallPerimeter;
  const gateDefs = layout.gates ?? [{ id: 'north', x: layout.gate.x, z: wp.northZ, yaw: 0, axis: 'x', label: names.gate }];
  for (const gd of gateDefs) {
    const wallGate = assets.object('civic.wallGate');
    wallGate.position.set(gd.x, 0, gd.z);
    wallGate.rotation.y = gd.yaw ?? 0;
    add(wallGate);
    const labelText = gd.id === 'north' ? names.gate : gd.label;
    world.labels.push({
      text: labelText,
      kind: 'public',
      key: gd.id === 'north' ? 'gate' : `gate_${gd.id}`,
      anchor: new THREE.Vector3(gd.x, (wallGate.userData.height ?? 6.3) + 0.6, gd.z),
    });
    const entry = {
      id: gd.id,
      label: labelText,
      x: gd.x,
      z: gd.z,
      yaw: gd.yaw ?? 0,
      axis: gd.axis ?? 'x',
      object: wallGate,
      open: 1,
      targetOpen: 1,
      manualClosed: false,
      raidLocked: false,
      setOpen: (k) => {
        const clamped = Math.max(0, Math.min(1, Number(k) || 0));
        entry.open = clamped;
        wallGate.userData.setOpen?.(clamped);
      },
    };
    world.cityGates.set(gd.id, entry);
  }
  world.setCityGateOpen = (id, k) => {
    const g = world.cityGates.get(id);
    if (!g) return false;
    g.targetOpen = Math.max(0, Math.min(1, Number(k) || 0));
    g.setOpen(g.targetOpen);
    return true;
  };
  world.toggleCityGate = (id) => {
    const g = world.cityGates.get(id);
    if (!g) return null;
    g.manualClosed = !g.manualClosed;
    g.targetOpen = g.manualClosed ? 0 : 1;
    navigator.rebuild();
    return g.manualClosed;
  };
  world.stepCityGates = (dt, actors = [], raidActive = false) => {
    let lockChanged = false;
    for (const g of world.cityGates.values()) {
      const nextRaidLock = !!raidActive;
      if (g.raidLocked !== nextRaidLock) {
        g.raidLocked = nextRaidLock;
        lockChanged = true;
      }
      if (g.manualClosed || g.raidLocked) {
        g.targetOpen = 0;
      } else {
        // 和平模式下城门在人物靠近 7.0m 时自动平滑敞开，无人经过后自动缓缓闭合
        let near = false;
        for (const a of actors) {
          if (Math.hypot(a.x - g.x, a.z - g.z) <= 7.0) { near = true; break; }
        }
        g.targetOpen = near ? 1 : 0;
      }
      const speed = 1.45;
      const diff = g.targetOpen - g.open;
      if (Math.abs(diff) > 0.002) {
        const step = Math.sign(diff) * Math.min(Math.abs(diff), speed * dt);
        g.setOpen(g.open + step);
      }
    }
    if (lockChanged) navigator.rebuild();
  };

  world.allWallTowers = [];
  const registerTower = (tw, isPrimary) => {
    const tower = assets.object('civic.wallTower');
    tower.position.set(tw.x, 0, tw.z);
    tower.rotation.y = tw.yaw ?? 0;
    add(tower);
    const doorOff = tower.userData.doorOffset ?? [0, 0, 3.3];
    const yaw = tw.yaw ?? 0;
    const doorPoint = {
      x: tw.x + doorOff[0] * Math.cos(yaw) + doorOff[2] * Math.sin(yaw),
      z: tw.z - doorOff[0] * Math.sin(yaw) + doorOff[2] * Math.cos(yaw),
    };
    const rec = { id: tw.id, x: tw.x, z: tw.z, yaw, deckY: tower.userData.deckY ?? 3.84, doorPoint, object: tower };
    world.allWallTowers.push(rec);
    if (isPrimary) {
      world.wallTowers.push(rec);
      world.labels.push({
        text: tw.id === 'wall_west' ? '西城箭塔' : '东城箭塔',
        kind: 'public',
        key: tw.id,
        anchor: new THREE.Vector3(tw.x, (tower.userData.height ?? 7) + 0.5, tw.z),
      });
    }
  };
  for (const tw of layout.wallTowers ?? []) registerTower(tw, true);
  for (const ct of layout.cornerTowers ?? []) registerTower(ct, false);

  // 北墙：分左右两段，伸入城角塔与北城门实心墩体内 0.8m，顶部巡逻走道完全连续
  const northLeftStart = wp.minX - 0.8;
  const northLeftEnd = wp.gateX - wp.gateHalfWidth - 0.6;
  const northRightStart = wp.gateX + wp.gateHalfWidth + 0.6;
  const northRightEnd = wp.maxX + 0.8;
  if (northLeftEnd > northLeftStart + 1) {
    const seg = assets.object('civic.wallSegment', { length: northLeftEnd - northLeftStart });
    seg.position.set((northLeftStart + northLeftEnd) / 2, 0, wp.northZ);
    add(seg);
  }
  if (northRightEnd > northRightStart + 1) {
    const seg = assets.object('civic.wallSegment', { length: northRightEnd - northRightStart });
    seg.position.set((northRightStart + northRightEnd) / 2, 0, wp.northZ);
    add(seg);
  }
  // 西墙与东墙：以西城门/东城门为界各自拆为南北两段，无缝闭合衔接城角塔、城门墩与海港护岸
  const placeSideWall = (xPos, gateZ, rotY) => {
    const segs = [
      [wp.northZ - 0.8, gateZ - wp.gateHalfWidth - 0.6],
      [gateZ + wp.gateHalfWidth + 0.6, wp.southZ],
    ];
    for (const [z0, z1] of segs) {
      if (z1 <= z0 + 1) continue;
      const seg = assets.object('civic.wallSegment', { length: z1 - z0 });
      seg.position.set(xPos, 0, (z0 + z1) / 2);
      seg.rotation.y = rotY;
      add(seg);
    }
  };
  placeSideWall(wp.minX, wp.westGateZ ?? -9, Math.PI / 2);
  placeSideWall(wp.maxX, wp.eastGateZ ?? -9, -Math.PI / 2);

  // 出城乡道（分别自北/西/东三座城门向外延伸至农田、牧场与树林外缘）
  const outRoadKit = new Kit();
  outRoadKit.add(M.street, groundPlane(3.4, 22, 4), m4(wp.gateX, 0.011, wp.northZ - 11.5));
  outRoadKit.add(M.street, groundPlane(24, 3.4, 4), m4(wp.minX - 12.5, 0.011, wp.westGateZ ?? -9));
  outRoadKit.add(M.street, groundPlane(24, 3.4, 4), m4(wp.maxX + 12.5, 0.011, wp.eastGateZ ?? -9));
  const outRoads = outRoadKit.build();
  outRoads.traverse((o) => { o.castShadow = false; });
  add(outRoads);

  // —— 北城防务区：城邦监牢（独立于居民区之外，拘留违纪/滋事者并公开可见） ——
  if (layout.prisonPoint) {
    const pp = layout.prisonPoint;
    const prisonObj = assets.object('civic.prison');
    prisonObj.position.set(pp.x, 0, pp.z);
    add(prisonObj);
    // 铺一条从北城门外接往监牢大门的石板押送道
    const roadKit = new Kit();
    const gateOutZ = layout.gate.z - 2.2;
    const prisonGateX = pp.x + (prisonObj.userData.gateOffset?.[0] ?? 1.4);
    const prisonGateZ = pp.z + (prisonObj.userData.gateOffset?.[2] ?? 4.6);
    roadKit.add(M.street, groundPlane(Math.abs(prisonGateX - layout.gate.x) + 3.2, 2.8, 3), m4((layout.gate.x + prisonGateX) / 2, 0.012, Math.max(gateOutZ, prisonGateZ + 0.6)));
    roadKit.add(M.street, groundPlane(2.8, Math.abs(gateOutZ - prisonGateZ) + 2.4, 3), m4(prisonGateX, 0.013, (gateOutZ + prisonGateZ) / 2));
    const prisonRoad = roadKit.build();
    prisonRoad.traverse((o) => { o.castShadow = false; });
    add(prisonRoad);
    world.labels.push({
      text: names.prison,
      kind: 'public',
      key: 'prison',
      anchor: new THREE.Vector3(pp.x, (prisonObj.userData.height ?? 5.1) + 0.6, pp.z),
    });
    const yardOffsets = prisonObj.userData.yardOffsets ?? [[0.2, 0, 0.4], [2.3, 0, 0.5], [0.35, 0, -1.4], [2.35, 0, -1.3]];
    world.prison = {
      x: pp.x,
      z: pp.z,
      gatePoint: { x: prisonGateX, z: prisonGateZ + 0.5 },
      yardPoints: yardOffsets.map(([ox, oy, oz]) => ({ x: pp.x + ox, y: (oy ?? 0) + 0.28, z: pp.z + oz })),
      object: prisonObj,
    };
  }

  // —— 4 处固定可交互环境物件（喷泉、橄榄榨油篮、神庙香炉、港口物资箱） ——
  const addInteractiveProp = (id, labelText, assetId, x, z, y = 0) => {
    const obj = assets.object(assetId);
    obj.position.set(x, y, z);
    add(obj);
    const label = { text: labelText, kind: 'prop', key: `prop:${id}`, anchor: new THREE.Vector3(x, y + (obj.userData.height ?? 1.8) + 0.4, z) };
    world.labels.push(label);
    world.interactiveProps.push({ id, labelText, x, y, z, object: obj, label });
  };
  // 城邦喷泉置于公民广场 (0,0) 与南侧海港大理石立像 (0,15.5) 中间，双讲台辩论台 (0,3.6) 居于广场与喷泉之间
  addInteractiveProp('world:well', '城邦喷泉', 'prop.fountain', 0, 8.6);
  addInteractiveProp('world:temple_brazier', '神庙圣火盆', 'prop.brazier', pub('temple').cx - 3.6, pub('temple').cz + PLOT / 2 - 1.0);
  addInteractiveProp('world:olive_basket', '橄榄丰收篮', 'prop.basket', -13.2, layout.northWallZ + 3.2);
  addInteractiveProp('world:harbor_crates', '港口补给箱', 'prop.crate', -4.2, layout.quayZ - 2.2);
  world.stepFountains = (wall) => {
    for (const prop of world.interactiveProps) {
      prop.object?.userData?.animateFountain?.(wall);
    }
  };

  /** 动态投放/回收 AI 导演事件调查线索物件（prop.clueMarker）。 */
  world.syncClues = (events) => {
    const want = new Map();
    for (const ev of events ?? []) {
      if (ev.resolved) continue;
      for (const clue of ev.clues ?? []) {
        const cid = clue.id ?? clue.propId;
        if (!clue.found && cid) want.set(cid, { ev, clue });
      }
    }
    for (const [pid, entry] of world.clueProps) {
      if (want.has(pid)) continue;
      disposeGroup(entry.object);
      const idx = world.labels.indexOf(entry.label);
      if (idx >= 0) world.labels.splice(idx, 1);
      world.clueProps.delete(pid);
    }
    let idx = 0;
    const spots = [
      { x: -7.5, z: 3.8 },
      { x: 7.2, z: -6.4 },
      { x: -4.2, z: layout.quayZ - 2.6 },
      { x: 6.4, z: -22.0 },
    ];
    for (const [pid, { ev, clue }] of want) {
      if (world.clueProps.has(pid)) continue;
      const fallback = spots[(hashSeed(pid) + idx++) % spots.length];
      const spot = Number.isFinite(clue.x) && Number.isFinite(clue.z) ? { x: clue.x, z: clue.z } : fallback;
      const obj = assets.object('prop.clueMarker');
      obj.position.set(spot.x, 0, spot.z);
      add(obj);
      const label = { text: `线索：${clue.title ?? ev.title ?? '异常卷轴'}`, kind: 'clue', key: `clue:${pid}`, anchor: new THREE.Vector3(spot.x, 2.1, spot.z) };
      world.labels.push(label);
      world.clueProps.set(pid, { id: pid, eventId: ev.id, title: clue.title ?? ev.title, x: spot.x, z: spot.z, object: obj, label });
    }
  };

  // —— 新手引导金色光环地标（指向雅典娜 / 废墟 / 市民 / 辩论讲台） ——
  const beaconMat = new THREE.MeshBasicMaterial({ color: 0xf6c959, transparent: true, opacity: 0.85, side: THREE.DoubleSide });
  const beacon = new THREE.Mesh(new THREE.RingGeometry(0.85, 1.22, 32).rotateX(-Math.PI / 2), beaconMat);
  beacon.position.y = 0.08;
  beacon.visible = false;
  add(beacon);
  world.beacon = beacon;
  world.setBeacon = (x, z, visible, wall = 0) => {
    beacon.visible = !!visible;
    if (!visible) return;
    const pulse = 1 + 0.14 * Math.sin(wall / 280);
    beacon.position.set(x, world.groundAt(x, z) + 0.08, z);
    beacon.scale.setScalar(pulse);
    beaconMat.opacity = 0.62 + 0.28 * Math.sin(wall / 280);
  };

  // —— 门扇系统 ——
  world.doors = new Map();
  function buildLeaf(lw, lh, side) {
    const kit = new Kit();
    const cx = -side * lw / 2;
    kit.box(M.wood, lw, lh, 0.05, cx, lh / 2, 0);
    for (const fy of [0.2, 0.78]) kit.box(M.darkWood, lw - 0.08, 0.09, 0.02, cx, lh * fy, 0.034);
    kit.box(M.darkWood, 0.05, lh - 0.04, 0.02, cx + side * (lw / 2 - 0.05), lh / 2, 0.034);
    kit.add(M.bronze, new THREE.TorusGeometry(0.055, 0.009, 6, 16), m4(cx - side * (lw / 2 - 0.16), Math.min(1.25, lh * 0.58), 0.05));
    const g = kit.build();
    g.traverse((o) => { if (o.isMesh) { o.castShadow = true; o.receiveShadow = true; } });
    return g;
  }
  function addDoors(entry, bld, plot) {
    (entry.group.userData.doors ?? []).forEach((d, i) => {
      if (!usableSill(d)) return;
      const id = `${bld.key}#${i}`;
      const x = plot.cx + d.x;
      const z = plot.cz + d.z;
      const two = d.w > 1.4;
      const lw = (two ? d.w / 2 : d.w) - 0.04;
      const lh = d.h - 0.05;
      const leaves = [];
      for (const side of two ? [-1, 1] : [-1]) {
        const pivot = new THREE.Group();
        pivot.name = `door:${id}`;
        pivot.position.set(x + side * (d.w / 2 - 0.02), d.y + 0.02, z + 0.09);
        pivot.add(buildLeaf(lw, lh, side));
        add(pivot);
        leaves.push({ pivot, side });
      }
      world.doors.set(id, { id, building: `b:${bld.key}`, x, z, y: d.y, w: d.w, h: d.h, nx: 0, nz: 1, leaves, open: 0, plan: undefined });
      entry.doors.push(id);
    });
  }
  function removeDoors(entry) {
    for (const id of entry?.doors ?? []) {
      const d = world.doors.get(id);
      if (!d) continue;
      for (const { pivot } of d.leaves) disposeGroup(pivot);
      world.doors.delete(id);
    }
  }
  world.doorPlan = (id) => {
    const d = world.doors.get(id);
    if (!d) return null;
    if (d.plan !== undefined) return d.plan;
    const step = findDoorstep(d, layout.walkable);
    const plot = layout.plots.get(d.building);
    let approach = null;
    if (step && plot) {
      const half = PLOT / 2 + DOOR.pad;
      approach = planApproach(step, layout.sitePoint(d.building), layout.walkable,
        { minX: plot.cx - half, maxX: plot.cx + half, minZ: plot.cz - half, maxZ: plot.cz + half });
    }
    d.plan = step && approach ? { id, step, inside: insidePoint(d), approach, sill: d.y, nx: d.nx, nz: d.nz, x: d.x, z: d.z, w: d.w, h: d.h } : null;
    return d.plan;
  };
  world.doorFor = (site, seed) => {
    const ids = (world.buildings.get(site)?.doors ?? []).filter((id) => world.doorPlan(id));
    return ids.length ? world.doorPlan(ids[(seed >>> 0) % ids.length]) : null;
  };
  world.setDoorOpen = (id, k) => {
    const d = world.doors.get(id);
    if (!d || d.open === k) return;
    d.open = k;
    for (const { pivot, side } of d.leaves) pivot.rotation.y = -side * k * DOOR.openAngle;
  };

  function disposeGroup(group) {
    root.remove(group);
    group.traverse((o) => { if (o.isMesh && o.geometry && !o.geometry.userData?.shared) o.geometry.dispose(); });
  }

  // —— 16 块可规划建筑地块（废墟 / 空地 / 施工脚手架 / 14 类建筑 Lv1-3 / 受损） ——
  function isPlotUpgrading(bld) {
    return bld.condition === 'underconstruction'
      && (bld.kind === 'upgrading' || (bld.baseKind && bld.baseKind !== 'empty' && bld.baseKind !== 'ruin'))
      && (bld.level ?? 0) >= 1;
  }

  function assetKindForPlot(bld) {
    if (bld.condition === 'ruin' || bld.kind === 'ruin') return 'ruin';
    if (bld.condition === 'empty' || bld.kind === 'empty' || !bld.kind) return 'empty';
    if (isPlotUpgrading(bld)) return 'upgrading';
    if (bld.condition === 'underconstruction' || bld.state === 'underconstruction') return 'underconstruction';
    return assets.registry.has(`building.${bld.kind}`) ? bld.kind : 'house';
  }

  function plotProgressPct(bld) {
    const raw = Number(bld.progress ?? 0);
    return Math.max(0, Math.min(100, Math.round(raw <= 1 ? raw * 100 : raw)));
  }

  function plotLabelText(bld) {
    if (bld.condition === 'ruin') return `${bld.label || '废墟'}（待清理）`;
    if (bld.condition === 'empty') return '待建空地';
    if (isPlotUpgrading(bld)) return `${bld.label || '建筑'}（扩建至 Lv.${(bld.level ?? 1) + 1} · ${plotProgressPct(bld)}%）`;
    if (bld.condition === 'underconstruction') return `${bld.label || '施工中'}（新建 ${plotProgressPct(bld)}%）`;
    if (bld.condition === 'damaged') return `${bld.label || '建筑'}（受损）`;
    return `${bld.label || bld.key}${bld.level > 1 ? ` Lv.${bld.level}` : ''}`;
  }

  function placeBuilding(bld) {
    const plot = layout.plots.get(`b:${bld.key}`);
    if (!plot) return null;
    const r = rng(hashSeed(bld.key));
    const kind = assetKindForPlot(bld);
    const group = placeAt(assets.object(`building.${kind}`, { building: bld, rand: r }), plot);
    for (const [tx, tz] of group.userData.trees ?? []) {
      const tree = assets.object('plant.cypress', { height: 5 + r() * 2, seed: hashSeed(bld.key) % 97 });
      tree.position.set(tx, 0, tz);
      group.add(tree);
    }
    const height = group.userData.height ?? 4;
    const label = labelAt(plotLabelText(bld), plot, height, 'building', `b:${bld.key}`);
    const entry = {
      group,
      height,
      kind,
      building: bld,
      label,
      doors: [],
      signature: `${kind}:${bld.baseKind ?? ''}:${bld.condition}:${bld.level}:${Math.floor(plotProgressPct(bld) / 25)}:${bld.health < 70}`,
    };
    world.buildings.set(`b:${bld.key}`, entry);
    if (kind !== 'ruin' && kind !== 'empty' && kind !== 'underconstruction' && kind !== 'upgrading') addDoors(entry, bld, plot);
    return entry;
  }

  const initialPlots = normalizeCityPlots(city);
  for (const bld of initialPlots) placeBuilding(bld);

  /** 按地块签名增量替换变动过的地块（清废墟、动工、完工、升级、受损、修复）。 */
  world.syncPlots = (rawPlots) => {
    const normalized = normalizeCityPlots({ plots: rawPlots });
    let changed = false;
    for (const bld of normalized) {
      const id = `b:${bld.key}`;
      const existing = world.buildings.get(id);
      const nextKind = assetKindForPlot(bld);
      const nextSig = `${nextKind}:${bld.baseKind ?? ''}:${bld.condition}:${bld.level}:${Math.floor(plotProgressPct(bld) / 25)}:${bld.health < 70}`;
      if (existing && existing.signature === nextSig) {
        existing.building = bld;
        existing.label.text = plotLabelText(bld);
        continue;
      }
      if (existing) {
        removeDoors(existing);
        disposeGroup(existing.group);
        const li = world.labels.indexOf(existing.label);
        if (li >= 0) world.labels.splice(li, 1);
        world.buildings.delete(id);
      }
      if (!layout.plots.has(id)) layout.addBuildingPlot(bld);
      else layout.plots.get(id).building = bld;
      placeBuilding(bld);
      changed = true;
    }
    if (changed) {
      world.rebuildOccupancy();
      world.refreshLamps();
    }
    return changed;
  };

  world.replaceBuilding = (bld) => {
    const id = `b:${bld.key}`;
    const old = world.buildings.get(id);
    if (old) {
      removeDoors(old);
      disposeGroup(old.group);
      const li = world.labels.indexOf(old.label);
      if (li >= 0) world.labels.splice(li, 1);
      world.buildings.delete(id);
    }
    if (!layout.plots.has(id)) return false;
    layout.plots.get(id).building = bld;
    const placed = placeBuilding(bld) != null;
    world.rebuildOccupancy();
    world.refreshLamps();
    return placed;
  };

  // —— 城外自然橄榄树、柏树（按树种合并为 InstancedMesh，约 6 个 draw call 渲染整片城郊林地）与北郊农田牧场 ——
  // —— 外圈连续成片城郊农田、西郊牧场与务农/畜牧配套建筑 ——
  world.extraFields = [];
  world.extraPastures = [];
  world.extraSheep = [];
  world.farmBuildings = [];
  const outerClearZones = [];
  for (const site of layout.country ?? []) {
    outerClearZones.push({ minX: site.cx - 7.0, maxX: site.cx + 7.0, minZ: site.cz - 7.0, maxZ: site.cz + 7.0 });
  }
  for (let i = 0; i < (layout.outerFields ?? []).length; i++) {
    const f = layout.outerFields[i];
    if (!insideMap(f.cx, f.cz, 6.2)) continue;
    if (layout.prisonPoint && Math.hypot(f.cx - layout.prisonPoint.x, f.cz - layout.prisonPoint.z) < 11.5) continue;
    const crop = f.crop ?? FIELD_CROPS[i % FIELD_CROPS.length];
    const obj = assets.object(`civic.field-${crop}`, { seed: 41 + i * 7, scarecrow: i % 4 === 0 });
    obj.position.set(f.cx, 0, f.cz);
    add(obj);
    world.extraFields.push({ x: f.cx, z: f.cz, crop, object: obj });
    outerClearZones.push({ minX: f.cx - 6.8, maxX: f.cx + 6.8, minZ: f.cz - 6.8, maxZ: f.cz + 6.8 });
  }
  for (let i = 0; i < (layout.outerPastures ?? []).length; i++) {
    const p = layout.outerPastures[i];
    if (!insideMap(p.cx, p.cz, 6.5)) continue;
    const pen = assets.object('civic.pasture');
    pen.position.set(p.cx, 0, p.cz);
    add(pen);
    world.extraPastures.push({ x: p.cx, z: p.cz, object: pen });
    outerClearZones.push({ minX: p.cx - 7.2, maxX: p.cx + 7.2, minZ: p.cz - 7.2, maxZ: p.cz + 7.2 });
    for (let k = 0; k < 4; k++) {
      const sheep = buildSheep(M, 201 + i * 17 + k);
      sheep.root.name = `outer-sheep:${i}:${k}`;
      add(sheep.root);
      world.extraSheep.push({ ...sheep, seed: 201 + i * 17 + k, cx: p.cx, cz: p.cz });
    }
  }
  for (const fb of layout.farmBuildings ?? []) {
    if (!insideMap(fb.x, fb.z, 5.0)) continue;
    if (layout.prisonPoint && Math.hypot(fb.x - layout.prisonPoint.x, fb.z - layout.prisonPoint.z) < 10.5) continue;
    const obj = assets.object(`civic.${fb.kind}`);
    obj.position.set(fb.x, 0, fb.z);
    obj.rotation.y = fb.yaw ?? 0;
    add(obj);
    world.farmBuildings.push({ kind: fb.kind, x: fb.x, z: fb.z, label: fb.label, object: obj });
    outerClearZones.push({ minX: fb.x - 5.2, maxX: fb.x + 5.2, minZ: fb.z - 5.2, maxZ: fb.z + 5.2 });
  }

  // —— 城内零星橄榄/柏树 + 城门外外缘茂密树林（从地图边缘延伸至距城门约一半距离，全量合批为 InstancedMesh 保持高帧率） ——
  const occupied = new Set([...layout.plots.values()].map((p) => `${p.x},${p.z}`));
  const tr = rng(20261219);
  const wildBuckets = {
    oliveGrown: [],
    oliveYoung: [],
    cypress: [],
  };
  const blocksOuterTree = (px, pz) => {
    if (!insideMap(px, pz, 2.2)) return true;
    if (pz > shoreZ - 2.4) return true;
    if (Math.abs(pz - wp.northZ) < 4.4 && px >= wp.minX - 4.4 && px <= wp.maxX + 4.4) return true;
    if ((Math.abs(px - wp.minX) < 4.2 || Math.abs(px - wp.maxX) < 4.2) && pz >= wp.northZ - 4.2) return true;
    if (layout.prisonPoint && Math.hypot(px - layout.prisonPoint.x, pz - layout.prisonPoint.z) < 9.5) return true;
    // 为三条出城乡道留出畅通林间通道
    if (pz < wp.northZ && Math.abs(px - wp.gateX) < 4.4) return true;
    if (px < wp.minX && Math.abs(pz - (wp.westGateZ ?? -9)) < 4.4) return true;
    if (px > wp.maxX && Math.abs(pz - (wp.eastGateZ ?? -9)) < 4.4) return true;
    for (const zBox of outerClearZones) {
      if (px >= zBox.minX && px <= zBox.maxX && pz >= zBox.minZ && pz <= zBox.maxZ) return true;
    }
    return false;
  };
  // 城内空闲格点缀少量橄榄与柏树
  for (let x = -layout.ring; x <= layout.ring; x++) {
    for (let z = -layout.ring; z <= layout.seaZ - 1; z++) {
      if (occupied.has(`${x},${z}`)) continue;
      const n = 1 + Math.floor(tr() * 2);
      for (let k = 0; k < n; k++) {
        const isOlive = tr() < 0.72;
        const isGrown = isOlive ? tr() < 0.6 : false;
        const height = isOlive ? 1 : 6 + tr() * 3;
        const px = x * BLOCK + (tr() - 0.5) * PLOT * 0.7;
        const pz = z * BLOCK + (tr() - 0.5) * PLOT * 0.7;
        const ry = tr() * 6;
        if (blocksOuterTree(px, pz)) continue;
        if (isOlive) (isGrown ? wildBuckets.oliveGrown : wildBuckets.oliveYoung).push({ x: px, z: pz, ry, s: 1 });
        else wildBuckets.cypress.push({ x: px, z: pz, ry, s: height / 7 });
      }
    }
  }
  // 城墙外围茂密树林带：从北/西/东三面地图边缘向内延伸至距离城门约一半的位置（北/西带避开农田与牧场，东侧更茂密）
  const outerHalfN = (map.minZ + wp.northZ) * 0.5;
  const outerHalfW = (map.minX + wp.minX) * 0.5;
  const outerHalfE = (map.maxX + wp.maxX) * 0.5;
  const forestSpacing = 5.4;
  for (let fx = map.minX + 3.2; fx <= map.maxX - 3.2; fx += forestSpacing) {
    for (let fz = map.minZ + 3.2; fz <= shoreZ - 3.4; fz += forestSpacing) {
      const inNorthForest = fz <= outerHalfN;
      const inWestForest = fx <= outerHalfW;
      const inEastForest = fx >= outerHalfE - 4.0;
      if (!inNorthForest && !inWestForest && !inEastForest) continue;
      if (tr() > 0.74) continue;
      const px = fx + (tr() - 0.5) * 3.8;
      const pz = fz + (tr() - 0.5) * 3.8;
      if (blocksOuterTree(px, pz)) continue;
      const isOlive = tr() < 0.64;
      const isGrown = isOlive ? tr() < 0.68 : false;
      const height = isOlive ? 1 : 6.2 + tr() * 3.6;
      const ry = tr() * 6.28;
      if (isOlive) (isGrown ? wildBuckets.oliveGrown : wildBuckets.oliveYoung).push({ x: px, z: pz, ry, s: 0.92 + tr() * 0.25 });
      else wildBuckets.cypress.push({ x: px, z: pz, ry, s: height / 7 });
    }
  }
  const addInstancedTrees = (name, parts, items, hasCollision) => {
    if (items.length === 0) return;
    const dummy = new THREE.Object3D();
    const fp = hasCollision && parts[0] ? footprintOf(new THREE.Mesh(parts[0][0], parts[0][1]), { coverReach: null }) : null;
    parts.forEach(([geo, mat], idx) => {
      const im = new THREE.InstancedMesh(geo, mat, items.length);
      im.name = `${name}:${idx}`;
      im.castShadow = true;
      im.receiveShadow = true;
      if (idx === 0 && fp) im.userData.instancedFootprint = fp;
      items.forEach((it, i) => {
        dummy.position.set(it.x, 0, it.z);
        dummy.rotation.set(0, it.ry, 0);
        dummy.scale.setScalar(it.s);
        dummy.updateMatrix();
        im.setMatrixAt(i, dummy.matrix);
      });
      im.instanceMatrix.needsUpdate = true;
      add(im);
    });
  };
  if (wildBuckets.oliveGrown.length) {
    const g = oliveGeometries('grown', 37);
    addInstancedTrees('wild-olive-grown', [[g.bark, M.bark], [g.leaves, M.olive]], wildBuckets.oliveGrown, true);
  }
  if (wildBuckets.oliveYoung.length) {
    const g = oliveGeometries('young', 53);
    addInstancedTrees('wild-olive-young', [[g.bark, M.bark], [g.leaves, M.olive]], wildBuckets.oliveYoung, true);
  }
  if (wildBuckets.cypress.length) {
    const proto = assets.object('plant.cypress', { height: 7, seed: 5 });
    const parts = [];
    proto.traverse((o) => { if (o.isMesh) parts.push([o.geometry, o.material]); });
    addInstancedTrees('wild-cypress', parts, wildBuckets.cypress, true);
  }

  world.sheep = [];
  world.fields = [];
  for (const site of layout.country ?? []) {
    if (site.country === 'pasture') {
      const pen = assets.object('civic.pasture');
      pen.position.set(site.cx, 0, site.cz);
      add(pen);
      world.pasture = { x: site.cx, z: site.cz, object: pen };
      for (let k = 0; k < 6; k++) {
        const sheep = buildSheep(M, 101 + k);
        sheep.root.name = `sheep:${k}`;
        add(sheep.root);
        world.sheep.push({ ...sheep, seed: 101 + k, cx: site.cx, cz: site.cz });
      }
    } else {
      const crop = FIELD_CROPS[site.field % FIELD_CROPS.length];
      const field = assets.object(`civic.field-${crop}`, { seed: 11 + site.field, scarecrow: site.field === 0 });
      field.position.set(site.cx, 0, site.cz);
      add(field);
      world.fields.push({ x: site.cx, z: site.cz, crop, index: site.field, object: field });
    }
  }
  world.stepSheep = (wall, visible = true) => {
    for (const s of world.sheep) {
      s.root.visible = !!visible;
      if (!visible) continue;
      const a = sheepAt(s.seed, wall);
      s.root.position.set(s.cx + a.x, 0.03, s.cz + a.z);
      s.root.rotation.y = a.yaw;
      s.pose(a.phase, a.walking, a.graze);
    }
    for (const s of world.extraSheep ?? []) {
      const a = sheepAt(s.seed, wall);
      s.root.position.set(s.cx + a.x, 0.03, s.cz + a.z);
      s.root.rotation.y = a.yaw;
      s.pose(a.phase, a.walking, a.graze);
    }
  };

  const tp = pub('temple');
  for (const sx of [-1, 1]) {
    const c = assets.object('plant.cypress', { height: 8.5, seed: 5 + sx });
    c.position.set(tp.cx + sx * 8.0, 0, tp.cz - 3);
    add(c);
  }

  // —— 主角：雅典娜（神圣顾问/辩论对手，不再执行 Agent 任务）与玩家执政官 ——
  const athena = assets.figure('figure.athena');
  add(athena.root);
  world.athenaFigure = athena;
  world.athena = athena.root;
  const player = assets.figure('figure.player');
  add(player.root);
  world.playerFigure = player;
  world.player = player.root;

  world.setResidents = (list, nameOf = (kind) => kind) => {
    const want = new Map((list ?? []).map((r) => [r.kind, r]));
    for (const [kind, resident] of world.residents) {
      if (want.has(kind)) continue;
      root.remove(resident.figure.root);
      const li = world.labels.indexOf(resident.label);
      if (li >= 0) world.labels.splice(li, 1);
      world.residents.delete(kind);
    }
    for (const [kind, info] of want) {
      const role = RESIDENT_ROLES[kind];
      const plot = role ? pub(role.site) : null;
      if (!role || !plot) continue;
      let resident = world.residents.get(kind);
      if (!resident) {
        const figure = assets.figure(`figure.${kind}`);
        const x = plot.cx + role.spot[0];
        const z = plot.cz + role.spot[1];
        figure.root.position.set(x, 0.012, z);
        figure.root.rotation.y = role.facing;
        add(figure.root);
        const label = { text: nameOf(kind), kind: 'resident', key: `resident:${kind}`, anchor: new THREE.Vector3(x, (figure.root.userData.height ?? 1.75) + 0.55, z) };
        world.labels.push(label);
        resident = { kind, figure, label, role, spot: { x, z }, home: { x, z, yaw: role.facing }, out: { x, z }, work: role.work, phase: hashSeed(kind) % 9000, met: false };
        settleResident(resident);
        world.residents.set(kind, resident);
      }
      resident.met = !!info.met;
      resident.label.text = nameOf(kind);
      resident.label.unmet = !info.met;
    }
  };

  world.setBoard = (count) => {
    (agora.userData.notices ?? []).forEach((sheet, i) => { sheet.visible = i < count; });
  };

  // —— 城邦市民（来自 14 类建筑与住宅） ——
  world.citizens = new Map();
  world.setCitizens = (list) => {
    const want = new Map((list ?? []).map((c) => [c.id, c]));
    for (const [id, c] of world.citizens) {
      if (want.has(id)) continue;
      if (c.figure) {
        root.remove(c.figure.root);
        c.figure.root.traverse((o) => {
          if (o.isMesh && o.geometry && !o.geometry.userData?.shared) o.geometry.dispose();
          if (o.isSkinnedMesh) o.skeleton?.dispose();
        });
      }
      const i = world.labels.indexOf(c.label);
      if (i >= 0) world.labels.splice(i, 1);
      world.setStation(id, null);
      world.citizens.delete(id);
    }
    for (const [id, data] of want) {
      const existing = world.citizens.get(id);
      if (existing) {
        const moved = existing.data.home !== data.home;
        existing.data = data;
        existing.label.text = data.name ?? '';
        if (moved) existing.plan = null;
        continue;
      }
      const look = citizenLook(data.seed, { age: data.age ?? 'adult', trade: data.trade ?? null });
      const label = { text: data.name ?? '', kind: 'citizen', key: `citizen:${id}`, anchor: new THREE.Vector3() };
      world.labels.push(label);
      world.citizens.set(id, { id, data, look, figure: null, label, plan: null, nudge: { x: 0, z: 0 }, tier: 'C', yawNow: null, aiTarget: null, aiMood: data.mood ?? 'calm' });
    }
  };

  world.stations = new Map();
  world.setStation = (id, station) => {
    const old = world.stations.get(id);
    if (old && (!station || old.kind !== station.kind)) {
      disposeGroup(old.object);
      world.stations.delete(id);
    }
    if (!station) return;
    const entry = world.stations.get(id) ?? { object: add(assets.object(`prop.station-${station.kind}`)) };
    Object.assign(entry, { kind: station.kind, x: station.x, z: station.z, yaw: station.yaw });
    entry.object.name = `station:${id}`;
    entry.object.position.set(station.x, world.groundAt(station.x, station.z), station.z);
    entry.object.rotation.y = station.yaw;
    entry.object.scale.setScalar(station.scale ?? 1);
    world.stations.set(id, entry);
  };

  world.buildNextCitizen = () => {
    for (const c of world.citizens.values()) {
      if (c.figure) continue;
      c.figure = buildCitizen(M, c.look.spec);
      c.figure.root.name = `figure:citizen:${c.id}`;
      c.figure.root.visible = false;
      add(c.figure.root);
      return true;
    }
    return false;
  };

  // —— 街灯 ——
  function placeLampPosts() {
    world.lampPosts = [];
    const geo = new Kit();
    lampPost(geo, M);
    const proto = geo.build();
    const footprint = footprintOf(proto);
    const inset = STREET / 2 + 0.45;
    const clear = (x, z) => [[0, 0], [0.9, 0], [-0.9, 0], [0, 0.9], [0, -0.9]].every(([dx, dz]) => !occupancy.blocked(x + dx, z + dz))
      && insideMap(x, z, 2);
    for (let i = iMin; i < iMax; i++) {
      for (let j = Math.round(b.minZ / BLOCK); (j + 0.5) * BLOCK <= layout.quayZ + 0.01; j++) {
        const X = (i + 0.5) * BLOCK;
        const Z = (j + 0.5) * BLOCK;
        const quaySide = Math.abs(Z - layout.quayZ) < 0.01;
        const corners = [[1, -1], [-1, -1], [1, 1], [-1, 1]].filter(([, sz]) => !quaySide || sz < 0);
        const start = hashSeed(`lamp:${i},${j}`) % corners.length;
        for (let k = 0; k < corners.length; k++) {
          const [sx, sz] = corners[(start + k) % corners.length];
          const x = X + sx * inset;
          const z = Z + sz * inset;
          if (!clear(x, z)) continue;
          const post = proto.clone();
          post.position.set(x, 0, z);
          post.rotation.y = Math.atan2(-sx, -sz);
          post.userData.footprint = footprint;
          post.userData.lights = proto.userData.lights;
          add(post);
          world.lampPosts.push({ x, z, object: post });
          break;
        }
      }
    }
    if (world.lampPosts.length) world.rebuildOccupancy();
  }

  world.dispose = () => {
    scene.remove(root);
    const seen = new Set();
    root.traverse((o) => {
      if (o.isSkinnedMesh) o.skeleton?.dispose();
      if (!o.isMesh || !o.geometry || seen.has(o.geometry) || o.geometry.userData?.shared) return;
      seen.add(o.geometry);
      o.geometry.dispose();
    });
  };

  world.rebuildOccupancy();
  placeLampPosts();

  root.updateMatrixWorld(true);
  // 水岸白沫精准贴合实际建筑/地形轮廓：石岸、栈桥、灯塔连陆石引桥用矩形，灯塔圆形礁石台用真实圆形 SDF（绝不再出现方形海浪框）
  world.waterShores = [
    [map.minX, shoreZ - 0.2, map.maxX, shoreZ + 1.4],
    [-1.6, layout.quayZ, 1.6, layout.quayZ + 14],
    [layout.lighthousePoint.x - 1.55, shoreZ - 0.2, layout.lighthousePoint.x + 1.55, layout.lighthousePoint.z - 2.1],
  ];
  world.waterCircles = [
    [layout.lighthousePoint.x, layout.lighthousePoint.z, 4.18],
  ];

  world.lights = () => {
    root.updateMatrixWorld(true);
    const out = [];
    const p = new THREE.Vector3();
    const n = new THREE.Vector3();
    root.traverse((o) => {
      if (!o.userData.lights || !o.visible) return;
      for (const l of o.userData.lights) {
        p.set(l.x, l.y, l.z).applyMatrix4(o.matrixWorld);
        n.set(l.nx, 0, l.nz).transformDirection(o.matrixWorld);
        const facing = l.nx !== 0 || l.nz !== 0;
        out.push({ kind: l.kind, x: p.x, y: p.y, z: p.z, nx: facing ? n.x : 0, nz: facing ? n.z : 0, power: l.power, radius: l.radius });
      }
    });
    return out;
  };
  world.refreshLamps = () => {
    world.lampField = lampField(world.lights(), map);
    setLampField(world.lampField);
  };
  world.refreshLamps();
  return world;
}

export function nearestWalkable(p, walkable, maxR = 1.5) {
  if (walkable(p)) return { x: p.x, z: p.z };
  for (let r = 0.1; r <= maxR + 1e-9; r += 0.1) {
    const n = Math.max(8, Math.round((2 * Math.PI * r) / 0.1));
    for (let k = 0; k < n; k++) {
      const a = (k / n) * Math.PI * 2;
      const q = { x: p.x + Math.cos(a) * r, z: p.z + Math.sin(a) * r };
      if (walkable(q)) return q;
    }
  }
  return { x: p.x, z: p.z };
}

export function findOuting(home, walkable, distance = 2.4, groundAt = null) {
  const base = home.yaw + 1.2;
  const homeClear = walkable(home);
  const level = groundAt ? groundAt(home.x, home.z) : 0;
  for (let k = 0; k < 8; k++) {
    const a = base + (k % 2 === 0 ? 1 : -1) * Math.ceil(k / 2) * (Math.PI / 4);
    const out = { x: home.x + Math.sin(a) * distance, z: home.z + Math.cos(a) * distance };
    let clear = true;
    for (let d = 0.2; d <= distance + 1e-6 && clear; d += 0.2) {
      const p = { x: home.x + Math.sin(a) * d, z: home.z + Math.cos(a) * d };
      if (!walkable(p) && (homeClear || d > 0.8)) clear = false;
      if (groundAt && Math.abs(groundAt(p.x, p.z) - level) > 0.02) clear = false;
    }
    if (clear) return out;
  }
  return { x: home.x, z: home.z };
}
