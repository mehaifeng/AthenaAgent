// Phase 8+ 精细资源建筑分级产业动画系统（Lv.1 → Lv.2 → Lv.3 鲜明工序与机械演进）。
// 雇员无需在全图奔波找树找矿，直接在各自资源建筑院内进行木材锯解加工、圆石切割打磨、矿产破碎冶炼、
// 麦田风车打谷、橄榄石碾榨油、渔港吊网、陶轮制陶与烤炉烘烤等生动工业动画，并联动颗粒特效。
import * as THREE from '../../vendor/three.bundle.mjs';

export const ANIMATED_INDUSTRY_TYPES = Object.freeze([
  'lumberCamp', 'quarry', 'ironMine', 'farm', 'orchard',
  'fishery', 'workshop', 'bakery', 'warehouse', 'granary',
]);

function matOf(M, key, fallbackColor = 0x8b7d6b) {
  if (M && M[key]) return M[key];
  return new THREE.MeshStandardMaterial({ color: fallbackColor, roughness: 0.85 });
}

function clothShade(M, idx) {
  if (Array.isArray(M?.clothShades) && M.clothShades.length > 0) {
    return M.clothShades[((idx % M.clothShades.length) + M.clothShades.length) % M.clothShades.length];
  }
  return matOf(M, 'wood', 0x6f5a44);
}

function boxMesh(mat, w, h, d, x = 0, y = 0, z = 0) {
  const m = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), mat);
  m.position.set(x, y, z);
  m.castShadow = true;
  m.receiveShadow = true;
  return m;
}

function cylMesh(mat, rt, rb, h, seg = 10, x = 0, y = 0, z = 0) {
  const m = new THREE.Mesh(new THREE.CylinderGeometry(rt, rb, h, seg), mat);
  m.position.set(x, y, z);
  m.castShadow = true;
  m.receiveShadow = true;
  return m;
}

/** 构造精致的微型工坊操作工（穿植物染工作短袍，带可动躯干、头部与双臂关节，绝不发白泛光）。 */
function makeWorkerRig(M, clothIdx = 2) {
  const root = new THREE.Group();
  const skin = matOf(M, 'skin', 0xd2a884);
  const cloth = clothShade(M, clothIdx);
  const leather = matOf(M, 'leather', 0x5a3a26);
  const hair = (Array.isArray(M?.hairShades) && M.hairShades[clothIdx % M.hairShades.length]) || matOf(M, 'darkWood', 0x3b2c22);

  // 双腿与皮凉鞋
  root.add(cylMesh(skin, 0.065, 0.055, 0.62, 6, -0.1, 0.31, 0));
  root.add(cylMesh(skin, 0.065, 0.055, 0.62, 6, 0.1, 0.31, 0));
  root.add(boxMesh(leather, 0.11, 0.06, 0.18, -0.1, 0.03, 0.03));
  root.add(boxMesh(leather, 0.11, 0.06, 0.18, 0.1, 0.03, 0.03));

  // 可俯仰扭转的上半身
  const torso = new THREE.Group();
  torso.position.set(0, 0.62, 0);
  root.add(torso);

  torso.add(cylMesh(cloth, 0.17, 0.21, 0.62, 8, 0, 0.31, 0));
  torso.add(boxMesh(leather, 0.36, 0.07, 0.24, 0, 0.16, 0)); // 腰带

  // 头与头发
  const head = new THREE.Group();
  head.position.set(0, 0.72, 0);
  head.add(new THREE.Mesh(new THREE.SphereGeometry(0.13, 8, 8), skin));
  const cap = new THREE.Mesh(new THREE.SphereGeometry(0.136, 8, 6, 0, Math.PI * 2, 0, Math.PI * 0.58), hair);
  cap.position.y = 0.02;
  head.add(cap);
  torso.add(head);

  // 左右肩关节与手臂
  const armL = new THREE.Group();
  armL.position.set(-0.21, 0.56, 0);
  armL.add(cylMesh(skin, 0.05, 0.045, 0.46, 6, 0, -0.22, 0));
  torso.add(armL);

  const armR = new THREE.Group();
  armR.position.set(0.21, 0.56, 0);
  armR.add(cylMesh(skin, 0.05, 0.045, 0.46, 6, 0, -0.22, 0));
  torso.add(armR);

  return { root, torso, head, armL, armR };
}

/** 构造木质辐射飞轮/脚踏轮（用于 Lv.3 机械锯木厂与 Lv.3 巨型脚踏轮采石起重机）。 */
function makeSpokedWheel(M, radius, thickness, spokes = 8) {
  const wheel = new THREE.Group();
  const wood = matOf(M, 'wood', 0x9b744d);
  const darkWood = matOf(M, 'darkWood', 0x543a26);
  const bronze = matOf(M, 'bronze', 0x9b7642);

  // 双环轮辋（用 12 段直木拼成古希腊风格木轮圈）
  const segs = 12;
  const segLen = 2 * Math.PI * radius / segs + 0.04;
  for (let i = 0; i < segs; i++) {
    const a = (i / segs) * Math.PI * 2;
    const rim = boxMesh(darkWood, thickness, 0.14, segLen);
    rim.position.set(0, Math.sin(a) * radius, Math.cos(a) * radius);
    rim.rotation.x = -a;
    wheel.add(rim);
  }
  for (let i = 0; i < spokes; i++) {
    const a = (i / spokes) * Math.PI * 2;
    const spoke = boxMesh(wood, thickness * 0.72, 0.08, radius * 2);
    spoke.rotation.x = a;
    wheel.add(spoke);
  }
  const hub = cylMesh(bronze, 0.18, 0.18, thickness * 1.45, 8);
  hub.rotation.z = Math.PI * 0.5;
  wheel.add(hub);
  return wheel;
}

