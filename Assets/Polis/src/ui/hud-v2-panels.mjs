// Phase 7 城邦 V2 政务法典 / 仓储民生 / 军备海防抽屉与紧急警报定位条（100% createElement/textContent，严禁 innerHTML）。
// 彻底无辩论，面向所有玩家使用自然大白话说明物理仓库库存、人力岗位、政策民意代价与海陆战况。

const DOMAIN_LABEL = Object.freeze({
  civic: '民生与救灾',
  economy: '税收与商贸',
  military: '城防与海军',
  law: '治安与救火',
});

const FACTION_LABEL = Object.freeze({
  farmers: '农牧行会',
  artisans: '工匠行会',
  merchants: '商人工会',
  elders: '长老与祭司',
});

const RESOURCE_LABEL = Object.freeze({
  food: '粮食',
  timber: '木材',
  stone: '石料',
  metal: '金属',
  crafts: '工艺',
  silver: '银币',
});

const STANCE_OPTIONS = Object.freeze([
  { id: 'patrol', label: '常规巡防', desc: '卫兵按班次巡视街巷与城头，平衡治安与士气。' },
  { id: 'alert', label: '全城戒严', desc: '加派守军登墙值守、收紧夜巡，防备破墙与纵火。' },
  { id: 'sortie', label: '主动出击', desc: '城防重步兵与三列桨舰队主动迎击城外敌军与海盗。' },
]);

function el(doc, tag, cls = null, text = null) {
  const node = doc.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = String(text);
  return node;
}

function sumPhysicalCargo(rec) {
  if (!rec || typeof rec !== 'object') return 0;
  let total = 0;
  for (const [k, v] of Object.entries(rec)) {
    if (String(k).toLowerCase() === 'silver') continue;
    total += Number(v) || 0;
  }
  return total;
}

function formatResourceCost(costObj) {
  if (!costObj || typeof costObj !== 'object') return '无需额外物资';
  const parts = [];
  for (const [k, v] of Object.entries(costObj)) {
    const n = Math.round(Number(v) || 0);
    if (n > 0) parts.push(`${RESOURCE_LABEL[k.toLowerCase()] ?? k} ${n}`);
  }
  return parts.length ? parts.join(' · ') : '无需额外物资';
}

function formatFactionDeltas(deltas) {
  if (!deltas || typeof deltas !== 'object') return '';
  const parts = [];
  for (const [k, v] of Object.entries(deltas)) {
    const n = Math.round(Number(v) || 0);
    if (n !== 0) parts.push(`${FACTION_LABEL[k.toLowerCase()] ?? k} ${n > 0 ? `+${n}` : n}`);
  }
  return parts.join(' · ');
}

/** 统计全城物理仓储、实住人口与在岗人力概况。 */
export function computeEconomySnapshot(world) {
  const map = world?.mapV2;
  const buildings = map?.buildings ?? [];
  const warehouses = buildings.filter((b) =>
    (b.type === 'warehouse' || b.type === 'granary') && (b.condition === 'standing' || b.condition === 'damaged'));
  const totalCap = warehouses.reduce((s, w) => s + (Number(w.storageCap) || 0), 0) || Number(map?.totalStorageCapacity ?? 0);
  const totalUsed = warehouses.reduce((s, w) => s + sumPhysicalCargo(w.storage), 0);

  const housingCap = buildings
    .filter((b) => b.category === 'housing' && b.condition === 'standing')
    .reduce((s, h) => s + ((h.type === 'villa' ? 4 : 3) + Math.max(0, (Number(h.level) || 1) - 1) * 2), 0);
  const citizens = map?.livingCitizens ?? [];
  const population = citizens.length;
  const haulers = citizens.filter((c) => c.role === 'hauler' || (c.carryingAmount ?? 0) > 0).length;

  const workplaces = buildings.filter((b) => b.condition === 'standing' && Number(b.workerSlots ?? 0) > 0);
  const assignedTotal = workplaces.reduce((s, b) => s + Number(b.assignedWorkers ?? b.workersAssigned ?? 0), 0);
  const slotsTotal = workplaces.reduce((s, b) => s + Number(b.workerSlots ?? 0), 0);

  return {
    warehouses,
    totalCap,
    totalUsed,
    population,
    housingCap,
    haulers,
    workplaces,
    assignedTotal,
    slotsTotal,
  };
}

