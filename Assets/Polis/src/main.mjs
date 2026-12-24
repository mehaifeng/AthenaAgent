// 雅典娜的城邦（独立古希腊 AI 城邦游戏）前端主入口。
// 实时模式（mode=live）由应用内嵌 WebView 承载，与 C# 通过 bridge.mjs 交换封闭纯游戏协议；
// 美术审查模式（?gallery=<id>）单独渲染任意一件程序化资产。
import { createGame } from './game.mjs';
import { createTalk } from './talk.mjs';
import { createHud } from './hud.mjs';
import { createV2Toolbar } from './ui/v2-toolbar.mjs';
import { createMinimap } from './ui/minimap.mjs';
import { createDemoFloodedMapV2, createDemoCatalogV2, createDemoPolicyCatalogV2 } from './world/demo-v2.mjs';
import { isTypingTarget } from './controls.mjs';
import { connectHost } from './bridge.mjs';
import { createRelationsView } from './relations-view.mjs';
import { relationsView } from './relations.mjs';

const params = new URLSearchParams(location.search);
const live = params.get('mode') === 'live';
const status = { ready: false, errors: [], phase: 'boot', mode: live ? 'live' : 'standalone' };
window.__polis = status;
const record = (msg) => status.errors.push(String(msg));
window.addEventListener('error', (e) => record(e.message));
window.addEventListener('unhandledrejection', (e) => record(e.reason?.stack ?? e.reason));

let host = null;
let failedReported = false;
function fail(reason, error) {
  const detail = String(error?.stack ?? error?.message ?? error ?? '').slice(0, 4000);
  record(detail || reason);
  document.title = 'error';
  if (live && host && !failedReported) {
    failedReported = true;
    host.send('failed', { reason, detail });
  }
  const box = document.getElementById('error');
  if (box) {
    box.hidden = false;
    const d = box.querySelector('.detail');
    if (d) d.textContent = `${reason}: ${error?.message ?? error ?? ''}`;
  }
}

let liveGame = null;
let talk = null;
let hud = null;
let v2Toolbar = null;
let minimap = null;
let lastMinimapWall = 0;
let relationsPanel = null;
let lang = params.get('lang') ?? 'zh-CN';

const epoch = performance.now();
const clock = () => performance.now() - epoch;
let visible = true;
let loopRunning = false;
let lastRender = -Infinity;
let lastWall = performance.now();
const backlog = [];

const relationsOpen = () => !!relationsPanel?.isOpen;

function relationsContent(game) {
  return relationsView(game.relations, game.relationsPeople(), game.ui);
}

function toggleRelations(game) {
  if (relationsOpen()) {
    relationsPanel.close();
  } else {
    relationsPanel.open(relationsContent(game), game.ui);
    talk?.setSuppressed(true);
  }
}

function refreshRelations(game) {
  if (relationsOpen()) relationsPanel.update(relationsContent(game), game.ui);
}

function dismissTopmost(game) {
  if (relationsOpen()) { relationsPanel.close(); return; }
  if (hud?.isDrawerOpen) { hud.closeDrawer(); return; }
  if (talk?.isOpen || talk?.mode !== 'speak') { talk.close(); return; }
  game.dismiss();
}

function sentLocally(type, fields) {
  (window.__polisSent ??= []).push({ v: 1, type, ...fields });
  return false;
}

function wake() {
  if (!liveGame || loopRunning) return;
  loopRunning = true;
  requestAnimationFrame(liveLoop);
}

let walkedOnce = false;
function updateHint() {
  const el = document.getElementById('hint');
  if (!el || !liveGame) return;
  if (liveGame.playerMoving) walkedOnce = true;
  const ui = liveGame.ui;
  const show = !walkedOnce && !!liveGame.world && !talk?.isOpen && !hud?.isDrawerOpen && !relationsOpen();
  const text = show ? (document.hasFocus() ? ui.controlsHint : ui.focusHint) : '';
  if (el.textContent !== text) el.textContent = text;
  if (el.hidden !== !show) el.hidden = !show;
}

