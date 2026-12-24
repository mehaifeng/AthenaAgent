// Phase 2 重做城墙、箭塔、城门、连接角与实体登城马道（统一 4.0m 墙厚 / 2.8m 双人并排栈道 / 4.2m 标高）。
// 四状态：overgrown（藤蔓盘绕）、intact（Lv.1–3 阶梯演进）、damaged（裂痕焦黑）、breached（坍塌碎石豁口）。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit } from './kit.mjs';
import { rng, hashSeed } from './noise.mjs';
import { TERRAIN_V2, terrainHeightAt } from '../world/terrain-v2.mjs';

export const WALL_SPEC = Object.freeze({
  thickness: TERRAIN_V2.WALL_THICKNESS,      // 4.0m
  walkwayWidth: TERRAIN_V2.WALL_WALKWAY_WIDTH, // 2.8m（轻松两人并排巡逻）
  rampartY: TERRAIN_V2.RAMPART_Y,            // 4.2m 统一贯通标高
  outerParapetH: 1.18,
  innerRailH: 0.62,
  gateArchW: 3.6,
  gateArchH: 3.85,
  towerSize: 6.0,
  stairWidth: 2.4,
});

function addOrganicIvyClusters(kit, M, seedKey, spots) {
  const r = rng(hashSeed(seedKey));
  const ivyDark = M.cypress ?? M.ivy;
  for (const [x, y, z, w, h, d] of spots) {
    // 主垂帘叶团 + 错落小叶簇 + 攀爬枝干，彻底告别扁平方块贴片
    const count = Math.max(4, Math.round(w * 2.2));
    for (let i = 0; i < count; i++) {
      const ox = (i / Math.max(1, count - 1) - 0.5) * w + (r() - 0.5) * 0.35;
      const drop = h * (0.45 + r() * 0.65);
      const cw = 0.42 + r() * 0.48;
      const cd = Math.max(0.22, d * (0.7 + r() * 0.6));
      kit.box(i % 3 === 0 ? ivyDark : M.ivy, cw, drop, cd, x + ox, y - drop * 0.35, z + (r() - 0.5) * 0.14, (r() - 0.5) * 0.3, (r() - 0.5) * 0.12, (r() - 0.5) * 0.18);
      // 细藤枝
      if (i % 2 === 0) {
        kit.cylinder(M.bark, 0.04, 0.06, drop * 1.05, x + ox, y - drop * 0.35, z, 5, 0, (r() - 0.5) * 0.15);
      }
    }
  }
}

function addWallMerlons(kit, M, len, yBase, zOuter, lv, damaged, seed) {
  const r = rng(seed);
  const merlonMat = M.stone;
  const trimMat = M.marble;
  const spacing = 2.0;
  const count = Math.max(2, Math.floor(len / spacing));
  const step = len / count;

  // 外侧连贯女墙底座
  kit.box(M.vaultStone ?? M.stone, len, 0.68, 0.62, 0, yBase + 0.34, zOuter);
  if (lv >= 2) {
    kit.box(trimMat, len + 0.06, 0.14, 0.74, 0, yBase + 0.06, zOuter - 0.04);
  }

  for (let i = 0; i < count; i++) {
    if (damaged && r() < 0.28) continue; // 战损缺齿
    const mx = -len * 0.5 + (i + 0.5) * step;
    const mh = lv >= 3 ? 0.72 : 0.56;
    kit.box(merlonMat, 1.08, mh, 0.62, mx, yBase + 0.68 + mh * 0.5, zOuter);
    // 垛顶斜石盖帽
    kit.box(trimMat, 1.18, 0.12, 0.7, mx, yBase + 0.68 + mh + 0.06, zOuter);
    if (lv >= 3 && i % 2 === 0) {
      // Lv.3 悬挂圆盾装饰
      kit.cylinder(M.bronze, 0.38, 0.38, 0.08, mx, yBase + 0.55, zOuter - 0.34, 10, Math.PI * 0.5);
    }
  }
}

