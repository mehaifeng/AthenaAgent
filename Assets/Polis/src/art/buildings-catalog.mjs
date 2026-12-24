// Phase 3 五大类 28 种核心古希腊建筑专属造型 + Lv.1–3 阶梯演进 + 完整 6 状态（ruin / construction / standing / upgrading / damaged / burned）。
// 每座建筑同时输出 userData.emitters，供 particles.mjs 驱动明火、浓烟、炊烟与施工扬尘特效。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit } from './kit.mjs';
import { rng, hashSeed } from './noise.mjs';
import { buildIndustryAnimation } from './industry-anim.mjs';

export const BUILDING_STATES_V2 = Object.freeze(['ruin', 'construction', 'standing', 'upgrading', 'damaged', 'burned']);

export const ALL_CATALOG_BUILDING_TYPES = Object.freeze([
  // 住宅 (2)
  'cottage', 'villa',
  // 资源与仓储 (10)
  'farm', 'orchard', 'fishery', 'lumberCamp', 'quarry', 'ironMine', 'workshop', 'bakery', 'granary', 'warehouse',
  // 军事与治安 (6)
  'barracks', 'archeryRange', 'armory', 'shipyard', 'guardPost', 'prison',
  // 娱乐民生 (4)
  'tavern', 'theater', 'bathhouse', 'gymnasium',
  // 地标政务 (6)
  'agora', 'acropolisTemple', 'councilHall', 'tradePort', 'lighthouse', 'library',
]);

function addGableRoof(kit, roofMat, gableMat, w, d, yBase, pitchH, cx = 0, cz = 0) {
  // 阶梯双坡赤陶屋顶（比平盒真实得多，俯视清晰呈现屋脊阴影）
  const layers = 4;
  for (let i = 0; i < layers; i++) {
    const t = i / layers;
    const lw = w * (1 - t * 0.78);
    const lh = pitchH / layers + 0.04;
    kit.box(roofMat, lw, lh, d, cx, yBase + (i + 0.5) * (pitchH / layers), cz);
  }
  // 屋脊瓦条
  kit.box(roofMat, 0.36, 0.24, d + 0.16, cx, yBase + pitchH + 0.08, cz);
  // 前后山墙三角基底
  kit.box(gableMat, w * 0.68, pitchH * 0.52, 0.24, cx, yBase + pitchH * 0.28, cz + d * 0.44);
  kit.box(gableMat, w * 0.68, pitchH * 0.52, 0.24, cx, yBase + pitchH * 0.28, cz - d * 0.44);
}

function addColumnRow(kit, mat, count, xSpan, yBase, h, zPos, r = 0.18) {
  for (let i = 0; i < count; i++) {
    const x = count === 1 ? 0 : -xSpan * 0.5 + (i / (count - 1)) * xSpan;
    kit.cylinder(mat, r * 0.88, r, h, x, yBase + h * 0.5, zPos, 10);
    kit.box(mat, r * 2.5, 0.14, r * 2.5, x, yBase + h + 0.07, zPos);
  }
}

function addScaffolding(kit, M, w, d, curH, fullH, withCrane = false) {
  const pole = M.wood;
  const plank = M.darkWood;
  const sx = w * 0.48;
  const sz = d * 0.48;
  for (const px of [-sx, sx]) {
    for (const pz of [-sz, sz]) {
      kit.cylinder(pole, 0.08, 0.1, fullH + 0.8, px, (fullH + 0.8) * 0.5, pz, 6);
    }
  }
  const deckY = Math.max(0.8, curH + 0.25);
  kit.box(plank, w + 0.2, 0.1, 0.45, 0, deckY, sz);
  kit.box(plank, w + 0.2, 0.1, 0.45, 0, deckY, -sz);
  kit.box(plank, 0.45, 0.1, d + 0.2, -sx, deckY, 0);
  kit.box(plank, 0.45, 0.1, d + 0.2, sx, deckY, 0);
  // 斜向剪刀撑
  kit.box(pole, w * 0.8, 0.08, 0.08, 0, deckY * 0.55, sz + 0.04, 0, 0, 0.42);
  kit.box(pole, w * 0.8, 0.08, 0.08, 0, deckY * 0.55, -sz - 0.04, 0, 0, -0.42);
  if (withCrane) {
    // 简易木质单臂吊架
    kit.cylinder(plank, 0.11, 0.14, fullH + 1.8, sx + 0.35, (fullH + 1.8) * 0.5, sz - 0.35, 6);
    kit.box(plank, 2.4, 0.14, 0.14, sx - 0.5, fullH + 1.45, sz - 0.35, 0, 0, 0.3);
    kit.box(M.stone, 0.65, 0.55, 0.65, sx - 1.35, fullH + 0.55, sz - 0.35);
  }
}

function addDamageOverlay(kit, M, w, d, h, seed) {
  const r = rng(seed);
  const soot = M.sootStone ?? M.dark;
  const moss = M.mossStone ?? M.stone;
  kit.box(soot, w * 0.35, h * 0.45, 0.18, w * 0.22, h * 0.52, d * 0.43);
  kit.box(M.darkWood, w * 0.38, 0.14, d * 0.32, w * 0.16, h + 0.25, 0.1, 0.2, 0.12, -0.09);
  for (let i = 0; i < 4; i++) {
    kit.box(moss, 0.65 + r() * 0.5, 0.26 + r() * 0.24, 0.55 + r() * 0.4, (r() - 0.5) * w * 0.8, 0.2, d * 0.46 + r() * 0.4, r() * Math.PI);
  }
  kit.box(M.ivy, 1.35, 0.85, 0.25, -w * 0.32, 0.9, d * 0.44);
}

