// V2 底部自由建造、铺路、拆除/排水工具栏 + 镜头切换 + 3D 实体点选详情卡（严格零 innerHTML）。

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

function el(doc, tag, cls = null, text = null) {
  const n = doc.createElement(tag);
  if (cls) n.className = cls;
  if (text != null) n.textContent = String(text);
  return n;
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
    for (const spec of items) {
      const card = el(doc, 'button', activeSpec?.type === spec.type ? 'v2-pal-card active' : 'v2-pal-card');
      card.type = 'button';
      card.appendChild(el(doc, 'div', 'v2-pal-name', spec.name));
      const costParts = [];
      for (const [k, v] of Object.entries(spec.cost ?? {})) {
        if (v > 0) costParts.push(`${RESOURCE_ZH[k] ?? k}${v}`);
      }
      if ((spec.politicalCost ?? 0) > 0) costParts.push(`政治${spec.politicalCost}`);
      card.appendChild(el(doc, 'div', 'v2-pal-cost', costParts.join(' · ') || '免费'));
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
      const reason = evalResult?.reasonZh ?? '移动鼠标选址 · R 旋转 · 左键确认 · 右键取消';
      const bonus = evalResult?.bonuses?.length ? `（${evalResult.bonuses.join('；')}）` : '';
      statusBanner.textContent = `建造「${spec.name}」：${reason}${bonus}`;
    } else if (activeTool === 'road-dirt') {
      statusBanner.textContent = '铺设夯土路（免费）：按住左键在陆地拖拽铺路 · 右键/Esc 退出';
    } else if (activeTool === 'road-stone') {
      statusBanner.textContent = '铺设石板路（每2格耗1石料，大幅提速）：按住左键拖拽铺路 · 右键/Esc 退出';
    } else if (activeTool === 'road-remove') {
      statusBanner.textContent = '铲除道路：按住左键拖过待铲道路 · 右键/Esc 退出';
    } else if (activeTool === 'demolish') {
      statusBanner.textContent = '拆除建筑 / 清理灾后废墟：左键点击任意废墟或建筑即可拆除回收建材 · 右键退出';
    } else if (activeTool === 'drain') {
      statusBanner.textContent = '洪灾排水（耗4木2石）：左键点击积水洼地疏通退水 · 右键退出';
    }
  }

  function applyCameraMode(mode) {
    cameraMode = mode === 'avatar' ? 'avatar' : 'strategy';
    updateButtonStates();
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
    closeBtn.addEventListener('click', () => renderInspector(null));
    head.append(title, closeBtn);
    inspector.appendChild(head);

    if (hit.kind === 'building' && hit.data?.building) {
      const b = hit.data.building;
      title.textContent = `${b.name}${b.level > 0 ? ` · Lv.${b.level}` : ''}`;
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `状态：${CONDITION_ZH[b.condition] ?? b.condition} · 耐久 ${Math.round(b.health ?? 100)}%`));

      const stockEntries = Object.entries(b.storage ?? {}).filter(([, v]) => v > 0);
      if (stockEntries.length > 0 || (b.storageCap ?? 0) > 0) {
        const text = stockEntries.length > 0
          ? `仓内实存：${stockEntries.map(([k, v]) => `${RESOURCE_ZH[k] ?? k} ${v}`).join(' · ')}`
          : '仓内实存：暂无物资';
        inspector.appendChild(el(doc, 'div', 'v2-insp-stock', b.storageCap ? `${text}（容量 ${b.storageCap}）` : text));
      }

      const actions = el(doc, 'div', 'v2-insp-actions');
      if (b.condition === 'damaged' || b.condition === 'burned' || (b.condition === 'ruin' && b.type === 'agora')) {
        const rep = el(doc, 'button', 'v2-insp-btn primary', b.type === 'agora' ? '修缮重建广场' : '修缮恢复');
        rep.type = 'button';
        rep.addEventListener('click', () => { send('repair-building', { buildingId: b.id }); renderInspector(null); });
        actions.appendChild(rep);
      }
      if (b.condition === 'standing' && b.type === 'shipyard') {
        const shipBtn = el(doc, 'button', 'v2-insp-btn primary', '打造三列桨战舰');
        shipBtn.type = 'button';
        shipBtn.addEventListener('click', () => { send('build-warship', { shipyardId: b.id }); renderInspector(null); });
        actions.appendChild(shipBtn);
      }
      if (b.condition === 'standing' && (b.level ?? 1) < (b.maxLevel ?? 3)) {
        const up = el(doc, 'button', 'v2-insp-btn primary', `扩建至 Lv.${(b.level ?? 1) + 1}`);
        up.type = 'button';
        up.addEventListener('click', () => { send('upgrade-building', { buildingId: b.id }); renderInspector(null); });
        actions.appendChild(up);
      }
      if (b.type !== 'agora') {
        const dem = el(doc, 'button', 'v2-insp-btn danger', b.condition === 'ruin' || b.condition === 'burned' ? '清理废墟回收建材' : '拆除建筑');
        dem.type = 'button';
        dem.addEventListener('click', () => { send('demolish-building', { buildingId: b.id }); renderInspector(null); });
        actions.appendChild(dem);
      }
      inspector.appendChild(actions);
    } else if (hit.kind === 'flood-puddle' && hit.data?.puddle) {
      const p = hit.data.puddle;
      title.textContent = '洪灾积水洼地';
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `残余积水深度：${Math.round((p.waterLevel ?? 1) * 100)}%`));
      inspector.appendChild(el(doc, 'div', 'v2-insp-stock', '未排干前无法建造房屋。疏通暗沟排水需木材 4、石料 2。'));
      const actions = el(doc, 'div', 'v2-insp-actions');
      const drainBtn = el(doc, 'button', 'v2-insp-btn primary', '疏通排水退水');
      drainBtn.type = 'button';
      drainBtn.addEventListener('click', () => { send('drain-flood', { puddleId: p.id }); renderInspector(null); });
      actions.appendChild(drainBtn);
      inspector.appendChild(actions);
    } else if (hit.kind === 'resource-node' && hit.data?.resourceNode) {
      const n = hit.data.resourceNode;
      const names = { forest: '原生森林', stonedeposit: '山麓石矿脉', metalvein: '铜铁矿脉', fisheryshoal: '近海渔场' };
      title.textContent = names[n.kind] ?? '自然资源点';
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `自然储量：${n.remaining} / ${n.maxCapacity}`));
      inspector.appendChild(el(doc, 'div', 'v2-insp-stock', '在附近建造对应采集设施并雇佣居民，即可真实开采并运回仓库。'));
    } else if (hit.kind === 'citizen' && hit.data?.citizen) {
      const c = hit.data.citizen;
      title.textContent = String(c.name ?? c.id).slice(0, 4);
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `分工：${c.trade ?? c.role ?? '居民'} · 心境：${c.mood ?? '平静'}`));
      const actions = el(doc, 'div', 'v2-insp-actions');
      const chatBtn = el(doc, 'button', 'v2-insp-btn primary', '上前交谈');
      chatBtn.type = 'button';
      chatBtn.addEventListener('click', () => {
        onChatCitizen?.(c);
        renderInspector(null);
      });
      actions.appendChild(chatBtn);
      inspector.appendChild(actions);
    } else if (hit.kind === 'wall' && hit.data?.wall) {
      const w = hit.data.wall;
      const condMap = { overgrown: '藤蔓缠绕', intact: '完好坚固', damaged: '战损裂痕', breached: '洪水/攻城缺口' };
      const names = { wall_gate: '古城门楼', watch_tower: '城墙箭塔', wall_stair: '登城石马道', wall_segment: '古城墙段' };
      title.textContent = `${names[w.type] ?? '城墙段'} · Lv.${w.level ?? 1}`;
      inspector.appendChild(el(doc, 'div', 'v2-insp-meta', `状态：${condMap[w.condition] ?? w.condition} · 耐久 ${Math.round(w.health ?? 0)}`));
      inspector.appendChild(el(doc, 'div', 'v2-insp-stock', '厚 4.0m · 2.8m 双人并排巡防栈道 · 4.2m 统一标高。'));
      const actions = el(doc, 'div', 'v2-insp-actions');
      if (w.condition !== 'intact') {
        const rep = el(doc, 'button', 'v2-insp-btn primary', w.condition === 'breached' ? '巨石堵复缺口' : '清藤修缮加固');
        rep.type = 'button';
        rep.addEventListener('click', () => { send('repair-wall', { wallId: w.id }); renderInspector(null); });
        actions.appendChild(rep);
      }
      if (w.condition === 'intact' && (w.level ?? 1) < 3) {
        const up = el(doc, 'button', 'v2-insp-btn primary', `升级至 Lv.${(w.level ?? 1) + 1}`);
        up.type = 'button';
        up.addEventListener('click', () => { send('upgrade-wall', { wallId: w.id }); renderInspector(null); });
        actions.appendChild(up);
      }
      if (w.type === 'wall_gate' && w.condition !== 'breached') {
        const gateBtn = el(doc, 'button', 'v2-insp-btn', w.gateClosed ? '开启城门放行' : '关闭落闸防敌');
        gateBtn.type = 'button';
        gateBtn.addEventListener('click', () => { send('toggle-wall-gate', { wallId: w.id }); renderInspector(null); });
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

  return {
    setCatalog,
    applyToolState,
    applyCameraMode,
    renderInspector,
    get isPaletteOpen() { return !paletteWrap.hidden; },
    closePalette() {
      activeCategory = null;
      paletteWrap.hidden = true;
      updateButtonStates();
    },
  };
}
