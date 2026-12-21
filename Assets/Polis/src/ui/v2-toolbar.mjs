// V2 底部自由建造、铺路、拆除/排水工具栏 + 镜头切换 + 3D 实体点选详情卡（严格零 innerHTML）。
// 全链路明示所需资源与当前物理仓库余量（城墙修补/升级、新建建筑卡片与跟随横幅、建筑修缮/扩建/拆墟回收、洪灾排水、造舰）。

const CATEGORIES = Object.freeze([
  { id: 'housing', label: '住宅' },
  { id: 'resource', label: '资源与仓储' },
  { id: 'military', label: '军事城防' },
  { id: 'entertainment', label: '娱乐' },
  { id: 'landmark', label: '地标' },
]);

const CONDITION_ZH = Object.freeze({
  ruin: '灾后废墟',
  construction: '施工中',
  standing: '正常运转',
  upgrading: '扩建升级中',
  damaged: '受损待修',
  burned: '火焚焦骸',
});

const RESOURCE_ZH = Object.freeze({
  food: '粮食',
  timber: '木材',
  stone: '石料',
  metal: '铜铁',
  crafts: '工艺品',
  silver: '银币',
});

const WALL_NAME_ZH = Object.freeze({
  wall_gate: '古城门楼',
  wallgate: '古城门楼',
  watch_tower: '城墙箭塔',
  watchtower: '城墙箭塔',
  wall_stair: '登城石马道',
  wallstair: '登城石马道',
  wall_segment: '古城墙段',
  wallsegment: '古城墙段',
});

function el(doc, tag, cls = null, text = null) {
  const n = doc.createElement(tag);
  if (cls) n.className = cls;
  if (text != null) n.textContent = String(text);
  return n;
}

/** 计算城墙修缮成本（优先使用 C# 下发的 repairCost，独立预览回退与 PolisWallTopology.RepairCostFor 1:1 对齐）。 */
export function computeWallRepairCost(w) {
  if (w?.repairCost && Object.keys(w.repairCost).length > 0) return w.repairCost;
  const lenFactor = Math.max(1.0, (Number(w?.length) || 12) / 12.0);
  if (w?.condition === 'breached') {
    return {
      stone: Math.max(12, Math.round(10 * lenFactor)),
      timber: Math.max(6, Math.round(5 * lenFactor)),
    };
  }
  if (w?.condition === 'overgrown') {
    return {
      stone: Math.max(4, Math.round(4 * lenFactor)),
      timber: Math.max(2, Math.round(2 * lenFactor)),
    };
  }
  return {
    stone: Math.max(6, Math.round(6 * lenFactor)),
    timber: Math.max(3, Math.round(3 * lenFactor)),
  };
}

/** 计算城墙升级成本（与 PolisWallTopology.UpgradeCostFor 1:1 对齐）。 */
export function computeWallUpgradeCost(w) {
  if (w?.upgradeCost && Object.keys(w.upgradeCost).length > 0) return w.upgradeCost;
  const nextLv = Math.max(2, Math.min(3, (Number(w?.level) || 1) + 1));
  const lenFactor = Math.max(1.0, (Number(w?.length) || 12) / 12.0);
  const mult = nextLv === 2 ? 1.0 : 1.75;
  const cost = {
    stone: Math.max(10, Math.round(12 * lenFactor * mult)),
    timber: Math.max(6, Math.round(6 * lenFactor * mult)),
  };
  const wt = String(w?.type ?? '').toLowerCase();
  if (wt === 'watch_tower' || wt === 'watchtower' || wt === 'wall_gate' || wt === 'wallgate' || nextLv >= 3) {
    cost.metal = nextLv >= 3 ? 6 : 3;
  }
  return cost;
}

function computeBuildingRepairCost(b, catalogV2) {
  if (b?.repairCost && Object.keys(b.repairCost).length > 0) return b.repairCost;
  const spec = catalogV2.find((s) => s.type === b?.type);
  const mult = (b?.condition === 'ruin' || b?.condition === 'burned') ? 0.6 : 0.3;
  const out = {};
  if ((spec?.cost?.timber ?? 0) > 0) out.timber = Math.max(3, Math.round(spec.cost.timber * mult));
  if ((spec?.cost?.stone ?? 0) > 0) out.stone = Math.max(3, Math.round(spec.cost.stone * mult));
  if ((spec?.cost?.metal ?? 0) > 0) out.metal = Math.max(1, Math.round(spec.cost.metal * mult));
  if (Object.keys(out).length === 0) out.timber = 6;
  return out;
}