/** 构建任意建筑的灾后废墟态或火焚焦骸态（保留品类建筑特征，如神庙断柱、船坞断龙骨、作坊塌窑）。 */
function buildRuinOrBurned(b, M, burned) {
  const g = new THREE.Group();
  const kit = new Kit();
  const w = b.width ?? 6;
  const d = b.depth ?? 6;
  const r = rng(hashSeed(`${b.id}:${burned ? 'burn' : 'ruin'}`));
  const wallMat = burned ? (M.sootStone ?? M.dark) : (M.mossStone ?? M.stone);
  const woodMat = burned ? (M.charredWood ?? M.dark) : M.darkWood;
  const roofMat = burned ? (M.charredWood ?? M.dark) : (M.tile ?? M.roof);
  const emitters = [];

  // 破损台基
  kit.box(burned ? wallMat : M.pave, w * 0.96, 0.22, d * 0.96, 0, 0.11, 0);

  if (b.type === 'agora') {
    // 破败市政广场：断柱 + 倒伏柱鼓 + 干涸水井（彻底无辩论台）
    const pad = Math.max(w, d);
    for (let i = -2; i <= 2; i++) {
      const ch = (i === 0 || i === 1) ? 1.2 + r() * 0.8 : 3.2;
      kit.cylinder(burned ? wallMat : M.marble, 0.28, 0.32, ch, -pad * 0.42, 0.22 + ch * 0.5, i * 2.4, 10);
    }
    kit.cylinder(burned ? wallMat : M.marble, 0.28, 0.3, 2.2, -3.2, 0.52, 1.5, 10, Math.PI * 0.5, 0, 0.5);
    kit.cylinder(wallMat, 1.45, 1.65, 0.72, 0, 0.58, 0, 14);
    if (!burned) kit.box(M.ivy, 2.8, 0.45, 1.4, -pad * 0.42, 0.55, -2.4);
  } else if (b.category === 'landmark' || b.type === 'theater' || b.type === 'bathhouse') {
    // 地标/文化废墟：残存立柱 + 断裂石梁 + 倾倒山花
    const colCount = Math.max(3, Math.floor(w / 2.6));
    for (let i = 0; i < colCount; i++) {
      const cx = -w * 0.36 + (i / (colCount - 1)) * w * 0.72;
      const ch = 1.1 + r() * 2.4;
      kit.cylinder(burned ? wallMat : M.marble, 0.22, 0.26, ch, cx, 0.22 + ch * 0.5, -d * 0.36, 10);
    }
    kit.cylinder(burned ? wallMat : M.marble, 0.24, 0.26, 2.1, 0.4, 0.48, 0.6, 10, Math.PI * 0.5, 0, 0.65);
    kit.box(wallMat, w * 0.45, 0.85, 0.42, -w * 0.2, 0.64, d * 0.32);
  } else if (b.type === 'shipyard' || b.type === 'fishery' || b.type === 'tradePort') {
    // 临海设施废墟：折断栈桥木桩 + 倾斜船肋
    for (let px = -w * 0.35; px <= w * 0.35 + 0.1; px += 1.8) {
      kit.cylinder(woodMat, 0.14, 0.16, 1.2 + r() * 0.9, px, 0.6, d * 0.2, 6, (r() - 0.5) * 0.3);
    }
    kit.box(woodMat, w * 0.65, 0.16, 1.5, 0, 0.45, -0.4, 0.12, 0.15, -0.18);
  } else {
    // 常规民居/作坊/军事残屋：高低错落断墙 + 塌陷屋架与斜落屋瓦
    kit.box(wallMat, w * 0.84, 1.45, 0.38, 0, 0.94, -d * 0.38);
    kit.box(wallMat, 0.38, 1.18, d * 0.58, -w * 0.38, 0.8, -d * 0.08);
    kit.box(wallMat, 0.38, 0.76, d * 0.46, w * 0.38, 0.6, d * 0.12);
    kit.box(woodMat, w * 0.74, 0.18, 0.22, 0.15, 0.65, 0.18, 0.38, 0.22, 0.3);
    kit.box(woodMat, w * 0.58, 0.15, 0.18, -0.25, 0.52, -0.35, -0.42, 0.16, -0.24);
    kit.box(roofMat, w * 0.46, 0.18, d * 0.38, -0.45, 0.36, 0.42, 0.22, 0.24, -0.18);
    kit.box(wallMat, 1.15, 0.42, 0.92, w * 0.18, 0.34, -0.15, 0.45);
  }

  if (burned) {
    // 火焚态：深黑炭灰底层 + 发红发光的残余余烬 + 滚滚黑烟粒子发射点！
    kit.box(M.charredWood ?? M.dark, w * 0.78, 0.08, d * 0.78, 0, 0.26, 0);
    kit.box(M.emberGlow ?? M.accent, 0.95, 0.16, 0.85, -0.2, 0.32, 0.15);
    kit.box(M.emberGlow ?? M.accent, 0.65, 0.14, 0.65, 0.9, 0.3, -0.45);
    emitters.push({ lx: 0, ly: 0.75, lz: 0, kind: 'smoke', rate: 3.2, radius: w * 0.26 });
    emitters.push({ lx: 0, ly: 0.45, lz: 0.1, kind: 'fire', rate: 2.0, radius: 0.65 });
  } else {
    // 洪灾/自然废墟态：多簇立体青苔常春藤
    for (let i = 0; i < 4; i++) {
      kit.box(M.ivy, 0.9 + r() * 0.8, 0.55 + r() * 0.5, 0.42, (r() - 0.5) * w * 0.65, 0.85 + r() * 0.4, -d * 0.35 + (r() - 0.5) * 0.4);
    }
  }

  const built = kit.build(g);
  built.userData.pickKind = 'building';
  built.userData.building = b;
  built.userData.height = burned ? 2.2 : 2.1;
  built.userData.emitters = emitters;
  return built;
}