/** 1. 伐木与木材加工场（Lv.1 木马框锯 → Lv.2 双人高架大拉锯+旋臂吊木 → Lv.3 飞轮水动机械锯木厂+自动送木车） */
function buildLumberIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const w = b.width ?? 7;
  const d = b.depth ?? 7;
  const wood = matOf(M, 'wood', 0x9c754c);
  const darkWood = matOf(M, 'darkWood', 0x523927);
  const bark = matOf(M, 'bark', 0x4b3828);
  const steel = matOf(M, 'ashlar', 0xc9cfd4);
  const y0 = plinthH;
  const upd = [];

  if (lv === 1) {
    // Lv.1：木马锯架 + 横放圆木 + 木匠推拉框锯锯木
    const bx = 0.75, bz = d * 0.22;
    g.add(boxMesh(darkWood, 0.12, 0.82, 0.9, bx - 0.65, y0 + 0.41, bz));
    g.add(boxMesh(darkWood, 0.12, 0.82, 0.9, bx + 0.65, y0 + 0.41, bz));
    const log = cylMesh(bark, 0.22, 0.24, 2.15, 8, bx, y0 + 0.9, bz);
    log.rotation.z = Math.PI * 0.5;
    g.add(log);
    // 旁侧叠好的新鲜浅色木板
    for (let i = 0; i < 4; i++) {
      g.add(boxMesh(wood, 1.55, 0.09, 0.34, -w * 0.22, y0 + 0.05 + i * 0.1, d * 0.34));
    }

    const saw = new THREE.Group();
    saw.add(boxMesh(darkWood, 0.08, 0.45, 0.06, 0, 0.15, -0.45));
    saw.add(boxMesh(darkWood, 0.08, 0.45, 0.06, 0, 0.15, 0.45));
    saw.add(boxMesh(wood, 0.06, 0.07, 0.95, 0, 0.34, 0));
    saw.add(boxMesh(steel, 0.03, 0.1, 0.92, 0, -0.02, 0)); // 闪亮锯条
    saw.position.set(bx, y0 + 1.05, bz);
    g.add(saw);

    const worker = makeWorkerRig(M, 3);
    worker.root.position.set(bx, y0, bz + 0.92);
    worker.root.rotation.y = Math.PI;
    g.add(worker.root);

    let chipCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const s = Math.sin(t * 5.2);
      saw.position.z = bz + s * 0.34;
      saw.position.y = y0 + 1.05 - Math.abs(s) * 0.06;
      worker.torso.rotation.x = 0.22 + s * 0.14;
      worker.armL.rotation.x = -1.05 - s * 0.42;
      worker.armR.rotation.x = -1.05 - s * 0.42;
      chipCd -= dt;
      if (particles && chipCd <= 0 && Math.abs(s) > 0.7) {
        chipCd = 0.36;
        particles.burst('splinter', worldOrigin.x + bx, worldOrigin.y + y0 + 0.95, worldOrigin.z + bz, 2, 0.35);
      }
    });
  } else if (lv === 2) {
    // Lv.2：双人高架大拉锯台 + 旋转悬臂吊木架
    const sx = 0.9, sz = d * 0.22;
    for (const px of [-0.9, 0.9]) {
      for (const pz of [-0.55, 0.55]) {
        g.add(cylMesh(darkWood, 0.08, 0.1, 1.45, 6, sx + px, y0 + 0.72, sz + pz));
      }
    }
    g.add(boxMesh(wood, 2.2, 0.14, 1.3, sx, y0 + 1.46, sz));
    g.add(boxMesh(bark, 2.4, 0.36, 0.4, sx, y0 + 1.72, sz));

    // 垂直大框锯
    const pitSaw = new THREE.Group();
    pitSaw.add(boxMesh(steel, 0.05, 1.55, 0.16, 0, 0, 0));
    pitSaw.add(boxMesh(darkWood, 0.56, 0.08, 0.08, 0, 0.78, 0));
    pitSaw.add(boxMesh(darkWood, 0.56, 0.08, 0.08, 0, -0.78, 0));
    pitSaw.position.set(sx + 0.1, y0 + 1.65, sz);
    g.add(pitSaw);

    const topSawyer = makeWorkerRig(M, 2);
    topSawyer.root.position.set(sx + 0.1, y0 + 1.53, sz + 0.42);
    topSawyer.root.rotation.y = Math.PI;
    g.add(topSawyer.root);

    const botSawyer = makeWorkerRig(M, 9);
    botSawyer.root.position.set(sx + 0.1, y0, sz + 0.82);
    botSawyer.root.rotation.y = Math.PI;
    g.add(botSawyer.root);

    // 左侧旋转吊木旋臂
    const cranePivot = new THREE.Group();
    cranePivot.position.set(-w * 0.28, y0, d * 0.24);
    cranePivot.add(cylMesh(darkWood, 0.13, 0.16, 3.1, 8, 0, 1.55, 0));
    cranePivot.add(boxMesh(wood, 2.1, 0.14, 0.14, 0.9, 2.85, 0));
    const sling = new THREE.Group();
    sling.position.set(1.75, 2.75, 0);
    sling.add(cylMesh(matOf(M, 'awning', 0xd9c8a2), 0.03, 0.03, 1.35, 5, 0, -0.68, 0));
    const hungLog = cylMesh(bark, 0.18, 0.2, 1.55, 7, 0, -1.35, 0);
    hungLog.rotation.x = Math.PI * 0.5;
    sling.add(hungLog);
    cranePivot.add(sling);
    g.add(cranePivot);

    let chipCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const s = Math.sin(t * 4.4);
      pitSaw.position.y = y0 + 1.65 + s * 0.38;
      topSawyer.torso.rotation.x = 0.28 - s * 0.18;
      topSawyer.armL.rotation.x = -0.8 + s * 0.45;
      topSawyer.armR.rotation.x = -0.8 + s * 0.45;
      botSawyer.torso.rotation.x = 0.12 + s * 0.12;
      botSawyer.armL.rotation.x = -2.2 + s * 0.35;
      botSawyer.armR.rotation.x = -2.2 + s * 0.35;

      cranePivot.rotation.y = Math.sin(t * 0.85) * 0.65;
      sling.position.y = 2.75 + Math.sin(t * 1.7) * 0.18;

      chipCd -= dt;
      if (particles && chipCd <= 0 && Math.abs(s) > 0.72) {
        chipCd = 0.32;
        particles.burst('splinter', worldOrigin.x + sx, worldOrigin.y + y0 + 1.7, worldOrigin.z + sz, 3, 0.45);
      }
    });
  } else {
    // Lv.3：大型木质飞轮驱动机械锯木厂 + 双锯条高速往复 + 自动推料木车
    const mx = 0.15, mz = d * 0.22;
    const flywheel = makeSpokedWheel(M, 1.15, 0.28, 8);
    flywheel.position.set(w * 0.38, y0 + 1.35, mz);
    g.add(flywheel);

    // 机械双龙门锯架
    for (const px of [-1.1, 1.1]) {
      g.add(cylMesh(darkWood, 0.11, 0.13, 2.4, 6, mx + px, y0 + 1.2, mz));
    }
    g.add(boxMesh(darkWood, 2.45, 0.18, 0.24, mx, y0 + 2.38, mz));

    // 双排往复钢锯框
    const bladeFrame = new THREE.Group();
    bladeFrame.add(boxMesh(wood, 1.95, 0.12, 0.12, 0, 0.58, 0));
    bladeFrame.add(boxMesh(wood, 1.95, 0.12, 0.12, 0, -0.58, 0));
    bladeFrame.add(boxMesh(steel, 0.05, 1.12, 0.14, -0.32, 0, 0));
    bladeFrame.add(boxMesh(steel, 0.05, 1.12, 0.14, 0.32, 0, 0));
    bladeFrame.position.set(mx, y0 + 1.22, mz);
    g.add(bladeFrame);

    // 导轨与自动推料木车（载两根粗雪松方木）
    g.add(boxMesh(darkWood, 0.1, 0.12, 2.6, mx - 0.55, y0 + 0.36, mz));
    g.add(boxMesh(darkWood, 0.1, 0.12, 2.6, mx + 0.55, y0 + 0.36, mz));
    const carriage = new THREE.Group();
    carriage.add(boxMesh(wood, 1.35, 0.14, 1.35, 0, 0.48, 0));
    carriage.add(boxMesh(bark, 0.34, 0.34, 1.85, -0.32, 0.72, 0));
    carriage.add(boxMesh(bark, 0.34, 0.34, 1.85, 0.32, 0.72, 0));
    carriage.position.set(mx, y0, mz);
    g.add(carriage);

    const operator = makeWorkerRig(M, 5);
    operator.root.position.set(-w * 0.28, y0, mz + 0.65);
    operator.root.rotation.y = Math.PI * 0.55;
    g.add(operator.root);

    let chipCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      flywheel.rotation.x = t * 3.1;
      const stroke = Math.sin(t * 9.0);
      bladeFrame.position.y = y0 + 1.22 + stroke * 0.32;
      const feedPhase = (t * 0.28) % 1;
      carriage.position.z = mz - 0.68 + feedPhase * 1.36;
      operator.torso.rotation.x = 0.14 + Math.sin(t * 2.5) * 0.08;
      operator.armR.rotation.x = -0.9 + Math.sin(t * 3.2) * 0.25;
      chipCd -= dt;
      if (particles && chipCd <= 0) {
        chipCd = 0.24;
        particles.burst('splinter', worldOrigin.x + mx, worldOrigin.y + y0 + 0.9, worldOrigin.z + mz, 3, 0.55);
      }
    });
  }

  return { group: g, updaters: upd };
}