/** 1. 标准城墙段（4.0m 厚 × 2.8m 双人栈道 × 4.2m 标高） */
export function buildWallSegment(w, M) {
  const g = new THREE.Group();
  g.name = `wall:${w.id}`;
  const kit = new Kit();
  const len = w.length ?? 12;
  const thick = WALL_SPEC.thickness;
  const rampartY = WALL_SPEC.rampartY;
  const lv = Math.max(1, w.level ?? 1);
  const cond = w.condition ?? 'overgrown';
  const wallMat = M.vaultStone ?? M.stone;
  const seed = hashSeed(w.id);
  const r = rng(seed);

  if (cond === 'breached') {
    // 真实轰塌/洪水豁口：两端阶梯状断墙 + 中间完全可通行的碎石坡（绝不封死地面）
    const stub = Math.min(4.4, len * 0.22);
    for (const side of [-1, 1]) {
      const sx = side * (len * 0.5 - stub * 0.5);
      kit.box(wallMat, stub, rampartY * 0.88, thick, sx, rampartY * 0.44, 0);
      kit.box(M.pave, stub * 0.9, 0.16, WALL_SPEC.walkwayWidth, sx, rampartY * 0.88 + 0.08, 0);
      // 阶梯状碎裂断面
      const inward = -side;
      kit.box(wallMat, 1.6, rampartY * 0.56, thick * 0.82, sx + inward * (stub * 0.5 + 0.6), rampartY * 0.28, 0.15 * side);
      kit.box(M.stone, 1.3, rampartY * 0.3, thick * 0.68, sx + inward * (stub * 0.5 + 1.8), rampartY * 0.15, -0.2 * side);
    }
    // 豁口地面散落巨石与折断木梁（低矮 ≤ 0.32m，不挡视觉与通行）
    const gapSpan = Math.max(2, len - stub * 2 - 2.4);
    const debrisCount = Math.max(8, Math.round(gapSpan * 0.8));
    for (let k = 0; k < debrisCount; k++) {
      const rx = (r() - 0.5) * gapSpan;
      const rz = (r() - 0.5) * (thick + 2.8);
      const rw = 0.65 + r() * 0.9;
      const rh = 0.18 + r() * 0.28;
      kit.box(k % 3 === 0 ? wallMat : M.stone, rw, rh, 0.6 + r() * 0.75, rx, rh * 0.5, rz, r() * Math.PI);
    }
    kit.box(M.darkWood, 2.2, 0.14, 0.2, 0.3, 0.18, 0.4, 0.7);
    addOrganicIvyClusters(kit, M, `${w.id}:ivy`, [
      [-len * 0.5 + stub * 0.45, rampartY * 0.75, thick * 0.52, stub * 0.75, 2.2, 0.38],
      [len * 0.5 - stub * 0.45, rampartY * 0.72, -thick * 0.52, stub * 0.7, 2.0, 0.38],
    ]);
  } else {
    // 底部加宽石基（4.4m 宽 × 0.85m 高）增强厚重感
    kit.box(M.stone, len + 0.08, 0.85, thick + 0.42, 0, 0.425, 0);
    // 主墙体（4.0m 厚 × 4.2m 标高）
    kit.box(wallMat, len, rampartY - 0.85, thick, 0, 0.85 + (rampartY - 0.85) * 0.5, 0);
    // 顶部石腰线与 2.8m 双人并排石板栈道
    kit.box(M.marble, len + 0.06, 0.18, thick + 0.22, 0, rampartY - 0.09, 0);
    kit.box(M.pave, len + 0.04, 0.14, WALL_SPEC.walkwayWidth, 0, rampartY + 0.07, 0.1);

    // 外墙扶壁石柱（每 6m 一道，打破光秃墙面）
    const piers = Math.max(1, Math.floor(len / 6));
    for (let i = 0; i <= piers; i++) {
      const px = -len * 0.5 + (i / piers) * len;
      if (Math.abs(px) > len * 0.46) continue;
      kit.box(M.stone, 0.75, rampartY - 0.2, 0.38, px, (rampartY - 0.2) * 0.5, -thick * 0.5 - 0.14);
      kit.box(M.stone, 0.65, rampartY - 0.2, 0.32, px, (rampartY - 0.2) * 0.5, thick * 0.5 + 0.12);
    }

    // 外侧垛口女墙（朝 -Z 城外）与内侧矮护栏（朝 +Z 城内）
    addWallMerlons(kit, M, len, rampartY, -thick * 0.5 + 0.32, lv, cond === 'damaged', seed + 19);
    kit.box(M.stone, len, WALL_SPEC.innerRailH, 0.36, 0, rampartY + WALL_SPEC.innerRailH * 0.5, thick * 0.5 - 0.18);

    // Lv.2+ 城头军械架与火把架
    if (lv >= 2 && len >= 10) {
      for (const sx of [-len * 0.28, len * 0.28]) {
        kit.cylinder(M.bronze, 0.06, 0.08, 1.25, sx, rampartY + 0.62, thick * 0.5 - 0.48, 6);
        kit.box(M.lanternPane ?? M.gold, 0.24, 0.28, 0.24, sx, rampartY + 1.32, thick * 0.5 - 0.48);
        kit.light('lantern', sx, rampartY + 1.4, thick * 0.5 - 0.48, { power: 0.9, radius: 7 });
      }
    }

    if (cond === 'overgrown') {
      const ivySpots = [];
      const clusters = Math.max(2, Math.floor(len / 6));
      for (let i = 0; i < clusters; i++) {
        const vx = -len * 0.4 + (clusters === 1 ? 0 : (i / (clusters - 1)) * len * 0.8);
        ivySpots.push([vx, rampartY + 0.15, thick * 0.53, 2.8, 3.1, 0.36]);
        ivySpots.push([vx + 0.9, rampartY + 0.4, -thick * 0.53, 2.6, 2.9, 0.36]);
      }
      addOrganicIvyClusters(kit, M, `${w.id}:ivy`, ivySpots);
    } else if (cond === 'damaged') {
      // 受损焦痕与墙脚碎石
      const scorch = new THREE.MeshStandardMaterial({ color: 0x3b3530, roughness: 0.96 });
      kit.box(scorch, Math.min(4.2, len * 0.35), 2.4, thick + 0.16, 0, 1.8, 0);
      kit.box(M.stone, 1.4, 0.45, 1.1, -1.2, 0.22, -thick * 0.5 - 0.7, 0.4);
      kit.box(M.stone, 1.1, 0.38, 0.95, 1.4, 0.19, -thick * 0.5 - 0.6, 1.1);
    }
  }

  const built = kit.build(g);
  if (cond === 'breached') {
    // 为整段城墙缺口铺设透明全覆盖拾取盒，确保点击缺口中间任意空隙都能稳定选中并修补！
    const hitBox = new THREE.Mesh(
      new THREE.BoxGeometry(len, 2.8, thick + 1.8),
      new THREE.MeshBasicMaterial({ transparent: true, opacity: 0, depthWrite: false, colorWrite: false }),
    );
    hitBox.name = 'breach-hit-box';
    hitBox.position.set(0, 1.4, 0);
    hitBox.userData.pickKind = 'wall';
    hitBox.userData.wall = w;
    built.add(hitBox);
  }
  built.userData.pickKind = 'wall';
  built.userData.wall = w;
  return built;
}

