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
    // Lv.1：木马锯架 + 横放圆木 + 木匠推拉框锯锯木（前院完全独立，与棚内备料零重叠）
    const bx = 0.75, bz = 1.45;
    g.add(boxMesh(darkWood, 0.12, 0.82, 0.9, bx - 0.65, y0 + 0.41, bz));
    g.add(boxMesh(darkWood, 0.12, 0.82, 0.9, bx + 0.65, y0 + 0.41, bz));
    const log = cylMesh(bark, 0.22, 0.24, 2.05, 8, bx, y0 + 0.9, bz);
    log.rotation.z = Math.PI * 0.5;
    g.add(log);
    // 左前侧叠好的新鲜浅色木板（完全避开锯架）
    for (let i = 0; i < 4; i++) {
      g.add(boxMesh(wood, 1.45, 0.09, 0.34, -1.95, y0 + 0.05 + i * 0.1, 2.15));
    }

    const saw = new THREE.Group();
    saw.add(boxMesh(darkWood, 0.08, 0.45, 0.06, 0, 0.15, -0.45));
    saw.add(boxMesh(darkWood, 0.08, 0.45, 0.06, 0, 0.15, 0.45));
    saw.add(boxMesh(wood, 0.06, 0.07, 0.95, 0, 0.34, 0));
    saw.add(boxMesh(steel, 0.03, 0.1, 0.92, 0, -0.02, 0)); // 闪亮锯条
    saw.position.set(bx, y0 + 1.05, bz);
    g.add(saw);

    const worker = makeWorkerRig(M, 3);
    worker.root.position.set(bx, y0, bz + 0.98);
    worker.root.rotation.y = Math.PI;
    g.add(worker.root);

    let chipCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const s = Math.sin(t * 5.2);
      saw.position.z = bz + s * 0.28;
      saw.position.y = y0 + 1.05 - Math.abs(s) * 0.05;
      worker.torso.rotation.x = 0.22 + s * 0.14;
      worker.armL.rotation.x = -1.05 - s * 0.38;
      worker.armR.rotation.x = -1.05 - s * 0.38;
      chipCd -= dt;
      if (particles && chipCd <= 0 && Math.abs(s) > 0.7) {
        chipCd = 0.36;
        particles.burst('splinter', worldOrigin.x + bx, worldOrigin.y + y0 + 0.95, worldOrigin.z + bz, 2, 0.35);
      }
    });
  } else if (lv === 2) {
    // Lv.2：双梁开槽高架大拉锯台（锯片沿中槽垂切，上下锯工完全不穿板不穿头）+ 左前侧旋转悬臂吊木架
    const sx = 1.05, sz = 1.5;
    for (const px of [-0.95, 0.95]) {
      for (const pz of [-0.52, 0.52]) {
        g.add(cylMesh(darkWood, 0.08, 0.1, 1.52, 6, sx + px, y0 + 0.76, sz + pz));
      }
    }
    // 两条前后平行承重梁（中间留 0.42m 锯缝，绝不遮挡/穿模垂直大锯片）
    g.add(boxMesh(wood, 2.15, 0.12, 0.34, sx, y0 + 1.54, sz - 0.38));
    g.add(boxMesh(wood, 2.15, 0.12, 0.34, sx, y0 + 1.54, sz + 0.38));
    // 待锯方木横架在双梁上
    g.add(boxMesh(bark, 2.25, 0.32, 0.34, sx, y0 + 1.76, sz));

    // 垂直大框锯
    const pitSaw = new THREE.Group();
    pitSaw.add(boxMesh(steel, 0.04, 1.45, 0.14, 0, 0, 0));
    pitSaw.add(boxMesh(darkWood, 0.56, 0.07, 0.08, 0, 0.72, 0));
    pitSaw.add(boxMesh(darkWood, 0.56, 0.07, 0.08, 0, -0.72, 0));
    pitSaw.position.set(sx + 0.1, y0 + 1.62, sz);
    g.add(pitSaw);

    // 上锯工稳站前梁踏板外沿；下锯工站于锯台前侧地面（距前梁外沿 > 0.65m，绝不顶头穿板）
    const topSawyer = makeWorkerRig(M, 2);
    topSawyer.root.position.set(sx + 0.1, y0 + 1.6, sz + 0.48);
    topSawyer.root.rotation.y = Math.PI;
    g.add(topSawyer.root);

    const botSawyer = makeWorkerRig(M, 9);
    botSawyer.root.position.set(sx + 0.1, y0, sz + 1.18);
    botSawyer.root.rotation.y = Math.PI;
    g.add(botSawyer.root);

    // 左侧旋转吊木旋臂（摆角限幅，确保悬木始终在前院空旷处摆动）
    const cranePivot = new THREE.Group();
    cranePivot.position.set(-2.05, y0, 1.55);
    cranePivot.add(cylMesh(darkWood, 0.12, 0.15, 3.05, 8, 0, 1.52, 0));
    cranePivot.add(boxMesh(wood, 1.65, 0.14, 0.14, 0.72, 2.82, 0));
    const sling = new THREE.Group();
    sling.position.set(1.42, 2.74, 0);
    sling.add(cylMesh(matOf(M, 'awning', 0xd9c8a2), 0.03, 0.03, 1.25, 5, 0, -0.62, 0));
    const hungLog = cylMesh(bark, 0.17, 0.19, 1.35, 7, 0, -1.25, 0);
    hungLog.rotation.x = Math.PI * 0.5;
    sling.add(hungLog);
    cranePivot.add(sling);
    g.add(cranePivot);

    let chipCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const s = Math.sin(t * 4.4);
      pitSaw.position.y = y0 + 1.62 + s * 0.34;
      topSawyer.torso.rotation.x = 0.24 - s * 0.16;
      topSawyer.armL.rotation.x = -0.82 + s * 0.4;
      topSawyer.armR.rotation.x = -0.82 + s * 0.4;
      botSawyer.torso.rotation.x = 0.18 + s * 0.12;
      botSawyer.armL.rotation.x = -1.65 + s * 0.35;
      botSawyer.armR.rotation.x = -1.65 + s * 0.35;

      cranePivot.rotation.y = Math.sin(t * 0.85) * 0.52;
      sling.position.y = 2.74 + Math.sin(t * 1.7) * 0.16;

      chipCd -= dt;
      if (particles && chipCd <= 0 && Math.abs(s) > 0.72) {
        chipCd = 0.32;
        particles.burst('splinter', worldOrigin.x + sx, worldOrigin.y + y0 + 1.72, worldOrigin.z + sz, 3, 0.45);
      }
    });
  } else {
    // Lv.3：大型木质飞轮驱动机械锯木厂 + 双锯条高速往复 + 自动推料木车（全程在 z ∈ [0.25, 2.95]，绝不触碰后棚柱）
    const mx = 0.25, mz = 1.62;
    const flywheel = makeSpokedWheel(M, 1.05, 0.26, 8);
    flywheel.position.set(2.65, y0 + 1.25, mz);
    g.add(flywheel);

    // 机械双龙门锯架
    for (const px of [-0.95, 0.95]) {
      g.add(cylMesh(darkWood, 0.11, 0.13, 2.35, 6, mx + px, y0 + 1.18, mz));
    }
    g.add(boxMesh(darkWood, 2.15, 0.18, 0.24, mx, y0 + 2.32, mz));

    // 双排往复钢锯框
    const bladeFrame = new THREE.Group();
    bladeFrame.add(boxMesh(wood, 1.65, 0.12, 0.12, 0, 0.56, 0));
    bladeFrame.add(boxMesh(wood, 1.65, 0.12, 0.12, 0, -0.56, 0));
    bladeFrame.add(boxMesh(steel, 0.05, 1.08, 0.14, -0.28, 0, 0));
    bladeFrame.add(boxMesh(steel, 0.05, 1.08, 0.14, 0.28, 0, 0));
    bladeFrame.position.set(mx, y0 + 1.22, mz);
    g.add(bladeFrame);

    // 导轨与自动推料木车（载两根粗雪松方木）
    g.add(boxMesh(darkWood, 0.1, 0.12, 2.25, mx - 0.52, y0 + 0.36, mz));
    g.add(boxMesh(darkWood, 0.1, 0.12, 2.25, mx + 0.52, y0 + 0.36, mz));
    const carriage = new THREE.Group();
    carriage.add(boxMesh(wood, 1.28, 0.14, 1.15, 0, 0.48, 0));
    carriage.add(boxMesh(bark, 0.32, 0.32, 1.48, -0.28, 0.72, 0));
    carriage.add(boxMesh(bark, 0.32, 0.32, 1.48, 0.28, 0.72, 0));
    carriage.position.set(mx, y0, mz);
    g.add(carriage);

    const operator = makeWorkerRig(M, 5);
    operator.root.position.set(-2.05, y0, mz + 0.5);
    operator.root.rotation.y = Math.PI * 0.55;
    g.add(operator.root);

    let chipCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      flywheel.rotation.x = t * 3.1;
      const stroke = Math.sin(t * 9.0);
      bladeFrame.position.y = y0 + 1.22 + stroke * 0.3;
      const feedPhase = (t * 0.28) % 1;
      carriage.position.z = mz - 0.52 + feedPhase * 1.04;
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
    // Lv.1：圆石胚料加工台 + 石匠敲凿飞石粉（彻底避开最左侧静态石块堆与后侧吊架）
    const bx = -0.85, bz = 1.45;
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
    // Lv.2：前伸吊臂悬吊大理石块（x=1.9, z=1.45，彻底远离后侧 A 架支柱）+ 双石匠往复拉青铜砂锯
    const hoistPivot = new THREE.Group();
    hoistPivot.position.set(1.9, y0 + 4.45, 1.45);
    const ropeMesh = cylMesh(rope, 0.035, 0.035, 2.05, 6, 0, -1.02, 0);
    const slungBlock = boxMesh(marble, 1.05, 0.78, 0.88, 0, -2.05, 0);
    hoistPivot.add(ropeMesh, slungBlock);
    g.add(hoistPivot);

    // 地面大理石巨石与往复砂锯框（x=-0.95, m1=-2.25, m2=+0.35，与左右设施严格分离）
    const sx = -0.95, sz = 1.75;
    g.add(boxMesh(marble, 1.45, 0.82, 0.96, sx, y0 + 0.41, sz));
    const sandSaw = new THREE.Group();
    sandSaw.add(boxMesh(bronze, 2.1, 0.12, 0.05, 0, 0.86, 0));
    sandSaw.add(boxMesh(darkWood, 2.15, 0.1, 0.08, 0, 1.22, 0));
    sandSaw.add(boxMesh(stone, 0.34, 0.2, 0.2, 0, 1.35, 0)); // 压锯配重石
    sandSaw.position.set(sx, y0, sz);
    g.add(sandSaw);

    const m1 = makeWorkerRig(M, 7);
    m1.root.position.set(sx - 1.32, y0, sz);
    m1.root.rotation.y = Math.PI * 0.5;
    const m2 = makeWorkerRig(M, 2);
    m2.root.position.set(sx + 1.32, y0, sz);
    m2.root.rotation.y = -Math.PI * 0.5;
    g.add(m1.root, m2.root);

    let dustCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      const lift = 0.5 + 0.5 * Math.sin(t * 1.15);
      hoistPivot.position.y = y0 + 3.85 + lift * 0.85;
      slungBlock.rotation.y = Math.sin(t * 0.7) * 0.34;

      const s = Math.sin(t * 3.8);
      sandSaw.position.x = sx + s * 0.32;
      m1.torso.rotation.x = 0.2 + s * 0.14;
      m2.torso.rotation.x = 0.2 - s * 0.14;
      m1.armL.rotation.x = m1.armR.rotation.x = -1.05 - s * 0.3;
      m2.armL.rotation.x = m2.armR.rotation.x = -1.05 + s * 0.3;

      dustCd -= dt;
      if (particles && dustCd <= 0 && Math.abs(s) > 0.7) {
        dustCd = 0.3;
        particles.burst('dust', worldOrigin.x + sx, worldOrigin.y + y0 + 0.95, worldOrigin.z + sz, 3, 0.5);
      }
    });
  } else {
    // Lv.3：最右侧巨型脚踏转轮（配双侧落地木轴承支架，x=3.35, z=1.45）驱动前伸吊臂起吊大理石柱鼓 + 中左转台精雕柱头
    g.add(boxMesh(darkWood, 0.12, 1.32, 0.16, 3.02, y0 + 0.66, 1.45));
    g.add(boxMesh(darkWood, 0.12, 1.32, 0.16, 3.68, y0 + 0.66, 1.45));
    const treadwheel = makeSpokedWheel(M, 1.08, 0.42, 8);
    treadwheel.position.set(3.35, y0 + 1.24, 1.45);
    g.add(treadwheel);

    // 悬吊的帕特农风格大理石柱鼓
    const drumRig = new THREE.Group();
    drumRig.position.set(1.9, y0 + 4.85, 1.45);
    drumRig.add(cylMesh(rope, 0.04, 0.04, 2.25, 6, 0, -1.12, 0));
    const colDrum = cylMesh(marble, 0.54, 0.56, 1.0, 14, 0, -2.25, 0);
    drumRig.add(colDrum);
    g.add(drumRig);

    // 中左旋转精雕工作台（柱头坯料 + 石匠精修，彻底远离最左侧石块堆与右侧吊鼓）
    const tx = -1.05, tz = 1.5;
    const turntable = new THREE.Group();
    turntable.position.set(tx, y0 + 0.34, tz);
    turntable.add(cylMesh(stone, 0.88, 0.94, 0.3, 12, 0, 0, 0));
    turntable.add(cylMesh(marble, 0.5, 0.46, 0.6, 12, 0, 0.44, 0));
    turntable.add(boxMesh(marble, 1.18, 0.24, 1.18, 0, 0.84, 0)); // 柱头方冠
    g.add(turntable);

    const master = makeWorkerRig(M, 4);
    master.root.position.set(tx, y0, tz + 1.32);
    master.root.rotation.y = Math.PI;
    master.armR.add(cylMesh(darkWood, 0.07, 0.07, 0.24, 6, 0, -0.45, 0.24));
    g.add(master.root);

    let dustCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      treadwheel.rotation.x = t * 1.35;
      const lift = 0.5 + 0.5 * Math.sin(t * 0.95);
      drumRig.position.y = y0 + 4.15 + lift * 0.95;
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
    // Lv.1：中央碎矿石砧 + 矿工抡重镐砸矿迸火星 + 左侧斜槽洗矿水流（与右侧单炉 x=2.35 及后侧坑口零重叠）
    const ax = 0.2, az = 1.75;
    g.add(boxMesh(stone, 1.15, 0.65, 0.95, ax, y0 + 0.32, az));
    const oreChunk = new THREE.Mesh(new THREE.DodecahedronGeometry(0.32, 0), bronze);
    oreChunk.position.set(ax, y0 + 0.78, az);
    g.add(oreChunk);
    // 左前侧木质洗矿斜槽（完整稳坐于石台基之内）
    const sluice = boxMesh(darkWood, 1.55, 0.22, 0.64, -2.35, y0 + 0.42, 2.4);
    sluice.rotation.z = -0.16;
    g.add(sluice);
    const washWater = boxMesh(matOf(M, 'poolWater', 0x3ba6b4), 1.42, 0.08, 0.48, -2.35, y0 + 0.5, 2.4);
    washWater.rotation.z = -0.16;
    g.add(washWater);

    const miner = makeWorkerRig(M, 9);
    miner.root.position.set(ax, y0, az + 1.05);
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
    // Lv.2：双叶鼓风皮囊对准右翼双炉风口（x=0.88，完全在双炉 x≥1.59 左侧零穿模）+ 炽红炉口 + 左侧青铜铸锭排
    const bx = 0.88, bz = 1.9;
    const bellows = new THREE.Group();
    bellows.position.set(bx, y0 + 0.32, bz);
    bellows.add(boxMesh(darkWood, 0.88, 0.12, 0.6, 0, 0, 0));
    const bag = boxMesh(leather, 0.76, 0.42, 0.5, 0, 0.24, 0);
    const topLeaf = boxMesh(darkWood, 0.88, 0.1, 0.6, 0, 0.48, 0);
    bellows.add(bag, topLeaf);
    g.add(bellows);

    const hearthMat = emberBase.clone ? emberBase.clone() : emberBase;
    const hearthGlow = boxMesh(hearthMat, 0.22, 0.52, 0.58, 1.56, y0 + 0.56, 1.15);
    g.add(hearthGlow);
    // 冷却中的闪亮铜锭排
    for (let i = 0; i < 4; i++) {
      g.add(boxMesh(bronze, 0.34, 0.16, 0.2, -2.35 + i * 0.46, y0 + 0.1, 2.95));
    }

    const smelter = makeWorkerRig(M, 8);
    smelter.root.position.set(bx - 0.96, y0, bz);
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
        particles.burst('fire', worldOrigin.x + 1.56, worldOrigin.y + y0 + 0.7, worldOrigin.z + 1.15, 3, 0.38);
      }
    });
  } else {
    // Lv.3：木轨运矿车直出坑口（严格对准 x = -1.55 矿道门洞，绝不穿山石）+ 右中倾倒熔液坩埚与铸锭槽
    const rx = -1.55;
    g.add(boxMesh(darkWood, 0.1, 0.08, 2.75, rx - 0.4, y0 + 0.05, 1.78));
    g.add(boxMesh(darkWood, 0.1, 0.08, 2.75, rx + 0.4, y0 + 0.05, 1.78));

    const cart = new THREE.Group();
    cart.add(boxMesh(darkWood, 0.92, 0.56, 1.1, 0, 0.46, 0));
    cart.add(boxMesh(bronze, 0.74, 0.26, 0.88, 0, 0.76, 0)); // 满车矿石
    for (const wx of [-0.44, 0.44]) {
      for (const wz of [-0.34, 0.34]) {
        const wh = cylMesh(stone, 0.16, 0.16, 0.08, 8, wx, 0.18, wz);
        wh.rotation.z = Math.PI * 0.5;
        cart.add(wh);
      }
    }
    cart.position.set(rx, y0, 0.75);
    g.add(cart);

    // 倾倒青铜熔液坩埚支架与枢轴吊臂（前后实木立柱落地承托，彻底无悬空，与右翼炉身及矿轨完全隔离）
    g.add(boxMesh(darkWood, 0.12, 1.24, 0.12, 0.68, y0 + 0.62, 1.92));
    g.add(boxMesh(darkWood, 0.12, 1.24, 0.12, 0.68, y0 + 0.62, 2.78));
    g.add(boxMesh(darkWood, 0.1, 0.1, 0.96, 0.68, y0 + 1.15, 2.35));
    const cruciblePivot = new THREE.Group();
    cruciblePivot.position.set(0.68, y0 + 1.15, 2.35);
    cruciblePivot.add(cylMesh(stone, 0.34, 0.24, 0.54, 10, 0, 0, 0));
    const moltenMat = emberBase.clone ? emberBase.clone() : emberBase;
    const moltenTop = cylMesh(moltenMat, 0.28, 0.28, 0.1, 10, 0, 0.26, 0);
    const pourStream = cylMesh(moltenMat, 0.05, 0.08, 0.85, 6, 0.34, -0.35, 0);
    cruciblePivot.add(moltenTop, pourStream);
    g.add(cruciblePivot);

    // 铸锭长槽
    g.add(boxMesh(stone, 0.88, 0.24, 0.62, 1.0, y0 + 0.12, 2.35));
    g.add(boxMesh(bronze, 0.68, 0.12, 0.36, 1.0, y0 + 0.26, 2.35));

    const foundryMaster = makeWorkerRig(M, 4);
    foundryMaster.root.position.set(-0.22, y0, 2.45);
    foundryMaster.root.rotation.y = Math.PI * 0.5;
    g.add(foundryMaster.root);

    let sparkCd = 0;
    upd.push((t, dt, particles, worldOrigin) => {
      // 矿车周期滑出坑口、停顿卸矿、退回坑道（始终在 z ∈ [0.75, 2.65]，零穿山石）
      const cycle = (t * 0.26) % 1;
      const outT = cycle < 0.4 ? cycle / 0.4 : cycle < 0.62 ? 1 : Math.max(0, 1 - (cycle - 0.62) / 0.38);
      cart.position.z = 0.75 + outT * 1.9;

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
        particles.burst('fire', worldOrigin.x + 1.0, worldOrigin.y + y0 + 0.35, worldOrigin.z + 2.35, 4, 0.35);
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

  // Lv.1–3 都有在南侧田埂忙碌收割的农夫（脚底稳踩土层表面 y0+0.13，且避开麦垄绝不穿模）
  const farmer = makeWorkerRig(M, 0);
  farmer.root.position.set(w * 0.18, y0 + 0.135, d * 0.36);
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

    // 右上角专属石砌打谷圆场内的旋转打谷扫臂（与农舍和麦垄完全隔离零穿模）
    sweepArm = new THREE.Group();
    sweepArm.position.set(w * 0.195, y0 + 0.21, -d * 0.305);
    sweepArm.add(cylMesh(darkWood, 0.12, 0.14, 0.82, 8, 0, 0.41, 0));
    sweepArm.add(boxMesh(wood, 1.48, 0.12, 0.14, 0.68, 0.52, 0));
    g.add(sweepArm);
  }
  if (lv >= 3) {
    // 旋转石磨盘立于筒仓与麦田之间的开阔过道（x=-0.85, z=+2.85，零重叠）
    millstone = cylMesh(stone, 0.66, 0.68, 0.32, 14, -0.85, y0 + 0.3, 2.85);
    millstone.add(boxMesh(wood, 1.28, 0.09, 0.09, 0, 0.22, 0));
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
  // 稳踩果园土壤表层 y0+0.125 且与石碾/杠杆保距，绝不穿模
  worker.root.position.set(1.72, y0 + 0.125, 0.55);
  worker.root.rotation.y = -Math.PI * 0.58;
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
    // 实木支点柱 + 重石杠杆榨油梁（缓缓下压榨油、回弹，支点落地绝不悬空）
    g.add(cylMesh(darkWood, 0.14, 0.18, 1.18, 8, -1.42, y0 + 0.64, 0));
    const lever = new THREE.Group();
    lever.position.set(-1.42, y0 + 1.18, 0);
    lever.add(boxMesh(darkWood, 2.95, 0.2, 0.22, 1.42, 0, 0));
    const weight = cylMesh(stone, 0.34, 0.36, 0.5, 10, 2.55, -0.52, 0);
    lever.add(weight);
    g.add(lever);
    upd.push((t) => {
      const press = 0.5 + 0.5 * Math.sin(t * 1.45);
      lever.rotation.z = -0.18 * press;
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
  // 脚底稳站前伸木栈桥表面 y0+0.225，零沉脚
  fisher.root.position.set(0.35, y0 + 0.225, d * 0.34);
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
    crane.position.set(-0.95, y0 + 0.225, d * 0.28);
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
    // 陶轮与打铁砧全置于宽敞前院（z = 1.82，远离已后退至 z=0.55 的工坊主墙，零穿模！）
    const wheel = new THREE.Group();
    wheel.position.set(w * 0.2, y0 + 0.56, d * 0.26);
    wheel.add(cylMesh(wood, 0.44, 0.46, 0.12, 12, 0, 0, 0));
    const pot = cylMesh(clay, 0.16, 0.24, 0.44, 10, 0, 0.28, 0);
    wheel.add(pot);
    g.add(wheel);

    const potter = makeWorkerRig(M, 10);
    potter.root.position.set(w * 0.2, y0, d * 0.26 + 0.85);
    potter.root.rotation.y = Math.PI;
    g.add(potter.root);

    let smith = null;
    if (lv >= 3) {
      g.add(boxMesh(stone, 0.72, 0.68, 0.46, -w * 0.2, y0 + 0.34, d * 0.26));
      g.add(boxMesh(bronze, 0.35, 0.12, 0.18, -w * 0.2, y0 + 0.74, d * 0.26));
      smith = makeWorkerRig(M, 4);
      smith.root.position.set(-w * 0.2, y0, d * 0.26 + 0.85);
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
          particles.burst('fire', worldOrigin.x - w * 0.2, worldOrigin.y + y0 + 0.8, worldOrigin.z + d * 0.26, 3, 0.28);
        }
      }
    });
  } else {
    // 烘坊磨坊：长柄烤面包木铲推入后移炉膛（炉口 z≈0.35，烘焙师稳站铲柄后方 z=2.46，零穿胸！）+ Lv.3 前院旋转石磨
    const baker = makeWorkerRig(M, 11);
    baker.root.position.set(w * 0.28, y0, d * 0.41);
    baker.root.rotation.y = Math.PI;
    g.add(baker.root);

    const peel = new THREE.Group();
    peel.add(cylMesh(wood, 0.03, 0.03, 1.15, 6, 0, 0, -0.22).rotateX(Math.PI * 0.5));
    peel.add(boxMesh(wood, 0.4, 0.05, 0.44, 0, 0, -0.82));
    const loaf = new THREE.Mesh(new THREE.SphereGeometry(0.17, 8, 6), crust);
    loaf.scale.set(1.2, 0.65, 1.0);
    loaf.position.set(0, 0.1, -0.82);
    peel.add(loaf);
    peel.position.set(w * 0.28, y0 + 0.78, d * 0.31);
    g.add(peel);

    let quern = null;
    if (lv >= 3) {
      quern = cylMesh(stone, 0.48, 0.52, 0.34, 12, -w * 0.22, y0 + 0.2, d * 0.28);
      quern.add(cylMesh(wood, 0.04, 0.04, 0.44, 6, 0.32, 0.28, 0));
      g.add(quern);
    }

    upd.push((t) => {
      const s = 0.5 + 0.5 * Math.sin(t * 2.1);
      peel.position.z = d * 0.34 - s * 0.58;
      loaf.visible = s < 0.72;
      baker.torso.rotation.x = 0.14 + s * 0.18;
      baker.armL.rotation.x = baker.armR.rotation.x = -1.05 - s * 0.35;
      if (quern) quern.rotation.y = t * 2.2;
    });
  }

  return { group: g, updaters: upd };
}

