// V2 3D 射线拾取、自由选址建造（六重前端即时预览 + R 旋转 + 绿红反馈）、自由拖拽铺路与拆除/排水工具。
// 纯校验函数 validatePlacementClient 零 DOM 依赖，可供 Node 单测直接断言与 C# PlacementValidator 一致性。
import * as THREE from '../../vendor/three.bundle.mjs';
import {
  TERRAIN_V2,
  shoreZAt,
  terrainHeightAt,
  isWater,
  isCoastBand,
  isFertileSoil,
  footprintHeightSpread,
  snapToBuildGrid,
  toRoadTile,
  roadTileCenter,
} from '../world/terrain-v2.mjs';

export const PLACEMENT_RULES = Object.freeze({
  minBuildingClearanceM: 1.5,
  doorClearanceM: 2.5,
  maxAllowedHeightSpreadM: 0.55,
});

const RESOURCE_ZH = Object.freeze({
  food: '粮食',
  timber: '木材',
  stone: '石料',
  metal: '铜铁',
  crafts: '工艺品',
  silver: '银币',
});

const NODE_ZH = Object.freeze({
  forest: '森林林地',
  stonedeposit: '山麓石矿脉',
  metalvein: '铜铁矿脉',
  fisheryshoal: '近海渔场',
});