/** 2. 古城门楼（双堡墩 + 3.6m×3.85m 拱形门洞 + 青铜铁箍双扇木门 + 吊闸 + 4.2m 贯通城楼栈道） */
export function buildWallGate(w, M) {
  const g = new THREE.Group();
  g.name = `wall:${w.id}`;
  const kit = new Kit();
  const len = Math.max(10, w.length ?? 10);
  const thick = WALL_SPEC.thickness + 0.8;
  const rampartY = WALL_SPEC.rampartY;
  const archW = WALL_SPEC.gateArchW;
  const lv = Math.max(1, w.level ?? 1);
  const cond = w.condition ?? 'overgrown';
  const wallMat = M.vaultStone ?? M.stone;
  const pierW = (len - archW) * 0.5;

  // 左右厚重门堡墩（0→4.2m 实心底座，4.2m 以上留出 2.8m 宽城头贯通门洞，士兵走过城门楼绝不穿模！）
  const towerTopH = rampartY + 2.4 + (lv - 1) * 0.45;
  const sideThick = (thick - WALL_SPEC.walkwayWidth) * 0.5; // 外侧与内侧承重墩墙各 1.0m
  for (const side of [-1, 1]) {
    const px = side * (archW * 0.5 + pierW * 0.5);
    kit.box(M.stone, pierW + 0.24, 0.85, thick + 0.36, px, 0.425, 0);
    kit.box(wallMat, pierW, rampartY - 0.85, thick, px, 0.85 + (rampartY - 0.85) * 0.5, 0);
    // 4.2m 以上仅沿城外/城内两侧立墙墩，中间留出 2.8m 贯通拱廊让双排士兵直穿城门楼！
    const archPassH = towerTopH - rampartY - 0.35;
    kit.box(wallMat, pierW, archPassH, sideThick, px, rampartY + archPassH * 0.5, -thick * 0.5 + sideThick * 0.5);
    kit.box(wallMat, pierW, archPassH, sideThick, px, rampartY + archPassH * 0.5, thick * 0.5 - sideThick * 0.5);
    // 门堡顶盖与石腰线
    kit.box(wallMat, pierW, 0.35, thick, px, towerTopH - 0.175, 0);
    kit.box(M.marble, pierW + 0.16, 0.18, thick + 0.22, px, towerTopH + 0.05, 0);
    // 门堡垛口
    for (const ox of [-pierW * 0.28, pierW * 0.28]) {
      kit.box(M.stone, 0.9, 0.62, 0.48, px + ox, towerTopH + 0.42, -thick * 0.5 + 0.24);
      kit.box(M.stone, 0.9, 0.62, 0.48, px + ox, towerTopH + 0.42, thick * 0.5 - 0.24);
    }
    // 门前青铜火盆
    kit.cylinder(M.bronze, 0.38, 0.26, 0.95, px, 0.48, -thick * 0.5 - 0.65, 10);
    kit.box(M.lanternPane ?? M.gold, 0.42, 0.22, 0.42, px, 1.05, -thick * 0.5 - 0.65);
    kit.light('lantern', px, 1.2, -thick * 0.5 - 0.65, { power: 1.2, radius: 9 });
  }

  // 门洞上方拱券过梁 + 4.2m 贯通石板桥面
  if (cond !== 'breached') {
    kit.box(wallMat, archW + 0.4, 0.85, thick - 0.15, 0, rampartY - 0.425, 0);
    kit.box(M.marble, archW + 0.6, 0.22, thick + 0.15, 0, rampartY - 0.82, 0);
    // 拱顶拱心石
    kit.box(M.marble, 0.65, 0.65, thick + 0.26, 0, rampartY - 0.52, 0);
    // 4.2m 贯通栈道铺板
    kit.box(M.pave, len, 0.16, WALL_SPEC.walkwayWidth, 0, rampartY + 0.08, 0.1);
    // 门楼上方外侧城垛
    addWallMerlons(kit, M, archW + 0.6, rampartY, -thick * 0.5 + 0.32, lv, cond === 'damaged', hashSeed(w.id));
    kit.box(M.stone, archW + 0.4, WALL_SPEC.innerRailH, 0.36, 0, rampartY + WALL_SPEC.innerRailH * 0.5, thick * 0.5 - 0.18);

    // 城门悬挂赤陶红战旗
    kit.box(M.accent, 0.85, 1.9, 0.06, 0, rampartY + 0.1, -thick * 0.5 - 0.12);

    // 门洞青铜铁箍双扇橡木门 + 吊闸栅栏（随 gateClosed 真实切换！）
    const gateClosed = !!w.gateClosed;
    if (gateClosed) {
      kit.box(M.darkWood, archW - 0.12, 3.55, 0.32, 0, 1.78, 0);
      for (const hy of [0.85, 1.9, 2.95]) {
        kit.box(M.bronze, archW - 0.1, 0.16, 0.38, 0, hy, 0);
      }
      // 落下的青铜吊闸栅栏
      for (let gx = -1.4; gx <= 1.41; gx += 0.46) {
        kit.cylinder(M.bronze, 0.055, 0.055, 3.5, gx, 1.75, -0.45, 6);
      }
    } else {
      // 开启态：双扇大门折贴于门洞左右内壁，吊闸高悬在拱顶下方
      kit.box(M.darkWood, 0.26, 3.5, 1.65, -archW * 0.5 + 0.18, 1.75, 0.82);
      kit.box(M.darkWood, 0.26, 3.5, 1.65, archW * 0.5 - 0.18, 1.75, 0.82);
      kit.box(M.bronze, archW - 0.2, 0.24, 0.14, 0, 3.25, -0.45);
      for (let gx = -1.4; gx <= 1.41; gx += 0.46) {
        kit.cylinder(M.bronze, 0.05, 0.05, 0.55, gx, 3.12, -0.45, 6);
      }
    }
  } else {
    // 城门被撞毁：破碎门板倒卧地面
    kit.box(M.darkWood, 1.8, 0.22, 1.5, -0.7, 0.14, 0.9, 0.4);
    kit.box(M.darkWood, 1.6, 0.22, 1.4, 0.8, 0.14, -0.6, -0.5);
  }

  if (cond === 'overgrown') {
    addOrganicIvyClusters(kit, M, `${w.id}:ivy`, [
      [-archW * 0.5 - pierW * 0.5, towerTopH - 0.6, thick * 0.54, pierW * 0.8, 2.8, 0.35],
      [archW * 0.5 + pierW * 0.5, towerTopH - 0.8, -thick * 0.54, pierW * 0.8, 2.6, 0.35],
    ]);
  }

  const built = kit.build(g);
  if (cond === 'breached') {
    // 为整段城墙缺口铺设透明全覆盖拾取盒，确保点击缺口中间任意空隙都能稳定选中并修补！
    const hitBox = new THREE.Mesh(
      new THREE.BoxGeometry(len, 2.8, thick + 1.8),
      new THREE.MeshBasicMaterial({ transparent: true, opacity: 0, depthWrite: false, colorWrite: false }),
    );
    hitBox.name = 'breach-hit-box';
    hitBox.position.set(0, 1.4, 0);
    hitBox.userData.pickKind = 'wall';
    hitBox.userData.wall = w;
    built.add(hitBox);
  }
  built.userData.pickKind = 'wall';
  built.userData.wall = w;
  return built;
}

