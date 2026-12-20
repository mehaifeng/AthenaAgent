// 雅典娜的城邦（独立古希腊 AI 城邦游戏）前端主入口。
// 实时模式（mode=live）由应用内嵌 WebView 承载，与 C# 通过 bridge.mjs 交换封闭纯游戏协议；
// 美术审查模式（?gallery=<id>）单独渲染任意一件程序化资产。
import { createGame } from './game.mjs';
import { createTalk } from './talk.mjs';
import { createHud } from './hud.mjs';
import { createIntroDirector } from './intro.mjs';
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
let intro = null;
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
  if (intro?.active) { intro.skip(); return; }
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
  const show = !walkedOnce && !!liveGame.world && !intro?.active && !talk?.isOpen && !hud?.isDrawerOpen && !relationsOpen();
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
      hud?.setCatalogs({ buildings: m.buildingCatalog, decrees: m.decreeCatalog });
      if (m.assets && Object.keys(m.assets).length > 0) liveGame.setAssetManifest(m.assets).then(wake, (e) => record(e?.stack ?? e));
      wake();
    }),
    world: whenReady((m) => {
      liveGame.loadWorld(m);
      hud?.applyWorld(m);
      wake();
    }),
    'world-tick': whenReady((m) => {
      liveGame.applyWorldTick(m);
      hud?.applyTick(m);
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
    debate: whenReady((m) => {
      liveGame.setDebate(m);
      wake();
    }),
    'debate-crowd': whenReady((m) => {
      liveGame.setDebateCrowd(m);
      wake();
    }),
    toast: whenReady((m) => {
      hud?.pushToast(m.text, !!m.warn);
      wake();
    }),
    'play-intro': whenReady((m) => {
      intro?.start(performance.now(), { cityName: m.cityName, lang });
      talk?.setSuppressed(true);
      wake();
    }),
    chronicle: whenReady((m) => {
      hud?.openChronicle(m);
      wake();
    }),
    'settings-state': whenReady((m) => {
      hud?.applySettings(m);
      talk?.setSuppressed(hud?.isDrawerOpen || relationsOpen() || !!intro?.active || !!liveGame?.hasOpenPanel);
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

  intro = createIntroDirector(document.getElementById('polis-intro'), {
    onComplete: () => {
      talk?.setSuppressed(false);
      send('intro-complete');
      wake();
    },
  });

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
    drawerEl: document.getElementById('polis-drawer'),
    tickerEl: document.getElementById('polis-ticker'),
    send,
    onOpenRelations: () => { toggleRelations(liveGame); wake(); },
    onOpenDrawer: () => {
      liveGame?.releaseKeys();
      talk?.setSuppressed(true);
      wake();
    },
    onCloseDrawer: () => {
      talk?.setSuppressed(relationsOpen() || !!intro?.active || !!liveGame?.hasOpenPanel);
      wake();
    },
  });
  window.__polisHud = hud;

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
    onDebate: (options) => { talk.openDebate(options); wake(); },
    onDebateWaiting: (statusText) => { talk.setWaitingStatus(statusText); wake(); },
    onLendEnd: (kind) => { if (talk?.lentTo?.kind === kind) talk.endLent(); },
    onOpenPlot: (plotId) => { hud.openDrawer({ kind: 'plot', plotId }); talk.setSuppressed(true); wake(); },
    onOpenShip: () => { hud.openDrawer({ kind: 'ship' }); talk.setSuppressed(true); wake(); },
    onOpenCivic: () => { hud.openDrawer({ kind: 'civic' }); talk.setSuppressed(true); wake(); },
    onOpenConflict: (incidentId) => { hud.openDrawer({ kind: 'conflict', incidentId }); talk.setSuppressed(true); wake(); },
    onFeedEntry: (text, kind, speaker) => hud?.pushFeed(text, kind, speaker),
    introDirector: intro,
  });
  liveGame = game;
  window.__polisGame = game;

  relationsPanel = createRelationsView(document.getElementById('relations'), {
    onClose: () => {
      talk?.setSuppressed(hud?.isDrawerOpen || !!intro?.active || !!liveGame?.hasOpenPanel);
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
      talk.setSuppressed(hud.isDrawerOpen || relationsOpen() || intro.active);
      wake();
      return;
    }
    if (isTypingTarget(e.target)) return;
    if (e.key === 'Enter' && !e.shiftKey && !e.metaKey && !e.ctrlKey && !e.altKey) {
      if (!intro.active && !hud.isDrawerOpen && !relationsOpen()) {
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
    // 浏览器独立预览/测试模式：载入默认演示城邦数据
    const demoPlots = [
      { id: 'p_0_-1', x: 0, z: -1, condition: 'healthy', kind: 'house', level: 1, progress: 100, health: 100, name: '神庙街民居' },
      { id: 'p_-1_-1', x: -1, z: -1, condition: 'healthy', kind: 'bakery', level: 1, progress: 100, health: 100, name: '麦香面包房' },
      { id: 'p_1_-1', x: 1, z: -1, condition: 'healthy', kind: 'pottery', level: 1, progress: 100, health: 100, name: '红绘陶坊' },
      { id: 'p_1_1', x: 1, z: 1, condition: 'healthy', kind: 'barracks', level: 1, progress: 100, health: 100, name: '港口卫戍营' },
      { id: 'p_2_1', x: 2, z: 1, condition: 'ruin', kind: 'warehouse', level: 1, progress: 0, health: 20, name: '倾颓旧货栈' },
      { id: 'p_2_-1', x: 2, z: -1, condition: 'empty', kind: null, level: 1, progress: 0, health: 100, name: '待建空地' },
    ];
    game.loadWorld({
      slotId: 'preview', cityName: '艾吉翁演示城邦', seed: 42, day: 1, hour: 10.5, season: 'spring', weather: 'clear', timeScale: 1,
      resources: { silver: 180, food: 120, timber: 65, stone: 55, crafts: 20, morale: 74, renown: 25, defense: 30 },
      factions: { merchants: 50, artisans: 52, elders: 55 },
      activeDecrees: [], merchantShip: { docked: true, shipName: '罗德岛号', leavesOnDay: 4 },
      onboarding: { introCompleted: true, step: 0, completed: false, hint: '前往广场与雅典娜交谈' },
      story: { act: 1, ethos: '新兴之邦', endingUnlocked: false, endlessMode: false, entries: [] },
      plots: demoPlots, events: [], rumors: [], conflicts: [],
    });
    hud.applyWorld(game.worldDoc);
    status.phase = 'ready';
    status.ready = true;
    document.title = 'ready';
    wake();
  }
}

main().catch((err) => fail('boot', err));