function liveLoop(wall) {
  const fps = liveGame.policy(visible && !document.hidden);
  status.fps = fps;
  if (fps === 0) {
    loopRunning = false;
    status.paused = true;
    return;
  }
  status.paused = false;
  if (wall - lastRender >= 1000 / fps - 2) {
    const dt = Math.min(100, wall - lastWall);
    lastWall = wall;
    lastRender = wall;
    try {
      liveGame.frame(clock(), dt, wall);
      if (minimap && liveGame.worldDoc && wall - lastMinimapWall >= 80) {
        lastMinimapWall = wall;
        minimap.render(liveGame.worldDoc, liveGame.getCameraState?.(), wall);
      }
      updateHint();
    } catch (e) {
      loopRunning = false;
      fail('runtime', e);
      return;
    }
  }
  requestAnimationFrame(liveLoop);
}

function liveHandlers() {
  const whenReady = (fn) => (m) => (liveGame ? fn(m) : backlog.push(() => fn(m)));
  return {
    init: whenReady((m) => {
      lang = m.lang ?? lang;
      liveGame.setTables(m.tables ?? {});
      talk?.setTables(liveGame.ui);
      hud?.setCatalogs({ buildings: m.buildingCatalog, decrees: m.decreeCatalog, policiesV2: m.policyCatalogV2 });
      if (Array.isArray(m.buildingCatalogV2)) v2Toolbar?.setCatalog(m.buildingCatalogV2);
      if (m.assets && Object.keys(m.assets).length > 0) liveGame.setAssetManifest(m.assets).then(wake, (e) => record(e?.stack ?? e));
      wake();
    }),
    world: whenReady((m) => {
      liveGame.loadWorld(m);
      hud?.applyWorld(m);
      v2Toolbar?.refreshOnWorldUpdate?.();
      wake();
    }),
    'world-tick': whenReady((m) => {
      liveGame.applyWorldTick(m);
      hud?.applyTick(m);
      v2Toolbar?.refreshOnWorldUpdate?.();
      wake();
    }),
    'time-scale': whenReady((m) => {
      if (liveGame.worldDoc) {
        liveGame.worldDoc.timeScale = m.scale;
        hud?.applyWorld(liveGame.worldDoc);
      }
      wake();
    }),
    'npc-plans': whenReady((m) => {
      liveGame.applyNpcPlans(m.plans ?? []);
      wake();
    }),
    citizens: whenReady((m) => {
      liveGame.setCitizensPayload(m);
      refreshRelations(liveGame);
      wake();
    }),
    relations: whenReady((m) => {
      liveGame.setRelations(m);
      refreshRelations(liveGame);
      wake();
    }),
    talk: whenReady((m) => {
      liveGame.setTalk(m);
      wake();
    }),
    'ambient-end': whenReady((m) => {
      liveGame.endAmbient(m);
      wake();
    }),
    'chorus-end': whenReady((m) => {
      liveGame.endChorus(m);
      wake();
    }),
    'knock-reply': whenReady((m) => {
      liveGame.setKnockReply(m);
      wake();
    }),
    'call-out-reply': whenReady((m) => {
      liveGame.setCallOutReply(m);
      wake();
    }),
    toast: whenReady((m) => {
      hud?.pushToast(m.text, !!m.warn);
      wake();
    }),
    chronicle: whenReady((m) => {
      hud?.openChronicle(m);
      wake();
    }),
    'settings-state': whenReady((m) => {
      hud?.applySettings(m);
      talk?.setSuppressed(hud?.isDrawerOpen || relationsOpen() || !!liveGame?.hasOpenPanel);
      wake();
    }),
    visibility: (m) => {
      visible = !!m.visible;
      status.visible = visible;
      wake();
    },
    onUnknown: (m) => record(`unknown host message: ${m?.type}`),
    onError: (e) => record(e?.stack ?? e),
  };
}