/** 2. 采石与圆石处理工坊（Lv.1 手工凿打圆石 → Lv.2 绞盘吊石+往复石锯 → Lv.3 巨型脚踏轮起重机吊大理石柱鼓） */
function buildQuarryIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const d = b.depth ?? 9;
  const marble = matOf(M, 'marble', 0xe5dfd2);
  const stone = matOf(M, 'stone', 0x9c968b);
  const wood = matOf(M, 'wood', 0x9c754c);
  const darkWood = matOf(M, 'darkWood', 0x523927);
  const rope = matOf(M, 'awning', 0xd9c8a2);
  const bronze = matOf(M, 'bronze', 0x9e7844);
  const y0 = plinthH;
  const upd = [];

  if (lv === 1) {
    // Lv.1：圆石胚料加工台 + 石匠敲凿飞石粉
    const bx = -1.2, bz = d * 0.16;
    g.add(boxMesh(darkWood, 1.35, 0.28, 1.15, bx, y0 + 0.14, bz));
    const boulder = new THREE.Mesh(new THREE.DodecahedronGeometry(0.62, 0), marble);
    boulder.position.set(bx, y0 + 0.72, bz);
    boulder.castShadow = true;
    g.add(boulder);

    const mason = makeWorkerRig(M, 7);
    mason.root.position.set(bx, y0, bz + 1.05);
    mason.root.rotation.y = Math.PI;
    // 右手木槌 + 左手铜凿
    const mallet = new THREE.Group();
    mallet.add(cylMesh(wood, 0.035, 0.035, 0.42, 6, 0, -0.42, 0.16));
    mallet.add(cylMesh(darkWood, 0.09, 0.09, 0.22, 7, 0, -0.45, 0.34));
    mason.armR.add(mallet);
    mason.armL.add(cylMesh(bronze, 0.025, 0.025, 0.28, 5, 0, -0.42, 0.18));
    g.add(mason.root);

    let dustCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const cyc = (t * 2.4) % 1;
      const strike = cyc < 0.7 ? -Math.sin(cyc / 0.7 * Math.PI * 0.5) * 1.15 : -1.15 + ((cyc - 0.7) / 0.3) * 1.45;
      mason.armR.rotation.x = -0.85 + strike;
      mason.armL.rotation.x = -1.1;
      mason.torso.rotation.x = 0.22 + (cyc > 0.7 ? 0.1 : 0);
      dustCd -= dt;
      if (particles && dustCd <= 0 && cyc > 0.85) {
        dustCd = 0.35;
        particles.burst('dust', worldOrigin.x + bx, worldOrigin.y + y0 + 0.85, worldOrigin.z + bz, 3, 0.45);
      }
    });
  } else if (lv === 2) {
    // Lv.2：旋转绞盘起重机悬吊大理石块 + 双石匠往复拉青铜砂锯打磨圆石
    const hoistPivot = new THREE.Group();
    hoistPivot.position.set(1.5, y0 + 4.05, 0.2);
    const ropeMesh = cylMesh(rope, 0.035, 0.035, 2.2, 6, 0, -1.1, 0);
    const slungBlock = boxMesh(marble, 1.1, 0.82, 0.92, 0, -2.2, 0);
    hoistPivot.add(ropeMesh, slungBlock);
    g.add(hoistPivot);

    // 地面大理石巨石与往复砂锯框
    const sx = -1.4, sz = d * 0.16;
    g.add(boxMesh(marble, 1.55, 0.85, 1.05, sx, y0 + 0.42, sz));
    const sandSaw = new THREE.Group();
    sandSaw.add(boxMesh(bronze, 2.3, 0.12, 0.05, 0, 0.88, 0));
    sandSaw.add(boxMesh(darkWood, 2.35, 0.1, 0.08, 0, 1.24, 0));
    sandSaw.add(boxMesh(stone, 0.36, 0.22, 0.22, 0, 1.38, 0)); // 压锯配重石
    sandSaw.position.set(sx, y0, sz);
    g.add(sandSaw);

    const m1 = makeWorkerRig(M, 7);
    m1.root.position.set(sx - 1.45, y0, sz);
    m1.root.rotation.y = Math.PI * 0.5;
    const m2 = makeWorkerRig(M, 2);
    m2.root.position.set(sx + 1.45, y0, sz);
    m2.root.rotation.y = -Math.PI * 0.5;
    g.add(m1.root, m2.root);

    let dustCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const lift = 0.5 + 0.5 * Math.sin(t * 1.15);
      hoistPivot.position.y = y0 + 3.45 + lift * 0.95;
      slungBlock.rotation.y = Math.sin(t * 0.7) * 0.38;

      const s = Math.sin(t * 3.8);
      sandSaw.position.x = sx + s * 0.36;
      m1.torso.rotation.x = 0.2 + s * 0.14;
      m2.torso.rotation.x = 0.2 - s * 0.14;
      m1.armL.rotation.x = m1.armR.rotation.x = -1.05 - s * 0.32;
      m2.armL.rotation.x = m2.armR.rotation.x = -1.05 + s * 0.32;

      dustCd -= dt;
      if (particles && dustCd <= 0 && Math.abs(s) > 0.7) {
        dustCd = 0.3;
        particles.burst('dust', worldOrigin.x + sx, worldOrigin.y + y0 + 0.95, worldOrigin.z + sz, 3, 0.5);
      }
    });
  } else {
    // Lv.3：古希腊巨型木质脚踏转轮起重机（Treadwheel Crane）起吊白色大理石凹槽柱鼓 + 转台精雕柱头
    const treadwheel = makeSpokedWheel(M, 1.38, 0.48, 8);
    treadwheel.position.set(2.05, y0 + 1.48, 0.85);
    g.add(treadwheel);

    // 悬吊的帕特农风格大理石柱鼓
    const drumRig = new THREE.Group();
    drumRig.position.set(1.2, y0 + 4.4, 1.25);
    drumRig.add(cylMesh(rope, 0.04, 0.04, 2.3, 6, 0, -1.15, 0));
    const colDrum = cylMesh(marble, 0.56, 0.58, 1.05, 14, 0, -2.3, 0);
    drumRig.add(colDrum);
    g.add(drumRig);

    // 左侧旋转精雕工作台（柱头坯料 + 双石匠精修）
    const tx = -1.65, tz = d * 0.18;
    const turntable = new THREE.Group();
    turntable.position.set(tx, y0 + 0.35, tz);
    turntable.add(cylMesh(stone, 0.92, 0.98, 0.32, 12, 0, 0, 0));
    turntable.add(cylMesh(marble, 0.52, 0.48, 0.62, 12, 0, 0.45, 0));
    turntable.add(boxMesh(marble, 1.25, 0.24, 1.25, 0, 0.85, 0)); // 柱头方冠
    g.add(turntable);

    const master = makeWorkerRig(M, 4);
    master.root.position.set(tx, y0, tz + 1.28);
    master.root.rotation.y = Math.PI;
    master.armR.add(cylMesh(darkWood, 0.07, 0.07, 0.24, 6, 0, -0.45, 0.24));
    g.add(master.root);

    let dustCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      treadwheel.rotation.x = t * 1.35;
      const lift = 0.5 + 0.5 * Math.sin(t * 0.95);
      drumRig.position.y = y0 + 3.55 + lift * 1.15;
      colDrum.rotation.y = t * 0.35;
      turntable.rotation.y = t * 0.42;
      const tap = Math.sin(t * 6.4);
      master.armR.rotation.x = -1.1 + tap * 0.42;
      master.armL.rotation.x = -1.0;
      dustCd -= dt;
      if (particles && dustCd <= 0 && tap > 0.78) {
        dustCd = 0.28;
        particles.burst('dust', worldOrigin.x + tx, worldOrigin.y + y0 + 1.0, worldOrigin.z + tz, 3, 0.5);
      }
    });
  }

  return { group: g, updaters: upd };
}

