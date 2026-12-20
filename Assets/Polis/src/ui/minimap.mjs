// Phase 7 交互式 2D 战略小地图 + 地图多视角切换条（严格零 innerHTML，纯 Canvas + createElement）。
// 支持点击与拖拽直达全岛任意坐标、实时显示镜头视口框、城墙缺口、自然资源、物流与战舰动态。
import { TERRAIN_V2, shoreZAt, isFertileSoil } from '../world/terrain-v2.mjs';
import { MAP_LENSES, LENS_META } from './map-lens.mjs';

export const MINIMAP_BOUNDS = Object.freeze({
  minX: TERRAIN_V2.WORLD_MIN_X,
  maxX: TERRAIN_V2.WORLD_MAX_X,
  minZ: TERRAIN_V2.WORLD_LAND_MIN_Z,
  maxZ: TERRAIN_V2.WORLD_SEA_MAX_Z,
});

/** 将世界坐标 (wx, wz) 线性映射到小地图画布像素坐标 (px, py)。 */
export function worldToMinimap(wx, wz, size = 196) {
  const u = (wx - MINIMAP_BOUNDS.minX) / (MINIMAP_BOUNDS.maxX - MINIMAP_BOUNDS.minX);
  const v = (wz - MINIMAP_BOUNDS.minZ) / (MINIMAP_BOUNDS.maxZ - MINIMAP_BOUNDS.minZ);
  return {
    px: Math.max(0, Math.min(size, u * size)),
    py: Math.max(0, Math.min(size, v * size)),
  };
}

/** 将小地图画布像素坐标 (px, py) 反映射回世界坐标 (wx, wz)。 */
export function minimapToWorld(px, py, size = 196) {
  const u = Math.max(0, Math.min(1, px / Math.max(1, size)));
  const v = Math.max(0, Math.min(1, py / Math.max(1, size)));
  return {
    wx: MINIMAP_BOUNDS.minX + u * (MINIMAP_BOUNDS.maxX - MINIMAP_BOUNDS.minX),
    wz: MINIMAP_BOUNDS.minZ + v * (MINIMAP_BOUNDS.maxZ - MINIMAP_BOUNDS.minZ),
  };
}

function el(doc, tag, cls = null, text = null) {
  const n = doc.createElement(tag);
  if (cls) n.className = cls;
  if (text != null) n.textContent = String(text);
  return n;
}