async function main() {
  status.phase = 'webgl';
  const probe = document.createElement('canvas').getContext('webgl2');
  if (!probe) throw new Error('当前环境不支持 WebGL 2，无法渲染 3D 古希腊城邦');
  probe.getExtension('WEBGL_lose_context')?.loseContext();

  if (params.get('gallery')) {
    status.phase = 'gallery';
    const { runGallery } = await import('./gallery.mjs');
    return runGallery({ params, status });
  }

  status.phase = 'build';
  const send = (type, fields = {}) => (host ? host.send(type, fields) : sentLocally(type, fields));

  talk = createTalk(document.getElementById('talk'), {
    send: (type, fields = {}) => send(type, type === 'chat' && fields.who ? { ...fields, ...(liveGame?.stateOf(fields.who) ?? {}) } : fields),
    onOpen: () => liveGame?.releaseKeys(),
    onLent: (event, info) => liveGame?.lentEvent(event, info),
    onSpeak: (parsed) => { liveGame?.speak(parsed); wake(); },
  });
  window.__polisTalk = talk;

  hud = createHud({
    hudEl: document.getElementById('polis-hud'),
    objectiveEl: document.getElementById('polis-objective'),
    alertsEl: document.getElementById('polis-alerts'),
    drawerEl: document.getElementById('polis-drawer'),
    tickerEl: document.getElementById('polis-ticker'),
    send,
    onOpenRelations: () => { toggleRelations(liveGame); wake(); },
    onFocusPoint: (wx, wz) => { liveGame?.focusPoint(wx, wz); wake(); },
    onApplySettings: (st) => {
      if (st?.graphicsQuality) liveGame?.setGraphicsQuality?.(st.graphicsQuality);
    },
    onOpenDrawer: () => {
      liveGame?.releaseKeys();
      talk?.setSuppressed(true);
      wake();
    },
    onCloseDrawer: () => {
      talk?.setSuppressed(relationsOpen() || !!liveGame?.hasOpenPanel);
      wake();
    },
  });
  window.__polisHud = hud;

  v2Toolbar = createV2Toolbar({
    containerEl: document.getElementById('polis-v2-ui'),
    send,
    getGame: () => liveGame,
    onChatCitizen: (c) => {
      talk?.openChat({ id: c.id, name: String(c.name ?? c.id).slice(0, 4), bust: null, door: false });
      wake();
    },
  });
  window.__polisV2Toolbar = v2Toolbar;

  const game = createGame({
    params,
    status,
    send,
    onTalk: () => { talk.openAthena(); wake(); },
    onUiBlocked: (blocked) => talk?.setSuppressed(blocked),
    modalOpen: () => relationsOpen() || hud.isDrawerOpen,
    topInset: 96,
    defaultView: 'player',
    talkOpen: () => !!talk?.isOpen,
    onChat: (target) => { talk.openChat(target); wake(); },
    onChatReplied: (id) => {
      if ((talk.lentTo?.kind === 'chat' || talk.lentTo?.kind === 'athena') && talk.lentTo.id === id) talk.resumeLent();
    },
    onLendEnd: (kind) => { if (talk?.lentTo?.kind === kind) talk.endLent(); },
    onOpenPlot: (plotId) => { hud.openDrawer({ kind: 'plot', plotId }); talk.setSuppressed(true); wake(); },
    onOpenShip: () => { hud.openDrawer({ kind: 'ship' }); talk.setSuppressed(true); wake(); },
    onOpenCivic: () => { hud.openDrawer({ kind: 'civic' }); talk.setSuppressed(true); wake(); },
    onOpenConflict: (incidentId) => { hud.openDrawer({ kind: 'conflict', incidentId }); talk.setSuppressed(true); wake(); },
    onFeedEntry: (text, kind, speaker) => hud?.pushFeed(text, kind, speaker),
    onSelectEntity: (hit) => { v2Toolbar?.renderInspector(hit); wake(); },
    onToolChange: (st) => { v2Toolbar?.applyToolState(st); wake(); },
    onCameraModeChange: (mode) => {
      document.body.classList.toggle('v2-strategy', mode === 'strategy');
      v2Toolbar?.applyCameraMode(mode);
      wake();
    },
    onMapLensChange: (lens) => {
      minimap?.setActiveLens(lens);
      wake();
    },
    onOverviewChange: (active) => {
      minimap?.setOverviewActive(active);
      wake();
    },
  });
  liveGame = game;
  window.__polisGame = game;

  const minimapEl = document.getElementById('polis-minimap');
  if (minimapEl) {
    minimap = createMinimap({
      containerEl: minimapEl,
      onSelectLens: (lens) => { game.setMapLens(lens); wake(); },
      onFocusPoint: (wx, wz) => { game.focusPoint(wx, wz); wake(); },
      onToggleOverview: () => { game.toggleStrategicOverview(); wake(); },
    });
    window.__polisMinimap = minimap;
  }

  relationsPanel = createRelationsView(document.getElementById('relations'), {
    onClose: () => {
      talk?.setSuppressed(hud?.isDrawerOpen || !!liveGame?.hasOpenPanel);
      wake();
    },
  });
  window.__polisRelations = relationsPanel;

  window.addEventListener('resize', () => game.resize());

  window.addEventListener('keydown', (e) => {
    if (e.isComposing || e.keyCode === 229) return;
    // Escape 优先在全局捕获处理：无论焦点是否在输入框或输入框因等待回复被禁用，按 Esc 都能稳定退出对话/面板
    if (e.key === 'Escape') {
      e.preventDefault();
      dismissTopmost(game);
      talk.setSuppressed(hud.isDrawerOpen || relationsOpen());
      wake();
      return;
    }
    if (isTypingTarget(e.target)) return;
    if (e.key === 'Enter' && !e.shiftKey && !e.metaKey && !e.ctrlKey && !e.altKey) {
      if (!hud.isDrawerOpen && !relationsOpen()) {
        e.preventDefault();
        talk.open({ focus: true });
        wake();
      }
      return;
    }
  });

  if (live) {
    document.body.classList.add('live');
    host = connectHost(liveHandlers());
    for (const run of backlog.splice(0)) run();
    status.phase = 'ready';
    status.ready = true;
    document.title = 'ready';
    host.send('ready');
    wake();
  } else {
    // 浏览器独立预览/测试模式：载入 V2 洪灾废墟开局世界（0 道路、破败广场、2 完好民宅 6 幸存者、7 处废墟、6 处积水、藤蔓豁口城墙）
    const demoCatalogV2 = createDemoCatalogV2();
    v2Toolbar.setCatalog(demoCatalogV2);
    hud.setCatalogs({ policiesV2: createDemoPolicyCatalogV2() });
    const demoMapV2 = createDemoFloodedMapV2();
    game.loadWorld({
      slotId: 'preview-v2', cityName: '艾吉翁', seed: 42, day: 1, hour: 9.4, season: 'spring', weather: 'clear', timeScale: 1,
      politicalPower: 24,
      maxPolicySlots: 3,
      domesticOrder: { summary: '街巷安稳', activeFires: 0, unrestRisk: 0.12 },
      militaryStance: 'patrol',
      fleet: [],
      activeSiege: null,
      cameraMode: 'strategy',
      mapV2: demoMapV2,
      resources: { silver: 160, food: 107, timber: 65, stone: 45, metal: 14, crafts: 10, morale: 58, renown: 10, defense: 18 },
      factions: { merchants: 55, artisans: 60, elders: 62, farmers: 58 },
      activeDecrees: [], merchantShip: { docked: false, shipName: '米利都商船', leavesOnDay: 0 },
      onboarding: { step: 0, completed: false, hint: '洪水退去后的城邦百废待兴：点击底部工具栏自由建造民宅、铺设道路、清理废墟或疏通积水' },
      story: { act: 1, ethos: '灾后余生', endingUnlocked: false, endlessMode: false, entries: [] },
      plots: [], events: [], rumors: [], conflicts: [],
    });
    hud.applyWorld(game.worldDoc);
    minimap?.render(game.worldDoc, game.getCameraState?.(), performance.now());
    status.phase = 'ready';
    status.ready = true;
    document.title = 'ready';
    wake();
  }
}

main().catch((err) => fail('boot', err));