/** 3. 矿产分选与铜铁冶炼工坊（Lv.1 重锤碎矿+斜槽洗矿 → Lv.2 双叶皮囊鼓风炼炉 → Lv.3 双联高炉+木轨运矿车+倾倒青铜坩埚） */
function buildMineIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const w = b.width ?? 8;
  const d = b.depth ?? 8;
  const stone = matOf(M, 'sootStone', 0x4b443e);
  const bronze = matOf(M, 'bronze', 0x9e7844);
  const wood = matOf(M, 'wood', 0x9b744c);
  const darkWood = matOf(M, 'darkWood', 0x523927);
  const leather = matOf(M, 'leather', 0x5c3c27);
  const emberBase = matOf(M, 'emberGlow', 0xff621a);
  const y0 = plinthH;
  const upd = [];

  if (lv === 1) {
    // Lv.1：碎矿石砧 + 矿工抡重镐砸矿迸火星 + 斜槽洗矿水流
    const ax = -0.9, az = d * 0.22;
    g.add(boxMesh(stone, 1.15, 0.65, 0.95, ax, y0 + 0.32, az));
    g.add(new THREE.Mesh(new THREE.DodecahedronGeometry(0.32, 0), bronze)).position.set(ax, y0 + 0.78, az);
    // 旁侧木质洗矿斜槽（完整稳坐于石台基之内）
    const sluice = boxMesh(darkWood, 1.55, 0.22, 0.64, -w * 0.27, y0 + 0.42, d * 0.31);
    sluice.rotation.z = -0.16;
    g.add(sluice);
    const washWater = boxMesh(matOf(M, 'poolWater', 0x3ba6b4), 1.42, 0.08, 0.48, -w * 0.27, y0 + 0.5, d * 0.31);
    washWater.rotation.z = -0.16;
    g.add(washWater);

    const miner = makeWorkerRig(M, 9);
    miner.root.position.set(ax, y0, az + 0.98);
    miner.root.rotation.y = Math.PI;
    const sledge = new THREE.Group();
    sledge.add(cylMesh(wood, 0.035, 0.035, 0.68, 6, 0, -0.45, 0.28));
    sledge.add(boxMesh(stone, 0.14, 0.16, 0.34, 0, -0.45, 0.58));
    miner.armR.add(sledge);
    g.add(miner.root);

    let sparkCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const cyc = (t * 2.1) % 1;
      const swing = cyc < 0.72 ? -Math.sin((cyc / 0.72) * Math.PI * 0.5) * 1.65 : -1.65 + ((cyc - 0.72) / 0.28) * 1.9;
      miner.armR.rotation.x = -0.75 + swing;
      miner.armL.rotation.x = -0.75 + swing * 0.85;
      miner.torso.rotation.x = 0.15 + (cyc > 0.72 ? 0.22 : -0.05);
      washWater.position.y = y0 + 0.5 + Math.sin(t * 7.0) * 0.015;
      sparkCd -= dt;
      if (particles && sparkCd <= 0 && cyc > 0.86) {
        sparkCd = 0.4;
        particles.burst('fire', worldOrigin.x + ax, worldOrigin.y + y0 + 0.86, worldOrigin.z + az, 3, 0.35);
        particles.burst('dust', worldOrigin.x + ax, worldOrigin.y + y0 + 0.8, worldOrigin.z + az, 2, 0.35);
      }
    });
  } else if (lv === 2) {
    // Lv.2：双叶鼓风皮囊 + 脉动炽红炼炉火口 + 青铜铸锭槽
    const bx = w * 0.02, bz = d * 0.25;
    const bellows = new THREE.Group();
    bellows.position.set(bx, y0 + 0.32, bz);
    bellows.add(boxMesh(darkWood, 0.95, 0.12, 0.62, 0, 0, 0));
    const bag = boxMesh(leather, 0.82, 0.42, 0.52, 0, 0.24, 0);
    const topLeaf = boxMesh(darkWood, 0.95, 0.1, 0.62, 0, 0.48, 0);
    bellows.add(bag, topLeaf);
    g.add(bellows);

    const hearthMat = emberBase.clone ? emberBase.clone() : emberBase;
    const hearthGlow = boxMesh(hearthMat, 0.68, 0.52, 0.32, w * 0.24, y0 + 0.56, d * 0.24 + 0.68);
    g.add(hearthGlow);
    // 冷却中的闪亮铜锭排
    for (let i = 0; i < 4; i++) {
      g.add(boxMesh(bronze, 0.36, 0.16, 0.2, -w * 0.24 + i * 0.46, y0 + 0.12, d * 0.36));
    }

    const smelter = makeWorkerRig(M, 8);
    smelter.root.position.set(bx - 0.82, y0, bz);
    smelter.root.rotation.y = Math.PI * 0.5;
    g.add(smelter.root);

    let sparkCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const pump = 0.5 + 0.5 * Math.sin(t * 3.8);
      bag.scale.y = 0.48 + pump * 0.72;
      bag.position.y = 0.1 + bag.scale.y * 0.21;
      topLeaf.position.y = 0.16 + bag.scale.y * 0.42;
      topLeaf.rotation.z = (pump - 0.5) * 0.22;
      if ('emissiveIntensity' in hearthMat) hearthMat.emissiveIntensity = 0.9 + (1 - pump) * 1.85;
      smelter.torso.rotation.x = 0.18 + (1 - pump) * 0.24;
      smelter.armL.rotation.x = smelter.armR.rotation.x = -0.95 - (1 - pump) * 0.35;
      sparkCd -= dt;
      if (particles && sparkCd <= 0 && pump < 0.22) {
        sparkCd = 0.38;
        particles.burst('fire', worldOrigin.x + w * 0.24, worldOrigin.y + y0 + 0.7, worldOrigin.z + d * 0.24 + 0.7, 3, 0.38);
      }
    });
  } else {
    // Lv.3：木轨运矿车自动进出坑口（偏左摆放避免被双炉烟囱遮挡）+ 倾倒火红熔液坩埚吊臂 + 双鼓风炽光高炉
    const rx = -1.95;
    g.add(boxMesh(darkWood, 0.1, 0.08, 3.0, rx - 0.42, y0 + 0.05, d * 0.22));
    g.add(boxMesh(darkWood, 0.1, 0.08, 3.0, rx + 0.42, y0 + 0.05, d * 0.22));

    const cart = new THREE.Group();
    cart.add(boxMesh(darkWood, 0.95, 0.58, 1.15, 0, 0.46, 0));
    cart.add(boxMesh(bronze, 0.76, 0.26, 0.92, 0, 0.78, 0)); // 满车矿石
    for (const wx of [-0.46, 0.46]) {
      for (const wz of [-0.36, 0.36]) {
        const wh = cylMesh(stone, 0.16, 0.16, 0.08, 8, wx, 0.18, wz);
        wh.rotation.z = Math.PI * 0.5;
        cart.add(wh);
      }
    }
    cart.position.set(rx, y0, d * 0.12);
    g.add(cart);

    // 倾倒青铜熔液坩埚吊臂
    const cruciblePivot = new THREE.Group();
    cruciblePivot.position.set(w * 0.16, y0 + 1.15, d * 0.34);
    cruciblePivot.add(cylMesh(stone, 0.38, 0.26, 0.58, 10, 0, 0, 0));
    const moltenMat = emberBase.clone ? emberBase.clone() : emberBase;
    const moltenTop = cylMesh(moltenMat, 0.32, 0.32, 0.1, 10, 0, 0.28, 0);
    const pourStream = cylMesh(moltenMat, 0.05, 0.08, 0.85, 6, 0.38, -0.35, 0);
    cruciblePivot.add(moltenTop, pourStream);
    g.add(cruciblePivot);

    // 铸锭长槽
    g.add(boxMesh(stone, 1.2, 0.24, 0.65, w * 0.22, y0 + 0.12, d * 0.36));
    g.add(boxMesh(bronze, 0.95, 0.12, 0.36, w * 0.22, y0 + 0.26, d * 0.36));

    const foundryMaster = makeWorkerRig(M, 4);
    foundryMaster.root.position.set(w * 0.02, y0, d * 0.38);
    foundryMaster.root.rotation.y = Math.PI * 0.45;
    g.add(foundryMaster.root);

    let sparkCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      // 矿车周期滑出坑口、停顿卸矿、退回坑道
      const cycle = (t * 0.26) % 1;
      const outT = cycle < 0.4 ? cycle / 0.4 : cycle < 0.62 ? 1 : Math.max(0, 1 - (cycle - 0.62) / 0.38);
      cart.position.z = d * 0.04 + outT * 2.15;

      // 坩埚周期性倾倒熔融金属流
      const pourPhase = (t * 0.42) % 1;
      const pouring = pourPhase > 0.45 && pourPhase < 0.82;
      const tilt = pouring ? Math.sin(((pourPhase - 0.45) / 0.37) * Math.PI) * 0.85 : 0;
      cruciblePivot.rotation.z = -tilt;
      pourStream.visible = tilt > 0.35;
      if ('emissiveIntensity' in moltenMat) moltenMat.emissiveIntensity = 1.4 + tilt * 1.4;
      foundryMaster.armR.rotation.x = -0.8 - tilt * 0.55;

      sparkCd -= dt;
      if (particles && sparkCd <= 0 && tilt > 0.45) {
        sparkCd = 0.26;
        particles.burst('fire', worldOrigin.x + w * 0.22, worldOrigin.y + y0 + 0.35, worldOrigin.z + d * 0.36, 4, 0.35);
      }
    });
  }

  return { group: g, updaters: upd };
}