/** 渲染顶部下方可点击的紧急警报定位条（失火 / 攻城 / 海盗 / 墙体缺口 / 仓库满载）。 */
export function renderAlertsStrip(alertsEl, world, onJump) {
  if (!alertsEl) return;
  alertsEl.replaceChildren();
  const map = world?.mapV2;
  if (!map) {
    alertsEl.hidden = true;
    return;
  }

  const pills = [];
  const fires = (map.buildings ?? []).filter((b) => b.onFire);
  if (fires.length > 0) {
    pills.push({
      kind: 'danger',
      text: `火警：${fires[0].name}起火（共 ${fires.length} 处）· 点此定位`,
      x: fires[0].x,
      z: fires[0].z,
    });
  }
  if (world.activeSiege && !world.activeSiege.resolved) {
    pills.push({
      kind: 'danger',
      text: `攻城战：${world.activeSiege.title || '敌军正在进攻城墙'} · 点此观战`,
      x: world.activeSiege.entryX ?? 0,
      z: world.activeSiege.entryZ ?? -52,
    });
  }
  const pirates = (world.fleet ?? []).filter((s) => s.side === 'pirate');
  if (pirates.length > 0) {
    pills.push({
      kind: 'danger',
      text: `海盗来袭：${pirates.length} 艘敌船逼近港湾 · 点此观战`,
      x: pirates[0].x,
      z: pirates[0].z,
    });
  }
  const breaches = (map.walls ?? []).filter((w) => w.condition === 'breached');
  if (breaches.length > 0) {
    pills.push({
      kind: 'warn',
      text: `城墙有 ${breaches.length} 处洪水缺口待修 · 点此查看`,
      x: breaches[0].x,
      z: breaches[0].z,
    });
  }
  const econ = computeEconomySnapshot(world);
  if (econ.totalCap > 0 && econ.totalUsed >= econ.totalCap * 0.94 && econ.warehouses.length > 0) {
    pills.push({
      kind: 'warn',
      text: `仓库已存 ${econ.totalUsed}/${econ.totalCap}，部分工坊即将停产 · 点此定位`,
      x: econ.warehouses[0].x,
      z: econ.warehouses[0].z,
    });
  }

  if (pills.length === 0) {
    alertsEl.hidden = true;
    return;
  }
  alertsEl.hidden = false;
  const doc = alertsEl.ownerDocument;
  for (const p of pills.slice(0, 4)) {
    const btn = el(doc, 'button', `v2-alert-pill ${p.kind}`, p.text);
    btn.type = 'button';
    btn.addEventListener('click', () => onJump?.(p.x, p.z));
    alertsEl.appendChild(btn);
  }
}