function computeBuildingUpgradeCost(b, catalogV2) {
  if (b?.upgradeCost && Object.keys(b.upgradeCost).length > 0) return b.upgradeCost;
  const spec = catalogV2.find((s) => s.type === b?.type);
  const curLv = Math.max(1, Math.min(2, Number(b?.level) || 1));
  const mult = curLv * 0.9;
  const out = {};
  if ((spec?.cost?.silver ?? 0) > 0) out.silver = Math.max(10, Math.round(spec.cost.silver * mult));
  if ((spec?.cost?.timber ?? 0) > 0) out.timber = Math.max(4, Math.round(spec.cost.timber * mult));
  if ((spec?.cost?.stone ?? 0) > 0) out.stone = Math.max(4, Math.round(spec.cost.stone * mult));
  if ((spec?.cost?.metal ?? 0) > 0 || curLv >= 2) {
    const m = Math.max((spec?.cost?.metal ?? 0) > 0 ? 4 : 0, Math.round(((spec?.cost?.metal ?? 0) + (curLv >= 2 ? 6 : 0)) * mult));
    if (m > 0) out.metal = m;
  }
  return out;
}

function computeRuinSalvage(b, catalogV2) {
  if (b?.salvageYield && Object.keys(b.salvageYield).length > 0) return b.salvageYield;
  const spec = catalogV2.find((s) => s.type === b?.type);
  const out = {};
  if ((spec?.cost?.timber ?? 0) > 0) out.timber = Math.max(6, Math.round(spec.cost.timber * 0.45));
  if ((spec?.cost?.stone ?? 0) > 0) out.stone = Math.max(6, Math.round(spec.cost.stone * 0.45));
  if ((spec?.cost?.metal ?? 0) > 0) out.metal = Math.max(2, Math.round(spec.cost.metal * 0.35));
  if (Object.keys(out).length === 0) { out.timber = 8; out.stone = 8; }
  return out;
}

function formatCompactCost(cost, politicalCost = 0) {
  const parts = [];
  for (const [k, v] of Object.entries(cost ?? {})) {
    const n = Math.round(Number(v) || 0);
    if (n > 0) parts.push(`${RESOURCE_ZH[k.toLowerCase()] ?? k}${n}`);
  }
  if (politicalCost > 0) parts.push(`政治${politicalCost}`);
  return parts.join(' · ') || '免费';
}

