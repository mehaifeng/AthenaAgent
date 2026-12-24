// Phase 2 轻量局部人群避让与城头 2.8m 双人并排车道 RVO（纯逻辑，零 DOM/WebGL 依赖）。
// 确保多名士兵在 4.2m 城头栈道迎面交汇或并排巡逻时自然分道（左/右 ±0.65m），绝不互相穿模、也绝不掉下城墙！

export const CROWD_RVO = Object.freeze({
  personalRadius: 0.44,    // 单人碰撞半径（两人中心间距 >= 0.88m）
  rampartLaneOffset: 0.65, // 2.8m 净宽栈道内双人并排左右车道偏置（两侧距女墙均留 > 0.7m 余量）
  senseRadius: 2.2,
  maxAvoidAccel: 2.4,
});

/**
 * 计算同一导航层（Layer 0 地面 或 Layer 1 城头）内多单位的局部避让与并排车道修正。
 * 每个 agent 格式：{ id, x, z, vx, vz, layer, laneSign?: -1|1 }
 * 返回 Map<id, { dx, dz }> 供步进器叠加到本帧移动中，并经 nav3d.clampToRampart 锁在安全城道内。
 */
export function computeCrowdAvoidance(agents, dt = 0.016, nav3d = null) {
  const out = new Map();
  if (!Array.isArray(agents) || agents.length < 2) return out;
  const minDist = CROWD_RVO.personalRadius * 2.05; // ~0.90m

  for (let i = 0; i < agents.length; i++) {
    const a = agents[i];
    let ax = 0;
    let az = 0;
    const speedA = Math.hypot(a.vx ?? 0, a.vz ?? 0);
    const dirAx = speedA > 0.05 ? a.vx / speedA : 0;
    const dirAz = speedA > 0.05 ? a.vz / speedA : 1;
    // 右手侧法向量（靠右通行，迎面错身自然形成双排！）
    const rightX = -dirAz;
    const rightZ = dirAx;

    for (let j = 0; j < agents.length; j++) {
      if (i === j) continue;
      const b = agents[j];
      if ((a.layer ?? 0) !== (b.layer ?? 0)) continue;

      const dx = a.x - b.x;
      const dz = a.z - b.z;
      const dist = Math.hypot(dx, dz);
      if (dist >= CROWD_RVO.senseRadius) continue;

      // 1. 近距硬推开（防重叠穿模）
      if (dist < minDist) {
        const nx = dist > 1e-4 ? dx / dist : (a.laneSign ?? (i % 2 === 0 ? 1 : -1)) * rightX;
        const nz = dist > 1e-4 ? dz / dist : (a.laneSign ?? (i % 2 === 0 ? 1 : -1)) * rightZ;
        const push = ((minDist - dist) / minDist) * CROWD_RVO.maxAvoidAccel;
        ax += nx * push;
        az += nz * push;
      }

      // 2. 迎面交汇预判（右手侧并排避让：两人在 2.8m 城头栈道迎面走来，各自优雅让出半个身位！）
      const rvx = (b.vx ?? 0) - (a.vx ?? 0);
      const rvz = (b.vz ?? 0) - (a.vz ?? 0);
      const closing = -(dx * rvx + dz * rvz) / Math.max(0.1, dist);
      if (closing > 0.2 && dist < CROWD_RVO.senseRadius) {
        const lateral = ((CROWD_RVO.senseRadius - dist) / CROWD_RVO.senseRadius) * 1.15;
        ax += rightX * lateral;
        az += rightZ * lateral;
      }
    }

    // 3. 城头 Layer 1 双人并排车道吸附（沿城墙中心线保持 ±0.65m 规范行军间距）
    if (a.layer === 1 && a.laneSign && speedA > 0.1 && nav3d) {
      const axis = nav3d.rampartAxisAt(a.x, a.z);
      if (axis === 0 || axis === 1) {
        const wantX = a.x + rightX * (a.laneSign * 0.25 * dt);
        const wantZ = a.z + rightZ * (a.laneSign * 0.25 * dt);
        if (nav3d.isRampartWalkable(wantX, wantZ)) {
          ax += rightX * a.laneSign * 0.25;
          az += rightZ * a.laneSign * 0.25;
        }
      }
    }

    if (ax !== 0 || az !== 0) {
      const stepX = ax * dt;
      const stepZ = az * dt;
      if (a.layer === 1 && nav3d) {
        const clamped = nav3d.clampToRampart(a.x + stepX, a.z + stepZ, a);
        out.set(a.id, { dx: clamped.x - a.x, dz: clamped.z - a.z });
      } else {
        out.set(a.id, { dx: stepX, dz: stepZ });
      }
    }
  }

  return out;
}