/** 8. 综合仓库 & 粮仓（Lv.2–3 门檐吊货滑轮缓缓升降货箱/粮袋，与静态吊梁及货堆零重叠） */
function buildStorageIndustry(b, M, lv, plinthH) {
  const g = new THREE.Group();
  const d = b.depth ?? 7;
  const wood = matOf(M, 'wood', 0x9b744c);
  const rope = matOf(M, 'awning', 0xd9c8a2);
  const y0 = plinthH;
  const upd = [];

  if (lv >= 2) {
    const hoist = new THREE.Group();
    const hx = b.type === 'granary' ? 1.05 : 0;
    // 严格对准檐下外挑木梁底面（granary: plinthH + 0.88 + h - 0.24；warehouse: plinthH + h + 0.34）
    const hWall = b.type === 'granary' ? 2.6 + (lv - 1) * 0.95 : 2.75 + (lv - 1) * 1.05;
    const beamY = b.type === 'granary' ? y0 + 0.88 + hWall - 0.24 : y0 + hWall + 0.32;
    hoist.position.set(hx, beamY, d * 0.49);
    const ropeLen = 1.45;
    hoist.add(cylMesh(rope, 0.03, 0.03, ropeLen, 5, 0, -ropeLen * 0.5, 0));
    const load = b.type === 'granary'
      ? cylMesh(rope, 0.3, 0.34, 0.58, 8, 0, -ropeLen - 0.22, 0)
      : boxMesh(wood, 0.64, 0.52, 0.64, 0, -ropeLen - 0.22, 0);
    hoist.add(load);
    g.add(hoist);
    upd.push((t) => {
      // 绳索顶端紧固于木梁，通过缩放绳长与同步升降货箱实现真实滑轮收放（绳顶绝不脱离木梁！）
      const s = 0.72 + 0.28 * Math.sin(t * 1.4);
      hoist.children[0].scale.y = s;
      hoist.children[0].position.y = -ropeLen * 0.5 * s;
      load.position.y = -ropeLen * s - 0.22;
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
