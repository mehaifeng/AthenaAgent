// 独立城邦游戏 HUD 与交互抽屉（严格只使用 createElement / textContent，杜绝任何 innerHTML 拼接）。
// 涵盖：顶部实体仓储与政治资源条、可点击警报定位条、V2 无辩论政务法典/仓储民生/军备海防抽屉、
// 底部可折叠街巷见闻栏、异邦商船贸易、冲突处置、终局《城邦编年史》与扩展城邦设置。
import {
  computeEconomySnapshot,
  renderAlertsStrip,
  renderCivicV2Drawer,
  renderEconomyV2Drawer,
  renderMilitaryV2Drawer,
} from './ui/hud-v2-panels.mjs';

const SEASON_LABEL = Object.freeze({ spring: '春', summer: '夏', autumn: '秋', winter: '冬' });
const WEATHER_LABEL = Object.freeze({ clear: '晴朗', breezy: '微风', rain: '细雨', fog: '海雾' });
const ACT_LABEL = Object.freeze({ 1: '第 I 幕 · 立城微光', 2: '第 II 幕 · 暗流初起', 3: '第 III 幕 · 雅典娜之试' });
const FACTION_LABEL = Object.freeze({ merchants: '商人工会', artisans: '工匠行会', elders: '长老与祭司', farmers: '农牧行会' });

function el(doc, tag, cls = null, text = null) {
  const node = doc.createElement(tag);
  if (cls) node.className = cls;
  if (text != null) node.textContent = String(text);
  return node;
}

function formatClock(hour) {
  const h = ((Number(hour) || 0) % 24 + 24) % 24;
  const hh = Math.floor(h);
  const mm = Math.floor((h - hh) * 60);
  return `${String(hh).padStart(2, '0')}:${String(mm).padStart(2, '0')}`;
}