/** 渲染 28 种完好建筑的主体几何（Lv.1 / Lv.2 / Lv.3 明显形态演进）。 */
function buildStandingGeometry(kit, b, M, emitters) {
  const w = b.width ?? 6;
  const d = b.depth ?? 6;
  const lv = Math.max(1, Math.min(3, b.level ?? 1));
  const r = rng(hashSeed(b.id));
  const plaster = M.plasterShades?.[Math.floor(r() * M.plasterShades.length)] ?? M.plaster;
  const tile = M.tileShades?.[Math.floor(r() * M.tileShades.length)] ?? M.tile;
  const ashlar = M.ashlar ?? M.stone;
  const plinthH = 0.28 + (lv - 1) * 0.08;
  kit.box(M.pave, w * 0.98, plinthH, d * 0.98, 0, plinthH * 0.5, 0);

  let topY = plinthH + 3.2;

  switch (b.type) {
    // —— 1. 住宅（Housing）——
    case 'cottage': {
      const h1 = 2.65;
      kit.box(plaster, w * 0.82, h1, d * 0.78, 0, plinthH + h1 * 0.5, -0.15);
      kit.box(M.darkWood, 1.15, 1.9, 0.14, 0, plinthH + 0.95, d * 0.39 - 0.15);
      kit.box(M.windowLit, 0.72, 0.68, 0.12, -w * 0.24, plinthH + 1.55, d * 0.39 - 0.15);
      kit.box(M.windowLit, 0.72, 0.68, 0.12, w * 0.24, plinthH + 1.55, d * 0.39 - 0.15);
      kit.light('window', 0, plinthH + 1.4, d * 0.45, { nx: 0, nz: 1 });
      if (lv === 1) {
        addGableRoof(kit, tile, plaster, w * 0.92, d * 0.88, plinthH + h1, 1.15, 0, -0.15);
        kit.cylinder(M.terracotta, 0.18, 0.24, 0.65, w * 0.32, plinthH + 0.32, d * 0.4, 8);
        topY = plinthH + h1 + 1.3;
      } else {
        // Lv.2–3 双层带悬挑木阳台与石柱廊
        const h2 = lv >= 3 ? 2.4 : 1.95;
        kit.box(plaster, w * 0.84, h2, d * 0.76, 0, plinthH + h1 + h2 * 0.5, -0.15);
        kit.box(M.wood, w * 0.88, 0.16, 0.85, 0, plinthH + h1 + 0.05, d * 0.34);
        kit.box(M.darkWood, w * 0.86, 0.55, 0.1, 0, plinthH + h1 + 0.35, d * 0.42);
        kit.box(M.windowLit, 0.72, 0.68, 0.12, -w * 0.2, plinthH + h1 + h2 * 0.55, d * 0.38 - 0.15);
        kit.box(M.windowLit, 0.72, 0.68, 0.12, w * 0.2, plinthH + h1 + h2 * 0.55, d * 0.38 - 0.15);
        if (lv >= 3) {
          addColumnRow(kit, M.marble, 4, w * 0.66, plinthH, h1, d * 0.42, 0.14);
          kit.cylinder(M.bronze, 0.16, 0.2, 0.45, 0, plinthH + h1 + h2 + 1.35, 0, 8);
        }
        addGableRoof(kit, tile, plaster, w * 0.94, d * 0.88, plinthH + h1 + h2, 1.25, 0, -0.15);
        topY = plinthH + h1 + h2 + 1.45;
      }
      break;
    }

    case 'villa': {
      // 柱廊庭院大宅（U 形柱廊环抱庭院，Lv.2+ 喷泉，Lv.3 双层柱廊+金铜饰）
      const h1 = 3.1;
      kit.box(M.marble, w * 0.88, h1, d * 0.36, 0, plinthH + h1 * 0.5, -d * 0.26);
      kit.box(plaster, w * 0.28, h1, d * 0.52, -w * 0.3, plinthH + h1 * 0.5, d * 0.14);
      kit.box(plaster, w * 0.28, h1, d * 0.52, w * 0.3, plinthH + h1 * 0.5, d * 0.14);
      addColumnRow(kit, M.marble, 4, w * 0.54, plinthH, h1, d * 0.38, 0.17);
      // 庭院碧水池与绿植
      kit.cylinder(M.marble, 1.05, 1.15, 0.42, 0, plinthH + 0.21, d * 0.12, 12);
      kit.cylinder(M.poolWater ?? M.water, 0.86, 0.86, 0.36, 0, plinthH + 0.26, d * 0.12, 12);
      kit.light('lantern', 0, plinthH + 2.4, d * 0.36);
      if (lv >= 2) {
        const h2 = 2.2 + (lv - 2) * 0.6;
        kit.box(M.marble, w * 0.84, h2, d * 0.34, 0, plinthH + h1 + h2 * 0.5, -d * 0.26);
        addGableRoof(kit, tile, M.marble, w * 0.92, d * 0.46, plinthH + h1 + h2, 1.25, 0, -d * 0.26);
        topY = plinthH + h1 + h2 + 1.4;
      } else {
        addGableRoof(kit, tile, M.marble, w * 0.92, d * 0.44, plinthH + h1, 1.1, 0, -d * 0.26);
        topY = plinthH + h1 + 1.3;
      }
      addGableRoof(kit, tile, plaster, w * 0.34, d * 0.58, plinthH + h1, 0.75, -w * 0.3, d * 0.14);
      addGableRoof(kit, tile, plaster, w * 0.34, d * 0.58, plinthH + h1, 0.75, w * 0.3, d * 0.14);
      break;
    }

    // —— 2. 资源与仓储（Resource）——
    case 'farm': {
      kit.box(M.soil, w * 0.92, 0.14, d * 0.92, 0, plinthH + 0.06, 0);
      // 右半区整齐麦陇（Lv.2+ 在右上角留出石砌打谷圆场供动态打谷扫臂运转，绝不穿模）
      const minRow = lv >= 2 ? -1 : -3;
      for (let row = minRow; row <= 2; row++) {
        kit.box(M.wheat, w * 0.42, 0.55 + lv * 0.08, 0.55, w * 0.205, plinthH + 0.38, row * 1.15);
      }
      if (lv >= 2) {
        kit.cylinder(M.pave, 1.65, 1.72, 0.14, w * 0.195, plinthH + 0.14, -d * 0.305, 16);
      }
      // 农舍与石砌谷筒仓（Lv.2+ 添风车翼）
      kit.box(plaster, w * 0.34, 2.3, d * 0.42, -w * 0.28, plinthH + 1.15, -d * 0.2);
      addGableRoof(kit, M.reed ?? tile, plaster, w * 0.4, d * 0.48, plinthH + 2.3, 0.95, -w * 0.28, -d * 0.2);
      if (lv >= 2) {
        kit.cylinder(ashlar, 1.05, 1.25, 3.6 + (lv - 2) * 0.9, -w * 0.28, plinthH + 1.8 + (lv - 2) * 0.45, d * 0.24, 12);
        kit.cylinder(tile, 0.1, 1.25, 0.9, -w * 0.28, plinthH + 4.05 + (lv - 2) * 0.9, d * 0.24, 12);
        // 动态旋转四叶风车翼由 industry-anim.mjs 挂载驱动
      }
      topY = plinthH + (lv >= 2 ? 4.8 : 3.4);
      break;
    }

    case 'orchard': {
      kit.box(M.soil, w * 0.9, 0.12, d * 0.9, 0, plinthH + 0.06, 0);
      const count = 2 + lv;
      for (let ix = 0; ix < count; ix++) {
        for (let iz = 0; iz < 2; iz++) {
          const tx = -w * 0.34 + (ix / Math.max(1, count - 1)) * w * 0.68;
          const tz = -d * 0.22 + iz * d * 0.46;
          kit.cylinder(M.bark, 0.14, 0.2, 1.35, tx, plinthH + 0.7, tz, 6);
          kit.cylinder(M.olive, 0.45, 0.95, 1.25, tx, plinthH + 1.75, tz, 8);
        }
      }
      // 橄榄榨油石臼/石槽基座（动态石杵 / 杠杆压榨梁 / Trapetum 双轮旋转石碾由 industry-anim.mjs 驱动）
      kit.cylinder(M.stone, 0.95, 1.05, 0.55, 0, plinthH + 0.32, 0, 12);
      topY = plinthH + 2.8;
      break;
    }

    case 'fishery': {
      // 贴海渔港木栈桥 + 晒鱼架 + 系泊小艇 + 鱼棚
      kit.box(M.wood, w * 0.86, 0.26, d * 0.45, 0, plinthH + 0.12, -d * 0.2);
      kit.box(M.wood, 2.8, 0.24, d * 0.6, 0, plinthH + 0.1, d * 0.24);
      for (const px of [-1.2, 1.2]) {
        for (const pz of [d * 0.08, d * 0.45]) {
          kit.cylinder(M.darkWood, 0.16, 0.18, 2.2, px, -0.55, pz, 6);
        }
      }
      kit.box(plaster, w * 0.48, 2.4 + (lv - 1) * 0.6, d * 0.36, -w * 0.18, plinthH + 1.2 + (lv - 1) * 0.3, -d * 0.24);
      addGableRoof(kit, lv >= 2 ? tile : (M.reed ?? tile), plaster, w * 0.54, d * 0.44, plinthH + 2.4 + (lv - 1) * 0.6, 0.9, -w * 0.18, -d * 0.24);
      // 晒鱼架与小渔船
      kit.box(M.darkWood, 2.2, 1.2, 0.12, w * 0.26, plinthH + 0.7, -d * 0.12);
      kit.box(M.fish, 1.6, 0.28, 0.18, w * 0.26, plinthH + 0.95, -d * 0.12);
      kit.box(M.darkWood, 1.4, 0.48, 3.2, 2.3, -0.35, d * 0.28);
      topY = plinthH + 3.4 + (lv - 1) * 0.6;
      break;
    }

    case 'lumberCamp': {
      // 伐木锯木棚（后半区）+ 棚下避雨圆木垛（前院完全留空供 Lv.1–3 锯木机/拉锯台/飞轮车无穿模运转）
      kit.box(M.wood, w * 0.68, 0.18, d * 0.44, 0, plinthH + 2.35, -d * 0.21);
      for (const px of [-w * 0.3, w * 0.3]) {
        for (const pz of [-d * 0.39, -d * 0.03]) {
          kit.cylinder(M.darkWood, 0.12, 0.14, 2.35, px, plinthH + 1.18, pz, 6);
        }
      }
      addGableRoof(kit, M.reed ?? tile, M.wood, w * 0.76, d * 0.52, plinthH + 2.4, 0.85, 0, -d * 0.21);
      // 棚内整齐堆放的备料圆木垛（退至 z = -d*0.21，彻底脱离前院动画作业区）
      for (let i = 0; i < 3 + lv; i++) {
        kit.cylinder(M.bark, 0.2, 0.2, 2.2, -w * 0.12 + (i % 3) * 0.44, plinthH + 0.22 + Math.floor(i / 3) * 0.36, -d * 0.21, 8, Math.PI * 0.5, 0, Math.PI * 0.5);
      }
      topY = plinthH + 3.5;
      break;
    }

    case 'quarry': {
      // 阶梯采石场（后半区）+ 后移重型 A 型起重吊架（前伸悬臂，与悬吊石块/脚踏轮零碰撞）+ 左侧规整石方堆
      kit.box(M.stone, w * 0.78, 0.9, d * 0.42, 0, plinthH + 0.45, -d * 0.24);
      kit.box(ashlar, w * 0.52, 0.85, d * 0.26, -w * 0.12, plinthH + 1.32, -d * 0.28);
      // A 型木吊架立柱立于后缘 z = -0.25 + 顶部承重横梁 + 前伸吊臂至 z = +1.45，结构稳固无悬空
      const craneH = 4.2 + lv * 0.45;
      kit.cylinder(M.darkWood, 0.14, 0.18, craneH, 1.25, plinthH + craneH * 0.5, -0.25, 6);
      kit.cylinder(M.darkWood, 0.14, 0.18, craneH, 2.55, plinthH + craneH * 0.5, -0.25, 6);
      kit.box(M.darkWood, 1.7, 0.22, 0.26, 1.9, plinthH + craneH - 0.18, -0.25);
      kit.box(M.wood, 0.22, 0.22, 2.25, 1.9, plinthH + craneH + 0.04, 0.62);
      // 堆放规整石方移至最左侧边缘（x = -3.45），完全避开中央与右侧石匠/砂锯/转台作业区
      const blockCnt = Math.min(3, 1 + lv);
      for (let k = 0; k < blockCnt; k++) {
        kit.box(M.marble, 0.92, 0.72, 0.84, -3.45, plinthH + 0.36, 0.75 + k * 0.98);
      }
      emitters.push({ lx: 0, ly: 1.0, lz: 0, kind: 'dust', rate: 1.4, radius: 1.4 });
      topY = plinthH + 4.4;
      break;
    }

    case 'ironMine': {
      // 矿丘坑口木支护（偏左 x = -1.55 与 Lv.3 矿车轨道严格对准）+ 右翼青铜冶炼炉（与鼓风皮囊/坩埚零碰撞）
      kit.box(M.vaultStone ?? M.stone, w * 0.78, 2.8, d * 0.46, 0, plinthH + 1.4, -d * 0.22);
      kit.box(M.dark, 1.75, 2.0, 0.65, -1.55, plinthH + 1.0, d * 0.02);
      kit.box(M.darkWood, 2.15, 0.22, 0.26, -1.55, plinthH + 2.05, d * 0.06);
      kit.box(M.darkWood, 0.22, 2.1, 0.26, -2.52, plinthH + 1.05, d * 0.06);
      kit.box(M.darkWood, 0.22, 2.1, 0.26, -0.58, plinthH + 1.05, d * 0.06);
      // 右翼冶炼炉烟囱（Lv.1 单炉 / Lv.2+ 前后双联高炉，全部置于 x = +2.35，彻底腾空中央作业区）
      for (let f = 0; f < Math.min(2, lv); f++) {
        const fx = 2.35;
        const fz = 1.15 + f * 1.55;
        kit.cylinder(M.sootStone ?? M.stone, 0.52, 0.76, 3.4 + lv * 0.4, fx, plinthH + 1.7 + lv * 0.2, fz, 10);
        kit.box(M.emberGlow ?? M.accent, 0.42, 0.42, 0.48, fx - 0.64, plinthH + 0.55, fz);
        emitters.push({ lx: fx, ly: plinthH + 3.6 + lv * 0.4, lz: fz, kind: 'smoke', rate: 2.2, radius: 0.35 });
      }
      topY = plinthH + 3.8 + lv * 0.4;
      break;
    }

    case 'workshop':
    case 'bakery': {
      // 主工坊退至后半区（z = -d*0.19），前院腾出宽敞明亮的陶轮/铁砧/面包铲操作区，零穿模！
      const h = 2.8 + (lv - 1) * 0.75;
      kit.box(plaster, w * 0.62, h, d * 0.54, -w * 0.14, plinthH + h * 0.5, -d * 0.19);
      addGableRoof(kit, tile, plaster, w * 0.7, d * 0.62, plinthH + h, 1.05, -w * 0.14, -d * 0.19);
      // 标志性圆顶陶窑 / 烤面包砖炉（置于右后方，火口朝 +Z 面向操作区）
      const kilnH = 2.4 + lv * 0.35;
      const kilnZ = -d * 0.12;
      kit.cylinder(b.type === 'bakery' ? M.terracotta : ashlar, 0.88, 1.22, kilnH * 0.65, w * 0.28, plinthH + kilnH * 0.32, kilnZ, 12);
      kit.cylinder(M.terracotta, 0.3, 0.88, kilnH * 0.55, w * 0.28, plinthH + kilnH * 0.85, kilnZ, 10);
      kit.box(M.emberGlow ?? M.accent, 0.55, 0.45, 0.25, w * 0.28, plinthH + 0.48, kilnZ + 1.06);
      kit.box(M.windowLit, 0.8, 0.7, 0.12, -w * 0.14, plinthH + 1.4, d * 0.09);
      kit.light('window', -w * 0.14, plinthH + 1.4, d * 0.15, { nx: 0, nz: 1 });
      emitters.push({ lx: w * 0.28, ly: plinthH + kilnH * 1.18, lz: kilnZ, kind: 'smoke', rate: 1.8, radius: 0.28 });
      topY = plinthH + h + 1.2;
      break;
    }

    case 'granary': {
      // 防潮架空石墩 + 通风木栅墙 + 陡坡赤陶仓顶 + 门口粮袋（真实反映仓储功能）
      for (const px of [-w * 0.36, 0, w * 0.36]) {
        for (const pz of [-d * 0.34, d * 0.34]) {
          kit.box(M.stone, 0.68, 0.72, 0.68, px, plinthH + 0.36, pz);
        }
      }
      const h = 2.6 + (lv - 1) * 0.95;
      kit.box(M.wood, w * 0.86, 0.2, d * 0.82, 0, plinthH + 0.78, 0);
      kit.box(lv >= 2 ? ashlar : M.wood, w * 0.82, h, d * 0.78, 0, plinthH + 0.88 + h * 0.5, 0);
      addGableRoof(kit, tile, M.wood, w * 0.94, d * 0.9, plinthH + 0.88 + h, 1.35, 0, 0);
      if (lv >= 2) {
        // 右侧檐下外挑吊粮木梁（露出墙面外侧，与动态吊袋绳索严格对齐不悬空）
        kit.box(M.darkWood, 0.22, 0.22, 1.45, 1.05, plinthH + 0.88 + h - 0.18, d * 0.46);
      }
      // 堆放粮袋（靠左摆放，避开右侧吊粮区）
      const foodAmt = b.storage?.food ?? 0;
      const sacks = Math.min(6, 2 + Math.floor(foodAmt / 40));
      for (let i = 0; i < sacks; i++) {
        kit.cylinder(M.awning, 0.28, 0.34, 0.62, -w * 0.28 + (i % 3) * 0.62, plinthH + 0.32 + Math.floor(i / 3) * 0.52, d * 0.44, 8);
      }
      topY = plinthH + 0.88 + h + 1.45;
      break;
    }

    case 'warehouse': {
      // 实体综合仓库：宽敞货棚 + 门口按实际 storage 堆放木料、石料、陶罐与铜锭！
      const h = 2.75 + (lv - 1) * 1.05;
      kit.box(lv >= 2 ? ashlar : plaster, w * 0.88, h, d * 0.78, 0, plinthH + h * 0.5, -0.2);
      kit.box(M.dark, 2.2, 2.15, 0.16, 0, plinthH + 1.08, d * 0.39 - 0.2);
      addGableRoof(kit, b.condition === 'damaged' ? (M.reed ?? tile) : tile, plaster, w * 0.96, d * 0.88, plinthH + h, 1.2, 0, -0.2);
      if (lv >= 2) {
        // 挑檐吊货梁
        kit.box(M.darkWood, 0.24, 0.24, 1.5, 0, plinthH + h + 0.4, d * 0.44);
      }
      // 按实体库存可视化堆货（粮食/木材/石料/铜铁一目了然）
      const st = b.storage ?? {};
      if ((st.timber ?? 0) > 0 || lv >= 1) kit.box(M.wood, 1.35, 0.72, 0.85, -w * 0.3, plinthH + 0.36, d * 0.42);
      if ((st.stone ?? 0) > 0) kit.box(M.marble, 1.05, 0.68, 0.85, w * 0.3, plinthH + 0.34, d * 0.42);
      if ((st.food ?? 0) > 0) kit.cylinder(M.terracotta, 0.26, 0.32, 0.82, w * 0.14, plinthH + 0.41, d * 0.44, 8);
      if ((st.metal ?? 0) > 0) kit.box(M.bronze, 0.75, 0.42, 0.55, -w * 0.14, plinthH + 0.21, d * 0.45);
      kit.light('lantern', 0, plinthH + 2.35, d * 0.44);
      topY = plinthH + h + 1.35;
      break;
    }

    // —— 3. 军事与治安（Military）——
    case 'barracks':
    case 'armory':
    case 'guardPost': {
      const h = (b.type === 'guardPost' ? 3.8 : 3.2) + (lv - 1) * 1.1;
      kit.box(M.vaultStone ?? ashlar, w * 0.86, h, d * 0.82, 0, plinthH + h * 0.5, 0);
      kit.box(M.stone, w * 0.92, 0.36, d * 0.88, 0, plinthH + h + 0.18, 0);
      for (let mx = -w * 0.36; mx <= w * 0.36 + 0.05; mx += 1.35) {
        kit.box(M.stone, 0.68, 0.56, 0.38, mx, plinthH + h + 0.62, d * 0.42);
        kit.box(M.stone, 0.68, 0.56, 0.38, mx, plinthH + h + 0.62, -d * 0.42);
      }
      // 青铜圆盾阵徽 + 军旗
      kit.cylinder(M.bronze, 0.52, 0.52, 0.1, 0, plinthH + h * 0.62, d * 0.42, 12, Math.PI * 0.5);
      kit.cylinder(M.wood, 0.06, 0.08, 2.8, w * 0.34, plinthH + h + 1.6, d * 0.3, 6);
      kit.box(M.accent, 1.05, 0.62, 0.06, w * 0.34 + 0.52, plinthH + h + 2.55, d * 0.3);
      kit.box(M.darkWood, 1.55, 2.2, 0.16, 0, plinthH + 1.1, d * 0.42);
      if (b.type === 'armory') {
        kit.cylinder(M.sootStone ?? M.stone, 0.45, 0.68, 2.4, -w * 0.28, plinthH + h + 1.2, -d * 0.2, 8);
        emitters.push({ lx: -w * 0.28, ly: plinthH + h + 2.5, lz: -d * 0.2, kind: 'smoke', rate: 2.0, radius: 0.3 });
      }
      kit.light('lantern', 0, plinthH + 2.5, d * 0.48);
      topY = plinthH + h + 2.6;
      break;
    }

    case 'archeryRange': {
      // 射箭场：遮阳靶棚 + 3 面草编靶心靶牌
      kit.box(M.soil, w * 0.9, 0.1, d * 0.9, 0, plinthH + 0.05, 0);
      kit.box(M.wood, w * 0.84, 0.18, 2.4, 0, plinthH + 2.6, d * 0.3);
      for (const px of [-w * 0.38, 0, w * 0.38]) {
        kit.cylinder(M.darkWood, 0.12, 0.14, 2.6, px, plinthH + 1.3, d * 0.3, 6);
      }
      for (const tx of [-2.2, 0, 2.2]) {
        kit.cylinder(M.wheat, 0.58, 0.58, 0.22, tx, plinthH + 1.15, -d * 0.34, 12, Math.PI * 0.5);
        kit.cylinder(M.accent, 0.24, 0.24, 0.25, tx, plinthH + 1.15, -d * 0.33, 10, Math.PI * 0.5);
        kit.box(M.darkWood, 0.12, 1.1, 0.12, tx, plinthH + 0.55, -d * 0.38);
      }
      topY = plinthH + 3.0;
      break;
    }

    case 'shipyard': {
      // 海军船坞：双滑道龙骨木架 + 建造中的战舰船肋 + 大型门式木吊车
      kit.box(ashlar, w * 0.94, 0.45, d * 0.42, 0, plinthH + 0.22, -d * 0.25);
      // 船坞帆库
      kit.box(plaster, w * 0.42, 2.9 + (lv - 1) * 0.7, d * 0.34, -w * 0.24, plinthH + 1.65 + (lv - 1) * 0.35, -d * 0.26);
      addGableRoof(kit, tile, plaster, w * 0.48, d * 0.42, plinthH + 3.1 + (lv - 1) * 0.7, 1.0, -w * 0.24, -d * 0.26);
      // 倾斜下水滑道 + 在建三列桨船体骨架
      kit.box(M.darkWood, 2.4, 0.24, d * 0.68, w * 0.16, 0.1, d * 0.14, 0, 0.12, 0);
      kit.box(M.wood, 1.7, 0.95, 4.6, w * 0.16, 0.78, d * 0.12, 0, 0.12, 0);
      kit.box(M.bronze, 0.45, 0.38, 1.1, w * 0.16, 0.65, d * 0.44); // 青铜撞角
      // 船坞大吊车
      kit.cylinder(M.darkWood, 0.16, 0.2, 5.2, w * 0.42, 2.6, 0, 6);
      kit.box(M.wood, 3.6, 0.2, 0.2, w * 0.22, 4.8, 0, 0, 0, 0.22);
      topY = 5.4;
      break;
    }

    case 'prison': {
      // 城邦监牢：高石围墙 + 铁栅拘留院 + 守卫室
      kit.box(M.vaultStone ?? ashlar, w * 0.9, 2.8, 0.42, 0, plinthH + 1.4, -d * 0.42);
      kit.box(M.vaultStone ?? ashlar, 0.42, 2.8, d * 0.86, -w * 0.43, plinthH + 1.4, 0);
      kit.box(M.vaultStone ?? ashlar, 0.42, 2.8, d * 0.86, w * 0.43, plinthH + 1.4, 0);
      // 前排清晰垂直铁栅栏
      kit.box(M.dark, w * 0.88, 0.16, 0.16, 0, plinthH + 2.7, d * 0.42);
      for (let bx = -w * 0.38; bx <= w * 0.38 + 0.05; bx += 0.52) {
        kit.cylinder(M.dark, 0.055, 0.055, 2.7, bx, plinthH + 1.35, d * 0.42, 6);
      }
      kit.box(ashlar, w * 0.42, 3.1, d * 0.34, -w * 0.22, plinthH + 1.55, -d * 0.24);
      kit.box(tile, w * 0.48, 0.35, d * 0.4, -w * 0.22, plinthH + 3.25, -d * 0.24);
      topY = plinthH + 3.6;
      break;
    }

    // —— 4. 娱乐民生（Entertainment）——
    case 'tavern': {
      const h = 2.8 + (lv - 1) * 1.1;
      kit.box(plaster, w * 0.78, h, d * 0.62, 0, plinthH + h * 0.5, -d * 0.12);
      addGableRoof(kit, tile, plaster, w * 0.88, d * 0.72, plinthH + h, 1.15, 0, -d * 0.12);
      // 招牌葡萄藤凉棚与露天酒桌
      kit.box(M.wood, w * 0.74, 0.12, 2.1, 0, plinthH + 2.35, d * 0.32);
      kit.box(M.ivy, w * 0.72, 0.26, 1.95, 0, plinthH + 2.52, d * 0.32);
      for (const px of [-w * 0.34, w * 0.34]) kit.cylinder(M.wood, 0.1, 0.12, 2.35, px, plinthH + 1.18, d * 0.44, 6);
      kit.cylinder(M.terracotta, 0.32, 0.38, 0.85, -w * 0.26, plinthH + 0.42, d * 0.34, 8);
      kit.box(M.wood, 1.1, 0.68, 0.75, w * 0.14, plinthH + 0.34, d * 0.34);
      kit.box(M.windowLit, 1.1, 0.8, 0.12, 0, plinthH + 1.45, d * 0.19);
      kit.light('lantern', 0, plinthH + 2.2, d * 0.46, { power: 1.25, radius: 9 });
      topY = plinthH + h + 1.3;
      break;
    }

    case 'theater': {
      // 古希腊半圆形阶梯露天剧场（一眼辨认！）
      const tiers = 3 + lv;
      const baseR = Math.min(w, d) * 0.46;
      kit.cylinder(M.marble, baseR * 0.44, baseR * 0.46, 0.22, 0, plinthH + 0.11, d * 0.15, 18);
      for (let t = 0; t < tiers; t++) {
        const rad = baseR * (0.52 + t * 0.12);
        const y = plinthH + (t + 1) * 0.52;
        const segs = 9;
        for (let s = 0; s < segs; s++) {
          const a = Math.PI + ((s + 0.5) / segs) * Math.PI;
          const sx = Math.cos(a) * rad;
          const sz = Math.sin(a) * rad + d * 0.15;
          kit.box(t % 2 === 0 ? M.marble : ashlar, (rad * Math.PI) / segs + 0.18, 0.56, 0.78, sx, y * 0.5 + 0.2, sz, -a + Math.PI * 0.5);
        }
      }
      // 舞台背景柱廊 Skene
      kit.box(M.marble, w * 0.68, 2.2 + lv * 0.45, 0.85, 0, plinthH + 1.1 + lv * 0.22, d * 0.36);
      addColumnRow(kit, M.marble, 4, w * 0.58, plinthH, 2.1 + lv * 0.45, d * 0.28, 0.16);
      topY = plinthH + tiers * 0.55 + 1.2;
      break;
    }

    case 'bathhouse': {
      // 罗马/希腊拱顶公共浴场 + 蔚蓝碧水大浴池
      kit.box(ashlar, w * 0.9, 2.8 + lv * 0.4, d * 0.34, 0, plinthH + 1.4 + lv * 0.2, -d * 0.28);
      kit.cylinder(M.marble, w * 0.18, w * 0.28, 1.3 + lv * 0.25, 0, plinthH + 3.4 + lv * 0.4, -d * 0.28, 14);
      // 露天碧水浴池
      kit.box(M.marble, w * 0.72, 0.52, d * 0.46, 0, plinthH + 0.26, d * 0.16);
      kit.box(M.poolWater ?? M.water, w * 0.62, 0.42, d * 0.36, 0, plinthH + 0.35, d * 0.16);
      addColumnRow(kit, M.marble, 4, w * 0.74, plinthH, 2.6, d * 0.42, 0.17);
      emitters.push({ lx: 0, ly: plinthH + 0.8, lz: d * 0.16, kind: 'dust', rate: 1.5, radius: 1.4 });
      topY = plinthH + 4.4 + lv * 0.5;
      break;
    }

    case 'gymnasium': {
      // 角力场沙池 + 四周柱廊
      kit.box(M.wheat, w * 0.66, 0.14, d * 0.62, 0, plinthH + 0.08, 0);
      addColumnRow(kit, M.marble, 5, w * 0.84, plinthH, 2.8 + (lv - 1) * 0.4, -d * 0.4, 0.18);
      addColumnRow(kit, M.marble, 5, w * 0.84, plinthH, 2.8 + (lv - 1) * 0.4, d * 0.4, 0.18);
      kit.box(M.marble, w * 0.92, 0.38, 1.1, 0, plinthH + 3.0 + (lv - 1) * 0.4, -d * 0.4);
      kit.box(tile, w * 0.96, 0.26, 1.35, 0, plinthH + 3.3 + (lv - 1) * 0.4, -d * 0.4);
      kit.cylinder(M.bronzePatina ?? M.bronze, 0.28, 0.34, 1.4, 0, plinthH + 0.9, -d * 0.24, 8);
      topY = plinthH + 3.8 + (lv - 1) * 0.4;
      break;
    }

    // —— 5. 地标政务（Landmark）——
    case 'agora': {
      // 完整修复后的市政广场（东西双柱廊 + 中心大理石双层喷泉 + 城邦律法石碑；彻底无辩论台/讲台！）
      const pad = Math.max(w, d);
      const colH = 3.5 + (lv - 1) * 0.55;
      for (const side of [-1, 1]) {
        const sx = side * pad * 0.42;
        for (let i = -2; i <= 2; i++) {
          kit.cylinder(M.marble, 0.24, 0.28, colH, sx, plinthH + colH * 0.5, i * 2.4, 12);
        }
        kit.box(M.marble, 1.35, 0.42, pad * 0.86, sx, plinthH + colH + 0.21, 0);
        kit.box(tile, 1.75, 0.3, pad * 0.9, sx, plinthH + colH + 0.56, 0);
      }
      // 中心大理石喷泉池
      kit.cylinder(M.marble, 1.85, 2.05, 0.82, 0, plinthH + 0.41, 0, 18);
      kit.cylinder(M.poolWater ?? M.water, 1.58, 1.58, 0.65, 0, plinthH + 0.52, 0, 16);
      kit.cylinder(M.marble, 0.45, 0.62, 1.45, 0, plinthH + 1.0, 0, 12);
      kit.cylinder(M.bronzePatina ?? M.bronze, 0.85, 0.35, 0.24, 0, plinthH + 1.72, 0, 12);
      kit.light('lantern', 0, plinthH + 2.4, 0, { power: 1.5, radius: 13 });
      topY = plinthH + colH + 1.0;
      break;
    }

    case 'acropolisTemple': {
      // 雅典娜帕特农级围柱式多立克神庙（三层大理石台基 + 四周列柱 + 三角山花 + 金铜檐饰）
      kit.box(M.marble, w * 0.96, 0.32, d * 0.96, 0, plinthH + 0.16, 0);
      kit.box(M.marble, w * 0.9, 0.32, d * 0.9, 0, plinthH + 0.48, 0);
      const base = plinthH + 0.64;
      const colH = 4.2 + (lv - 1) * 0.85;
      const nx = 4 + lv;
      const nz = 5 + lv;
      addColumnRow(kit, M.marble, nx, w * 0.78, base, colH, d * 0.4, 0.24);
      addColumnRow(kit, M.marble, nx, w * 0.78, base, colH, -d * 0.4, 0.24);
      for (let iz = 1; iz < nz - 1; iz++) {
        const z = -d * 0.4 + (iz / (nz - 1)) * d * 0.8;
        kit.cylinder(M.marble, 0.21, 0.24, colH, -w * 0.39, base + colH * 0.5, z, 10);
        kit.cylinder(M.marble, 0.21, 0.24, colH, w * 0.39, base + colH * 0.5, z, 10);
      }
      // 内殿 Cellas + 暖金神龛光
      kit.box(M.marble, w * 0.54, colH * 0.92, d * 0.56, 0, base + colH * 0.46, 0);
      kit.box(M.gold, 1.35, 2.4, 0.22, 0, base + 1.2, d * 0.29);
      // 檐部与三角山花
      kit.box(M.marble, w * 0.88, 0.62, d * 0.88, 0, base + colH + 0.31, 0);
      addGableRoof(kit, tile, M.marble, w * 0.92, d * 0.92, base + colH + 0.62, 1.85 + (lv - 1) * 0.25, 0, 0);
      kit.cylinder(M.gold, 0.24, 0.32, 0.85, 0, base + colH + 2.8 + (lv - 1) * 0.25, d * 0.44, 8);
      kit.light('lantern', 0, base + 2.6, d * 0.42, { power: 1.8, radius: 14 });
      topY = base + colH + 3.2;
      break;
    }

    case 'councilHall': {
      // 议政厅（Bouleuterion）：宏伟门廊 + 双青铜三足鼎 + 穹顶议事殿
      const h = 3.8 + (lv - 1) * 0.8;
      kit.box(M.marble, w * 0.86, h, d * 0.72, 0, plinthH + h * 0.5, -d * 0.08);
      addColumnRow(kit, M.marble, 6, w * 0.76, plinthH, h, d * 0.36, 0.22);
      kit.box(M.marble, w * 0.9, 0.52, d * 0.86, 0, plinthH + h + 0.26, 0);
      addGableRoof(kit, tile, M.marble, w * 0.92, d * 0.86, plinthH + h + 0.52, 1.5, 0, 0);
      if (lv >= 2) {
        kit.cylinder(M.bronzePatina ?? M.gold, 1.6, 2.3, 1.25, 0, plinthH + h + 2.1, -0.3, 14);
      }
      // 门前双青铜三足鼎
      for (const tx of [-w * 0.32, w * 0.32]) {
        kit.cylinder(M.bronze, 0.38, 0.26, 1.15, tx, plinthH + 0.58, d * 0.44, 10);
        kit.box(M.emberGlow ?? M.gold, 0.42, 0.24, 0.42, tx, plinthH + 1.22, d * 0.44);
      }
      kit.light('lantern', 0, plinthH + 2.8, d * 0.44, { power: 1.6, radius: 12 });
      topY = plinthH + h + 2.6;
      break;
    }

    case 'tradePort': {
      // 远洋商港：巨石防波栈桥 + 海关大理石屋 + 吊货巨臂 + 彩色商摊棚
      kit.box(ashlar, w * 0.96, 0.55, d * 0.46, 0, plinthH + 0.28, -d * 0.24);
      kit.box(M.stone, w * 0.92, 0.48, d * 0.54, 0, 0.05, d * 0.24);
      kit.box(plaster, w * 0.44, 3.1 + (lv - 1) * 0.7, d * 0.36, -w * 0.22, plinthH + 1.7 + (lv - 1) * 0.35, -d * 0.24);
      addGableRoof(kit, tile, plaster, w * 0.5, d * 0.44, plinthH + 3.25 + (lv - 1) * 0.7, 1.1, -w * 0.22, -d * 0.24);
      // 港湾大吊臂与彩棚
      kit.cylinder(M.darkWood, 0.18, 0.22, 4.8, w * 0.28, 2.4, d * 0.12, 6);
      kit.box(M.wood, 3.4, 0.2, 0.2, w * 0.14, 4.5, d * 0.26, 0.4, 0, 0.25);
      kit.box(M.accent, 2.2, 0.14, 1.8, w * 0.24, plinthH + 2.2, -d * 0.22);
      kit.light('lantern', w * 0.28, 3.6, d * 0.38, { power: 1.5, radius: 13 });
      topY = 5.2;
      break;
    }

    case 'lighthouse': {
      // 亚历山大法洛斯式阶梯八角海港灯塔（Lv.1=9m, Lv.2=12m, Lv.3=15m）
      const t1 = 3.8 + lv * 0.8;
      const t2 = 2.8 + lv * 0.8;
      kit.box(ashlar, w * 0.78, t1, d * 0.78, 0, plinthH + t1 * 0.5, 0);
      kit.cylinder(M.marble, 1.65, 2.05, t2, 0, plinthH + t1 + t2 * 0.5, 0, 8);
      const lanY = plinthH + t1 + t2;
      kit.cylinder(M.marble, 1.9, 1.75, 0.42, 0, lanY + 0.21, 0, 8);
      // 敞开式八柱灯室与明亮火炬
      for (let i = 0; i < 6; i++) {
        const a = (i / 6) * Math.PI * 2;
        kit.cylinder(M.marble, 0.14, 0.16, 2.1, Math.cos(a) * 1.25, lanY + 1.45, Math.sin(a) * 1.25, 8);
      }
      kit.cylinder(M.emberGlow ?? M.gold, 0.72, 0.55, 1.45, 0, lanY + 1.25, 0, 10);
      kit.cylinder(M.bronzePatina ?? M.bronze, 0.15, 1.75, 1.35, 0, lanY + 3.15, 0, 8);
      kit.light('lantern', 0, lanY + 1.5, 0, { power: 2.5, radius: 18 });
      emitters.push({ lx: 0, ly: lanY + 1.8, lz: 0, kind: 'fire', rate: 2.8, radius: 0.45 });
      topY = lanY + 3.9;
      break;
    }

    case 'library': {
      // 大图书馆：经典环形圆殿（Tholos）+ 大理石列柱 + 穹顶与猫头鹰金徽
      const rad = Math.min(w, d) * 0.42;
      const h = 3.8 + (lv - 1) * 0.75;
      kit.cylinder(M.marble, rad * 1.06, rad * 1.12, 0.48, 0, plinthH + 0.24, 0, 20);
      kit.cylinder(M.marble, rad * 0.78, rad * 0.8, h, 0, plinthH + 0.48 + h * 0.5, 0, 18);
      const colN = 10 + lv * 2;
      for (let i = 0; i < colN; i++) {
        const a = (i / colN) * Math.PI * 2;
        kit.cylinder(M.marble, 0.18, 0.22, h, Math.cos(a) * rad * 0.96, plinthH + 0.48 + h * 0.5, Math.sin(a) * rad * 0.96, 8);
      }
      kit.cylinder(tile, rad * 0.18, rad * 1.08, 1.85 + (lv - 1) * 0.3, 0, plinthH + 0.48 + h + 0.95, 0, 18);
      kit.cylinder(M.gold, 0.28, 0.22, 0.75, 0, plinthH + 0.48 + h + 2.25 + (lv - 1) * 0.3, 0, 8);
      kit.light('lantern', 0, plinthH + 2.4, rad, { power: 1.5, radius: 12 });
      topY = plinthH + h + 3.0;
      break;
    }

    default: {
      const h = 3.0 + (lv - 1) * 1.0;
      kit.box(plaster, w * 0.84, h, d * 0.82, 0, plinthH + h * 0.5, 0);
      addGableRoof(kit, tile, plaster, w * 0.94, d * 0.9, plinthH + h, 1.15, 0, 0);
      topY = plinthH + h + 1.3;
      break;
    }
  }

  return topY;
}