/** 4. 麦田农庄（Lv.1 挥镰收麦 → Lv.2 旋转打谷扫臂+风车 → Lv.3 巨型转翼风车+石磨盘） */
function buildFarmIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const w = b.width ?? 10;
  const d = b.depth ?? 10;
  const wood = matOf(M, 'wood', 0x9b744c);
  const darkWood = matOf(M, 'darkWood', 0x523927);
  const sail = matOf(M, 'sailCloth', 0xf0e8d4);
  const stone = matOf(M, 'stone', 0x9a9488);
  const y0 = plinthH;
  const upd = [];

  // Lv.1–3 都有在田埂忙碌收割的农夫
  const farmer = makeWorkerRig(M, 0);
  farmer.root.position.set(w * 0.16, y0 + 0.08, d * 0.36);
  farmer.root.rotation.y = Math.PI;
  farmer.armR.add(boxMesh(matOf(M, 'ashlar', 0xcfd3d6), 0.35, 0.05, 0.06, 0.14, -0.42, 0.2)); // 弯镰
  g.add(farmer.root);

  let rotor = null;
  let sweepArm = null;
  let millstone = null;

  if (lv >= 2) {
    // 旋转四叶风车帆翼（与筒仓对齐，彻底活起来！）
    rotor = new THREE.Group();
    rotor.position.set(-w * 0.28, y0 + 3.25 + (lv - 2) * 0.55, d * 0.24 + 1.38);
    for (let i = 0; i < 4; i++) {
      const arm = new THREE.Group();
      arm.rotation.z = (i * Math.PI) * 0.5;
      arm.add(boxMesh(darkWood, 0.1, 1.55 + (lv - 2) * 0.35, 0.08, 0, 0.8, 0));
      arm.add(boxMesh(sail, 0.42, 1.25 + (lv - 2) * 0.3, 0.04, 0.22, 0.88, 0.04));
      rotor.add(arm);
    }
    g.add(rotor);

    // 圆形石砌打谷扫臂
    sweepArm = new THREE.Group();
    sweepArm.position.set(w * 0.14, y0 + 0.16, -d * 0.22);
    sweepArm.add(cylMesh(darkWood, 0.12, 0.14, 0.9, 8, 0, 0.45, 0));
    sweepArm.add(boxMesh(wood, 2.5, 0.12, 0.14, 1.15, 0.55, 0));
    g.add(sweepArm);
  }
  if (lv >= 3) {
    millstone = cylMesh(stone, 0.78, 0.78, 0.32, 14, -w * 0.05, y0 + 0.42, d * 0.28);
    millstone.add(boxMesh(wood, 1.5, 0.09, 0.09, 0, 0.22, 0));
    g.add(millstone);
  }

  upd.push((t) => {
    const s = Math.sin(t * 3.1);
    farmer.torso.rotation.x = 0.26 + s * 0.15;
    farmer.armR.rotation.x = -0.95 + s * 0.48;
    farmer.armR.rotation.y = s * 0.42;
    if (rotor) rotor.rotation.z = -t * (lv >= 3 ? 2.15 : 1.4);
    if (sweepArm) sweepArm.rotation.y = t * 1.1;
    if (millstone) millstone.rotation.y = t * 1.65;
  });

  return { group: g, updaters: upd };
}