/** 3. 城墙箭塔（6×6m；4.2m 标高四向贯通拱门让巡逻兵直接穿行；顶层瞭望战台 + 烽火盆 + Lv.2 扭力弩炮） */
export function buildWatchTower(w, M) {
  const g = new THREE.Group();
  g.name = `wall:${w.id}`;
  const kit = new Kit();
  const s = WALL_SPEC.towerSize; // 6.0m
  const rampartY = WALL_SPEC.rampartY;
  const lv = Math.max(1, w.level ?? 1);
  const cond = w.condition ?? 'overgrown';
  const wallMat = M.vaultStone ?? M.stone;

  // 底层实心基础塔墩（0m → 4.2m，宽 6.2m 完美包覆 4.0m 城墙衔接角，杜绝任何缝隙）
  kit.box(M.stone, s + 0.45, 0.9, s + 0.45, 0, 0.45, 0);
  kit.box(wallMat, s, rampartY - 0.9, s, 0, 0.9 + (rampartY - 0.9) * 0.5, 0);
  kit.box(M.marble, s + 0.26, 0.2, s + 0.26, 0, rampartY - 0.08, 0);
  // 4.2m 贯通地板（与相邻城墙栈道严格齐平）
  kit.box(M.pave, s - 0.2, 0.16, s - 0.2, 0, rampartY + 0.08, 0);

  if (cond !== 'breached') {
    // 4.2m → 7.0m 四角石柱承重（四面留出 3.2m 宽贯通拱口，士兵可从东西南北任意城墙顺畅穿过塔身！）
    const midH = 2.75 + (lv - 1) * 0.35;
    const cornerOff = s * 0.5 - 0.65;
    for (const cx of [-cornerOff, cornerOff]) {
      for (const cz of [-cornerOff, cornerOff]) {
        kit.box(wallMat, 1.3, midH, 1.3, cx, rampartY + midH * 0.5, cz);
      }
    }
    // 顶层瞭望战台（y = 7.0m+）
    const deckY = rampartY + midH;
    kit.box(wallMat, s + 0.32, 0.55, s + 0.32, 0, deckY + 0.275, 0);
    kit.box(M.pave, s - 0.3, 0.14, s - 0.3, 0, deckY + 0.62, 0);

    // 塔顶四面女墙与垛齿
    const merlonY = deckY + 0.55;
    for (const side of [-1, 1]) {
      kit.box(M.stone, s + 0.2, 0.52, 0.45, 0, merlonY + 0.26, side * (s * 0.5 - 0.08));
      kit.box(M.stone, 0.45, 0.52, s + 0.2, side * (s * 0.5 - 0.08), merlonY + 0.26, 0);
      for (const off of [-2.1, 0, 2.1]) {
        kit.box(M.stone, 0.85, 0.58, 0.45, off, merlonY + 0.8, side * (s * 0.5 - 0.08));
        kit.box(M.stone, 0.45, 0.58, 0.85, side * (s * 0.5 - 0.08), merlonY + 0.8, off);
      }
    }

    // 塔顶青铜烽火盆 + 飘扬军旗
    kit.cylinder(M.bronze, 0.52, 0.34, 0.72, -1.35, deckY + 1.0, -1.35, 10);
    kit.box(M.lanternPane ?? M.gold, 0.55, 0.28, 0.55, -1.35, deckY + 1.44, -1.35);
    kit.light('lantern', -1.35, deckY + 1.6, -1.35, { power: 1.4, radius: 12 });

    kit.cylinder(M.wood, 0.06, 0.08, 3.2, 1.6, deckY + 2.15, 1.6, 6);
    kit.box(M.accent, 1.15, 0.68, 0.06, 2.18, deckY + 3.25, 1.6);

    // Lv.2+ 架设城头扭力弩炮（清晰可辨的希腊重型城防器械）
    if (lv >= 2) {
      kit.cylinder(M.darkWood, 0.28, 0.42, 0.85, 0.2, deckY + 1.05, -0.3, 8);
      kit.box(M.wood, 0.34, 0.24, 2.2, 0.2, deckY + 1.55, -0.5);
      kit.box(M.darkWood, 2.2, 0.16, 0.18, 0.2, deckY + 1.58, -1.25);
      kit.cylinder(M.bronze, 0.18, 0.18, 0.52, -0.45, deckY + 1.55, -1.25, 8);
      kit.cylinder(M.bronze, 0.18, 0.18, 0.52, 0.85, deckY + 1.55, -1.25, 8);
    }
  }

  if (cond === 'overgrown') {
    addOrganicIvyClusters(kit, M, `${w.id}:ivy`, [
      [0, rampartY - 0.1, s * 0.53, s * 0.75, 3.2, 0.38],
      [s * 0.53, rampartY - 0.2, 0, 0.38, 3.0, s * 0.7],
      [0, rampartY - 0.2, -s * 0.53, s * 0.65, 2.8, 0.38],
    ]);
  }

  const built = kit.build(g);
  if (w.condition === 'breached') {
    const hitBox = new THREE.Mesh(
      new THREE.BoxGeometry(s + 1.2, 2.8, s + 1.2),
      new THREE.MeshBasicMaterial({ transparent: true, opacity: 0, depthWrite: false, colorWrite: false }),
    );
    hitBox.name = 'breach-hit-box';
    hitBox.position.set(0, 1.4, 0);
    hitBox.userData.pickKind = 'wall';
    hitBox.userData.wall = w;
    built.add(hitBox);
  }
  built.userData.pickKind = 'wall';
  built.userData.wall = w;
  return built;
}