/** 渲染 V2 政务法典抽屉（无辩论！政治点数 + 仓库实体物资颁布，清晰展示正负面民意与国内治安状态）。 */
export function renderCivicV2Drawer(doc, titleEl, body, { world, policyCatalogV2, send, onJump, onClose }) {
  const pp = Math.round(Number(world?.politicalPower ?? 24));
  const activeSet = new Set(world?.activeDecrees ?? []);
  const maxSlots = Number(world?.maxPolicySlots ?? 3);
  const order = world?.domesticOrder ?? {};
  titleEl.textContent = '城邦政务与法典';

  // 1. 政治点数与治安总览条
  const summaryRow = el(doc, 'div', 'v2-stat-strip');
  summaryRow.append(
    el(doc, 'span', 'v2-stat-chip highlight', `当前政治点数：${pp}`),
    el(doc, 'span', 'v2-stat-chip', `已施行政策：${activeSet.size} / ${maxSlots} 项`),
    el(doc, 'span', 'v2-stat-chip', `民心指数：${Math.round(world?.resources?.morale ?? 58)}`),
    el(doc, 'span', order.activeFires > 0 || order.unrestRisk > 0.45 ? 'v2-stat-chip warn' : 'v2-stat-chip',
      `城内治安：${order.summary || (order.activeFires > 0 ? `${order.activeFires} 处起火` : '街巷安稳')}`),
  );
  body.appendChild(summaryRow);

  // 2. 四大阶层民意条
  const factions = world?.factions ?? {};
  const facGrid = el(doc, 'div', 'v2-faction-bars');
  for (const [k, label] of Object.entries(FACTION_LABEL)) {
    const val = Math.max(0, Math.min(100, Math.round(Number(factions[k] ?? 50))));
    const item = el(doc, 'div', 'v2-fac-bar-item');
    const top = el(doc, 'div', 'v2-fac-bar-head');
    top.append(el(doc, 'span', null, label), el(doc, 'span', 'v2-fac-val', `${val} / 100`));
    const track = el(doc, 'div', 'v2-bar-track');
    const fill = el(doc, 'div', `v2-bar-fill ${val >= 60 ? 'good' : val >= 40 ? 'mid' : 'bad'}`);
    fill.style.width = `${val}%`;
    track.appendChild(fill);
    item.append(top, track);
    facGrid.appendChild(item);
  }
  body.appendChild(facGrid);

  // 3. 当前待决城邦事件
  const events = (world?.events ?? []).filter((e) => !e.resolved);
  if (events.length > 0) {
    body.appendChild(el(doc, 'h3', 'drawer-sub', `待决城邦风波（${events.length}）`));
    for (const ev of events) {
      const box = el(doc, 'div', 'event-box warn');
      box.appendChild(el(doc, 'div', 'event-title', ev.title));
      box.appendChild(el(doc, 'p', 'event-desc', ev.summary ?? ev.description ?? ''));
      const optRow = el(doc, 'div', 'drawer-actions');
      for (const opt of ev.options ?? []) {
        const btn = el(doc, 'button', 'drawer-btn primary compact', opt.label);
        btn.type = 'button';
        btn.addEventListener('click', () => send('resolve-event', { eventId: ev.id, optionId: opt.id }));
        optRow.appendChild(btn);
      }
      box.appendChild(optRow);
      body.appendChild(box);
    }
  }

  // 4. 12 项 V2 政策按领域分组展示
  body.appendChild(el(doc, 'h3', 'drawer-sub', '城邦法典（消耗政治点数与仓库实体物资直接颁布，同时引发支持与反对民意）'));
  const policies = Array.isArray(policyCatalogV2) ? policyCatalogV2 : [];
  for (const [domain, domainTitle] of Object.entries(DOMAIN_LABEL)) {
    const group = policies.filter((p) => p.domain === domain);
    if (group.length === 0) continue;
    body.appendChild(el(doc, 'div', 'v2-domain-head', domainTitle));
    const grid = el(doc, 'div', 'catalog-grid');
    for (const p of group) {
      const enacted = activeSet.has(p.id);
      const item = el(doc, 'div', enacted ? 'catalog-item enacted' : 'catalog-item');
      item.appendChild(el(doc, 'div', 'catalog-name', enacted ? `${p.title}（施行中）` : p.title));
      item.appendChild(el(doc, 'div', 'catalog-summary', p.summary));
      if (p.prosCons) item.appendChild(el(doc, 'div', 'v2-pros-cons', p.prosCons));
      item.appendChild(el(doc, 'div', 'catalog-cost', `开销：政治点数 ${p.politicalCost} · ${formatResourceCost(p.resourceCost)}`));
      const fText = formatFactionDeltas(p.factionDeltas);
      if (fText) item.appendChild(el(doc, 'div', 'v2-fac-impact', `民意波动：${fText}`));

      const row = el(doc, 'div', 'drawer-actions');
      if (!enacted) {
        const b = el(doc, 'button', 'drawer-btn primary compact', `颁布（-${p.politicalCost} 政治）`);
        b.type = 'button';
        b.disabled = pp < p.politicalCost || activeSet.size >= maxSlots;
        b.addEventListener('click', () => send('enact-decree', { decreeId: p.id }));
        row.appendChild(b);
      } else {
        const b = el(doc, 'button', 'drawer-btn compact', '废止该政策');
        b.type = 'button';
        b.addEventListener('click', () => send('repeal-policy', { policyId: p.id }));
        row.appendChild(b);
      }
      item.appendChild(row);
      grid.appendChild(item);
    }
    body.appendChild(grid);
  }
}