export function createV2Toolbar({ containerEl, send, getGame, onChatCitizen = null }) {
  const doc = containerEl.ownerDocument;
  let catalogV2 = [];
  let activeCategory = null; // null | category id
  let activeTool = 'select';
  let activeSpec = null;
  let cameraMode = 'strategy';
  let selectedHit = null;

  const root = el(doc, 'div', 'v2-toolbar-root');
  const statusBanner = el(doc, 'div', 'v2-tool-banner');
  statusBanner.hidden = true;

  const paletteWrap = el(doc, 'div', 'v2-build-palette');
  paletteWrap.hidden = true;

  const dock = el(doc, 'div', 'v2-dock');

  const camBtn = el(doc, 'button', 'v2-dock-btn v2-cam-btn', '战略镜头 [Tab]');
  camBtn.type = 'button';
  camBtn.addEventListener('click', () => getGame()?.toggleCameraMode?.());

  const catBtns = new Map();
  const catWrap = el(doc, 'div', 'v2-dock-group');
  for (const cat of CATEGORIES) {
    const b = el(doc, 'button', 'v2-dock-btn', cat.label);
    b.type = 'button';
    b.addEventListener('click', () => {
      activeCategory = activeCategory === cat.id ? null : cat.id;
      renderPalette();
      updateButtonStates();
    });
    catWrap.appendChild(b);
    catBtns.set(cat.id, b);
  }

  const toolsWrap = el(doc, 'div', 'v2-dock-group');
  const toolSpecs = [
    { id: 'road-dirt', label: '夯土路' },
    { id: 'road-stone', label: '石板路' },
    { id: 'road-remove', label: '铲路' },
    { id: 'demolish', label: '拆墟' },
    { id: 'drain', label: '排水' },
  ];
  const toolBtns = new Map();
  for (const t of toolSpecs) {
    const b = el(doc, 'button', 'v2-dock-btn', t.label);
    b.type = 'button';
    b.addEventListener('click', () => {
      activeCategory = null;
      paletteWrap.hidden = true;
      const next = activeTool === t.id ? 'select' : t.id;
      getGame()?.placement?.setTool(next, null);
    });
    toolsWrap.appendChild(b);
    toolBtns.set(t.id, b);
  }

  dock.append(camBtn, catWrap, toolsWrap);

  // 实体点选浮卡（右侧轻量上下文卡）
  const inspector = el(doc, 'div', 'v2-inspector');
  inspector.hidden = true;

  root.append(statusBanner, paletteWrap, dock);
  containerEl.append(root, inspector);

  function getStockAndPp() {
    const g = getGame?.();
    const stock = g?.worldDoc?.mapV2?.warehouseStock ?? {};
    const pp = Number(g?.worldDoc?.politicalPower ?? 0);
    return { stock, pp };
  }

  function checkAffordable(cost, politicalCost = 0) {
    const { stock, pp } = getStockAndPp();
    const missing = [];
    if (politicalCost > pp) missing.push(`政治点数缺 ${politicalCost - pp}`);
    for (const [k, v] of Object.entries(cost ?? {})) {
      const need = Math.round(Number(v) || 0);
      if (need <= 0) continue;
      const have = Math.round(Number(stock[k.toLowerCase()] ?? 0));
      if (have < need) missing.push(`${RESOURCE_ZH[k.toLowerCase()] ?? k}缺 ${need - have}`);
    }
    return { ok: missing.length === 0, missing, stock, pp };
  }

  /** 构建清晰标明「所需资源 / 仓库现有」的可视化消耗块（足够显示绿色，不足标红）。 */
  function buildCostBlock(label, cost, politicalCost = 0) {
    const { stock, pp } = getStockAndPp();
    const box = el(doc, 'div', 'v2-cost-box');
    box.appendChild(el(doc, 'div', 'v2-cost-label', label));
    const chips = el(doc, 'div', 'v2-cost-chips');
    let any = false;
    if (politicalCost > 0) {
      any = true;
      const enough = pp >= politicalCost;
      chips.appendChild(el(doc, 'span', `v2-cost-chip ${enough ? 'ok' : 'lack'}`, `政治 ${politicalCost}（现有 ${Math.round(pp)}）`));
    }
    for (const [k, v] of Object.entries(cost ?? {})) {
      const need = Math.round(Number(v) || 0);
      if (need <= 0) continue;
      any = true;
      const key = k.toLowerCase();
      const have = Math.round(Number(stock[key] ?? 0));
      const enough = have >= need;
      chips.appendChild(el(doc, 'span', `v2-cost-chip ${enough ? 'ok' : 'lack'}`, `${RESOURCE_ZH[key] ?? key} ${need}（现有 ${have}）`));
    }
    if (!any) chips.appendChild(el(doc, 'span', 'v2-cost-chip ok', '免费'));
    box.appendChild(chips);
    return box;
  }

  function setCatalog(list) {
    catalogV2 = Array.isArray(list) ? list : [];
    if (activeCategory) renderPalette();
  }

  function renderPalette() {
    paletteWrap.replaceChildren();
    if (!activeCategory) {
      paletteWrap.hidden = true;
      return;
    }
    const items = catalogV2.filter((s) => s.category === activeCategory && !s.isFortification);
    if (items.length === 0) {
      paletteWrap.hidden = true;
      return;
    }
    const { stock, pp } = getStockAndPp();
    for (const spec of items) {
      const afford = checkAffordable(spec.cost, spec.politicalCost ?? 0);
      const cls = [
        'v2-pal-card',
        activeSpec?.type === spec.type ? 'active' : '',
        !afford.ok ? 'unaffordable' : '',
      ].filter(Boolean).join(' ');
      const card = el(doc, 'button', cls);
      card.type = 'button';
      const head = el(doc, 'div', 'v2-pal-head');
      head.appendChild(el(doc, 'span', 'v2-pal-name', spec.name));
      if (spec.category === 'resource' || spec.category === 'military') {
        head.appendChild(el(doc, 'span', 'v2-pal-scope', '全城生效'));
      }
      card.appendChild(head);

      // 逐项资源消耗胶囊（足够绿、不足红，建造前一目了然！）
      const costRow = el(doc, 'div', 'v2-pal-cost-row');
      for (const [k, v] of Object.entries(spec.cost ?? {})) {
        const n = Math.round(Number(v) || 0);
        if (n <= 0) continue;
        const key = k.toLowerCase();
        const have = Math.round(Number(stock[key] ?? 0));
        costRow.appendChild(el(doc, 'span', `v2-pal-pill ${have >= n ? 'ok' : 'lack'}`, `${RESOURCE_ZH[key] ?? key} ${n}`));
      }
      if ((spec.politicalCost ?? 0) > 0) {
        costRow.appendChild(el(doc, 'span', `v2-pal-pill ${pp >= spec.politicalCost ? 'ok' : 'lack'}`, `政治 ${spec.politicalCost}`));
      }
      if (!costRow.childElementCount) costRow.appendChild(el(doc, 'span', 'v2-pal-pill ok', '免费'));
      card.appendChild(costRow);

      card.appendChild(el(doc, 'div', 'v2-pal-desc', spec.desc ?? ''));
      card.addEventListener('click', () => {
        getGame()?.placement?.setTool('build', spec);
      });
      paletteWrap.appendChild(card);
    }
    paletteWrap.hidden = false;
  }

  function updateButtonStates() {
    camBtn.textContent = cameraMode === 'avatar' ? '执政官漫步 [Tab]' : '战略镜头 [Tab]';
    camBtn.classList.toggle('active', cameraMode === 'avatar');
    for (const [cid, b] of catBtns) b.classList.toggle('active', activeCategory === cid);
    for (const [tid, b] of toolBtns) b.classList.toggle('active', activeTool === tid);
  }

  function applyToolState({ tool, spec, evalResult }) {
    activeTool = tool ?? 'select';
    activeSpec = spec ?? null;
    updateButtonStates();
    if (activeCategory) renderPalette();

    if (activeTool === 'select') {
      statusBanner.hidden = true;
      return;
    }
    statusBanner.hidden = false;
    statusBanner.classList.toggle('error', activeTool === 'build' && evalResult && !evalResult.allowed);
    if (activeTool === 'build' && spec) {
      const costText = formatCompactCost(spec.cost, spec.politicalCost ?? 0);
      const scopeHint = (spec.category === 'resource' || spec.category === 'military') ? ' · 全城生效' : '';
      const reason = evalResult?.reasonZh ?? '移动鼠标选址 · R 旋转 · 左键确认 · 右键取消';
      const bonus = evalResult?.bonuses?.length ? `（${evalResult.bonuses.join('；')}）` : '';
      statusBanner.textContent = `新建「${spec.name}」｜消耗：${costText}${scopeHint}｜${reason}${bonus}`;
    } else if (activeTool === 'road-dirt') {
      statusBanner.textContent = '铺设夯土路｜消耗：免费｜按住左键在陆地拖拽铺路 · 右键/Esc 退出';
    } else if (activeTool === 'road-stone') {
      const stoneHave = Math.round(Number(getStockAndPp().stock.stone ?? 0));
      statusBanner.textContent = `铺设石板路｜消耗：每 2 格 1 石料（现有石料 ${stoneHave}）｜按住左键拖拽铺路 · 右键/Esc 退出`;
    } else if (activeTool === 'road-remove') {
      statusBanner.textContent = '铲除道路：按住左键拖过待铲道路 · 右键/Esc 退出';
    } else if (activeTool === 'demolish') {
      statusBanner.textContent = '拆除建筑 / 清理灾后废墟：左键点击任意废墟或建筑即可拆除并回收木石 · 右键退出';
    } else if (activeTool === 'drain') {
      const { stock } = getStockAndPp();
      statusBanner.textContent = `洪灾排水｜消耗：木材 4（现有 ${Math.round(stock.timber ?? 0)}）· 石料 2（现有 ${Math.round(stock.stone ?? 0)}）｜左键点击积水潭疏通`;
    }
  }

  function applyCameraMode(mode) {
    cameraMode = mode === 'avatar' ? 'avatar' : 'strategy';
    updateButtonStates();
  }

  function dismissInspector() {
    selectedHit = null;
    inspector.hidden = true;
    inspector.replaceChildren();
    getGame()?.clearSelection?.();
  }

  function renderInspector(hit) {
    selectedHit = hit;
    inspector.replaceChildren();
    if (!hit) {
      inspector.hidden = true;
      return;
    }

    const head = el(doc, 'div', 'v2-insp-head');
    const title = el(doc, 'div', 'v2-insp-title', '');
    const closeBtn = el(doc, 'button', 'v2-insp-close', '×');
    closeBtn.type = 'button';
    closeBtn.addEventListener('click', dismissInspector);
    head.append(title, closeBtn);
    inspector.appendChild(head);

    if (hit.kind === 'building' && hit.data?.building) {
      const b = hit.data.building;
      title.textContent = `${b.name}${b.level > 0 ? ` · Lv.${b.level}` : ''}`;
      const staffTxt = (b.workerSlots ?? 0) > 0 ? ` · 在岗 ${b.assignedWorkers ?? b.workersAssigned ?? 0}/${b.workerSlots}` : '';
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `状态：${CONDITION_ZH[b.condition] ?? b.condition} · 耐久 ${Math.round(b.health ?? 100)}%${staffTxt}`));

      if (b.category === 'resource' || b.category === 'military') {
        const spec = catalogV2.find((s) => s.type === b.type);
        const lvMult = (b.level ?? 1) <= 1 ? '1.0×' : (b.level ?? 1) === 2 ? '1.8×' : '2.8×';
        const prodNote = spec?.primaryOutput
          ? ` · 产出：${RESOURCE_ZH[spec.primaryOutput] ?? spec.primaryOutput}（当前等级效率 ${lvMult}，升级继续提速）`
          : '';
        inspector.appendChild(el(doc, 'div', 'v2-insp-scope-note',
          b.category === 'resource'
            ? `作用范围：全城生效${prodNote}`
            : '作用范围：全城生效（为整座城邦提供守备与治安防卫）'));
      }

      const stockEntries = Object.entries(b.storage ?? {}).filter(([, v]) => v > 0);
      if (stockEntries.length > 0 || (b.storageCap ?? 0) > 0) {
        const text = stockEntries.length > 0
          ? `仓内实存：${stockEntries.map(([k, v]) => `${RESOURCE_ZH[k] ?? k} ${v}`).join(' · ')}`
          : '仓内实存：暂无物资';
        inspector.appendChild(el(doc, 'div', 'v2-insp-stock', b.storageCap ? `${text}（容量 ${b.storageCap}）` : text));
      }

      const actions = el(doc, 'div', 'v2-insp-actions');
      if (b.condition === 'damaged' || b.condition === 'burned' || (b.condition === 'ruin' && b.type === 'agora')) {
        const repCost = computeBuildingRepairCost(b, catalogV2);
        const afford = checkAffordable(repCost);
        inspector.appendChild(buildCostBlock(b.type === 'agora' ? '修缮重建所需资源' : '修缮恢复所需资源', repCost));
        const rep = el(doc, 'button', 'v2-insp-btn primary', `${b.type === 'agora' ? '修缮重建广场' : '修缮恢复'}（${formatCompactCost(repCost)}）`);
        rep.type = 'button';
        rep.disabled = !afford.ok;
        rep.addEventListener('click', () => { send('repair-building', { buildingId: b.id }); dismissInspector(); });
        actions.appendChild(rep);
      }
      if (b.condition === 'standing' && b.type === 'shipyard') {
        const shipCost = { timber: 36, metal: 10, silver: 45 };
        const afford = checkAffordable(shipCost);
        inspector.appendChild(buildCostBlock('打造三列桨战舰所需资源', shipCost));
        const shipBtn = el(doc, 'button', 'v2-insp-btn primary', `打造三列桨战舰（${formatCompactCost(shipCost)}）`);
        shipBtn.type = 'button';
        shipBtn.disabled = !afford.ok;
        shipBtn.addEventListener('click', () => { send('build-warship', { shipyardId: b.id }); dismissInspector(); });
        actions.appendChild(shipBtn);
      }
      if (b.condition === 'standing' && (b.level ?? 1) < (b.maxLevel ?? 3)) {
        const upCost = computeBuildingUpgradeCost(b, catalogV2);
        const afford = checkAffordable(upCost);
        inspector.appendChild(buildCostBlock(`扩建至 Lv.${(b.level ?? 1) + 1} 所需资源`, upCost));
        const up = el(doc, 'button', 'v2-insp-btn primary', `扩建至 Lv.${(b.level ?? 1) + 1}（${formatCompactCost(upCost)}）`);
        up.type = 'button';
        up.disabled = !afford.ok;
        up.addEventListener('click', () => { send('upgrade-building', { buildingId: b.id }); dismissInspector(); });
        actions.appendChild(up);
      }
      if (b.type !== 'agora') {
        if (b.condition === 'ruin' || b.condition === 'burned') {
          const salvage = computeRuinSalvage(b, catalogV2);
          inspector.appendChild(el(doc, 'div', 'v2-insp-stock', `清理废墟可回收：${formatCompactCost(salvage)}（免费清理，回收建材直接入库）`));
        }
        const dem = el(doc, 'button', 'v2-insp-btn danger', b.condition === 'ruin' || b.condition === 'burned' ? '清理废墟回收建材' : '拆除建筑');
        dem.type = 'button';
        dem.addEventListener('click', () => { send('demolish-building', { buildingId: b.id }); dismissInspector(); });
        actions.appendChild(dem);
      }
      inspector.appendChild(actions);
    } else if (hit.kind === 'flood-puddle' && hit.data?.puddle) {
      const p = hit.data.puddle;
      const drainCost = p.drainCost ?? { timber: 4, stone: 2 };
      const afford = checkAffordable(drainCost);
      title.textContent = '洪灾积水洼地';
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `残余积水深度：${Math.round((p.waterLevel ?? 1) * 100)}%`));
      inspector.appendChild(buildCostBlock('疏通暗沟排水所需资源', drainCost));
      const actions = el(doc, 'div', 'v2-insp-actions');
      const drainBtn = el(doc, 'button', 'v2-insp-btn primary', `疏通排水退水（${formatCompactCost(drainCost)}）`);
      drainBtn.type = 'button';
      drainBtn.disabled = !afford.ok;
      drainBtn.addEventListener('click', () => { send('drain-flood', { puddleId: p.id }); dismissInspector(); });
      actions.appendChild(drainBtn);
      inspector.appendChild(actions);
    } else if (hit.kind === 'resource-node' && hit.data?.resourceNode) {
      const n = hit.data.resourceNode;
      const names = { forest: '原生森林', stonedeposit: '山麓石矿脉', metalvein: '铜铁矿脉', fisheryshoal: '近海渔场' };
      title.textContent = names[String(n.kind ?? '').toLowerCase()] ?? '自然地貌资源';
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `自然风貌储量：${n.remaining} / ${n.maxCapacity}`));
    } else if (hit.kind === 'citizen' && hit.data?.citizen) {
      const c = hit.data.citizen;
      title.textContent = String(c.name ?? c.id).slice(0, 4);
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `分工：${c.trade ?? c.role ?? '居民'} · 心境：${c.mood ?? '平静'}`));
      const actions = el(doc, 'div', 'v2-insp-actions');
      const chatBtn = el(doc, 'button', 'v2-insp-btn primary', '上前交谈');
      chatBtn.type = 'button';
      chatBtn.addEventListener('click', () => {
        onChatCitizen?.(c);
        dismissInspector();
      });
      actions.appendChild(chatBtn);
      inspector.appendChild(actions);
    } else if (hit.kind === 'wall' && hit.data?.wall) {
      const w = hit.data.wall;
      const condMap = { overgrown: '藤蔓缠绕', intact: '完好坚固', damaged: '战损裂痕', breached: '洪水/攻城缺口' };
      const wt = String(w.type ?? '').toLowerCase();
      title.textContent = `${WALL_NAME_ZH[wt] ?? '古城墙段'} · Lv.${w.level ?? 1}`;
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `状态：${condMap[w.condition] ?? w.condition} · 耐久 ${Math.round(w.health ?? 0)} · 长度 ${Math.round(w.length ?? 12)}m`));
      inspector.appendChild(el(doc, 'div', 'v2-insp-stock', '厚 4.0m · 2.8m 双人并排巡防栈道 · 4.2m 统一标高。'));
      const actions = el(doc, 'div', 'v2-insp-actions');
      if (w.condition !== 'intact') {
        const repCost = computeWallRepairCost(w);
        const afford = checkAffordable(repCost);
        inspector.appendChild(buildCostBlock(w.condition === 'breached' ? '巨石堵复缺口所需资源' : '清藤修缮加固所需资源', repCost));
        const rep = el(doc, 'button', 'v2-insp-btn primary', `${w.condition === 'breached' ? '巨石堵复缺口' : '清藤修缮加固'}（${formatCompactCost(repCost)}）`);
        rep.type = 'button';
        rep.disabled = !afford.ok;
        rep.addEventListener('click', () => { send('repair-wall', { wallId: w.id }); dismissInspector(); });
        actions.appendChild(rep);
      }
      if (w.condition === 'intact' && (w.level ?? 1) < 3) {
        const upCost = computeWallUpgradeCost(w);
        const afford = checkAffordable(upCost);
        inspector.appendChild(buildCostBlock(`加固升级至 Lv.${(w.level ?? 1) + 1} 所需资源`, upCost));
        const up = el(doc, 'button', 'v2-insp-btn primary', `升级至 Lv.${(w.level ?? 1) + 1}（${formatCompactCost(upCost)}）`);
        up.type = 'button';
        up.disabled = !afford.ok;
        up.addEventListener('click', () => { send('upgrade-wall', { wallId: w.id }); dismissInspector(); });
        actions.appendChild(up);
      }
      if ((wt === 'wall_gate' || wt === 'wallgate') && w.condition !== 'breached') {
        const gateBtn = el(doc, 'button', 'v2-insp-btn', w.gateClosed ? '开启城门放行' : '关闭落闸防敌');
        gateBtn.type = 'button';
        gateBtn.addEventListener('click', () => { send('toggle-wall-gate', { wallId: w.id }); dismissInspector(); });
        actions.appendChild(gateBtn);
      }
      inspector.appendChild(actions);
    } else if (hit.kind === 'warship' && hit.data?.warship) {
      const s = hit.data.warship;
      title.textContent = `${s.side === 'polis' ? '城邦三列桨战舰' : '海盗敌船'}「${String(s.name ?? '').slice(0, 4)}」`;
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `船体耐久：${Math.round(s.hp ?? 0)} / ${Math.round(s.maxHp ?? 100)} · 状态：${s.state}${s.onFire ? '（船帆着火）' : ''}`));
      inspector.appendChild(el(doc, 'div', 'v2-insp-stock', s.side === 'polis' ? '自主巡航爱琴海湾，遇敌自动火箭齐射、青铜撞角冲撞并接舷清剿。' : '敌方海上武装，正企图突破海防或抢滩登陆！'));
    } else if (hit.kind === 'garrison' && hit.data?.soldier) {
      const s = hit.data.soldier;
      title.textContent = String(s.name ?? '守卫').slice(0, 4);
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `${s.role === 'archer' ? '城头弓手' : '重装守卫'} · 所在层：${s.layer === 1 ? '4.2m 城头栈道' : '地面巡防'}`));
      inspector.appendChild(el(doc, 'div', 'v2-insp-stock', '全自动执行城楼双排巡逻、登城增援与城防反击，无需执政官手动操控。'));
    } else {
      inspector.hidden = true;
      return;
    }

    inspector.hidden = false;
  }

  function refreshOnWorldUpdate() {
    if (activeCategory) renderPalette();
    if (selectedHit && !inspector.hidden) {
      const g = getGame?.();
      const mapV2 = g?.worldDoc?.mapV2;
      if (selectedHit.kind === 'building' && selectedHit.data?.building?.id && mapV2?.buildings) {
        const fresh = mapV2.buildings.find((x) => x.id === selectedHit.data.building.id);
        if (fresh) {
          selectedHit = { ...selectedHit, data: { ...selectedHit.data, building: fresh } };
          renderInspector(selectedHit);
        }
      } else if (selectedHit.kind === 'wall' && selectedHit.data?.wall?.id && mapV2?.walls) {
        const fresh = mapV2.walls.find((x) => x.id === selectedHit.data.wall.id);
        if (fresh) {
          selectedHit = { ...selectedHit, data: { ...selectedHit.data, wall: fresh } };
          renderInspector(selectedHit);
        }
      } else if (selectedHit.kind === 'flood-puddle' && selectedHit.data?.puddle?.id && mapV2?.floodPuddles) {
        const fresh = mapV2.floodPuddles.find((x) => x.id === selectedHit.data.puddle.id);
        if (fresh) {
          selectedHit = { ...selectedHit, data: { ...selectedHit.data, puddle: fresh } };
          renderInspector(selectedHit);
        } else {
          dismissInspector();
        }
      }
    }
  }

  return {
    setCatalog,
    applyToolState,
    applyCameraMode,
    renderInspector,
    refreshOnWorldUpdate,
    get isPaletteOpen() { return !paletteWrap.hidden; },
    closePalette() {
      activeCategory = null;
      paletteWrap.hidden = true;
      updateButtonStates();
    },
  };
}
