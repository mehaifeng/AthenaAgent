// Phase 6 陆地攻城器械资产：带轮木棚攻城锤（Battering Ram）与城头扭力弩炮（Ballista）。
import * as THREE from '../../vendor/three.bundle.mjs';
import { Kit } from './kit.mjs';

/** 构建带木护顶棚与四只辐条木轮的重型攻城锤（朝 +Z 方向冲撞，内部锤木支持前后往复撞击动画）。 */
export function buildBatteringRamMesh(M) {
  const g = new THREE.Group();
  g.name = 'siege-ram';
  const kit = new Kit();

  // 底盘与四只包铜大木轮
  kit.box(M.darkWood, 2.2, 0.28, 4.4, 0, 0.65, 0);
  for (const wx of [-1.25, 1.25]) {
    for (const wz of [-1.45, 1.45]) {
      kit.cylinder(M.wood, 0.62, 0.62, 0.24, wx, 0.62, wz, 12, 0, Math.PI * 0.5);
      kit.cylinder(M.bronze, 0.2, 0.2, 0.28, wx, 0.62, wz, 8, 0, Math.PI * 0.5);
    }
  }
  // 倾斜厚木防箭护棚（双坡 A 形覆盖，防城头箭雨）
  kit.box(M.darkWood, 0.18, 1.85, 4.3, -1.1, 1.65, 0);
  kit.box(M.darkWood, 0.18, 1.85, 4.3, 1.1, 1.65, 0);
  kit.box(M.wood, 1.65, 0.16, 4.6, -0.68, 2.85, 0, 0, 0, 0.52);
  kit.box(M.wood, 1.65, 0.16, 4.6, 0.68, 2.85, 0, 0, 0, -0.52);
  kit.box(M.leather ?? M.hide, 2.4, 0.12, 4.4, 0, 3.12, 0);

  const built = kit.build(g);

  // 独立悬吊冲撞大原木 + 青铜公羊撞头（支持每帧往复猛撞城墙！）
  const beamKit = new Kit();
  beamKit.cylinder(M.bark ?? M.darkWood, 0.26, 0.28, 5.2, 0, 1.45, 0.4, 10, Math.PI * 0.5);
  beamKit.box(M.bronze, 0.68, 0.62, 0.95, 0, 1.45, 3.1);
  const ramBeam = beamKit.build();
  built.add(ramBeam);

  built.userData.ramBeam = ramBeam;
  built.userData.stepRam = (nowMs) => {
    ramBeam.position.z = Math.sin(nowMs * 0.0045) * 0.65;
  };
  return built;
}
