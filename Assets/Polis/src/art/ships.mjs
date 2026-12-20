// Phase 6 古希腊三列桨战舰（Trireme）、海盗黑帆战船（Pirate Galley）与两栖登陆船 3D 程序化模型（含动态划桨与燃烧火帆）。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit } from './kit.mjs';

/** 构建一艘古希腊三列桨战舰或海盗战船（船头朝 +Z，内置左右可动画划桨组）。 */
export function buildWarshipMesh(ship, M) {
  const g = new THREE.Group();
  g.name = `ship:${ship.id}`;
  const isPolis = ship.side === 'polis';
  const isTransport = ship.kind === 'transport';
  const len = isTransport ? 8.5 : isPolis ? 11.2 : 10.2;
  const beam = isTransport ? 3.2 : 2.65;

  const hullMat = isPolis ? M.wood : M.darkWood;
  const trimMat = isPolis ? M.playerCloth : M.accent;
  const sailMat = isPolis ? (M.sailCloth ?? M.cloth) : (M.pirateSail ?? M.dark);
  const ramMat = isPolis ? M.bronze : M.sootStone ?? M.dark;

  const kit = new Kit();

  // 1. 船体主龙骨、弧形两舷与甲板
  kit.box(hullMat, beam, 1.05, len * 0.72, 0, 0.35, 0);
  // 尖削船艏与船艉翘首（Aphlaston）
  kit.box(hullMat, beam * 0.68, 0.95, len * 0.24, 0, 0.42, len * 0.42);
  kit.box(hullMat, beam * 0.62, 0.95, len * 0.22, 0, 0.55, -len * 0.42);
  kit.box(trimMat, beam + 0.12, 0.24, len * 0.74, 0, 0.85, 0);
  kit.box(M.wood, beam * 0.84, 0.14, len * 0.72, 0, 0.92, 0);
  // 船艉高翘尾饰
  kit.box(trimMat, 0.42, 1.7, 0.85, 0, 1.55, -len * 0.5, 0, -0.35, 0);

  // 2. 标志性青铜撞角（Embolon，船头水线处锋利突刺）
  if (!isTransport) {
    kit.box(ramMat, 0.56, 0.42, 2.2, 0, 0.18, len * 0.54);
    kit.box(ramMat, 0.26, 0.24, 1.05, 0, 0.18, len * 0.66);
    // 船头辟邪大眼饰（古希腊战舰经典特征）
    kit.cylinder(M.marble, 0.22, 0.22, 0.1, -beam * 0.36, 0.68, len * 0.42, 8, 0, Math.PI * 0.5);
    kit.cylinder(M.marble, 0.22, 0.22, 0.1, beam * 0.36, 0.68, len * 0.42, 8, 0, Math.PI * 0.5);
  }

  // 3. 桅杆、横桁与鼓风大方帆（己方白帆蓝红饰带；海盗黑帆骷髅红标）
  const mastH = isTransport ? 5.2 : 6.4;
  kit.cylinder(M.darkWood, 0.12, 0.16, mastH, 0, mastH * 0.5 + 0.8, 0.4, 8);
  kit.cylinder(M.wood, 0.08, 0.08, beam * 2.15, 0, mastH * 0.78 + 0.8, 0.6, 6, 0, Math.PI * 0.5);
  // 鼓风微弧帆面（3 段拼接形成饱满迎风感）
  const sailW = beam * 1.95;
  const sailH = mastH * 0.55;
  kit.box(sailMat, sailW, sailH * 0.42, 0.12, 0, mastH * 0.64 + 0.6, 0.82, 0, 0.16, 0);
  kit.box(sailMat, sailW, sailH * 0.42, 0.12, 0, mastH * 0.42 + 0.6, 0.92, 0, -0.14, 0);
  // 战舰帆徽条
  kit.box(isPolis ? M.playerCloth : M.accent, sailW * 0.86, 0.45, 0.16, 0, mastH * 0.55 + 0.6, 0.96);
  // 桅顶飘扬战旗
  kit.box(isPolis ? M.playerCloth : M.accent, 0.08, 0.55, 1.35, 0, mastH + 0.7, -0.3);

  // 4. 甲板两舷青铜盾牌阵列（三列桨战舰最具辨识度的剪影！）
  const shieldCount = isTransport ? 3 : 5;
  for (let i = 0; i < shieldCount; i++) {
    const sz = -len * 0.28 + (i / Math.max(1, shieldCount - 1)) * len * 0.56;
    kit.cylinder(isPolis ? M.bronze : M.sootStone ?? M.dark, 0.36, 0.36, 0.08, -beam * 0.52, 1.25, sz, 10, 0, Math.PI * 0.5);
    kit.cylinder(isPolis ? M.bronze : M.sootStone ?? M.dark, 0.36, 0.36, 0.08, beam * 0.52, 1.25, sz, 10, 0, Math.PI * 0.5);
  }
  // 船头作战火盆（用于点燃火箭）
  kit.cylinder(M.bronze, 0.28, 0.2, 0.55, 0, 1.22, len * 0.32, 8);
  if (ship.onFire || ship.state === 'engaging' || ship.state === 'ramming') {
    kit.box(M.emberGlow ?? M.accent, 0.45, 0.45, 0.45, 0, 1.65, len * 0.32);
  }

  const hullGroup = kit.build(g);

  // 5. 动态双排划桨组（每侧 6 支桨，每帧随海浪与划水周期摆动！）
  const oarLeft = new THREE.Group();
  const oarRight = new THREE.Group();
  const oarGeo = new THREE.BoxGeometry(2.6, 0.08, 0.14);
  const oarMat = M.wood;
  const oarPairs = isTransport ? 4 : 6;
  for (let i = 0; i < oarPairs; i++) {
    const oz = -len * 0.28 + (i / Math.max(1, oarPairs - 1)) * len * 0.56;
    const ml = new THREE.Mesh(oarGeo, oarMat);
    ml.position.set(-beam * 0.5 - 1.1, 0.52, oz);
    ml.rotation.z = 0.28;
    oarLeft.add(ml);

    const mr = new THREE.Mesh(oarGeo, oarMat);
    mr.position.set(beam * 0.5 + 1.1, 0.52, oz);
    mr.rotation.z = -0.28;
    oarRight.add(mr);
  }
  hullGroup.add(oarLeft, oarRight);

  hullGroup.userData.pickKind = 'warship';
  hullGroup.userData.warship = ship;
  hullGroup.userData.oarLeft = oarLeft;
  hullGroup.userData.oarRight = oarRight;
  hullGroup.userData.stepOars = (nowMs, speed = 1.0) => {
    const ph = nowMs * 0.0045 * speed;
    const sweep = Math.sin(ph) * 0.32;
    const dip = Math.cos(ph) * 0.18;
    oarLeft.rotation.y = sweep;
    oarLeft.rotation.z = dip;
    oarRight.rotation.y = -sweep;
    oarRight.rotation.z = -dip;
  };
  return hullGroup;
}