/** 5. 橄榄果园与榨油坊（Lv.1 石臼捣果 → Lv.2 重石杠杆榨油梁 → Lv.3 古希腊双轮旋转石碾 Trapetum） */
function buildOrchardIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const wood = matOf(M, 'wood', 0x9b744c);
  const darkWood = matOf(M, 'darkWood', 0x523927);
  const stone = matOf(M, 'stone', 0x9b9589);
  const y0 = plinthH;
  const upd = [];

  const worker = makeWorkerRig(M, 6);
  worker.root.position.set(1.35, y0 + 0.06, 0.45);
  worker.root.rotation.y = -Math.PI * 0.5;
  g.add(worker.root);

  if (lv === 1) {
    const pestle = cylMesh(wood, 0.06, 0.09, 1.15, 7, 0.25, y0 + 0.95, 0);
    g.add(pestle);
    upd.push((t) => {
      const p = Math.sin(t * 5.0);
      pestle.position.y = y0 + 0.95 + p * 0.24;
      worker.armL.rotation.x = worker.armR.rotation.x = -1.05 - p * 0.35;
    });
  } else if (lv === 2) {
    // 重石杠杆榨油梁（缓缓下压榨油、回弹）
    const lever = new THREE.Group();
    lever.position.set(-1.35, y0 + 1.05, 0);
    lever.add(boxMesh(darkWood, 3.2, 0.22, 0.24, 1.5, 0, 0));
    const weight = cylMesh(stone, 0.36, 0.38, 0.56, 10, 2.85, -0.58, 0);
    lever.add(weight);
    g.add(lever);
    upd.push((t) => {
      const press = 0.5 + 0.5 * Math.sin(t * 1.45);
      lever.rotation.z = -0.22 * press;
      worker.torso.rotation.x = 0.16 + press * 0.18;
      worker.armR.rotation.x = -0.95 - press * 0.32;
    });
  } else {
    // Lv.3：古希腊双立轮 Trapetum 旋转橄榄石碾（公转 + 自转）
    const orbit = new THREE.Group();
    orbit.position.set(0, y0 + 0.85, 0);
    orbit.add(boxMesh(wood, 2.2, 0.14, 0.14, 0, 0.28, 0));
    const w1 = cylMesh(stone, 0.42, 0.42, 0.24, 12, -0.62, 0.12, 0);
    w1.rotation.z = Math.PI * 0.5;
    const w2 = cylMesh(stone, 0.42, 0.42, 0.24, 12, 0.62, 0.12, 0);
    w2.rotation.z = Math.PI * 0.5;
    orbit.add(w1, w2);
    g.add(orbit);
    upd.push((t) => {
      orbit.rotation.y = t * 1.25;
      w1.rotation.x = t * 3.1;
      w2.rotation.x = -t * 3.1;
      worker.armR.rotation.x = -1.0 + Math.sin(t * 2.6) * 0.22;
    });
  }

  return { group: g, updaters: upd };
}

