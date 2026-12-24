// Phase 3 统一实例化 GPU 粒子池（单 InstancedMesh 零额外绘制调用爆发）：
// 支持 5 类实时环境与战斗特效：fire（明火）、smoke（黑烟/炊烟）、dust（施工扬尘）、waterSplash（灭火/海浪水花）、splinter（碎木石屑）。
import * as THREE from '../../vendor/three.bundle.mjs';

const MAX_PARTICLES = 320;

const KIND_STYLE = Object.freeze({
  fire: { color: 0xff741c, size: 0.42, life: 0.85, vy: 1.85, spread: 0.55, grow: -0.45 },
  smoke: { color: 0x3b3734, size: 0.62, life: 2.35, vy: 1.35, spread: 0.48, grow: 0.95 },
  dust: { color: 0xcab896, size: 0.46, life: 1.35, vy: 0.72, spread: 0.95, grow: 0.75 },
  waterSplash: { color: 0x8be2ec, size: 0.32, life: 0.68, vy: 2.35, spread: 1.4, grow: -0.3 },
  splinter: { color: 0x8a6440, size: 0.24, life: 0.75, vy: 2.8, spread: 2.1, grow: -0.2 },
});

export function createParticleSystem(scene) {
  const geom = new THREE.DodecahedronGeometry(0.5, 0);
  const mat = new THREE.MeshBasicMaterial({
    color: 0xffffff,
    transparent: true,
    opacity: 0.78,
    depthWrite: false,
  });

  const mesh = new THREE.InstancedMesh(geom, mat, MAX_PARTICLES);
  mesh.name = 'polis-particles-v2';
  mesh.frustumCulled = false;
  mesh.instanceMatrix.setUsage(THREE.DynamicDrawUsage);

  const particles = Array.from({ length: MAX_PARTICLES }, () => ({
    active: false,
    kind: 'smoke',
    x: 0,
    y: -999,
    z: 0,
    vx: 0,
    vy: 0,
    vz: 0,
    age: 0,
    life: 1,
    baseSize: 0.4,
    grow: 0,
    rot: 0,
    color: new THREE.Color(0xffffff),
  }));

  let cursor = 0;
  let emitters = []; // [{ x, y, z, kind, rate, radius }]
  const tmpMat = new THREE.Matrix4();
  const tmpPos = new THREE.Vector3();
  const tmpQuat = new THREE.Quaternion();
  const tmpEuler = new THREE.Euler();
  const tmpScale = new THREE.Vector3();
  const zeroMat = new THREE.Matrix4().makeScale(0, 0, 0);

  for (let i = 0; i < MAX_PARTICLES; i++) {
    mesh.setMatrixAt(i, zeroMat);
    mesh.setColorAt(i, new THREE.Color(0xffffff));
  }
  mesh.instanceMatrix.needsUpdate = true;
  if (mesh.instanceColor) mesh.instanceColor.needsUpdate = true;
  scene.add(mesh);

  function spawn(kind, x, y, z, radius = 0.6) {
    const st = KIND_STYLE[kind] ?? KIND_STYLE.smoke;
    const p = particles[cursor];
    cursor = (cursor + 1) % MAX_PARTICLES;
    p.active = true;
    p.kind = kind;
    const ang = Math.random() * Math.PI * 2;
    const rad = Math.random() * radius;
    p.x = x + Math.cos(ang) * rad;
    p.y = y + Math.random() * 0.25;
    p.z = z + Math.sin(ang) * rad;
    p.vx = (Math.random() - 0.5) * st.spread;
    p.vy = st.vy * (0.78 + Math.random() * 0.45);
    p.vz = (Math.random() - 0.5) * st.spread;
    p.age = 0;
    p.life = st.life * (0.75 + Math.random() * 0.5);
    p.baseSize = st.size * (0.75 + Math.random() * 0.5);
    p.grow = st.grow;
    p.rot = Math.random() * Math.PI * 2;
    p.color.setHex(st.color);
    if (kind === 'fire' && Math.random() < 0.35) p.color.setHex(0xffc940);
    mesh.setColorAt(cursor === 0 ? MAX_PARTICLES - 1 : cursor - 1, p.color);
  }

  function burst(kind, x, y, z, count = 8, radius = 0.8) {
    for (let i = 0; i < count; i++) spawn(kind, x, y, z, radius);
  }

  function setEmitters(list = []) {
    emitters = list.map((e) => ({ ...e, accum: Math.random() * 0.4 }));
  }

  function step(dtSec) {
    const dt = Math.min(0.08, Math.max(0.001, dtSec));

    for (const em of emitters) {
      em.accum += dt * (em.rate ?? 3.5);
      while (em.accum >= 1.0) {
        em.accum -= 1.0;
        spawn(em.kind, em.x, em.y, em.z, em.radius ?? 0.8);
      }
    }

    let colorDirty = false;
    let activeCount = 0;
    for (let i = 0; i < MAX_PARTICLES; i++) {
      const p = particles[i];
      if (!p.active) continue;
      p.age += dt;
      if (p.age >= p.life) {
        p.active = false;
        mesh.setMatrixAt(i, zeroMat);
        continue;
      }
      activeCount++;
      const t = p.age / p.life;
      if (p.kind === 'waterSplash' || p.kind === 'splinter') {
        p.vy -= 5.8 * dt; // 重力抛物线
      } else if (p.kind === 'smoke') {
        p.vx += 0.35 * dt; // 轻海风飘散
      }
      p.x += p.vx * dt;
      p.y += p.vy * dt;
      p.z += p.vz * dt;
      p.rot += dt * 1.4;

      const fade = t < 0.15 ? t / 0.15 : 1 - (t - 0.15) / 0.85;
      const sc = Math.max(0.02, p.baseSize * (1 + p.grow * t) * Math.max(0.15, fade));
      tmpPos.set(p.x, p.y, p.z);
      tmpEuler.set(p.rot * 0.7, p.rot, 0);
      tmpQuat.setFromEuler(tmpEuler);
      tmpScale.set(sc, sc, sc);
      tmpMat.compose(tmpPos, tmpQuat, tmpScale);
      mesh.setMatrixAt(i, tmpMat);
      colorDirty = true;
    }

    mesh.instanceMatrix.needsUpdate = true;
    if (colorDirty && mesh.instanceColor) mesh.instanceColor.needsUpdate = true;
    return activeCount;
  }

  function dispose() {
    scene.remove(mesh);
    geom.dispose();
    mat.dispose();
  }

  return {
    mesh,
    spawn,
    burst,
    setEmitters,
    step,
    dispose,
  };
}