/** 前端 60fps 实时自由选址校验（与 C# PlacementValidator.ValidatePlacement 逐规则一致）。 */
export function validatePlacementClient(mapV2, spec, rawX, rawZ, rotationDeg = 0, politicalPower = 0, checkResources = true) {
  if (!mapV2 || !spec) return { allowed: false, reasonCode: 'missing_spec', reasonZh: '未选择建筑类型', bonuses: [] };

  const x = snapToBuildGrid(rawX);
  const z = snapToBuildGrid(rawZ);
  let rot = ((rotationDeg % 360) + 360) % 360;
  if (rot % 90 !== 0) rot = (Math.round(rot / 90) * 90) % 360;

  const rotated = rot === 90 || rot === 270;
  const w = rotated ? spec.depth : spec.width;
  const d = rotated ? spec.width : spec.depth;
  const hw = w * 0.5;
  const hd = d * 0.5;
  const bonuses = [];
  const deny = (reasonCode, reasonZh) => ({ allowed: false, reasonCode, reasonZh, bonuses: [], x, z, rotationDeg: rot });

  // 0. 唯一地标检查
  if (spec.isUnique && (mapV2.buildings ?? []).some((b) => b.type === spec.type)) {
    return deny('unique_exists', `城邦已建有「${spec.name}」，该地标全城仅限一座。`);
  }

  // 1. 世界边界与疆域圈
  if (
    x - hw < TERRAIN_V2.WORLD_MIN_X + 4 ||
    x + hw > TERRAIN_V2.WORLD_MAX_X - 4 ||
    z - hd < TERRAIN_V2.WORLD_LAND_MIN_Z + 4 ||
    z + hd > TERRAIN_V2.WORLD_SEA_MAX_Z - 12
  ) {
    return deny('out_of_world', '选址超出城邦地图范围。');
  }
  const territory = mapV2.territoryRadiusM ?? 74;
  if (Math.hypot(x, z) > territory) {
    return deny('outside_territory', `超出城邦管辖疆域（当前半径 ${Math.round(territory)}m）。`);
  }

  // 2. 海岸、水域、坡度与未干涸积水洼地
  if (spec.requiresCoast) {
    if (!isCoastBand(x, z)) return deny('requires_coast', `「${spec.name}」必须贴近南部海岸线建造。`);
  } else {
    if (isWater(x, z) || isWater(x - hw, z + hd) || isWater(x + hw, z + hd)) {
      return deny('in_water', '陆地建筑不能建在海水中。');
    }
    const spread = footprintHeightSpread(x, z, w, d);
    if (spread > PLACEMENT_RULES.maxAllowedHeightSpreadM) {
      return deny('too_steep', `此地坡度过陡（高差 ${spread.toFixed(1)}m），请换平坦处。`);
    }
    for (const puddle of mapV2.floodPuddles ?? []) {
      if ((puddle.waterLevel ?? 1) <= 0.25) continue;
      const dx = (x - puddle.x) / ((puddle.rx ?? 6) + hw * 0.65);
      const dz = (z - puddle.z) / ((puddle.rz ?? 5) + hd * 0.65);
      if (dx * dx + dz * dz < 1.0) {
        return deny('flooded_ground', '此处仍有洪灾积水洼地，请先排水或避开。');
      }
    }
  }

  // 3. 自然资源节点邻近规则
  if (spec.requiresNearNode) {
    const maxRange = Math.max(20, spec.radius ?? 20);
    let best = null;
    let bestDist = Infinity;
    for (const n of mapV2.resourceNodes ?? []) {
      if (n.kind !== spec.requiresNearNode || (n.remaining ?? 0) <= 0) continue;
      const dist = Math.hypot(n.x - x, n.z - z);
      if (dist < bestDist) {
        bestDist = dist;
        best = n;
      }
    }
    if (!best || bestDist > maxRange + (best.radius ?? 10) * 0.6) {
      return deny('missing_resource_node', `「${spec.name}」须建在${NODE_ZH[spec.requiresNearNode] ?? '自然资源点'}旁（≤ ${Math.round(maxRange)}m）。`);
    }
    bonuses.push(`邻近资源点（余量 ${best.remaining}）`);
  }

  // 4. 建筑净空防重叠 + 城墙净空 + 正门前 2.5m 出入口净空
  const clearance = spec.isFortification ? 0 : PLACEMENT_RULES.minBuildingClearanceM;
  for (const other of mapV2.buildings ?? []) {
    const oRot = (((other.rotationDeg ?? 0) % 180) + 180) % 180 === 90;
    const ohw = (oRot ? other.depth : other.width) * 0.5;
    const ohd = (oRot ? other.width : other.depth) * 0.5;
    if (Math.abs(x - other.x) < hw + ohw + clearance && Math.abs(z - other.z) < hd + ohd + clearance) {
      return deny('overlap_building', `与「${other.name}」过近，请留出至少 ${PLACEMENT_RULES.minBuildingClearanceM.toFixed(1)}m 通道。`);
    }
  }

  if (!spec.isFortification) {
    for (const wall of mapV2.walls ?? []) {
      const wRot = (((wall.rotationDeg ?? 0) % 180) + 180) % 180 === 90;
      const whw = (wRot ? TERRAIN_V2.WALL_THICKNESS : (wall.length ?? 6)) * 0.5;
      const whd = (wRot ? (wall.length ?? 6) : TERRAIN_V2.WALL_THICKNESS) * 0.5;
      if (Math.abs(x - wall.x) < hw + whw + 1.2 && Math.abs(z - wall.z) < hd + whd + 1.2) {
        return deny('overlap_wall', '太靠近城墙或城防设施，请留出内侧巡防通道。');
      }
    }

    const rad = (rot * Math.PI) / 180;
    const doorX = x + Math.sin(rad) * (spec.depth * 0.5 + PLACEMENT_RULES.doorClearanceM * 0.5);
    const doorZ = z + Math.cos(rad) * (spec.depth * 0.5 + PLACEMENT_RULES.doorClearanceM * 0.5);
    for (const other of mapV2.buildings ?? []) {
      const oRot = (((other.rotationDeg ?? 0) % 180) + 180) % 180 === 90;
      const ohw = (oRot ? other.depth : other.width) * 0.5;
      const ohd = (oRot ? other.width : other.depth) * 0.5;
      if (Math.abs(doorX - other.x) < ohw + 1.0 && Math.abs(doorZ - other.z) < ohd + 1.0) {
        return deny('door_blocked', `建筑大门前被「${other.name}」遮挡，请按 R 旋转朝向。`);
      }
    }
  }

  // 5. 物理仓库实际库存与政治点数
  if (checkResources) {
    if ((spec.politicalCost ?? 0) > politicalPower) {
      return deny('lack_political_power', `政治点数不足（需 ${spec.politicalCost}，当前 ${politicalPower}）。`);
    }
    const stock = mapV2.warehouseStock ?? {};
    for (const [k, cost] of Object.entries(spec.cost ?? {})) {
      if (!cost || cost <= 0) continue;
      const have = stock[k] ?? 0;
      if (have < cost) {
        return deny('lack_resource', `仓库${RESOURCE_ZH[k] ?? k}不足（需 ${cost}，实存 ${have}）。`);
      }
    }
  }

  if (spec.fertileBonus && isFertileSoil(x, z)) bonuses.push('肥沃冲积土：农作产出 +35%');
  return { allowed: true, reasonCode: null, reasonZh: '左键确认建造 · R 旋转 · 右键取消', bonuses, x, z, rotationDeg: rot };
}