/** 4. 实体登城石马道（宽 2.4m，长 8.0m，18 级实体石阶 + 拱券底座 + 顶层衔接桥，严格 0m → 4.2m 无瞬移零穿模） */
export const WALL_STAIR_STEPS = 18;

export function buildWallStair(w, M) {
  const g = new THREE.Group();
  g.name = `wall:${w.id}`;
  const kit = new Kit();
  const len = w.length ?? 8.0;
  const stairW = WALL_SPEC.stairWidth;
  const rampartY = WALL_SPEC.rampartY;
  const wallMat = M.vaultStone ?? M.stone;
  const steps = WALL_STAIR_STEPS;

  // 本地坐标约定：-X 端为地面入口（y = 0），+X 端为城头入口（y = 4.2m），紧贴 -Z 侧城墙内壁
  for (let i = 0; i < steps; i++) {
    const t = (i + 1) / steps;
    const sh = rampartY * t;
    const sx = -len * 0.5 + (i + 0.5) * (len / steps);
    kit.box(wallMat, len / steps + 0.05, sh, stairW, sx, sh * 0.5, 0);
    // 阶面浅色防滑石条（顶面 = sh + 0.10）
    kit.box(M.pave, len / steps + 0.03, 0.12, stairW - 0.24, sx, sh + 0.04, 0);
    // 外侧阶梯矮护墙（防跌落）
    kit.box(M.stone, len / steps + 0.04, 0.62, 0.26, sx, sh + 0.31, stairW * 0.5 - 0.13);
  }

  // 顶部转角衔接桥（从马道顶端平稳并入城墙 4.2m 栈道，杜绝踏空缝隙）
  kit.box(wallMat, 2.4, rampartY, stairW + 1.8, len * 0.5 + 1.0, rampartY * 0.5, -0.9);
  kit.box(M.pave, 2.3, 0.16, stairW + 1.6, len * 0.5 + 1.0, rampartY + 0.08, -0.9);
  kit.box(M.stone, 2.4, 0.62, 0.28, len * 0.5 + 1.0, rampartY + 0.31, stairW * 0.5 - 0.14);

  const built = kit.build(g);
  built.userData.pickKind = 'wall';
  built.userData.wall = w;
  return built;
}

/** 统一城防构件分派入口（同时兼容 snake_case 与 camelCase 类型标识）。 */
export function buildFortificationPiece(w, M) {
  const wt = String(w?.type ?? '').toLowerCase().replace(/_/g, '');
  if (wt === 'wallstair') return buildWallStair(w, M);
  if (wt === 'watchtower') return buildWatchTower(w, M);
  if (wt === 'wallgate') return buildWallGate(w, M);
  return buildWallSegment(w, M);
}