export function createMinimap({ containerEl, onSelectLens, onFocusPoint, onToggleOverview }) {
  const doc = containerEl.ownerDocument;
  const SIZE = 196;

  const wrap = el(doc, 'div', 'v2-minimap-wrap');
  const head = el(doc, 'div', 'v2-minimap-head');
  const lensBtns = new Map();

  for (const lens of MAP_LENSES) {
    const meta = LENS_META[lens];
    const b = el(doc, 'button', lens === 'normal' ? 'v2-lens-btn active' : 'v2-lens-btn', meta.label);
    b.type = 'button';
    b.title = `${meta.title}（快捷键 ${meta.shortcut}）`;
    b.dataset.lens = lens;
    b.addEventListener('click', () => onSelectLens?.(lens));
    lensBtns.set(lens, b);
    head.appendChild(b);
  }

  const overviewBtn = el(doc, 'button', 'v2-lens-btn v2-overview-btn', '全览');
  overviewBtn.type = 'button';
  overviewBtn.title = '切换全景战略俯瞰视角（快捷键 M）';
  overviewBtn.addEventListener('click', () => onToggleOverview?.());
  head.appendChild(overviewBtn);

  const canvas = doc.createElement('canvas');
  canvas.className = 'v2-minimap-canvas';
  canvas.width = SIZE;
  canvas.height = SIZE;
  const ctx = canvas.getContext('2d');

  // 视角图例条（仅非实景视角时显现）
  const legendEl = el(doc, 'div', 'v2-lens-legend');
  legendEl.hidden = true;

  wrap.append(legendEl, head, canvas);
  containerEl.appendChild(wrap);

  let activeLens = 'normal';
  let overviewActive = false;
  let dragging = false;

  // 预渲染静态地形底图（陆地 + 卫城 + 爱琴海港湾），每帧只需 blit 后叠加实时动态元素
  const baseCanvas = doc.createElement('canvas');
  baseCanvas.width = SIZE;
  baseCanvas.height = SIZE;
  const baseCtx = baseCanvas.getContext('2d');

  function bakeBaseTerrain(emphasizeFertile) {
    if (!baseCtx) return;
    baseCtx.fillStyle = '#8b7d60';
    baseCtx.fillRect(0, 0, SIZE, SIZE);

    // 卫城高地浅石色
    const acTL = worldToMinimap(-28, -94, SIZE);
    const acBR = worldToMinimap(28, -64, SIZE);
    baseCtx.fillStyle = '#aba08a';
    baseCtx.fillRect(acTL.px, acTL.py, acBR.px - acTL.px, acBR.py - acTL.py);

    // 肥沃冲积平原（资源视角高亮绿，常规视角柔和橄榄绿）
    baseCtx.fillStyle = emphasizeFertile ? 'rgba(69, 185, 107, 0.56)' : 'rgba(116, 146, 88, 0.24)';
    const step = 4;
    for (let px = 0; px < SIZE; px += step) {
      for (let py = 0; py < SIZE; py += step) {
        const { wx, wz } = minimapToWorld(px + 2, py + 2, SIZE);
        if (isFertileSoil(wx, wz)) baseCtx.fillRect(px, py, step, step);
      }
    }

    // 爱琴海港湾水体
    baseCtx.beginPath();
    const firstShore = worldToMinimap(MINIMAP_BOUNDS.minX, shoreZAt(MINIMAP_BOUNDS.minX), SIZE);
    baseCtx.moveTo(0, firstShore.py);
    for (let px = 0; px <= SIZE; px += 4) {
      const { wx } = minimapToWorld(px, 0, SIZE);
      const pt = worldToMinimap(wx, shoreZAt(wx), SIZE);
      baseCtx.lineTo(px, pt.py);
    }
    baseCtx.lineTo(SIZE, SIZE);
    baseCtx.lineTo(0, SIZE);
    baseCtx.closePath();
    const grad = baseCtx.createLinearGradient(0, firstShore.py, 0, SIZE);
    grad.addColorStop(0, '#3e92a8');
    grad.addColorStop(0.35, '#256c8f');
    grad.addColorStop(1, '#184b6b');
    baseCtx.fillStyle = grad;
    baseCtx.fill();

    // 海岸浅滩白线
    baseCtx.beginPath();
    baseCtx.moveTo(0, firstShore.py);
    for (let px = 0; px <= SIZE; px += 4) {
      const { wx } = minimapToWorld(px, 0, SIZE);
      const pt = worldToMinimap(wx, shoreZAt(wx), SIZE);
      baseCtx.lineTo(px, pt.py);
    }
    baseCtx.strokeStyle = 'rgba(235, 224, 198, 0.65)';
    baseCtx.lineWidth = 1.4;
    baseCtx.stroke();
  }
  bakeBaseTerrain(false);

  function jumpFromEvent(e) {
    const rect = canvas.getBoundingClientRect();
    const px = ((e.clientX - rect.left) / Math.max(1, rect.width)) * SIZE;
    const py = ((e.clientY - rect.top) / Math.max(1, rect.height)) * SIZE;
    const { wx, wz } = minimapToWorld(px, py, SIZE);
    onFocusPoint?.(wx, wz);
  }

  canvas.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    dragging = true;
    canvas.setPointerCapture?.(e.pointerId);
    jumpFromEvent(e);
  });
  canvas.addEventListener('pointermove', (e) => {
    if (!dragging) return;
    jumpFromEvent(e);
  });
  canvas.addEventListener('pointerup', () => { dragging = false; });
  canvas.addEventListener('pointercancel', () => { dragging = false; });

  function setActiveLens(lens) {
    activeLens = MAP_LENSES.includes(lens) ? lens : 'normal';
    for (const [k, btn] of lensBtns.entries()) {
      btn.classList.toggle('active', k === activeLens);
    }
    bakeBaseTerrain(activeLens === 'resource');

    legendEl.replaceChildren();
    const meta = LENS_META[activeLens];
    if (!meta || meta.legend.length === 0) {
      legendEl.hidden = true;
    } else {
      legendEl.hidden = false;
      legendEl.appendChild(el(doc, 'div', 'v2-legend-title', meta.title));
      for (const item of meta.legend) {
        const row = el(doc, 'div', 'v2-legend-row');
        const dot = el(doc, 'span', 'v2-legend-dot');
        dot.style.background = item.color;
        row.append(dot, el(doc, 'span', 'v2-legend-text', item.text));
        legendEl.appendChild(row);
      }
    }
  }

  function setOverviewActive(active) {
    overviewActive = !!active;
    overviewBtn.classList.toggle('active', overviewActive);
  }

  function render(worldDoc, cameraState = null, nowMs = 0) {
    if (!ctx || !worldDoc?.mapV2) return;
    const map = worldDoc.mapV2;
    ctx.drawImage(baseCanvas, 0, 0);

    // 1. 洪水积水洼地
    for (const p of map.floodPuddles ?? []) {
      if ((Number(p.waterLevel) || 0) <= 0.05) continue;
      const pt = worldToMinimap(p.x, p.z, SIZE);
      const rx = Math.max(2.5, ((p.rx ?? 6) / 240) * SIZE);
      const rz = Math.max(2.0, ((p.rz ?? 5) / 240) * SIZE);
      ctx.fillStyle = activeLens === 'resource' ? 'rgba(56, 189, 248, 0.82)' : 'rgba(62, 138, 158, 0.72)';
      ctx.beginPath();
      ctx.ellipse(pt.px, pt.py, rx, rz, 0, 0, Math.PI * 2);
      ctx.fill();
    }

    // 2. 自然资源节点（资源视角加亮放大）
    for (const n of map.resourceNodes ?? []) {
      const pt = worldToMinimap(n.x, n.z, SIZE);
      const kind = String(n.kind ?? '').toLowerCase();
      const col = kind === 'forest' ? '#228b4d' : kind === 'stonedeposit' ? '#95a5b8' : kind === 'metalvein' ? '#d98c36' : '#32c5e6';
      const r = activeLens === 'resource' ? 4.4 : 2.6;
      ctx.fillStyle = col;
      ctx.beginPath();
      ctx.arc(pt.px, pt.py, r, 0, Math.PI * 2);
      ctx.fill();
      if (activeLens === 'resource') {
        ctx.strokeStyle = 'rgba(255,255,255,0.72)';
        ctx.lineWidth = 0.8;
        ctx.stroke();
      }
    }

    // 3. 动态铺设道路与被毁路面
    for (const rd of map.roads ?? []) {
      const wx = rd.gx * TERRAIN_V2.ROAD_TILE_SIZE;
      const wz = rd.gz * TERRAIN_V2.ROAD_TILE_SIZE;
      const pt = worldToMinimap(wx, wz, SIZE);
      ctx.fillStyle = rd.condition === 'wrecked' ? '#7a2e24' : rd.kind === 'stone' ? '#ded4be' : '#b79e79';
      ctx.fillRect(pt.px - 1, pt.py - 1, 2.2, 2.2);
    }

    // 4. 城墙环（完好灰白 / 藤蔓橄榄灰 / 豁口闪烁亮红）
    const pulse = 0.55 + 0.45 * Math.sin(nowMs * 0.006);
    for (const w of map.walls ?? []) {
      const pt = worldToMinimap(w.x, w.z, SIZE);
      const lenPx = Math.max(3, ((w.length ?? 8) / 240) * SIZE);
      const thickPx = 2.6;
      const horiz = (Math.abs(w.rotationDeg ?? 0) % 180) < 45;
      if (w.condition === 'breached') {
        ctx.fillStyle = `rgba(255, 72, 72, ${0.5 + 0.5 * pulse})`;
      } else if (w.condition === 'overgrown') {
        ctx.fillStyle = '#7d8a6b';
      } else {
        ctx.fillStyle = '#ddd6c8';
      }
      ctx.fillRect(
        pt.px - (horiz ? lenPx * 0.5 : thickPx * 0.5),
        pt.py - (horiz ? thickPx * 0.5 : lenPx * 0.5),
        horiz ? lenPx : thickPx,
        horiz ? thickPx : lenPx,
      );
    }

    // 5. 建筑群（按当前视角着色）
    const buildings = map.buildings ?? [];
    const stores = buildings.filter((b) => (b.type === 'warehouse' || b.type === 'granary') && b.condition !== 'ruin');

    if (activeLens === 'economy') {
      // 经济视角：画产区 → 仓库连线
      ctx.strokeStyle = 'rgba(241, 196, 15, 0.72)';
      ctx.lineWidth = 1.1;
      for (const b of buildings) {
        if (b.condition !== 'standing' || b.category !== 'resource' || b.type === 'warehouse' || b.type === 'granary') continue;
        if (!stores.length) continue;
        const near = stores.reduce((best, s) => (Math.hypot(s.x - b.x, s.z - b.z) < Math.hypot(best.x - b.x, best.z - b.z) ? s : best), stores[0]);
        const p1 = worldToMinimap(b.x, b.z, SIZE);
        const p2 = worldToMinimap(near.x, near.z, SIZE);
        ctx.beginPath();
        ctx.moveTo(p1.px, p1.py);
        ctx.lineTo(p2.px, p2.py);
        ctx.stroke();
      }
    }

    for (const b of buildings) {
      const pt = worldToMinimap(b.x, b.z, SIZE);
      const bw = Math.max(3.5, ((b.width ?? 6) / 240) * SIZE);
      const bd = Math.max(3.5, ((b.depth ?? 6) / 240) * SIZE);

      let col = '#cfc5b4';
      if (b.onFire) {
        col = '#ff3b30';
      } else if (b.condition === 'burned') {
        col = '#2a2220';
      } else if (b.condition === 'ruin') {
        col = '#6d655b';
      } else if (activeLens === 'economy') {
        const cap = Number(b.storageCap) || 0;
        const used = Object.entries(b.storage ?? {}).reduce((a, [k, v]) => (String(k).toLowerCase() === 'silver' ? a : a + (Number(v) || 0)), 0);
        col = cap > 0 && used >= cap * 0.92 ? '#e74c3c' : b.condition === 'construction' ? '#f39c12' : '#2ecc71';
      } else if (activeLens === 'politics') {
        if (b.type === 'guardPost' || b.type === 'barracks' || b.type === 'prison') col = '#2e86de';
        else if (b.category === 'entertainment' || b.category === 'landmark') col = '#27ae60';
        else col = (worldDoc.resources?.morale ?? 58) >= 55 ? '#66cc88' : '#e67e22';
      } else {
        col = b.category === 'housing' ? '#f0c27b'
          : b.category === 'resource' ? '#81b868'
          : b.category === 'military' ? '#c95c48'
          : b.category === 'entertainment' ? '#b876d1'
          : '#f4d35e';
      }
      ctx.fillStyle = col;
      ctx.fillRect(pt.px - bw * 0.5, pt.py - bd * 0.5, bw, bd);
    }

    // 6. 海战舰队与陆地围城标点
    for (const ship of worldDoc.fleet ?? []) {
      const pt = worldToMinimap(ship.x, ship.z, SIZE);
      ctx.fillStyle = ship.side === 'polis' ? '#6be0ff' : '#ff5252';
      ctx.beginPath();
      ctx.arc(pt.px, pt.py, 3.2, 0, Math.PI * 2);
      ctx.fill();
    }
    if (worldDoc.activeSiege && !worldDoc.activeSiege.resolved) {
      const pt = worldToMinimap(worldDoc.activeSiege.entryX ?? 0, worldDoc.activeSiege.entryZ ?? -52, SIZE);
      ctx.strokeStyle = `rgba(255, 58, 58, ${0.5 + 0.5 * pulse})`;
      ctx.lineWidth = 2;
      ctx.beginPath();
      ctx.arc(pt.px, pt.py, 7 + pulse * 3, 0, Math.PI * 2);
      ctx.stroke();
    }

    // 7. 活体市民与镜头当前视口框
    ctx.fillStyle = '#fff5d6';
    for (const c of map.livingCitizens ?? []) {
      const pt = worldToMinimap(c.x ?? -16, c.z ?? -10, SIZE);
      ctx.fillRect(pt.px - 0.9, pt.py - 0.9, 1.8, 1.8);
    }

    if (cameraState) {
      const pt = worldToMinimap(cameraState.targetX ?? 0, cameraState.targetZ ?? 0, SIZE);
      const zoom = Math.max(0.2, Number(cameraState.zoom) || 0.72);
      const halfW = Math.min(SIZE * 0.48, (36 / zoom) * (SIZE / 240));
      const halfH = Math.min(SIZE * 0.42, (24 / zoom) * (SIZE / 240));
      ctx.strokeStyle = 'rgba(255, 250, 236, 0.92)';
      ctx.lineWidth = 1.5;
      ctx.strokeRect(pt.px - halfW, pt.py - halfH, halfW * 2, halfH * 2);
    }
  }

  return {
    root: wrap,
    canvas,
    setActiveLens,
    setOverviewActive,
    render,
  };
}