/** 统一 V2 建筑构建入口（全面支持 28 类建筑 × Lv.1–3 × 6 种完整状态 + 实时粒子发射点）。 */
export function buildCatalogBuilding(b, M) {
  const cond = b.condition ?? 'standing';
  if (cond === 'ruin') return buildRuinOrBurned(b, M, false);
  if (cond === 'burned') return buildRuinOrBurned(b, M, true);

  const g = new THREE.Group();
  g.name = `bld:${b.id}`;
  const kit = new Kit();
  const w = b.width ?? 6;
  const d = b.depth ?? 6;
  const emitters = [];

  if (cond === 'construction') {
    const prog = Math.max(0.1, Math.min(0.95, b.progress ?? 0.35));
    const fullH = (b.category === 'landmark' ? 4.8 : 3.4) + (Math.max(1, b.targetLevel ?? 1) - 1) * 0.9;
    const curH = Math.max(0.65, fullH * prog);
    kit.box(M.pave, w * 0.98, 0.28, d * 0.98, 0, 0.14, 0);
    kit.box(M.ashlar ?? M.plaster, w * 0.82, curH, d * 0.8, 0, 0.28 + curH * 0.5, 0);
    addScaffolding(kit, M, w, d, curH, fullH, prog > 0.3);
    // 工地真实送达备料堆（木材+石料）
    kit.box(M.wood, 1.5, 0.45, 0.72, w * 0.3, 0.46, d * 0.46);
    kit.box(M.marble, 1.1, 0.55, 0.9, -w * 0.3, 0.5, d * 0.44);
    emitters.push({ lx: 0, ly: curH * 0.6, lz: 0, kind: 'dust', rate: 2.2, radius: w * 0.32 });
    const built = kit.build(g);
    built.userData.pickKind = 'building';
    built.userData.building = b;
    built.userData.height = fullH + 1.0;
    built.userData.emitters = emitters;
    return built;
  }

  // standing | upgrading | damaged
  const topY = buildStandingGeometry(kit, b, M, emitters);

  if (cond === 'upgrading') {
    addScaffolding(kit, M, w + 0.4, d + 0.4, topY * 0.72, topY + 1.2, true);
    emitters.push({ lx: 0, ly: topY * 0.7, lz: 0, kind: 'dust', rate: 2.5, radius: w * 0.35 });
  } else if (cond === 'damaged') {
    addDamageOverlay(kit, M, w, d, topY * 0.7, hashSeed(b.id));
  }

  if (b.onFire) {
    // 失火燃烧态：烈焰 + 浓烟粒子爆发
    kit.box(M.emberGlow ?? M.accent, w * 0.36, 0.65, d * 0.36, 0, topY * 0.72, 0);
    emitters.push({ lx: 0, ly: topY * 0.75, lz: 0, kind: 'fire', rate: 8.5, radius: w * 0.28 });
    emitters.push({ lx: 0, ly: topY * 0.95, lz: 0, kind: 'smoke', rate: 6.0, radius: w * 0.34 });
  }

  const built = kit.build(g);
  const plinthH = 0.28 + (Math.max(1, Math.min(3, b.level ?? 1)) - 1) * 0.08;
  const industry = buildIndustryAnimation(b, M, plinthH);
  if (industry) {
    built.add(industry.group);
    built.userData.industryGroup = industry.group;
    built.userData.stepIndustry = industry.step;
  }
  built.userData.pickKind = 'building';
  built.userData.building = b;
  built.userData.height = topY + 0.4;
  built.userData.emitters = emitters;
  return built;
}