/** 渲染 V2 仓储与民生人力抽屉（真实物理仓库明细 + 人口住房 + 在岗雇佣表）。 */
export function renderEconomyV2Drawer(doc, titleEl, body, { world, onJump, onClose }) {
  titleEl.textContent = '仓储库存与民生人力';
  const econ = computeEconomySnapshot(world);
  const pct = econ.totalCap > 0 ? Math.min(100, Math.round((econ.totalUsed / econ.totalCap) * 100)) : 0;

  body.appendChild(el(doc, 'p', 'drawer-note', '城邦的每一份粮食、木材、石料与铜铁都实实在在存放在实体仓库或市民手中。仓库装满后，对应产区会暂停产出，需扩建综合仓库或城邦粮仓。'));

  const statRow = el(doc, 'div', 'v2-stat-strip');
  statRow.append(
    el(doc, 'span', pct >= 90 ? 'v2-stat-chip warn' : 'v2-stat-chip highlight', `全城仓容：${econ.totalUsed} / ${econ.totalCap}（${pct}%）`),
    el(doc, 'span', 'v2-stat-chip', `实住居民：${econ.population} / ${econ.housingCap} 住容`),
    el(doc, 'span', 'v2-stat-chip', `在岗人力：${econ.assignedTotal} / ${econ.slotsTotal} 岗位`),
    el(doc, 'span', 'v2-stat-chip', `活跃搬运工：${econ.haulers} 人`),
  );
  body.appendChild(statRow);

  body.appendChild(el(doc, 'h3', 'drawer-sub', `实体仓库与粮仓（${econ.warehouses.length} 座）`));
  if (econ.warehouses.length === 0) {
    body.appendChild(el(doc, 'p', 'drawer-note', '当前没有可用仓库，请尽快在底部工具栏建造综合仓库或城邦粮仓。'));
  } else {
    const wGrid = el(doc, 'div', 'catalog-grid');
    for (const w of econ.warehouses) {
      const used = sumPhysicalCargo(w.storage);
      const cap = Number(w.storageCap) || 240;
      const card = el(doc, 'div', 'catalog-item');
      card.appendChild(el(doc, 'div', 'catalog-name', `${w.name}（Lv.${w.level ?? 1}）`));
      card.appendChild(el(doc, 'div', 'catalog-cost', `已用库容：${used} / ${cap}`));
      card.appendChild(el(doc, 'div', 'catalog-summary', formatResourceCost(w.storage)));
      const jumpBtn = el(doc, 'button', 'drawer-btn compact', '镜头定位到此处');
      jumpBtn.type = 'button';
      jumpBtn.addEventListener('click', () => { onJump?.(w.x, w.z); onClose?.(); });
      card.appendChild(jumpBtn);
      wGrid.appendChild(card);
    }
    body.appendChild(wGrid);
  }

  body.appendChild(el(doc, 'h3', 'drawer-sub', `全城运转建筑与雇佣情况（${econ.workplaces.length} 处）`));
  if (econ.workplaces.length === 0) {
    body.appendChild(el(doc, 'p', 'drawer-note', '目前仅有幸存民宅与临时仓棚，兴建农庄、伐木营或采石场后，居民会自动前往上岗并搬运物资。'));
  } else {
    const list = el(doc, 'div', 'drawer-stack');
    for (const b of econ.workplaces) {
      const row = el(doc, 'div', 'v2-work-row');
      row.append(
        el(doc, 'span', 'v2-work-name', `${b.name}（Lv.${b.level ?? 1}）`),
        el(doc, 'span', 'v2-work-staff', `在岗 ${b.assignedWorkers ?? b.workersAssigned ?? 0} / ${b.workerSlots ?? 0} 人`),
      );
      const jumpBtn = el(doc, 'button', 'drawer-btn compact', '定位');
      jumpBtn.type = 'button';
      jumpBtn.addEventListener('click', () => { onJump?.(b.x, b.z); onClose?.(); });
      row.appendChild(jumpBtn);
      list.appendChild(row);
    }
    body.appendChild(list);
  }
}