/** 6. 渔港（Lv.1 小舟摇晃+渔夫收网 → Lv.2 摇摆晒鱼架+双舟 → Lv.3 码头旋臂吊网机） */
function buildFisheryIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const d = b.depth ?? 8;
  const wood = matOf(M, 'wood', 0x9b744c);
  const darkWood = matOf(M, 'darkWood', 0x523927);
  const rope = matOf(M, 'awning', 0xd9c8a2);
  const fish = matOf(M, 'fish', 0x9aa5ab);
  const y0 = plinthH;
  const upd = [];

  const fisher = makeWorkerRig(M, 1);
  fisher.root.position.set(0.35, y0 + 0.18, d * 0.34);
  g.add(fisher.root);

  const bobBoat = new THREE.Group();
  bobBoat.position.set(-2.2, -0.32, d * 0.32);
  bobBoat.add(boxMesh(darkWood, 1.35, 0.44, 2.9, 0, 0, 0));
  bobBoat.add(boxMesh(fish, 0.72, 0.24, 0.95, 0, 0.26, 0));
  g.add(bobBoat);

  let crane = null;
  let basket = null;
  if (lv >= 3) {
    crane = new THREE.Group();
    crane.position.set(-0.95, y0 + 0.2, d * 0.28);
    crane.add(cylMesh(darkWood, 0.11, 0.14, 2.8, 7, 0, 1.4, 0));
    crane.add(boxMesh(wood, 2.1, 0.13, 0.13, -0.85, 2.55, 0));
    basket = new THREE.Group();
    basket.position.set(-1.65, 2.45, 0);
    basket.add(cylMesh(rope, 0.03, 0.03, 1.45, 5, 0, -0.72, 0));
    basket.add(cylMesh(wood, 0.44, 0.34, 0.46, 8, 0, -1.55, 0));
    basket.add(cylMesh(fish, 0.38, 0.32, 0.14, 8, 0, -1.32, 0));
    crane.add(basket);
    g.add(crane);
  }

  let splashCd = 0;
  upd.push((t, dt, particles, worldOrigin) => {
    bobBoat.position.y = -0.32 + Math.sin(t * 2.2) * 0.1;
    bobBoat.rotation.z = Math.sin(t * 1.8) * 0.07;
    const pull = Math.sin(t * 3.4);
    fisher.torso.rotation.x = 0.22 + pull * 0.14;
    fisher.armL.rotation.x = fisher.armR.rotation.x = -1.1 + pull * 0.36;
    if (crane && basket) {
      crane.rotation.y = Math.sin(t * 0.8) * 0.75;
      basket.position.y = 2.45 + Math.sin(t * 1.6) * 0.45;
    }
    splashCd -= dt;
    if (particles && splashCd <= 0 && pull > 0.82) {
      splashCd = 0.65;
      particles.burst('waterSplash', worldOrigin.x - 1.5, -0.45, worldOrigin.z + d * 0.36, 2, 0.4);
    }
  });

  return { group: g, updaters: upd };
}