/** 创建 3D 建造虚影预览、拖拽道路预览与自由拾取控制器。 */
export function createPlacementController(scene, camera, domElement, { send, onSelectEntity = null, onToolChange = null } = {}) {
  const raycaster = new THREE.Raycaster();
  const ndc = new THREE.Vector2();
  const groundPlane = new THREE.Plane(new THREE.Vector3(0, 1, 0), 0);

  // 当前工具态：'select' | 'build' | 'road-dirt' | 'road-stone' | 'road-remove' | 'demolish' | 'drain'
  let tool = 'select';
  let activeSpec = null;
  let rotationDeg = 0;
  let lastEval = null;
  let mapV2 = null;
  let politicalPower = 0;

  // 建造虚影网格组
  const ghostGroup = new THREE.Group();
  ghostGroup.name = 'placement-ghost-v2';
  ghostGroup.visible = false;
  scene.add(ghostGroup);

  const okMat = new THREE.MeshBasicMaterial({ color: 0x3ec47c, transparent: true, opacity: 0.44, depthWrite: false });
  const badMat = new THREE.MeshBasicMaterial({ color: 0xe05246, transparent: true, opacity: 0.48, depthWrite: false });
  const ghostBox = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), okMat);
  const doorArrow = new THREE.Mesh(new THREE.ConeGeometry(0.65, 1.4, 4).rotateX(Math.PI / 2), new THREE.MeshBasicMaterial({ color: 0xffe296, transparent: true, opacity: 0.85 }));
  const radiusRing = new THREE.Mesh(
    new THREE.RingGeometry(0.96, 1.0, 48).rotateX(-Math.PI / 2),
    new THREE.MeshBasicMaterial({ color: 0x62d99a, transparent: true, opacity: 0.55, side: THREE.DoubleSide, depthWrite: false }),
  );
  ghostGroup.add(ghostBox, doorArrow, radiusRing);

  // 道路拖拽预览组
  const roadPreviewGroup = new THREE.Group();
  roadPreviewGroup.name = 'road-preview-v2';
  scene.add(roadPreviewGroup);
  let paintingRoad = false;
  const paintedTiles = new Map(); // "gx,gz" -> [gx, gz]
  const roadPreviewMat = new THREE.MeshBasicMaterial({ color: 0xe8c77b, transparent: true, opacity: 0.58, depthWrite: false });
  const roadRemoveMat = new THREE.MeshBasicMaterial({ color: 0xe05246, transparent: true, opacity: 0.55, depthWrite: false });

  function setMapState(nextMap, nextPp) {
    mapV2 = nextMap;
    politicalPower = nextPp ?? 0;
  }

  function setTool(nextTool, spec = null) {
    tool = nextTool ?? 'select';
    activeSpec = spec;
    paintingRoad = false;
    clearRoadPreview();
    if (tool !== 'build' || !activeSpec) {
      ghostGroup.visible = false;
      lastEval = null;
    }
    onToolChange?.({ tool, spec: activeSpec, rotationDeg, evalResult: lastEval });
  }

  function rotate() {
    if (tool !== 'build') return;
    rotationDeg = (rotationDeg + 90) % 360;
    if (lastEval) updateGhostAt(lastEval.x, lastEval.z);
  }

  function clearRoadPreview() {
    paintedTiles.clear();
    while (roadPreviewGroup.children.length) roadPreviewGroup.remove(roadPreviewGroup.children[0]);
  }

  function addRoadPreviewTile(gx, gz) {
    const key = `${gx},${gz}`;
    if (paintedTiles.has(key)) return;
    paintedTiles.set(key, [gx, gz]);
    const [cx, cz] = roadTileCenter(gx, gz);
    const y = terrainHeightAt(cx, cz) + 0.14;
    const m = new THREE.Mesh(
      new THREE.PlaneGeometry(TERRAIN_V2.ROAD_TILE_SIZE * 0.94, TERRAIN_V2.ROAD_TILE_SIZE * 0.94).rotateX(-Math.PI / 2),
      tool === 'road-remove' ? roadRemoveMat : roadPreviewMat,
    );
    m.position.set(cx, y, cz);
    roadPreviewGroup.add(m);
  }

  function screenToWorldGround(clientX, clientY, terrainMesh = null) {
    const rect = domElement.getBoundingClientRect();
    ndc.x = ((clientX - rect.left) / Math.max(1, rect.width)) * 2 - 1;
    ndc.y = -((clientY - rect.top) / Math.max(1, rect.height)) * 2 + 1;
    raycaster.setFromCamera(ndc, camera);
    if (terrainMesh) {
      const hits = raycaster.intersectObject(terrainMesh, false);
      if (hits.length > 0) return hits[0].point;
    }
    const pt = new THREE.Vector3();
    if (raycaster.ray.intersectPlane(groundPlane, pt)) {
      pt.y = terrainHeightAt(pt.x, pt.z);
      return pt;
    }
    return null;
  }

  function updateGhostAt(rawX, rawZ) {
    if (tool !== 'build' || !activeSpec || !mapV2) {
      ghostGroup.visible = false;
      return;
    }
    const ev = validatePlacementClient(mapV2, activeSpec, rawX, rawZ, rotationDeg, politicalPower, true);
    lastEval = ev;
    const y = Math.max(TERRAIN_V2.SEA_SURFACE_Y + 0.1, terrainHeightAt(ev.x, ev.z));
    const h = activeSpec.category === 'landmark' ? 5.2 : activeSpec.category === 'military' ? 4.0 : 3.2;
    ghostGroup.visible = true;
    ghostGroup.position.set(ev.x, y, ev.z);
    ghostGroup.rotation.y = (ev.rotationDeg * Math.PI) / 180;
    ghostBox.scale.set(activeSpec.width, h, activeSpec.depth);
    ghostBox.position.y = h * 0.5;
    ghostBox.material = ev.allowed ? okMat : badMat;
    doorArrow.position.set(0, 0.55, activeSpec.depth * 0.5 + 1.15);
    if ((activeSpec.radius ?? 0) > 0) {
      radiusRing.visible = true;
      radiusRing.scale.setScalar(activeSpec.radius);
      radiusRing.position.y = 0.25;
    } else {
      radiusRing.visible = false;
    }
    onToolChange?.({ tool, spec: activeSpec, rotationDeg, evalResult: ev });
  }

  function pickEntityAt(clientX, clientY, pickRoots) {
    const rect = domElement.getBoundingClientRect();
    ndc.x = ((clientX - rect.left) / Math.max(1, rect.width)) * 2 - 1;
    ndc.y = -((clientY - rect.top) / Math.max(1, rect.height)) * 2 + 1;
    raycaster.setFromCamera(ndc, camera);
    const hits = raycaster.intersectObjects(pickRoots.filter(Boolean), true);
    for (const h of hits) {
      let obj = h.object;
      while (obj) {
        if (obj.userData?.pickKind && obj.userData.pickKind !== 'ground') {
          return { kind: obj.userData.pickKind, data: obj.userData, point: h.point };
        }
        obj = obj.parent;
      }
    }
    return null;
  }

  function handlePointerMove(e, terrainMesh) {
    if (tool === 'build' && activeSpec) {
      const pt = screenToWorldGround(e.clientX, e.clientY, terrainMesh);
      if (pt) updateGhostAt(pt.x, pt.z);
    } else if (paintingRoad && (tool === 'road-dirt' || tool === 'road-stone' || tool === 'road-remove')) {
      const pt = screenToWorldGround(e.clientX, e.clientY, terrainMesh);
      if (pt) {
        const [gx, gz] = toRoadTile(pt.x, pt.z);
        addRoadPreviewTile(gx, gz);
      }
    }
  }

  function handlePointerDown(e, terrainMesh) {
    if (e.button === 2 && tool !== 'select') {
      setTool('select');
      return true;
    }
    if (e.button !== 0) return false;

    if (tool === 'road-dirt' || tool === 'road-stone' || tool === 'road-remove') {
      const pt = screenToWorldGround(e.clientX, e.clientY, terrainMesh);
      if (pt) {
        paintingRoad = true;
        clearRoadPreview();
        const [gx, gz] = toRoadTile(pt.x, pt.z);
        addRoadPreviewTile(gx, gz);
        return true;
      }
    }
    return false;
  }

  function handlePointerUp(e, terrainMesh, pickRoots) {
    if (paintingRoad) {
      paintingRoad = false;
      const tiles = [...paintedTiles.values()];
      clearRoadPreview();
      if (tiles.length > 0) {
        if (tool === 'road-remove') send('remove-roads', { tiles });
        else send('paint-roads', { kind: tool === 'road-stone' ? 'stone' : 'dirt', tiles });
      }
      return true;
    }

    if (e.button !== 0) return false;

    if (tool === 'build' && activeSpec) {
      const pt = screenToWorldGround(e.clientX, e.clientY, terrainMesh);
      if (pt) {
        updateGhostAt(pt.x, pt.z);
        if (lastEval?.allowed) {
          send('place-building', {
            buildingType: activeSpec.type,
            x: lastEval.x,
            z: lastEval.z,
            rotationDeg: lastEval.rotationDeg,
          });
        }
      }
      return true;
    }

    const hit = pickEntityAt(e.clientX, e.clientY, pickRoots);
    if (tool === 'demolish') {
      if (hit?.kind === 'building' && hit.data.building?.id) {
        send('demolish-building', { buildingId: hit.data.building.id });
        return true;
      }
      return false;
    }
    if (tool === 'drain') {
      if (hit?.kind === 'flood-puddle' && hit.data.puddle?.id) {
        send('drain-flood', { puddleId: hit.data.puddle.id });
        return true;
      }
      return false;
    }

    // 默认自由点选实体（建筑、废墟、积水洼地、资源点、居民）
    if (hit) {
      onSelectEntity?.(hit);
      return true;
    }
    onSelectEntity?.(null);
    return false;
  }

  return {
    get tool() { return tool; },
    get activeSpec() { return activeSpec; },
    get rotationDeg() { return rotationDeg; },
    get lastEval() { return lastEval; },
    get isPaintingRoad() { return paintingRoad; },
    setMapState,
    setTool,
    rotate,
    handlePointerMove,
    handlePointerDown,
    handlePointerUp,
  };
}