/** 渲染 V2 军备与海陆防务抽屉（戒备姿态、城墙缺口一键定位、实时攻城态势与爱琴海舰队）。 */
export function renderMilitaryV2Drawer(doc, titleEl, body, { world, send, onJump, onClose }) {
  titleEl.textContent = '城防军备与爱琴海舰队';
  const map = world?.mapV2 ?? {};
  const walls = map.walls ?? [];
  const breaches = walls.filter((w) => w.condition === 'breached');
  const overgrown = walls.filter((w) => w.condition === 'overgrown');
  const stance = world?.militaryStance ?? 'patrol';
  const fleet = world?.fleet ?? [];
  const polisShips = fleet.filter((s) => s.side === 'polis');
  const pirateShips = fleet.filter((s) => s.side === 'pirate');
  const standingYard = (map.buildings ?? []).find((b) => b.type === 'shipyard' && b.condition === 'standing');

  const statRow = el(doc, 'div', 'v2-stat-strip');
  statRow.append(
    el(doc, 'span', 'v2-stat-chip highlight', `综合城防：${Math.round(world?.resources?.defense ?? 18)}`),
    el(doc, 'span', breaches.length > 0 ? 'v2-stat-chip warn' : 'v2-stat-chip', `城墙缺口：${breaches.length} 处 · 藤蔓待修：${overgrown.length} 处`),
    el(doc, 'span', 'v2-stat-chip', `己方战舰：${polisShips.length} 艘`),
    el(doc, 'span', pirateShips.length > 0 ? 'v2-stat-chip warn' : 'v2-stat-chip', `敌方海盗船：${pirateShips.length} 艘`),
  );
  body.appendChild(statRow);

  // 1. 守军戒备姿态切换
  body.appendChild(el(doc, 'h3', 'drawer-sub', '全城守军作战姿态（守卫与舰队均 100% 自动迎敌）'));
  const stanceRow = el(doc, 'div', 'catalog-grid');
  for (const st of STANCE_OPTIONS) {
    const card = el(doc, 'div', stance === st.id ? 'catalog-item enacted' : 'catalog-item');
    card.appendChild(el(doc, 'div', 'catalog-name', st.label));
    card.appendChild(el(doc, 'div', 'catalog-summary', st.desc));
    const b = el(doc, 'button', stance === st.id ? 'drawer-btn primary compact' : 'drawer-btn compact', stance === st.id ? '当前姿态' : '切换为此姿态');
    b.type = 'button';
    b.disabled = stance === st.id;
    b.addEventListener('click', () => send('set-military-stance', { stance: st.id }));
    card.appendChild(b);
    stanceRow.appendChild(card);
  }
  body.appendChild(stanceRow);

  // 2. 城墙缺口快速定位
  if (breaches.length > 0) {
    body.appendChild(el(doc, 'h3', 'drawer-sub', `待修补的城墙缺口（${breaches.length} 处）`));
    const bRow = el(doc, 'div', 'drawer-actions');
    breaches.forEach((w, idx) => {
      const btn = el(doc, 'button', 'drawer-btn compact', `查看第 ${idx + 1} 处缺口`);
      btn.type = 'button';
      btn.addEventListener('click', () => { onJump?.(w.x, w.z); onClose?.(); });
      bRow.appendChild(btn);
    });
    body.appendChild(bRow);
  }

  // 3. 爱琴海舰队与造舰
  body.appendChild(el(doc, 'h3', 'drawer-sub', '爱琴海舰队动态'));
  if (standingYard) {
    const buildShipBtn = el(doc, 'button', 'drawer-btn primary', '在海军船坞打造三列桨战舰（耗 木材 36 · 金属 8 · 银币 60）');
    buildShipBtn.type = 'button';
    buildShipBtn.addEventListener('click', () => send('build-warship', { buildingId: standingYard.id }));
    body.appendChild(buildShipBtn);
  } else {
    body.appendChild(el(doc, 'p', 'drawer-note', '在南岸沿海兴建一座「海军船坞」后，即可建造希腊三列桨战舰自动巡航迎击海盗。'));
  }

  if (fleet.length > 0) {
    const fList = el(doc, 'div', 'drawer-stack');
    for (const s of fleet) {
      const row = el(doc, 'div', 'v2-work-row');
      const sideTag = s.side === 'polis' ? '己方三列桨' : '海盗敌船';
      row.append(
        el(doc, 'span', 'v2-work-name', `${s.name}（${sideTag}）`),
        el(doc, 'span', 'v2-work-staff', `耐久 ${s.hp}/${s.maxHp}${s.onFire ? ' · 起火' : ''}`),
      );
      const jumpBtn = el(doc, 'button', 'drawer-btn compact', '观战');
      jumpBtn.type = 'button';
      jumpBtn.addEventListener('click', () => { onJump?.(s.x, s.z); onClose?.(); });
      row.appendChild(jumpBtn);
      fList.appendChild(row);
    }
    body.appendChild(fList);
  }
}