/** 7. 工匠作坊 & 烘坊磨坊（作坊：高速旋转陶轮 / Lv.3 青铜打铁砧；烘坊：推拉长木铲烤面包 / Lv.3 旋转石磨） */
function buildCraftOrBakeryIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const w = b.width ?? 7;
  const d = b.depth ?? 7;
  const wood = matOf(M, 'wood', 0x9b744c);
  const darkWood = matOf(M, 'darkWood', 0x523927);
  const clay = matOf(M, 'terracotta', 0xb66d48);
  const crust = matOf(M, 'crust', 0xc99652);
  const bronze = matOf(M, 'bronze', 0x9e7844);
  const stone = matOf(M, 'stone', 0x9a9488);
  const y0 = plinthH;
  const upd = [];

  if (b.type === 'workshop') {
    const wheel = new THREE.Group();
    wheel.position.set(w * 0.18, y0 + 0.56, d * 0.3);
    wheel.add(cylMesh(wood, 0.46, 0.48, 0.12, 12, 0, 0, 0));
    const pot = cylMesh(clay, 0.16, 0.24, 0.44, 10, 0, 0.28, 0);
    wheel.add(pot);
    g.add(wheel);

    const potter = makeWorkerRig(M, 10);
    potter.root.position.set(w * 0.18, y0, d * 0.3 + 0.85);
    potter.root.rotation.y = Math.PI;
    g.add(potter.root);

    let smith = null;
    if (lv >= 3) {
      g.add(boxMesh(stone, 0.72, 0.68, 0.46, -w * 0.22, y0 + 0.34, d * 0.32));
      g.add(boxMesh(bronze, 0.35, 0.12, 0.18, -w * 0.22, y0 + 0.74, d * 0.32));
      smith = makeWorkerRig(M, 4);
      smith.root.position.set(-w * 0.22, y0, d * 0.32 + 0.85);
      smith.root.rotation.y = Math.PI;
      smith.armR.add(cylMesh(darkWood, 0.04, 0.04, 0.38, 6, 0, -0.42, 0.2));
      g.add(smith.root);
    }

    let sparkCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      wheel.rotation.y = t * (5.5 + lv * 1.4);
      pot.scale.y = 0.85 + 0.22 * Math.sin(t * 2.2);
      potter.armL.rotation.x = potter.armR.rotation.x = -1.08 + Math.sin(t * 3.0) * 0.08;
      if (smith) {
        const hit = Math.sin(t * 7.2);
        smith.armR.rotation.x = -1.05 + hit * 0.68;
        sparkCd -= dt;
        if (particles && sparkCd <= 0 && hit > 0.84) {
          sparkCd = 0.35;
          particles.burst('fire', worldOrigin.x - w * 0.22, worldOrigin.y + y0 + 0.8, worldOrigin.z + d * 0.32, 3, 0.28);
        }
      }
    });
  } else {
    // 烘坊磨坊：长柄烤面包木铲推入发光炉膛 + Lv.3 旋转石磨
    const baker = makeWorkerRig(M, 11);
    baker.root.position.set(w * 0.26, y0, d * 0.36);
    baker.root.rotation.y = Math.PI;
    g.add(baker.root);

    const peel = new THREE.Group();
    peel.add(cylMesh(wood, 0.03, 0.03, 1.4, 6, 0, 0, 0).rotateX(Math.PI * 0.5));
    peel.add(boxMesh(wood, 0.42, 0.05, 0.48, 0, 0, -0.82));
    const loaf = new THREE.Mesh(new THREE.SphereGeometry(0.18, 8, 6), crust);
    loaf.scale.set(1.2, 0.65, 1.0);
    loaf.position.set(0, 0.1, -0.82);
    peel.add(loaf);
    peel.position.set(w * 0.26, y0 + 0.72, d * 0.32);
    g.add(peel);

    let quern = null;
    if (lv >= 3) {
      quern = cylMesh(stone, 0.52, 0.55, 0.34, 12, -w * 0.22, y0 + 0.42, d * 0.32);
      quern.add(cylMesh(wood, 0.04, 0.04, 0.48, 6, 0.36, 0.32, 0));
      g.add(quern);
    }

    upd.push((t) => {
      const s = 0.5 + 0.5 * Math.sin(t * 2.1);
      peel.position.z = d * 0.38 - s * 0.68;
      loaf.visible = s < 0.72;
      baker.torso.rotation.x = 0.14 + s * 0.18;
      baker.armL.rotation.x = baker.armR.rotation.x = -1.05 - s * 0.35;
      if (quern) quern.rotation.y = t * 2.2;
    });
  }

  return { group: g, updaters: upd };
}

/** 8. 综合仓库 & 粮仓（Lv.2–3 门檐吊货滑轮缓缓升降货箱/粮袋） */
function buildStorageIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const d = b.depth ?? 7;
  const wood = matOf(M, 'wood', 0x9b744c);
  const rope = matOf(M, 'awning', 0xd9c8a2);
  const y0 = plinthH;
  const upd = [];

  if (lv >= 2) {
    const hoist = new THREE.Group();
    hoist.position.set(0, y0 + 3.2 + (lv - 1) * 0.9, d * 0.48);
    hoist.add(cylMesh(rope, 0.03, 0.03, 1.5, 5, 0, -0.75, 0));
    hoist.add(b.type === 'granary'
      ? cylMesh(rope, 0.32, 0.36, 0.62, 8, 0, -1.55, 0)
      : boxMesh(wood, 0.68, 0.54, 0.68, 0, -1.55, 0));
    g.add(hoist);
    upd.push((t) => {
      hoist.position.y = y0 + 2.8 + (lv - 1) * 0.85 + Math.sin(t * 1.4) * 0.58;
    });
  }
  return { group: g, updaters: upd };
}

/**
 * 为任意运转中的资源/仓储建筑挂载专属精细产业动画组件。
 * 返回 `{ group, step(nowMs, dtSec, particles, worldOrigin) }`；非资源建筑返回 null。
 */
export function buildIndustryAnimation(b, M, plinthH = 0.3) {
  if (!b || !ANIMATED_INDUSTRY_TYPES.includes(b.type)) return null;
  if (b.condition !== 'standing' && b.condition !== 'damaged') return null;
  const lv = Math.max(1, Math.min(3, Number(b.level) || 1));

  let res = null;
  if (b.type === 'lumberCamp') res = buildLumberIndustry(b, M, lv, plinthH);
  else if (b.type === 'quarry') res = buildQuarryIndustry(b, M, lv, plinthH);
  else if (b.type === 'ironMine') res = buildMineIndustry(b, M, lv, plinthH);
  else if (b.type === 'farm') res = buildFarmIndustry(b, M, lv, plinthH);
  else if (b.type === 'orchard') res = buildOrchardIndustry(b, M, lv, plinthH);
  else if (b.type === 'fishery') res = buildFisheryIndustry(b, M, lv, plinthH);
  else if (b.type === 'workshop' || b.type === 'bakery') res = buildCraftOrBakeryIndustry(b, M, lv, plinthH);
  else if (b.type === 'warehouse' || b.type === 'granary') res = buildStorageIndustry(b, M, lv, plinthH);

  if (!res) return null;
  res.group.name = `industry:${b.type}:lv${lv}`;
  return {
    group: res.group,
    level: lv,
    step(nowMs, dtSec, particles, worldOrigin) {
      const t = nowMs / 1000;
      for (const fn of res.updaters) fn(t, dtSec, particles, worldOrigin);
    },
  };
}