export function createHud({ hudEl, objectiveEl, alertsEl = null, drawerEl, tickerEl, send, onOpenRelations, onFocusPoint = null, onApplySettings = null, onOpenDrawer = null, onCloseDrawer = null }) {
  const doc = hudEl.ownerDocument;
  let world = null;
  let buildingCatalog = [];
  let decreeCatalog = [];
  let policyCatalogV2 = [];
  let activeDrawer = null; // null | { kind: 'plot'|'ship'|'civic'|'economy'|'military'|'conflict'|'chronicle'|'settings', ... }
  let chronicleData = null;
  let settingsState = null;
  let settingsDraft = null;
  let lastTickerKey = '';
  let feedExpanded = false;
  let lastRumorSeen = '';
  const feedEntries = []; // [{ text, kind: 'warn'|'toast'|'rumor'|'street'|'speech', speaker, at }]

  drawerEl?.addEventListener('click', (e) => {
    if (e.target === drawerEl && activeDrawer != null) closeDrawer();
  });
  drawerEl?.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && activeDrawer != null) {
      e.preventDefault();
      e.stopPropagation();
      closeDrawer();
    }
  });

  // —— 顶部资源与控制条（仅建一次结构，数据逐帧/按 tick 增量更新 textContent） ——
  hudEl.replaceChildren();
  const leftGroup = el(doc, 'div', 'hud-group hud-left');
  const cityBadge = el(doc, 'span', 'hud-city', '雅典娜的城邦');
  const actBadge = el(doc, 'span', 'hud-act', ACT_LABEL[1]);
  const clockBadge = el(doc, 'span', 'hud-clock', '第 1 日 · 08:00 · 春 · 晴朗');
  const speedWrap = el(doc, 'div', 'hud-speeds');
  const speedBtns = [
    { scale: 0, label: '暂停' },
    { scale: 1, label: '1×' },
    { scale: 2, label: '2×' },
  ].map(({ scale, label }) => {
    const b = el(doc, 'button', 'hud-speed-btn', label);
    b.type = 'button';
    b.addEventListener('click', () => send('set-time-scale', { scale }));
    speedWrap.appendChild(b);
    return { scale, btn: b };
  });
  leftGroup.append(cityBadge, actBadge, clockBadge, speedWrap);

  const resGroup = el(doc, 'div', 'hud-group hud-res');
  const resCells = {};
  for (const [key, label] of [
    ['silver', '银币'], ['food', '粮食'], ['timber', '木材'], ['stone', '石料'],
    ['metal', '金属'], ['storage', '仓容'], ['pop', '人口'], ['political', '政治'],
    ['morale', '民心'], ['defense', '城防'],
  ]) {
    const pill = el(doc, 'span', `res-pill res-${key}`);
    const kEl = el(doc, 'span', 'res-k', label);
    const vEl = el(doc, 'span', 'res-v', '0');
    pill.append(kEl, vEl);
    resGroup.appendChild(pill);
    resCells[key] = vEl;
  }

  const rightGroup = el(doc, 'div', 'hud-group hud-actions');
  const btnCivic = el(doc, 'button', 'hud-btn hud-btn-civic', '政务法典');
  btnCivic.type = 'button';
  btnCivic.addEventListener('click', () => toggleDrawer({ kind: 'civic' }));

  const btnEconomy = el(doc, 'button', 'hud-btn', '仓储民生');
  btnEconomy.type = 'button';
  btnEconomy.addEventListener('click', () => toggleDrawer({ kind: 'economy' }));

  const btnMilitary = el(doc, 'button', 'hud-btn', '军备海防');
  btnMilitary.type = 'button';
  btnMilitary.addEventListener('click', () => toggleDrawer({ kind: 'military' }));

  const btnRelations = el(doc, 'button', 'hud-btn', '人际');
  btnRelations.type = 'button';
  btnRelations.addEventListener('click', () => onOpenRelations?.());

  const btnChronicle = el(doc, 'button', 'hud-btn', '编年史');
  btnChronicle.type = 'button';
  btnChronicle.addEventListener('click', () => {
    if (chronicleData) openDrawer({ kind: 'chronicle' });
    else send('request-chronicle');
  });

  const btnSettings = el(doc, 'button', 'hud-btn', '设置');
  btnSettings.type = 'button';
  btnSettings.addEventListener('click', () => {
    if (activeDrawer?.kind === 'settings') {
      closeDrawer();
      return;
    }
    if (settingsState) {
      resetSettingsDraft();
      openDrawer({ kind: 'settings' });
    } else {
      send('open-settings');
    }
  });

  rightGroup.append(btnCivic, btnEconomy, btnMilitary, btnRelations, btnChronicle, btnSettings);
  hudEl.append(leftGroup, resGroup, rightGroup);

  function setCatalogs({ buildings, decrees, policiesV2 }) {
    if (Array.isArray(buildings)) buildingCatalog = buildings;
    if (Array.isArray(decrees)) decreeCatalog = decrees;
    if (Array.isArray(policiesV2)) policyCatalogV2 = policiesV2;
    if (activeDrawer) renderDrawer();
  }

  function applyWorld(w) {
    world = w;
    if (!w) return;
    cityBadge.textContent = w.cityName ?? '雅典娜的城邦';
    const act = w.story?.act ?? 1;
    actBadge.textContent = w.story?.endlessMode ? '无尽纪元 · 自由城邦' : (ACT_LABEL[act] ?? `第 ${act} 幕`);
    const season = SEASON_LABEL[w.season] ?? w.season ?? '春';
    const weather = WEATHER_LABEL[w.weather] ?? w.weather ?? '晴朗';
    clockBadge.textContent = `第 ${w.day ?? 1} 日 ${formatClock(w.hour)} · ${season} · ${weather}`;

    const ts = Number(w.timeScale ?? 1);
    for (const s of speedBtns) s.btn.classList.toggle('active', Math.abs(s.scale - ts) < 0.1);

    const r = w.resources ?? {};
    const econ = computeEconomySnapshot(w);
    const metalVal = w.mapV2?.warehouseStock?.metal ?? r.metal ?? 0;
    const cellValues = {
      silver: String(Math.round(r.silver ?? 0)),
      food: String(Math.round(r.food ?? 0)),
      timber: String(Math.round(r.timber ?? 0)),
      stone: String(Math.round(r.stone ?? 0)),
      metal: String(Math.round(metalVal)),
      storage: econ.totalCap > 0 ? `${Math.round(econ.totalUsed)}/${Math.round(econ.totalCap)}` : '0/0',
      pop: `${econ.population}/${econ.housingCap}`,
      political: String(Math.round(Number(w.politicalPower ?? 24))),
      morale: String(Math.round(r.morale ?? 58)),
      defense: String(Math.round(r.defense ?? 18)),
    };
    for (const [key, node] of Object.entries(resCells)) {
      node.textContent = cellValues[key] ?? '0';
    }

    const pendingEvents = (w.events ?? []).filter((e) => !e.resolved).length;
    const pendingConflicts = (w.conflicts ?? []).filter((c) => !c.resolved).length;
    const badgeCount = pendingEvents + pendingConflicts;
    btnCivic.textContent = badgeCount > 0 ? `政务法典 (${badgeCount})` : '政务法典';
    btnCivic.classList.toggle('alert', badgeCount > 0);

    const warAlert = (w.activeSiege && !w.activeSiege.resolved) || (w.fleet ?? []).some((s) => s.side === 'pirate');
    btnMilitary.classList.toggle('alert', warAlert);

    renderAlertsStrip(alertsEl, w, onFocusPoint);

    // 顶部目标指引栏
    const hint = w.onboarding?.hint ?? '';
    if (objectiveEl) {
      objectiveEl.hidden = !hint;
      objectiveEl.textContent = hint;
    }

    const latestRumor = (w.rumors ?? []).slice(-1)[0];
    if (latestRumor?.text && latestRumor.text !== lastRumorSeen) {
      lastRumorSeen = latestRumor.text;
      pushFeed(latestRumor.text, 'rumor', '街巷流言');
    } else {
      renderTicker();
    }
    if (activeDrawer && activeDrawer.kind !== 'settings' && activeDrawer.kind !== 'chronicle') renderDrawer();
  }

  function applyTick(tick) {
    if (!world || !tick) return;
    let plots = world.plots;
    if (Array.isArray(tick.plots) && tick.plots.length && Array.isArray(world.plots)) {
      const progressById = new Map(tick.plots.map((p) => [p.id, p.progress]));
      plots = world.plots.map((p) => (progressById.has(p.id) ? { ...p, progress: progressById.get(p.id) } : p));
    }
    let mapV2 = world.mapV2;
    if (mapV2 && (tick.warehouseStock || tick.economy || Array.isArray(tick.v2BuildingProgress) || Array.isArray(tick.v2BuildingStorage))) {
      let buildings = mapV2.buildings;
      if (Array.isArray(buildings) && (Array.isArray(tick.v2BuildingProgress) || Array.isArray(tick.v2BuildingStorage))) {
        const progById = new Map((tick.v2BuildingProgress ?? []).map((p) => [p.id, p]));
        const storeById = new Map((tick.v2BuildingStorage ?? []).map((s) => [s.id, s.storage]));
        buildings = buildings.map((b) => {
          const p = progById.get(b.id);
          const st = storeById.get(b.id);
          if (!p && !st) return b;
          return {
            ...b,
            ...(p ? { progress: p.progress, health: p.health } : null),
            ...(st ? { storage: st } : null),
          };
        });
      }
      mapV2 = {
        ...mapV2,
        ...(tick.warehouseStock ? { warehouseStock: tick.warehouseStock } : null),
        ...(tick.economy ? { economy: tick.economy, totalStorageCapacity: tick.economy.storageCapacity ?? mapV2.totalStorageCapacity } : null),
        buildings,
      };
    }
    world = {
      ...world,
      day: tick.day ?? world.day,
      hour: tick.hour ?? world.hour,
      season: tick.season ?? world.season,
      weather: tick.weather ?? world.weather,
      plots,
      mapV2,
      resources: tick.resources ?? world.resources,
      merchantShip: tick.merchantShip ?? world.merchantShip,
      story: tick.story ? { ...world.story, ...tick.story } : world.story,
      conflicts: tick.conflicts ?? world.conflicts,
      events: tick.events ?? world.events,
      rumors: tick.rumors ?? world.rumors,
      politicalPower: tick.politicalPower ?? world.politicalPower,
      domesticOrder: tick.domesticOrder ?? world.domesticOrder,
      militaryStance: tick.militaryStance ?? world.militaryStance,
      fleet: tick.fleet ?? world.fleet,
      activeSiege: tick.activeSiege !== undefined ? tick.activeSiege : world.activeSiege,
    };
    applyWorld(world);
  }

  function pushFeed(text, kind = 'street', speaker = null) {
    const clean = String(text ?? '').trim();
    if (!clean) return;
    const now = Date.now();
    // 12 秒内相同文案去重，避免刷屏
    const dup = feedEntries.find((e) => e.text === clean && e.speaker === speaker && now - e.at < 12_000);
    if (dup) {
      dup.at = now;
      renderTicker();
      return;
    }
    feedEntries.unshift({ text: clean, kind, speaker, at: now });
    if (feedEntries.length > 24) feedEntries.length = 24;
    renderTicker();
  }

  function pushToast(text, warn = false) {
    if (!text) return;
    pushFeed(text, warn ? 'warn' : 'toast', warn ? '警报' : '城邦通告');
  }

  function feedBadgeLabel(kind, speaker) {
    if (speaker) return speaker;
    if (kind === 'warn') return '警报';
    if (kind === 'toast') return '通告';
    if (kind === 'rumor') return '流言';
    if (kind === 'speech') return '街谈';
    return '见闻';
  }

  function renderTicker() {
    if (!tickerEl) return;
    const now = Date.now();
    const recent = feedEntries.slice(0, 18);
    const urgent = feedEntries.find((e) => (e.kind === 'warn' || e.kind === 'toast') && now - e.at < 12_000);
    const latest = urgent ?? feedEntries[0] ?? null;
    const key = `${feedExpanded ? '1' : '0'}|${recent.length}|${latest?.text ?? ''}|${recent.map((r) => `${r.kind}:${r.text}`).join('\n')}`;
    if (key === lastTickerKey) return;
    lastTickerKey = key;
    tickerEl.replaceChildren();
    if (recent.length === 0) {
      tickerEl.hidden = true;
      return;
    }
    tickerEl.hidden = false;

    if (!feedExpanded) {
      const bar = el(doc, 'div', `ticker-bar ${latest?.kind ?? 'street'}`);
      const badge = el(doc, 'span', 'ticker-tag', feedBadgeLabel(latest.kind, latest.speaker));
      const msg = el(doc, 'span', 'ticker-preview', latest.text);
      const toggle = el(doc, 'button', 'ticker-toggle', `见闻 (${recent.length}) ▴`);
      toggle.type = 'button';
      toggle.addEventListener('click', () => {
        feedExpanded = true;
        renderTicker();
      });
      bar.append(badge, msg, toggle);
      tickerEl.appendChild(bar);
      return;
    }

    const panel = el(doc, 'div', 'ticker-panel');
    const head = el(doc, 'div', 'ticker-panel-head');
    head.appendChild(el(doc, 'span', 'ticker-panel-title', `街巷见闻与动态（近 ${recent.length} 条）`));
    const collapseBtn = el(doc, 'button', 'ticker-toggle', '收起 ▾');
    collapseBtn.type = 'button';
    collapseBtn.addEventListener('click', () => {
      feedExpanded = false;
      renderTicker();
    });
    head.appendChild(collapseBtn);
    panel.appendChild(head);

    const list = el(doc, 'div', 'ticker-list');
    for (const item of recent) {
      const row = el(doc, 'div', `ticker-row ${item.kind}`);
      row.appendChild(el(doc, 'span', 'ticker-tag', feedBadgeLabel(item.kind, item.speaker)));
      row.appendChild(el(doc, 'span', 'ticker-text', item.text));
      list.appendChild(row);
    }
    panel.appendChild(list);
    tickerEl.appendChild(panel);
  }

  function resetSettingsDraft() {
    if (!settingsState) return;
    const providers = Array.isArray(settingsState.providers) ? settingsState.providers : [];
    const fallbackProv = providers[0]?.id ?? '';
    settingsDraft = {
      fastProviderId: settingsState.fastProviderId || fallbackProv,
      fastModel: settingsState.fastModel ?? '',
      fastMaxConcurrency: Number(settingsState.fastMaxConcurrency) || 10,
      narrativeProviderId: settingsState.narrativeProviderId || fallbackProv,
      narrativeModel: settingsState.narrativeModel ?? '',
      defaultTimeScale: Number(settingsState.defaultTimeScale) >= 1.5 ? 2 : 1,
      aiAutonomyLevel: settingsState.aiAutonomyLevel || 'normal',
      difficulty: settingsState.difficulty || 'standard',
      graphicsQuality: settingsState.graphicsQuality || 'high',
      defaultCameraMode: settingsState.defaultCameraMode || 'strategy',
    };
  }

  function applySettings(msg) {
    if (!msg) return;
    settingsState = {
      providers: Array.isArray(msg.providers) ? msg.providers : [],
      fastProviderId: msg.fastProviderId ?? '',
      fastModel: msg.fastModel ?? '',
      fastMaxConcurrency: Number(msg.fastMaxConcurrency) || 10,
      narrativeProviderId: msg.narrativeProviderId ?? '',
      narrativeModel: msg.narrativeModel ?? '',
      defaultTimeScale: Number(msg.defaultTimeScale) >= 1.5 ? 2 : 1,
      aiAutonomyLevel: msg.aiAutonomyLevel || 'normal',
      difficulty: msg.difficulty || 'standard',
      graphicsQuality: msg.graphicsQuality || 'high',
      defaultCameraMode: msg.defaultCameraMode || 'strategy',
      isReady: !!msg.isReady,
      fastError: msg.fastError ?? '',
      narrativeError: msg.narrativeError ?? '',
      feedback: msg.feedback ?? '',
      feedbackIsError: !!msg.feedbackIsError,
    };
    onApplySettings?.(settingsState);
    if (msg.closeOnSuccess && activeDrawer?.kind === 'settings') {
      settingsDraft = null;
      closeDrawer();
      return;
    }
    if (msg.open) {
      if (!settingsDraft || !msg.feedbackIsError) resetSettingsDraft();
      openDrawer({ kind: 'settings' });
    } else if (activeDrawer?.kind === 'settings') {
      if (!settingsDraft) resetSettingsDraft();
      renderDrawer();
    }
  }

  function openDrawer(spec) {
    activeDrawer = spec;
    onOpenDrawer?.(spec);
    renderDrawer();
  }

  function toggleDrawer(spec) {
    if (activeDrawer?.kind === spec.kind) closeDrawer();
    else openDrawer(spec);
  }

  function closeDrawer() {
    const wasOpen = activeDrawer != null;
    activeDrawer = null;
    if (drawerEl) {
      drawerEl.hidden = true;
      drawerEl.replaceChildren();
    }
    if (wasOpen) onCloseDrawer?.();
  }

  function openChronicle(data) {
    chronicleData = data;
    openDrawer({ kind: 'chronicle' });
  }

  function renderDrawer() {
    if (!drawerEl || !activeDrawer) return;
    drawerEl.replaceChildren();
    drawerEl.hidden = false;

    const card = el(doc, 'div', 'drawer-card');
    const head = el(doc, 'div', 'drawer-head');
    const title = el(doc, 'h2', 'drawer-title', '');
    const closeBtn = el(doc, 'button', 'drawer-close', '收起 (Esc)');
    closeBtn.type = 'button';
    closeBtn.addEventListener('click', closeDrawer);
    head.append(title, closeBtn);
    const body = el(doc, 'div', 'drawer-body');
    card.append(head, body);
    drawerEl.appendChild(card);

    if (activeDrawer.kind === 'plot') renderPlotDrawer(title, body, activeDrawer.plotId);
    else if (activeDrawer.kind === 'ship') renderShipDrawer(title, body);
    else if (activeDrawer.kind === 'civic') {
      if (policyCatalogV2.length > 0) {
        renderCivicV2Drawer(doc, title, body, { world, policyCatalogV2, send, onJump: onFocusPoint, onClose: closeDrawer });
      } else {
        renderCivicDrawer(title, body);
      }
    } else if (activeDrawer.kind === 'economy') renderEconomyV2Drawer(doc, title, body, { world, onJump: onFocusPoint, onClose: closeDrawer });
    else if (activeDrawer.kind === 'military') renderMilitaryV2Drawer(doc, title, body, { world, send, onJump: onFocusPoint, onClose: closeDrawer });
    else if (activeDrawer.kind === 'conflict') renderConflictDrawer(title, body, activeDrawer.incidentId);
    else if (activeDrawer.kind === 'chronicle') renderChronicleDrawer(title, body);
    else if (activeDrawer.kind === 'settings') renderSettingsDrawer(title, body);
  }

  function renderPlotDrawer(titleEl, body, plotId) {
    const plot = (world?.plots ?? []).find((p) => p.id === plotId);
    if (!plot) {
      titleEl.textContent = '地块信息';
      body.appendChild(el(doc, 'p', 'drawer-note', '未找到该地块数据。'));
      return;
    }
    titleEl.textContent = `${plot.name || '城邦地块'} (${plot.id})`;
    const cond = plot.condition;

    if (cond === 'ruin') {
      body.appendChild(el(doc, 'p', 'drawer-note', '这是一片震后倾颓的古希腊废墟。派遣民工清理它，可回收一批木材与石料，并腾出平整的待建空地。'));
      const btn = el(doc, 'button', 'drawer-btn primary', '清理废墟（消耗 15 银币，回收木材与石料）');
      btn.type = 'button';
      btn.addEventListener('click', () => {
        send('clear-ruin', { plotId });
        closeDrawer();
      });
      body.appendChild(btn);
      return;
    }

    if (cond === 'underconstruction') {
      body.appendChild(el(doc, 'p', 'drawer-note', `工匠正在脚手架上赶工建造「${plot.name}」，当前进度 ${Math.round(plot.progress ?? 0)}%。完工后将自动入驻市民并开始产出。`));
      return;
    }

    if (cond === 'empty') {
      body.appendChild(el(doc, 'p', 'drawer-note', '平整好的空地！从下方 14 类古希腊城邦建筑中挑选一座动工兴建：'));
      const grid = el(doc, 'div', 'catalog-grid');
      for (const spec of buildingCatalog) {
        const item = el(doc, 'div', 'catalog-item');
        item.appendChild(el(doc, 'div', 'catalog-name', spec.name));
        item.appendChild(el(doc, 'div', 'catalog-summary', spec.desc ?? spec.summary ?? ''));
        item.appendChild(el(doc, 'div', 'catalog-cost', `造价：银 ${spec.silver} · 木 ${spec.timber} · 石 ${spec.stone} · 居住 ${spec.housing}人`));
        const buildBtn = el(doc, 'button', 'drawer-btn primary compact', `兴建${spec.name}`);
        buildBtn.type = 'button';
        buildBtn.addEventListener('click', () => {
          send('build-plot', { plotId, kind: spec.kind ?? spec.slug });
          closeDrawer();
        });
        item.appendChild(buildBtn);
        grid.appendChild(item);
      }
      body.appendChild(grid);
      return;
    }

    // 已建成 / 受损建筑
    body.appendChild(el(doc, 'p', 'drawer-note', `当前等级：Lv.${plot.level ?? 1} / 3 · 建筑完好度：${Math.round(plot.health ?? 100)}%`));
    const row = el(doc, 'div', 'drawer-actions');
    if ((plot.level ?? 1) < 3) {
      const upBtn = el(doc, 'button', 'drawer-btn primary', `扩建升级至 Lv.${(plot.level ?? 1) + 1}`);
      upBtn.type = 'button';
      upBtn.addEventListener('click', () => {
        send('upgrade-plot', { plotId });
        closeDrawer();
      });
      row.appendChild(upBtn);
    }
    if (cond === 'damaged' || (plot.health ?? 100) < 95) {
      const repBtn = el(doc, 'button', 'drawer-btn', '修缮受损墙体');
      repBtn.type = 'button';
      repBtn.addEventListener('click', () => {
        send('repair-plot', { plotId });
        closeDrawer();
      });
      row.appendChild(repBtn);
    }
    body.appendChild(row);
  }

  function renderShipDrawer(titleEl, body) {
    const ship = world?.merchantShip;
    const shipTitle = ship?.originName ?? ship?.shipName;
    titleEl.textContent = shipTitle ? `异邦商船 · 来自${shipTitle}` : '港口异邦商船';
    if (!ship?.docked) {
      body.appendChild(el(doc, 'p', 'drawer-note', '港湾此刻尚无远航商船停靠。商船每隔数日会乘风靠岸，届时可在此出售工艺品并购入急需建材。'));
      return;
    }
    body.appendChild(el(doc, 'p', 'drawer-note', `商船正泊于栈桥西侧（将于第 ${ship.leavesOnDay} 日起锚离港）。今日行市：收购工艺品 ${ship.craftBuyPrice ?? 18} 银/件。`));
    const actions = [
      ['sell_crafts', '出售 10 工艺品 → 换取丰厚银币'],
      ['buy_timber', '购入 20 木材（消耗 35 银币）'],
      ['buy_stone', '购入 20 石料（消耗 40 银币）'],
      ['buy_food', '购入 25 粮食（消耗 30 银币）'],
    ];
    const col = el(doc, 'div', 'drawer-stack');
    for (const [act, label] of actions) {
      const b = el(doc, 'button', 'drawer-btn primary', label);
      b.type = 'button';
      b.addEventListener('click', () => send('trade-ship', { action: act }));
      col.appendChild(b);
    }
    body.appendChild(col);
  }

  function renderCivicDrawer(titleEl, body) {
    titleEl.textContent = '城邦政事 · 法令、事件与派系';

    // 1. 派系格局
    const factions = world?.factions ?? {};
    const facBar = el(doc, 'div', 'faction-row');
    for (const [k, label] of Object.entries(FACTION_LABEL)) {
      facBar.appendChild(el(doc, 'span', 'faction-pill', `${label}：${Math.round(factions[k] ?? 50)}`));
    }
    body.appendChild(facBar);

    // 2. 待处理 AI 导演事件
    const events = (world?.events ?? []).filter((e) => !e.resolved);
    body.appendChild(el(doc, 'h3', 'drawer-sub', `当前城邦事件（${events.length}）`));
    if (events.length === 0) {
      body.appendChild(el(doc, 'p', 'drawer-note', '城中此刻暂无待决紧急事件。随城邦运转，AI 导演会动态生成新的风波与调查线索。'));
    } else {
      for (const ev of events) {
        const box = el(doc, 'div', 'event-box');
        box.appendChild(el(doc, 'div', 'event-title', ev.title));
        box.appendChild(el(doc, 'p', 'event-desc', ev.summary ?? ev.description ?? ''));
        const clues = ev.clues ?? [];
        if (clues.length > 0) {
          const foundCount = clues.filter((c) => c.found).length;
          box.appendChild(el(doc, 'div', 'event-clue', foundCount > 0 ? `✓ 已勘查现场线索 (${foundCount}/${clues.length})，处置收益提升` : '★ 城中街头散落着发光线索卷轴，可先实地勘查'));
        }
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

    // 3. 活动冲突快捷入口
    const conflicts = (world?.conflicts ?? []).filter((c) => !c.resolved);
    if (conflicts.length > 0) {
      body.appendChild(el(doc, 'h3', 'drawer-sub', `正在发生的街头/城防冲突（${conflicts.length}）`));
      for (const c of conflicts) {
        const box = el(doc, 'div', 'event-box warn');
        box.appendChild(el(doc, 'div', 'event-title', c.title || c.summary || '城邦冲突'));
        if (c.cause) box.appendChild(el(doc, 'p', 'event-desc', `起因：${c.cause}`));
        const row = el(doc, 'div', 'drawer-actions');
        if (String(c.kind).toLowerCase() === 'raid') {
          const b = el(doc, 'button', 'drawer-btn primary compact', '吹响号角督战击退');
          b.type = 'button';
          b.addEventListener('click', () => send('resolve-conflict', { incidentId: c.id, action: 'defend' }));
          row.appendChild(b);
        } else {
          const b1 = el(doc, 'button', 'drawer-btn primary compact', '亲自上前劝架调停');
          b1.type = 'button';
          b1.addEventListener('click', () => send('resolve-conflict', { incidentId: c.id, action: 'mediate' }));
          row.appendChild(b1);
          box.appendChild(el(doc, 'p', 'event-desc', '若无人调停，巡逻卫兵赶到并警告无效后将自行依法逮捕并押送城北监牢。'));
        }
        box.appendChild(row);
        body.appendChild(box);
      }
    }

    // 4. 城邦政策（无需辩论，直接颁布并引发各阶层民意反应）
    const activeDecrees = new Set(world?.activeDecrees ?? []);
    body.appendChild(el(doc, 'h3', 'drawer-sub', '城邦政策（消耗政治点数与物资颁布，将影响各阶层民意）'));
    const decGrid = el(doc, 'div', 'catalog-grid');
    for (const d of decreeCatalog) {
      const enacted = activeDecrees.has(d.id);
      const item = el(doc, 'div', enacted ? 'catalog-item enacted' : 'catalog-item');
      item.appendChild(el(doc, 'div', 'catalog-name', enacted ? `${d.title}（已施行）` : d.title));
      item.appendChild(el(doc, 'div', 'catalog-summary', d.summary));
      const row = el(doc, 'div', 'drawer-actions');
      if (!enacted) {
        const b1 = el(doc, 'button', 'drawer-btn primary compact', '颁布政策');
        b1.type = 'button';
        b1.addEventListener('click', () => send('enact-decree', { decreeId: d.id }));
        row.append(b1);
      }
      item.appendChild(row);
      decGrid.appendChild(item);
    }
    body.appendChild(decGrid);
  }

  function renderConflictDrawer(titleEl, body, incidentId) {
    const c = (world?.conflicts ?? []).find((x) => x.id === incidentId && !x.resolved);
    titleEl.textContent = '现场处置';
    if (!c) {
      body.appendChild(el(doc, 'p', 'drawer-note', '这场风波已经平息。'));
      return;
    }
    const isRaid = String(c.kind).toLowerCase() === 'raid';
    titleEl.textContent = c.title || (isRaid ? '北城门海盗劫掠！' : '街头冲突现场');
    if (c.cause) body.appendChild(el(doc, 'div', 'event-clue', `事件起因：${c.cause}`));
    body.appendChild(el(doc, 'p', 'drawer-note', c.summary || c.title || (isRaid ? '海盗正冲击北城门，城墙弓箭手与巡逻卫兵正在奋力迎战！' : '两位市民在街头爆发口角并推搡起来，路人已赶去通知巡逻卫兵。')));
    const row = el(doc, 'div', 'drawer-actions');
    if (isRaid) {
      const b = el(doc, 'button', 'drawer-btn primary', '吹响号角督战击退海盗');
      b.type = 'button';
      b.addEventListener('click', () => { send('resolve-conflict', { incidentId: c.id, action: 'defend' }); closeDrawer(); });
      row.appendChild(b);
    } else {
      const b1 = el(doc, 'button', 'drawer-btn primary', '上前劝架平息争端（提升民心与人际）');
      b1.type = 'button';
      b1.addEventListener('click', () => { send('resolve-conflict', { incidentId: c.id, action: 'mediate' }); closeDrawer(); });
      row.appendChild(b1);
      body.appendChild(el(doc, 'p', 'drawer-note', '巡逻卫兵闻讯赶到后会先举矛警告；若滋事者拒不停手，卫兵将自主依法逮捕并押送城北「城邦监牢」，无需执政官亲自下令抓捕。'));
    }
    body.appendChild(row);
  }

  function renderChronicleDrawer(titleEl, body) {
    titleEl.textContent = chronicleData?.title ?? `《${world?.cityName ?? '城邦'}编年史》`;
    if (chronicleData?.ethos) {
      body.appendChild(el(doc, 'div', 'chronicle-ethos', `城邦精神定评：${chronicleData.ethos}`));
    }
    const narrative = chronicleData?.text || '这座城邦仍在书写自己的篇章——随着灾后重建、政策治理与海陆防务推进，AI 史官将为你执笔专属的《城邦编年史》。';
    for (const para of String(narrative).split(/\n+/).filter(Boolean)) {
      body.appendChild(el(doc, 'p', 'chronicle-para', para));
    }
    const entries = chronicleData?.entries ?? world?.story?.entries ?? [];
    if (entries.length) {
      body.appendChild(el(doc, 'h3', 'drawer-sub', '历史大事记'));
      const list = el(doc, 'ul', 'chronicle-list');
      for (const e of entries) {
        const line = typeof e === 'string'
          ? e
          : `第 ${e.day ?? '?'} 日 · ${e.title ?? ''}${e.detail ? `：${e.detail}` : ''}`;
        list.appendChild(el(doc, 'li', null, line));
      }
      body.appendChild(list);
    }
    if (world?.story?.endingUnlocked && !world?.story?.endlessMode) {
      const btn = el(doc, 'button', 'drawer-btn primary', '步入无尽沙盒纪元，继续治理城邦');
      btn.type = 'button';
      btn.addEventListener('click', () => { send('enter-endless'); closeDrawer(); });
      body.appendChild(btn);
    }
  }

  function renderSettingsDrawer(titleEl, body) {
    titleEl.textContent = '城邦游戏设置 · 供应商模型配置';
    body.appendChild(el(doc, 'p', 'drawer-note', '直接为当前城邦切换高并发快模型与强叙事模型。所有市民心智、流言舆论、敌军战术指挥与政务顾问均实时活跃，保存后立即生效。'));

    if (!settingsState) {
      body.appendChild(el(doc, 'p', 'drawer-note', '正在读取模型与供应商配置……'));
      return;
    }
    if (!settingsDraft) resetSettingsDraft();
    const providers = settingsState.providers ?? [];

    const buildModelSection = (sectionTitle, providerKey, modelKey, placeholder, withConcurrency) => {
      const sec = el(doc, 'div', 'settings-section');
      sec.appendChild(el(doc, 'h3', 'settings-section-title', sectionTitle));
      const grid = el(doc, 'div', 'settings-grid');

      grid.appendChild(el(doc, 'span', 'settings-label', '供应商'));
      const provSelect = el(doc, 'select', 'settings-select');
      provSelect.dataset.role = providerKey;
      if (providers.length === 0) {
        const opt = el(doc, 'option', null, '（尚未配置任何供应商，请先点击下方「管理应用供应商」）');
        opt.value = '';
        provSelect.appendChild(opt);
      } else {
        for (const p of providers) {
          const opt = el(doc, 'option', null, p.name || p.id);
          opt.value = p.id;
          if (p.id === settingsDraft[providerKey]) opt.selected = true;
          provSelect.appendChild(opt);
        }
      }
      grid.appendChild(provSelect);

      grid.appendChild(el(doc, 'span', 'settings-label', '模型 ID'));
      const split = el(doc, 'div', 'settings-split');
      const modelSelect = el(doc, 'select', 'settings-select');
      modelSelect.dataset.role = `${modelKey}Select`;
      const modelInput = el(doc, 'input', 'settings-input');
      modelInput.type = 'text';
      modelInput.dataset.role = modelKey;
      modelInput.placeholder = placeholder;
      modelInput.value = settingsDraft[modelKey] ?? '';

      const populateModels = (provId, autoPickIfEmpty) => {
        modelSelect.replaceChildren();
        const placeholderOpt = el(doc, 'option', null, '从供应商模型列表选取……');
        placeholderOpt.value = '';
        modelSelect.appendChild(placeholderOpt);
        const prov = providers.find((p) => p.id === provId);
        const list = Array.isArray(prov?.models) ? prov.models : [];
        for (const mid of list) {
          const opt = el(doc, 'option', null, mid);
          opt.value = mid;
          if (mid === settingsDraft[modelKey]) opt.selected = true;
          modelSelect.appendChild(opt);
        }
        if (autoPickIfEmpty && list.length > 0 && (!settingsDraft[modelKey] || !list.includes(settingsDraft[modelKey]))) {
          settingsDraft[modelKey] = list[0];
          modelInput.value = list[0];
          modelSelect.value = list[0];
        }
      };
      populateModels(settingsDraft[providerKey], false);

      provSelect.addEventListener('change', () => {
        settingsDraft[providerKey] = provSelect.value;
        populateModels(provSelect.value, true);
      });
      modelSelect.addEventListener('change', () => {
        if (modelSelect.value) {
          settingsDraft[modelKey] = modelSelect.value;
          modelInput.value = modelSelect.value;
        }
      });
      modelInput.addEventListener('input', () => {
        settingsDraft[modelKey] = modelInput.value;
      });
      split.append(modelSelect, modelInput);
      grid.appendChild(split);

      if (withConcurrency) {
        grid.appendChild(el(doc, 'span', 'settings-label', '最大并发路数'));
        const row = el(doc, 'div', 'settings-range-row');
        const range = el(doc, 'input', 'settings-range');
        range.type = 'range';
        range.min = '4';
        range.max = '24';
        range.step = '2';
        range.value = String(settingsDraft.fastMaxConcurrency);
        const valEl = el(doc, 'span', 'settings-range-val', `${settingsDraft.fastMaxConcurrency} 路并发`);
        range.addEventListener('input', () => {
          settingsDraft.fastMaxConcurrency = Number(range.value) || 10;
          valEl.textContent = `${settingsDraft.fastMaxConcurrency} 路并发`;
        });
        row.append(range, valEl);
        grid.appendChild(row);
      }

      sec.appendChild(grid);
      body.appendChild(sec);
    };

    buildModelSection(
      '① 高并发快模型（市民心智 · 街头群戏 · 流言舆论 · 智能敌军指挥 · 政策预演）',
      'fastProviderId',
      'fastModel',
      '输入或选择快速高并发模型（如 Flash / Mini）',
      true,
    );
    buildModelSection(
      '② 强叙事与战略顾问模型（雅典娜顾问 · 外交危机导演 · 史诗战报与编年史）',
      'narrativeProviderId',
      'narrativeModel',
      '输入或选择强写作与推理模型',
      false,
    );

    const paceSec = el(doc, 'div', 'settings-section');
    paceSec.appendChild(el(doc, 'h3', 'settings-section-title', '③ 默认城邦时间流速'));
    const pills = el(doc, 'div', 'settings-pills');
    const paceBtns = [
      { scale: 1, label: '1× 正常昼夜' },
      { scale: 2, label: '2× 加速建造与剧情' },
    ].map(({ scale, label }) => {
      const b = el(doc, 'button', settingsDraft.defaultTimeScale === scale ? 'settings-pill active' : 'settings-pill', label);
      b.type = 'button';
      b.addEventListener('click', () => {
        settingsDraft.defaultTimeScale = scale;
        for (const item of paceBtns) item.btn.classList.toggle('active', item.scale === scale);
      });
      pills.appendChild(b);
      return { scale, btn: b };
    });
    paceSec.appendChild(pills);
    body.appendChild(paceSec);

    // ④ V2 城邦自主、难度、画面与默认镜头偏好
    const prefSec = el(doc, 'div', 'settings-section');
    prefSec.appendChild(el(doc, 'h3', 'settings-section-title', '④ 城邦自主与体验偏好'));
    const prefGrid = el(doc, 'div', 'settings-grid');

    const addPillRow = (labelText, draftKey, choices) => {
      prefGrid.appendChild(el(doc, 'span', 'settings-label', labelText));
      const row = el(doc, 'div', 'settings-pills');
      const btns = choices.map(({ val, text }) => {
        const b = el(doc, 'button', settingsDraft[draftKey] === val ? 'settings-pill active' : 'settings-pill', text);
        b.type = 'button';
        b.addEventListener('click', () => {
          settingsDraft[draftKey] = val;
          for (const it of btns) it.btn.classList.toggle('active', it.val === val);
        });
        row.appendChild(b);
        return { val, btn: b };
      });
      prefGrid.appendChild(row);
    };

    addPillRow('AI 自主活跃度', 'aiAutonomyLevel', [
      { val: 'low', text: '低调省流' },
      { val: 'normal', text: '标准活跃' },
      { val: 'high', text: '高度鲜活' },
    ]);
    addPillRow('城邦挑战难度', 'difficulty', [
      { val: 'gentle', text: '轻松建城' },
      { val: 'standard', text: '标准史诗' },
      { val: 'siege', text: '铁血围城' },
    ]);
    addPillRow('3D 画面品质', 'graphicsQuality', [
      { val: 'medium', text: '均衡流畅' },
      { val: 'high', text: '高清精细' },
    ]);
    addPillRow('默认视角模式', 'defaultCameraMode', [
      { val: 'strategy', text: '自由战略镜头' },
      { val: 'avatar', text: '执政官漫步' },
    ]);

    prefSec.appendChild(prefGrid);
    body.appendChild(prefSec);

    if (settingsState.feedback) {
      body.appendChild(el(doc, 'div', settingsState.feedbackIsError ? 'settings-feedback error' : 'settings-feedback', settingsState.feedback));
    }

    const footer = el(doc, 'div', 'settings-footer');
    const provBtn = el(doc, 'button', 'drawer-btn', '管理应用供应商');
    provBtn.type = 'button';
    provBtn.addEventListener('click', () => send('open-app-providers'));

    const rightBtns = el(doc, 'div', 'drawer-actions');
    const cancelBtn = el(doc, 'button', 'drawer-btn', '取消');
    cancelBtn.type = 'button';
    cancelBtn.addEventListener('click', closeDrawer);

    const saveBtn = el(doc, 'button', 'drawer-btn primary', '保存并激活');
    saveBtn.type = 'button';
    saveBtn.addEventListener('click', () => {
      send('save-settings', {
        fastProviderId: String(settingsDraft.fastProviderId ?? '').trim(),
        fastModel: String(settingsDraft.fastModel ?? '').trim(),
        fastMaxConcurrency: Number(settingsDraft.fastMaxConcurrency) || 10,
        narrativeProviderId: String(settingsDraft.narrativeProviderId ?? '').trim(),
        narrativeModel: String(settingsDraft.narrativeModel ?? '').trim(),
        defaultTimeScale: Number(settingsDraft.defaultTimeScale) >= 1.5 ? 2 : 1,
        aiAutonomyLevel: settingsDraft.aiAutonomyLevel || 'normal',
        difficulty: settingsDraft.difficulty || 'standard',
        graphicsQuality: settingsDraft.graphicsQuality || 'high',
        defaultCameraMode: settingsDraft.defaultCameraMode || 'strategy',
      });
    });

    rightBtns.append(cancelBtn, saveBtn);
    footer.append(provBtn, rightBtns);
    body.appendChild(footer);
  }

  return {
    setCatalogs,
    applyWorld,
    applyTick,
    applySettings,
    pushToast,
    pushFeed,
    openDrawer,
    closeDrawer,
    openChronicle,
    get isDrawerOpen() { return activeDrawer != null; },
    get activeDrawerKind() { return activeDrawer?.kind ?? null; },
  };
}
