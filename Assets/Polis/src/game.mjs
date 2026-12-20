// 独立古希腊城邦 3D 实时游戏引擎：场景、昼夜四季天气、城防战斗与街头执法、AI 自主市民规划、
// 多路并发街头闲聊、雅典娜神圣顾问交谈、公民大会辩论、30 秒开场播片与地块建造交互。
// 彻底脱离工作区文件夹、会话卷轴展馆、橄榄林、群岛海图、Agent 委托与工具审批。
import * as THREE from '../vendor/three.bundle.mjs';
import { OrbitControls } from '../vendor/three.bundle.mjs';
import { createLayout, pointAlong, polyLength, PLAYER_SPEED, SPEED, ATHENA_STRIDE } from './layout.mjs';
import {
  VIEW, VIEW_MODES, RUN_FACTOR, MOVE_KEYS, nextView, moveDirection, slide, deadZoneShift, turnToward, isTypingTarget,
} from './controls.mjs';
import { createAthena, stepProgress, ATHENA } from './athena.mjs';
import { planCitizen, citizenAt, newScheduleClock, scheduleClock, holdSchedule, resumeSchedule, separate, assignTiers, pickChat, nextChatAfter, settleStations, TOWN } from './citizens.mjs';
import { MARKET, marketGeometry, assignVendors } from './market.mjs';
import { debateStage, assignAudience, supportersCount, DEBATE, bubbleExcerpt } from './debate.mjs';
import { DOOR } from './doors.mjs';
import {
  readRelations, EMPTY_RELATIONS, attitudeOf, greetingStyle, canChat, chatPreference, CHORUS, reactionOf, pickResponders, FACING_REACTIONS,
} from './relations.mjs';
import { createRenderer } from './render.mjs';
import { createOverlay } from './overlay.mjs';
import { makeMaterials, setNightWindows } from './art/materials.mjs';
import { setLampNight } from './art/lamps.mjs';
import { swellHeight } from './art/water.mjs';
import { createAssetLibrary } from './art/assets.mjs';
import { setClothWind } from './art/rig.mjs';
import { craftFor, craftSite, CRAFT_REFERENCE_HEIGHT } from './art/crafts.mjs';
import { windAt } from './art/springs.mjs';
import { countrySpot } from './art/countryside.mjs';
import { ONE_SHOT_MS, oneShotDone, KNOCK_MS } from './art/poses.mjs';
import { buildWorld, PUBLIC_NAMES } from './world.mjs';
import { framePolicy } from './frame-policy.mjs';
import { createWeatherSystem } from './weather.mjs';
import { createCombatDirector, resolveStreetConflictRoles } from './combat.mjs';

const CAMERA = { distance: 300, elevation: 33, azimuth: 45 };
export const BOAT_TRIP = Object.freeze({ periodMs: 180_000, tripMs: 20_000, offsetMs: 45_000 });
export const SPEAK_RADIUS = 7.5;
export const MAX_CONCURRENT_AMBIENT = 3; // 高并发快模型池支持全城同时多组街头闲聊
export const ATHENA_CHAT_EVERY_MS = 65_000;
export const KNOCK = Object.freeze({ answerMs: KNOCK_MS, replyWaitMs: 2500, callWaitMs: 1500, lingerMs: 15_000, leaveDistance: 12, maxGuests: 2 });
export const ATHENA_HOVER_ANCHOR = Object.freeze(new THREE.Vector3(0, -0.6, 0));
export const INTERACT_KEY = 'KeyE';
export const ASK_TIMEOUT_MS = 30_000;
export const SPEECH = Object.freeze({ holdMs: 4200, perCharMs: 90, fadeMs: 420, dotMs: 360 });
const SAVE_PLAYER_MS = 900;
const NEAR_ATHENA = 2.6;

export const UI_ZH = Object.freeze({
  dismiss: '知道了',
  close: '收起',
  viewLabel: '视角',
  viewFree: '自由',
  viewPlayer: '跟着你',
  viewAthena: '跟着雅典娜',
  viewFreeTip: '左键拖动旋转视角，右键拖动平移，滚轮缩放',
  controlsHint: 'WASD / 方向键漫步（Shift 奔跑）· 拖动转视角 · 靠近人/地块/物件按 E 互动 · Enter 当街发言',
  focusHint: '点一下城邦画面即可用键盘漫步',
  athenaHere: '雅典娜在这边',
  interactKey: 'E',
  interactTalk: '与雅典娜交谈（顾问）',
  interactResident: '和{name}说话',
  interactCitizen: '和{name}说话',
  interactBema: '登上讲台辩论',
  interactBoard: '查看布告栏（法令与事件）',
  interactShip: '与异邦商船交易',
  interactProp: '互动：{name}',
  interactClue: '勘查线索：{name}',
  interactConflict: '处置现场冲突',
  interactRuin: '清理废墟：{name}',
  interactEmpty: '规划并兴建建筑',
  interactPlot: '管理建筑：{name}',
  interactKnock: '敲「{name}」的门',
  talkName: '雅典娜',
  talkIdle: '守护女神正倾听你的治理方略',
  athenaThinking: '雅典娜正在思索回音……',
  talkPlaceholder: '向雅典娜请教城邦局势、民心或建城建议……',
  talkSend: '交谈',
  talkHint: 'Enter 发送 · Esc 告辞',
  speakName: '执政官',
  speakIdle: '在街上说点什么，附近市民会听见并接话',
  speakPlaceholder: '对街上的市民说点什么……',
  speakSend: '说',
  speakHint: 'Enter 发言 · Esc 收起 · 走到雅典娜或市民身边按 E 单独交谈',
  citizenChat: '聊几句',
  chatStatus: '和{name}聊天',
  chatPlaceholder: '对{name}说……',
  chatWaiting: '{name}正在思索……',
  chatSend: '说',
  chatHint: 'Enter 说 · Esc 告辞',
  askTimeout: '对方想了想，微微一笑没有作声。',
  athenaName: '雅典娜',
  citizenInfoTrade: '{trade} · {age} · 性子{temper}',
  citizenInfoHome: '住在「{home}」',
  citizenInfoNightOwl: '夜里也常出门',
  ageYoung: '年轻',
  ageAdult: '壮年',
  ageOld: '年长',
  bemaTitle: '公民大会讲台',
  bemaBody: '提出议题，你站正方，雅典娜站反方，辩论三轮，由市民陪审团投票表决。',
  bemaRecord: '历史战绩：{wins} 胜 {losses} 负 {ties} 平',
  bemaPropose: '提出辩论议题',
  debateName: '公民大会辩论',
  debateMotionStatus: '你站正方，雅典娜站反方',
  debateMotionPlaceholder: '提出城邦辩论议题……',
  debateArguePlaceholder: '第 {round} / {rounds} 轮：陈述你的论点……',
  debateArgueStatus: '议题：{motion}',
  debateSend: '陈述',
  debateHint: 'Enter 陈述 · Esc 休会',
  debateAthenaThinking: '雅典娜正在组织反驳……',
  debateJudging: '市民陪审团正在商议表决……',
  debateRound: '第 {round} / {rounds} 轮',
  debateYou: '执政官',
  debateAthena: '雅典娜',
  debateVotes: '陪审团：正方 {you} 票，反方 {athena} 票',
  debateYouWin: '公民大会通过了你的主张！',
  debateAthenaWins: '公民大会赞同了雅典娜的观点',
  debateTie: '双方势均力敌，平局休会',
  debateClose: '结束辩论',
  doorTitle: '{name}的门',
  doorPickHint: '屋里有人。你要找谁？',
  doorPick: '找这位',
  doorCall: '请他出来',
  doorTalk: '隔着门说话',
  doorLeave: '算了',
  doorNobody: '（屋里没有人应门）',
  knockSound: '咚、咚',
  doorChatStatus: '隔着门和{name}说话',
  doorChatPlaceholder: '隔着门对{name}说……',
  doorChatWaiting: '门里的{name}在想……',
  relationsButton: '人际',
  relationsTitle: '城邦人际图谱',
  relationsToYou: '市民如何看待执政官',
  relationsPick: '点击一位市民，查看其立场缘由与社交圈。',
  relationsEmpty: '城邦尚无居民。',
  relationsFriends: '志同道合',
  relationsRivals: '颇有嫌隙',
  relationsNone: '（暂无）',
  relationsWhy: '因为：{why}',
  relationsWhyTwo: '因为：{a}，{b}',
  relationsResidents: '城邦名宿',
  relationsCitizens: '城邦市民',
  relationsIndoors: '在屋内',
  bandClose: '亲近',
  bandFriendly: '友好',
  bandNeutral: '寻常',
  bandCool: '冷淡',
  bandHostile: '敌视',
  relationsAthena: '怎么看雅典娜：{band}',
  regardClose: '无比敬重',
  regardFriendly: '敬重',
  regardNeutral: '平常心',
  regardCool: '心存疑虑',
  regardHostile: '不以为然',
  whyWarm: '生性热络',
  whyPrickly: '脾气倔强',
  whyNature: '本性如此',
  whyChats: '常与你交谈',
  whyAnnoyed: '曾受扰恼',
  whyBusy: '城邦日渐兴旺',
  whyNeglected: '对治理颇有微词',
  whyIdle: '无所事事',
  whyPious: '敬重神明',
  whyDoubting: '不轻信神谕',
  whyReverent: '心怀虔诚',
  whyDefiant: '不喜约束',
  whyTrade: '行会立场使然',
  whyAge: '阅历使然',
  residentTitle: '{trade}{name}',
});

export const MARKET_ZH = Object.freeze({
  marketHawkBread: '刚出炉的面包，还热着呢！|大麦饼、小麦面包，都有！|新烤的芝麻饼，尝一个？',
  marketHawkPottery: '上好的陶罐，敲起来当当响！|油瓶、水罐、酒碗，都是自家窑里烧的！|看看这釉色，城里找不出第二家！',
  marketHawkCloth: '细羊毛织的布，又软又厚！|看看这花纹，织了整整一个月！|做件新袍子吧，过节穿正好！',
  marketHawkSandals: '结实的凉鞋，走到斯巴达都不坏！|量脚做鞋，包你合脚！|皮子是新鞣的，闻闻这味儿！',
  marketHawkGrain: '新磨的面粉，细得像雪！|大麦、小麦，论斗卖！|磨坊里刚磨的，还带着麦香！',
  marketHawkWood: '木碗木勺，轻便又耐用！|结实的板凳，坐一辈子！|橄榄木雕的，纹路多漂亮！',
  marketHawkGoods: '什么都有，过来看看！|油灯、篮子、针线，样样齐全！|远道运来的货，就这几件！',
  marketHawkOil: '头道橄榄油，香得很！|上好的葡萄酒，兑上水正好喝！|油和酒，论罐卖也论勺卖！',
  marketHawkProduce: '新摘的无花果，甜着呢！|葡萄、橄榄、卷心菜，都是今早地里的！|石榴熟了，红得跟火似的！',
  marketHawkFish: '今早刚上岸的鱼，鲜着呢！|沙丁鱼、金枪鱼，便宜卖了！|鱼要趁早买，过了晌午可就没了！',
  marketPitch: '喜欢就拿起来看看。|这是今天最好的一批。|你眼光真好，这个卖得最快。',
  marketAsk: '这个怎么卖？|这个多少钱？|这些一共要多少？',
  marketPrice: '两个奥波尔。|三个奥波尔，不还价。|一个德拉克马拿走。|给你算一个奥波尔吧。',
  marketHaggle: '便宜点吧？|太贵了，少算一点。|我是老主顾了，便宜些嘛。',
  marketConcede: '好吧好吧，就当交个朋友。|行，看你诚心，便宜你了。',
  marketRefuse: '这已经是最低价了。|不能再少了，本钱都不够。',
  marketThanks: '拿好，慢走！|多谢惠顾，下回再来！|用得好再来啊！',
  marketBought: '谢啦！|正是我想要的。|家里人准喜欢。',
  marketPass: '我再转转。|下回再说吧。|算了，不太合适。',
});

export const CITIZEN_ZH = Object.freeze({
  greet: '你好呀。|日安。|又见面了。|今天天气不错。|你也出来走走？',
  greetWarm: '是你呀！今天气色真好。|哎，你来啦！|见到你真高兴。|快过来坐坐！|正想着你呢。',
  ...MARKET_ZH,
});

export function speechAlpha(saying, now, keep = false) {
  if (!saying) return 0;
  if (saying.typing || saying.doneAt == null || keep) return 1;
  const hold = SPEECH.holdMs + SPEECH.perCharMs * [...String(saying.text ?? '')].length;
  const left = saying.doneAt + hold - now;
  return Math.max(0, Math.min(1, left / SPEECH.fadeMs));
}

export function thinkingDots(now) {
  return '·'.repeat(1 + (Math.floor(now / SPEECH.dotMs) % 3));
}

const fillText = (template, vars) => String(template ?? '').replace(/\{(\w+)\}/g, (_, k) => vars[k] ?? '');

export function citizenInfoLines(data, ui) {
  const age = ui[`age${String(data.age ?? 'adult').replace(/^./, (c) => c.toUpperCase())}`] ?? ui.ageAdult;
  const lines = [];
  if (data.tradeName) lines.push(fillText(ui.citizenInfoTrade, { trade: data.tradeName, age, temper: data.temper ?? '' }).replace(/ · (性子)?$/, ''));
  if (data.homeName) lines.push(fillText(ui.citizenInfoHome, { home: data.homeName }));
  if (data.nightOwl) lines.push(ui.citizenInfoNightOwl);
  return lines;
}

const PARCEL_CARRY = Object.freeze({ side: 'R', grip: 'both', prop: 'parcel' });

export function createGame({
  params,
  status,
  send,
  onTalk = null,
  onUiBlocked = null,
  onViewChange = null,
  modalOpen = () => false,
  topInset = 60,
  defaultView = 'player',
  talkOpen = () => false,
  onChat = null,
  onChatReplied = null,
  onLendEnd = null,
  onDebate = null,
  onDebateWaiting = null,
  onOpenPlot = null,
  onOpenShip = null,
  onOpenCivic = null,
  onOpenConflict = null,
  onFeedEntry = null,
  introDirector = null,
  renderer = null,
  materials = null,
  overlay: overlayOverride = null,
}) {
  const R = renderer ?? createRenderer({
    canvas: document.getElementById('scene'),
    ao: params.get('ao') !== '0',
    shadows: params.get('shadows') !== '0',
    grade: params.get('grade') === '1',
    accent: params.get('accent') !== '0',
    preserveDrawingBuffer: params.get('shot') === '1' || !!params.get('gallery'),
  });
  const M = materials ?? makeMaterials();
  const overlay = overlayOverride ?? createOverlay(document.getElementById('overlay'));
  const weatherSys = createWeatherSystem(R.scene, R);
  let assets = createAssetLibrary(M);
  const autoArrest = (incidentId) => send('resolve-conflict', { incidentId, action: 'arrest' });
  let combat = createCombatDirector(R.scene, assets, M, { onFeedEntry, onAutoArrest: autoArrest });
  status.assets = assets.report;

  let ui = { ...UI_ZH };
  let publicNames = { ...PUBLIC_NAMES };
  let citizenWords = { ...CITIZEN_ZH };

  // —— 城邦实时状态 ——
  let worldDoc = null;
  let slotKey = null;
  let layout = null;
  let world = null;
  let athenaBrain = null;
  let marketGeo = null;
  let stageInfo = null;

  let residentsData = [];
  let citizensData = { street: [], indoors: [], guards: [], census: null };
  let relations = EMPTY_RELATIONS;
  let citizenTiers = new Map();

  // 多路并发街头闲聊（最多 MAX_CONCURRENT_AMBIENT 组同时进行）
  const activeAmbients = new Map(); // pairKey → { a, b, start }
  const chatCooldown = new Map();
  let nextChatPickAt = 0;
  let athenaChatAt = -Infinity;

  let greeting = null;
  const greetedAt = new Map();
  let convo = null; // { id, sentAt }
  const sayings = new Map(); // speakerId → { text, typing, at, doneAt }
  let mine = null; // { text, at, doneAt }
  const listeners = new Map();
  const doorSayings = new Map();
  let knocking = null;
  let debate = null;
  let debateRecord = { wins: 0, losses: 0, ties: 0 };
  const audienceOf = new Map();
  let crowdQueue = [];

  // 面板（居民卡片、市民卡片、辩论讲台、敲门面板）
  let openPanel = null;
  let nearestTarget = null;
  let lastWall = performance.now();
  let lastInputAt = -Infinity;
  let lastRenderNight = -1;
  let isNightSky = false;
  let nightSince = null;
  let dawnAfter = null;
  const _projTmp = new THREE.Vector3();
  const _anchorTmp = new THREE.Vector3();

  function inView(x, z, y = 1.0) {
    _projTmp.set(x, y, z).project(R.camera);
    return _projTmp.x >= -1.14 && _projTmp.x <= 1.14 && _projTmp.y >= -1.14 && _projTmp.y <= 1.14 && _projTmp.z <= 1;
  }

  // —— 玩家与相机控制（固定跟随角色视角：可旋转与缩放镜头，彻底移除自由平移和视角切换） ——
  const playerPos = new THREE.Vector3(0, 0, 12);
  let playerYaw = Math.PI;
  let playerMoving = false;
  let playerMovedAt = 0;
  let playerSavedAt = 0;
  let playerDirty = false;
  let playerWalkDist = 0;
  let athenaWalkDist = 0;
  let debatePlayerPath = null;
  let debatePlayerIdx = 0;
  let debateAthenaPath = null;
  let debateAthenaIdx = 0;
  const follow = 'player';

  const keys = new Set();
  const controls = new OrbitControls(R.camera, R.renderer.domElement);
  controls.enableDamping = true;
  controls.dampingFactor = 0.1;
  controls.enablePan = false;
  controls.minZoom = 0.45;
  controls.maxZoom = 2.6;
  controls.maxPolarAngle = Math.PI / 2 - 0.14;
  controls.minPolarAngle = 0.28;
  controls.target.set(0, 0, 0);

  function placeCamera(target, azimuthDeg = CAMERA.azimuth, elevationDeg = CAMERA.elevation) {
    const az = THREE.MathUtils.degToRad(azimuthDeg);
    const el = THREE.MathUtils.degToRad(elevationDeg);
    const r = CAMERA.distance;
    R.camera.position.set(
      target.x + r * Math.cos(el) * Math.sin(az),
      target.y + r * Math.sin(el),
      target.z + r * Math.cos(el) * Math.cos(az),
    );
    R.camera.lookAt(target);
  }
  placeCamera(controls.target);

  controls.addEventListener('start', () => {
    lastInputAt = performance.now();
  });
  controls.addEventListener('change', () => {
    lastInputAt = performance.now();
  });

  // —— 键盘与点击事件 ——
  function releaseKeys() {
    keys.clear();
  }

  window.addEventListener('keydown', (e) => {
    lastInputAt = performance.now();
    if (introDirector?.active) {
      if (e.key === 'Escape' || e.code === 'Space') {
        e.preventDefault();
        introDirector.skip();
      }
      return;
    }
    if (isTypingTarget(e.target) || e.isComposing) return;
    if (modalOpen()) return;
    if (e.code in MOVE_KEYS || e.code === 'ShiftLeft' || e.code === 'ShiftRight') {
      if (debate?.active) return; // 辩论进行中禁止玩家用方向键脱离双讲台辩论场景
      keys.add(e.code);
      return;
    }
    if (e.code === INTERACT_KEY && !e.repeat) {
      if (debate?.active) return; // 辩论进行中屏蔽 E 交互，避免切出辩论场景
      e.preventDefault();
      interactNearest();
    }
  });
  window.addEventListener('keyup', (e) => keys.delete(e.code));
  window.addEventListener('blur', releaseKeys);

  R.renderer.domElement.addEventListener('pointerdown', (e) => {
    lastInputAt = performance.now();
    if (introDirector?.active) return;
    const hitId = overlay.hit(e.clientX, e.clientY);
    if (!hitId) return;
    e.stopPropagation();
    handleOverlayClick(hitId);
  });
  R.renderer.domElement.addEventListener('wheel', () => { lastInputAt = performance.now(); }, { passive: true });

  function handleOverlayClick(id) {
    if (id === 'panel-close' || id === 'debate-close') {
      openPanel = null;
      if (id === 'debate-close' && debate?.active) {
        send('debate-end');
        debate = null;
        audienceOf.clear();
        debatePlayerPath = null;
        debateAthenaPath = null;
        onLendEnd?.('debate');
      }
      syncUiBlocked();
      return;
    }
    if (id === 'bema-propose') {
      openPanel = null;
      syncUiBlocked();
      onDebate?.({ stage: 'motion', round: 1, rounds: 3, id: 'debate' });
      return;
    }
    if (id === 'citizen-chat' && openPanel?.targetId) {
      openCitizenChat(openPanel.targetId, false);
      return;
    }
    if (id.startsWith('citizen-chat:')) {
      openCitizenChat(id.slice('citizen-chat:'.length), false);
      return;
    }
    if (id.startsWith('door-pick:')) {
      const cid = id.slice('door-pick:'.length);
      const person = citizensData.indoors.find((x) => x.id === cid);
      const name = person?.name ?? cid;
      openPanel = {
        type: 'door',
        title: openPanel?.title ?? fillText(ui.doorTitle, { name: '' }),
        lines: [`门里应声的是 ${name}（${person?.tradeName ?? '市民'}）。`],
        bust: 'player',
        picked: cid,
        canCall: true,
        canTalk: true,
      };
      return;
    }
    if (id === 'door-talk' && openPanel?.picked) {
      openCitizenChat(openPanel.picked, true);
      return;
    }
    if (id.startsWith('door-talk:')) {
      openCitizenChat(id.slice('door-talk:'.length), true);
      return;
    }
    if (id === 'door-call' && openPanel?.picked) {
      send('call-out', { who: openPanel.picked });
      openPanel = null;
      syncUiBlocked();
      return;
    }
    if (id.startsWith('door-call:')) {
      const cid = id.slice('door-call:'.length);
      send('call-out', { who: cid });
      openPanel = null;
      syncUiBlocked();
      return;
    }
    if (id === 'resident-chat' && openPanel?.targetId) {
      const kind = openPanel.targetId;
      const r = residentsData.find((x) => x.kind === kind);
      openPanel = null;
      syncUiBlocked();
      onChat?.({ id: `resident:${kind}`, name: r?.name ?? kind, bust: kind, door: false });
      convo = { id: `resident:${kind}`, sentAt: 0 };
      return;
    }
    if (id.startsWith('resident-chat:')) {
      const kind = id.slice('resident-chat:'.length);
      const r = residentsData.find((x) => x.kind === kind);
      openPanel = null;
      syncUiBlocked();
      onChat?.({ id: `resident:${kind}`, name: r?.name ?? kind, bust: kind, door: false });
      convo = { id: `resident:${kind}`, sentAt: 0 };
    }
  }

  function openCitizenChat(cid, throughDoor) {
    const cit = world?.citizens?.get(cid);
    const data = cit?.data ?? citizensData.indoors.find((x) => x.id === cid);
    if (!data) return;
    openPanel = null;
    syncUiBlocked();
    convo = { id: cid, sentAt: 0 };
    onChat?.({ id: cid, name: data.name ?? cid, bust: cit?.look?.bust ?? null, door: throughDoor });
  }

  function syncUiBlocked() {
    onUiBlocked?.(!!openPanel || !!introDirector?.active || modalOpen());
  }

  // —— 加载或更新独立世界 ——
  function loadWorld(doc) {
    if (!doc) return;
    const isNewSlot = !world || slotKey !== doc.slotId;
    worldDoc = doc;

    if (isNewSlot) {
      slotKey = doc.slotId;
      if (world) world.dispose();
      combat.dispose();
      combat = createCombatDirector(R.scene, assets, M, { onFeedEntry, onAutoArrest: autoArrest });

      layout = createLayout(doc);
      world = buildWorld(R.scene, doc, layout, M, { names: publicNames, assets });
      M.water?.userData?.water?.update({ shores: world.waterShores, circles: world.waterCircles });
      const marketPlot = layout.plots.get('market');
      marketGeo = marketPlot ? marketGeometry(marketPlot.cx, marketPlot.cz, marketPlot.yaw ?? 0) : null;
      stageInfo = debateStage({
        bema: world.agora.userData.bema,
        center: { x: 0, z: 0 },
        walkable: layout.walkable,
        dais: world.agora.userData.dais,
      });
      athenaBrain = createAthena({ travelMs: layout.travelMs, home: 'agora:0', startAt: performance.now(), seed: doc.seed ?? 7 });

      // 玩家初始位置：存档记录位置或港口栈桥入口
      const px = Number.isFinite(doc.player?.x) ? doc.player.x : 0;
      const pz = Number.isFinite(doc.player?.z) ? doc.player.z : layout.quayZ - 2.0;
      playerPos.set(px, world.groundAt(px, pz) + 0.012, pz);
      world.player.position.copy(playerPos);
      if (Number.isFinite(doc.player?.zoom)) {
        R.camera.zoom = Math.max(0.45, Math.min(2.6, doc.player.zoom));
        R.camera.updateProjectionMatrix();
      }
      controls.target.set(playerPos.x, 0, playerPos.z);
      placeCamera(controls.target);

      status.city = { key: slotKey, plots: doc.plots?.length ?? 0 };
    } else {
      world.syncPlots(doc.plots ?? []);
    }

    world.setMerchantShipDocked(!!doc.merchantShip?.docked, doc.merchantShip?.originName ?? doc.merchantShip?.shipName);
    world.setBoard((doc.events ?? []).filter((e) => !e.resolved).length);
    world.syncClues(doc.events ?? []);
    if (citizensData.guards?.length) combat.syncGuards(citizensData.guards, world);
  }

  function applyWorldTick(tick) {
    if (!worldDoc || !tick) return;
    let plots = worldDoc.plots;
    if (Array.isArray(tick.plots) && tick.plots.length && Array.isArray(worldDoc.plots)) {
      const byId = new Map(tick.plots.map((p) => [p.id, p.progress]));
      plots = worldDoc.plots.map((p) => (byId.has(p.id) ? { ...p, progress: byId.get(p.id) } : p));
    }
    worldDoc = {
      ...worldDoc,
      day: tick.day ?? worldDoc.day,
      hour: tick.hour ?? worldDoc.hour,
      season: tick.season ?? worldDoc.season,
      weather: tick.weather ?? worldDoc.weather,
      plots,
      resources: tick.resources ?? worldDoc.resources,
      merchantShip: tick.merchantShip ?? worldDoc.merchantShip,
      story: tick.story ? { ...worldDoc.story, ...tick.story } : worldDoc.story,
      conflicts: tick.conflicts ?? worldDoc.conflicts,
      events: tick.events ?? worldDoc.events,
      rumors: tick.rumors ?? worldDoc.rumors,
    };
    if (world) {
      if (Array.isArray(tick.plots) && tick.plots.length) world.syncPlots(worldDoc.plots ?? []);
      world.setMerchantShipDocked(!!worldDoc.merchantShip?.docked, worldDoc.merchantShip?.originName ?? worldDoc.merchantShip?.shipName);
      world.setBoard((worldDoc.events ?? []).filter((e) => !e.resolved).length);
      world.syncClues(worldDoc.events ?? []);
    }
  }

  /** 应用 C# 高并发快模型批量推来的 NPC 自主意图规划（情绪、思考台词、去往地点）。 */
  function applyNpcPlans(plans) {
    if (!world || !Array.isArray(plans)) return;
    const now = performance.now();
    let bubbleShown = 0;
    let feedShown = 0;
    for (const p of plans) {
      const cid = p.id ?? p.citizenId;
      const cit = cid ? world.citizens.get(cid) : null;
      if (!cit) continue;
      cit.aiMood = p.mood ?? cit.aiMood;
      cit.aiGoal = p.goal ?? cit.aiGoal;
      cit.aiTarget = p.site ?? p.destination ?? null;
      const line = p.line ?? p.speech;
      if (!line) continue;
      const pos = cit.figure?.root?.position;
      const nearCam = pos && Math.hypot(pos.x - controls.target.x, pos.z - controls.target.z) <= 22;
      if (nearCam && bubbleShown < 1 && !sayings.has(cid) && Math.random() < 0.25) {
        sayings.set(cid, { text: line, typing: false, at: now, doneAt: now, ambient: true });
        bubbleShown++;
      } else if (feedShown < 2 && onFeedEntry) {
        onFeedEntry(line, 'speech', cit.data?.name ?? '市民');
        feedShown++;
      }
    }
  }

  function setCitizensPayload(payload) {
    citizensData = {
      street: payload?.street ?? [],
      indoors: payload?.indoors ?? [],
      guards: payload?.guards ?? [],
      census: payload?.census ?? null,
    };
    residentsData = payload?.residents ?? residentsData;
    if (!world) return;
    world.setResidents(residentsData, (kind) => residentsData.find((r) => r.kind === kind)?.name ?? kind);
    world.setCitizens(citizensData.street);
    combat.syncGuards(citizensData.guards, world);
    planAllCitizens();
  }

  function planAllCitizens() {
    if (!world || !layout) return;
    const vendorAssign = marketGeo ? assignVendors(citizensData.street) : { byStall: new Map(), byId: new Map() };
    const neighbours = [...world.buildings.keys()];
    const ctxLayout = {
      sitePoint: layout.sitePoint,
      route: layout.route,
      walkable: layout.walkable,
      hasSite: layout.hasSite,
      neighbours,
      doorFor: world.doorFor,
      workSpot: (site, seed, slot) => {
        if (site === 'pasture' || site === 'fields') return countrySpot(layout, site, seed, slot);
        if (site === 'harbor') {
          const z = layout.quayZ + 5.5 + ((seed >>> 0) % 4) * 1.4;
          const p = { x: -0.95, z };
          return layout.walkable(p) ? { ...p, yaw: -Math.PI / 2, via: [{ x: 0, z: layout.quayZ + 1.5 }, { x: 0, z }] } : null;
        }
        return null;
      },
    };
    const plannedList = [];
    for (const c of world.citizens.values()) {
      const craft = craftFor(c.data.trade, c.data.seed);
      const stallIdx = vendorAssign.byId.get(c.id);
      const stallGeo = stallIdx != null ? marketGeo?.[stallIdx] : null;
      const vendor = stallGeo
        ? { stall: stallIdx, x: stallGeo.vendor.x, z: stallGeo.vendor.z, yaw: stallGeo.vendor.yaw, via: stallGeo.via }
        : null;
      const spec = {
        ...c.data,
        slot: c.data.workSlot ?? c.data.slot ?? null,
        vendor,
        craft: craft.craft
          ? { ...craft, site: craftSite(craft, c.data.seed), scale: (c.look?.spec?.height ?? CRAFT_REFERENCE_HEIGHT) / CRAFT_REFERENCE_HEIGHT }
          : null,
      };
      c.plan = planCitizen(spec, ctxLayout);
      c.clock = c.clock ?? newScheduleClock();
      plannedList.push(c.plan);
    }
    settleStations(plannedList);
    for (const c of world.citizens.values()) {
      world.setStation(c.id, c.plan?.craft?.home?.station ?? null);
    }
  }

  function setRelations(rel) {
    relations = rel ? readRelations(rel) : EMPTY_RELATIONS;
  }

  function setTalk(msg) {
    const now = performance.now();
    const who = msg.who;
    if (!who) return;
    if (msg.done) {
      sayings.set(who, { text: msg.text ?? '', typing: false, at: now, doneAt: now });
      if (convo?.id === who) onChatReplied?.(who);
      if (who === 'athena') onChatReplied?.('athena');
    } else {
      sayings.set(who, { text: msg.text ?? '', typing: !msg.text, at: now, doneAt: null });
    }
  }

  function endAmbient(msg) {
    const key = [msg.a, msg.b].sort().join('|');
    activeAmbients.delete(key);
    nextChatPickAt = Math.max(nextChatPickAt, nextChatAfter(msg?.status ?? 'ok', performance.now()));
  }

  function endChorus() {
    const now = performance.now();
    for (const l of listeners.values()) l.until = Math.min(l.until, now + 2600);
  }

  function setKnockReply(msg) {
    if (!knocking) return;
    const answering = msg.who ?? [];
    if (answering.length === 0) {
      doorSayings.set(knocking.doorId, { text: ui.doorNobody, at: performance.now(), doneAt: performance.now() });
      knocking = null;
      return;
    }
    if (answering.length === 1) {
      const cid = answering[0];
      const person = citizensData.indoors.find((x) => x.id === cid);
      const name = person?.name ?? cid;
      openPanel = {
        type: 'door',
        title: fillText(ui.doorTitle, { name: knocking.buildingName }),
        lines: [`门里应声的是 ${name}（${person?.tradeName ?? '市民'}）。`],
        bust: 'player',
        picked: cid,
        canCall: true,
        canTalk: true,
      };
    } else {
      const people = answering.slice(0, 4).map((cid) => {
        const person = citizensData.indoors.find((x) => x.id === cid);
        const name = person?.name ?? cid;
        return { id: cid, line: `${name}（${person?.tradeName ?? '市民'}）` };
      });
      openPanel = {
        type: 'door',
        title: fillText(ui.doorTitle, { name: knocking.buildingName }),
        lines: [ui.doorPickHint],
        bust: 'player',
        people,
      };
    }
    syncUiBlocked();
    knocking = null;
  }

  function setCallOutReply(msg) {
    if (!msg.out) return;
    const now = performance.now();
    sayings.set(msg.who, { text: '我这就出来！', typing: false, at: now, doneAt: now });
  }

  function setDebate(msg) {
    if (msg.record) debateRecord = msg.record;
    if (!msg.active) {
      debate = null;
      audienceOf.clear();
      debatePlayerPath = null;
      debateAthenaPath = null;
      onLendEnd?.('debate');
      return;
    }
    const wasActive = !!debate?.active;
    debate = msg;
    openPanel = null;
    syncUiBlocked();
    keys.clear();
    if (!wasActive && world && stageInfo) {
      // 辩论开启时，为玩家与雅典娜分别规划 A* 路线，自动走向双讲台各自位置
      const nav = world.navigator;
      debatePlayerPath = nav ? nav.findPath(playerPos, stageInfo.you) : [{ x: playerPos.x, z: playerPos.z }, stageInfo.you];
      debatePlayerIdx = 1;
      debateAthenaPath = nav ? nav.findPath(world.athena.position, stageInfo.athena) : [{ x: world.athena.position.x, z: world.athena.position.z }, stageInfo.athena];
      debateAthenaIdx = 1;
    }
    const phase = String(msg.phase ?? '').toLowerCase();
    if (phase === 'waitingforyou' || phase === 'awaitingyourargument' || phase === 'open') {
      onDebate?.({
        stage: 'argue',
        round: msg.round ?? 1,
        rounds: msg.totalRounds ?? 3,
        motion: msg.motion ?? '',
        decreeId: msg.decreeId ?? null,
        id: msg.id ?? 'debate',
      });
    } else if (phase === 'waitingforjury') {
      onDebateWaiting?.(ui.debateJudging);
    } else if (phase === 'finished' || phase === 'verdict' || phase === 'done') {
      onLendEnd?.('debate');
    }

    // 召集广场附近市民围观陪审团
    if (world && stageInfo && audienceOf.size === 0) {
      const candidates = [];
      for (const c of world.citizens.values()) {
        if (!c.figure?.root?.visible || c.data?.detained) continue;
        candidates.push({ id: c.id, x: c.figure.root.position.x, z: c.figure.root.position.z });
      }
      const picked = assignAudience(candidates, stageInfo.audience, layout.walkable, { stage: stageInfo.stage });
      const now = performance.now();
      for (const [id, spot] of picked) audienceOf.set(id, { ...spot, start: now, supporter: false });
    }
  }

  function setDebateCrowd(msg) {
    const now = performance.now();
    const ids = [...audienceOf.keys()];
    (msg.reactions ?? []).forEach((r, idx) => {
      const id = ids[idx % Math.max(1, ids.length)];
      if (id) crowdQueue.push({ id, text: r.text, kind: r.kind, at: now + idx * DEBATE.crowdStaggerMs });
    });
  }

  // —— 街上自由发言 → 附近市民并发依次接话（chorus） ——
  function speak(parsed) {
    const text = String(parsed?.text ?? '').trim();
    if (!text || !world) return;
    const now = performance.now();
    mine = { text, at: now, doneAt: now };

    const near = [];
    for (const c of world.citizens.values()) {
      if (!c.figure?.root?.visible) continue;
      const d = Math.hypot(c.figure.root.position.x - playerPos.x, c.figure.root.position.z - playerPos.z);
      if (d <= SPEAK_RADIUS) near.push({ id: c.id, d });
    }
    for (const [kind, r] of world.residents) {
      const d = Math.hypot(r.figure.root.position.x - playerPos.x, r.figure.root.position.z - playerPos.z);
      if (d <= SPEAK_RADIUS) near.push({ id: `resident:${kind}`, d });
    }
    if (near.length === 0) return;

    const responders = pickResponders(near, relations, { radius: SPEAK_RADIUS, max: CHORUS.speakers });
    for (const n of near) {
      const speaks = responders.includes(n.id);
      const kind = reactionOf(attitudeOf(relations, n.id).band, speaks);
      listeners.set(n.id, { kind, start: now, until: now + CHORUS.holdMs, speaks });
    }
    if (responders.length > 0) send('chorus', { text, who: responders });
  }

  function lentEvent(event, info) {
    if (event === 'cancel') {
      if (info?.id && sayings.get(info.id)?.typing) sayings.delete(info.id);
      if (info?.kind === 'chat' || info?.kind === 'athena') convo = null;
      if (info?.kind === 'debate' && debate?.active) {
        send('debate-end');
        debate = null;
        audienceOf.clear();
        debatePlayerPath = null;
        debateAthenaPath = null;
      }
    } else if (event === 'sent') {
      const now = performance.now();
      if (info?.text) mine = { text: info.text, at: now, doneAt: now };
      if (info?.kind === 'chat') convo = { id: info.id, sentAt: now };
    }
  }

  // —— 靠近按 E 交互探测 ——
  function findNearestInteractable() {
    if (!world || !worldDoc) return null;
    const px = playerPos.x, pz = playerPos.z;
    let best = null;
    const consider = (priority, dist, maxDist, entry) => {
      if (dist > maxDist) return;
      if (!best || priority < best.priority || (priority === best.priority && dist < best.dist)) {
        best = { priority, dist, ...entry };
      }
    };

    // 1. 活动冲突（街头斗殴 / 北门劫掠，优先采用前线实时剧目坐标）
    for (const c of worldDoc.conflicts ?? []) {
      if (c.resolved) continue;
      const livePos = combat.getConflictPosition(c.id);
      const cx = livePos ? livePos.x : (Number(c.x) || 0);
      const cz = livePos ? livePos.z : (Number(c.z) || 0);
      consider(1, Math.hypot(cx - px, cz - pz), 5.6, {
        kind: 'conflict', id: c.id, label: ui.interactConflict, x: cx, y: 0.4, z: cz,
      });
    }

    // 2. 雅典娜（神圣顾问交谈）
    const ax = world.athena.position.x, az = world.athena.position.z;
    consider(2, Math.hypot(ax - px, az - pz), 3.2, {
      kind: 'athena', id: 'athena', label: ui.interactTalk, x: ax, y: world.athena.position.y, z: az,
    });

    // 3. 公民大会讲台
    if (stageInfo?.interact) {
      const bx = stageInfo.interact.x, bz = stageInfo.interact.z;
      consider(3, Math.hypot(bx - px, bz - pz), 3.0, {
        kind: 'bema', id: 'bema', label: ui.interactBema, x: bx, y: 0.4, z: bz,
      });
    }

    // 4. 广场布告石碑（法令与事件）
    const board = world.agora?.userData?.board;
    if (board) {
      consider(3, Math.hypot(board.x - px, board.z - pz), 3.4, {
        kind: 'board', id: 'board', label: ui.interactBoard, x: board.x, y: 0.4, z: board.z,
      });
    }

    // 5. 停靠的异邦商船
    if (worldDoc.merchantShip?.docked && world.merchantShip?.visible) {
      const sx = world.merchantShip.position.x, sz = world.merchantShip.position.z;
      consider(3, Math.hypot(sx - px, sz - pz), 7.5, {
        kind: 'ship', id: 'ship', label: ui.interactShip, x: -1.2, y: 0.2, z: sz,
      });
    }

    // 6. 调查线索标 & 4 处固定交互物件
    for (const clue of world.clueProps.values()) {
      consider(2, Math.hypot(clue.x - px, clue.z - pz), 3.4, {
        kind: 'clue', id: clue.id, label: fillText(ui.interactClue, { name: clue.title ?? '线索' }), x: clue.x, y: 0.4, z: clue.z,
      });
    }
    for (const prop of world.interactiveProps) {
      consider(4, Math.hypot(prop.x - px, prop.z - pz), 3.2, {
        kind: 'prop', id: prop.id, label: fillText(ui.interactProp, { name: prop.labelText }), x: prop.x, y: prop.y + 0.3, z: prop.z,
      });
    }
    // 6b. 北/西/东三座城门（靠近按 E 手动开启/关闭城门，和平期无人锁门时自动开关）
    for (const g of world.cityGates?.values() ?? []) {
      const dist = Math.hypot(g.x - px, g.z - pz);
      if (dist > 4.6) continue;
      consider(4, dist, 4.6, {
        kind: 'city-gate',
        id: g.id,
        label: g.manualClosed ? `开启${g.label}` : `关闭${g.label}`,
        x: g.x,
        y: 2.2,
        z: g.z,
      });
    }

    // 7. 城邦名宿 & 街头市民
    for (const [kind, r] of world.residents) {
      const rx = r.figure.root.position.x, rz = r.figure.root.position.z;
      consider(4, Math.hypot(rx - px, rz - pz), 2.8, {
        kind: 'resident', id: kind, label: fillText(ui.interactResident, { name: r.label.text }), x: rx, y: r.figure.root.position.y, z: rz,
      });
    }
    for (const c of world.citizens.values()) {
      if (!c.figure?.root?.visible) continue;
      const cx = c.figure.root.position.x, cz = c.figure.root.position.z;
      // 关押在监牢铁栅内的囚犯放大隔栏交互半径至 3.6m，方便执政官在铁栅外按 E 直接对话
      const reach = c.data.detained ? 3.6 : 2.8;
      consider(5, Math.hypot(cx - px, cz - pz), reach, {
        kind: 'citizen', id: c.id, label: fillText(ui.interactCitizen, { name: c.data.name ?? '' }), x: cx, y: c.figure.root.position.y, z: cz,
      });
    }

    // 8. 建筑门敲门（当屋内有市民）
    for (const d of world.doors.values()) {
      const inside = citizensData.indoors.filter((c) => c.home === d.building);
      if (inside.length === 0) continue;
      consider(6, Math.hypot(d.x - px, d.z - pz), 2.4, {
        kind: 'door', id: d.id, building: d.building, inside, label: fillText(ui.interactKnock, { name: world.buildings.get(d.building)?.building?.label ?? '房屋' }), x: d.x, y: d.y, z: d.z,
      });
    }

    // 9. 16 块城邦可规划地块（废墟 / 空地 / 施工中 / 已建建筑）
    for (const plot of worldDoc.plots ?? []) {
      const cx = plot.x * 18;
      const cz = plot.z * 18;
      const d = Math.hypot(cx - px, cz - pz);
      if (d > 8.6) continue;
      const lbl = plot.condition === 'ruin'
        ? fillText(ui.interactRuin, { name: plot.name || '废墟' })
        : plot.condition === 'empty'
          ? ui.interactEmpty
          : fillText(ui.interactPlot, { name: plot.name || plot.id });
      consider(7, d, 8.6, { kind: 'plot', id: plot.id, label: lbl, x: cx, y: 0.4, z: cz + 4.8 });
    }

    return best;
  }

  function interactNearest() {
    const t = nearestTarget;
    if (!t) return;
    if (t.kind === 'conflict') {
      onOpenConflict?.(t.id);
    } else if (t.kind === 'athena') {
      onTalk?.();
    } else if (t.kind === 'bema') {
      openPanel = {
        type: 'bema',
        title: ui.bemaTitle,
        lines: [
          ui.bemaBody,
          fillText(ui.bemaRecord, { wins: debateRecord.wins ?? 0, losses: debateRecord.losses ?? 0, ties: debateRecord.ties ?? 0 }),
        ],
        bust: 'herald',
      };
      syncUiBlocked();
    } else if (t.kind === 'board') {
      onOpenCivic?.();
    } else if (t.kind === 'ship') {
      onOpenShip?.();
    } else if (t.kind === 'clue' || t.kind === 'prop') {
      send('interact-prop', { propId: t.id });
    } else if (t.kind === 'city-gate') {
      const closed = world?.toggleCityGate?.(t.id);
      const g = world?.cityGates?.get(t.id);
      if (g) onFeedEntry?.(`${g.label}已${closed ? '关闭落栓' : '重新开启'}。`, 'street', '城门守卫');
    } else if (t.kind === 'plot') {
      onOpenPlot?.(t.id);
    } else if (t.kind === 'resident') {
      // 按 E 直接进入和该名宿的对话，省去多余的简介弹窗点击步骤
      const info = residentsData.find((r) => r.kind === t.id);
      if (info && !info.met) send('meet-resident', { kind: t.id });
      const rid = `resident:${t.id}`;
      openPanel = null;
      syncUiBlocked();
      convo = { id: rid, sentAt: 0 };
      onChat?.({ id: rid, name: info?.name ?? t.id, bust: t.id, door: false });
    } else if (t.kind === 'citizen') {
      // 按 E 直接打开和该市民（含监牢铁栅内囚犯）的对话框，不需要多点一步
      openCitizenChat(t.id, false);
    } else if (t.kind === 'door') {
      knocking = { doorId: t.id, buildingName: world.buildings.get(t.building)?.building?.label ?? '房屋' };
      doorSayings.set(t.id, { text: ui.knockSound, at: performance.now(), doneAt: performance.now() });
      send('knock', { who: t.inside.map((c) => c.id) });
    }
  }

  // —— 每帧主循环 ——
  function frame(t, dtMs, wall, opts = {}) {
    lastWall = wall;
    const dt = Math.min(0.1, Math.max(0.001, dtMs / 1000));
    if (!world || !layout) {
      R.render();
      return;
    }

    // 渐进实例化街上市民骨架（每帧最多 2 人，避免进城卡顿）
    for (let k = 0; k < 2; k++) if (!world.buildNextCitizen()) break;

    // 1. 推进独立昼夜、四季与天气（完全脱离 OS 主题）
    const weatherInfo = weatherSys.apply({
      hour: worldDoc?.hour ?? 9.5,
      season: worldDoc?.season ?? 'spring',
      weather: worldDoc?.weather ?? 'clear',
      target: controls.target,
      wall,
      dtMs,
      lighthouse: world.lighthouse,
    });
    if (Math.abs(weatherInfo.nightK - lastRenderNight) > 0.015) {
      lastRenderNight = weatherInfo.nightK;
      setNightWindows(M, weatherInfo.nightK, wall / 1000);
      overlay.setNight(weatherInfo.nightK > 0.55);
      document.body.classList.toggle('night', weatherInfo.nightK > 0.55);
    } else if (weatherInfo.nightK > 0.01) {
      setLampNight(weatherInfo.nightK, wall / 1000);
    }

    // 风与海浪
    const wVec = windAt(wall);
    wVec.multiplyScalar(weatherInfo.windMultiplier);
    setClothWind(wVec);
    M.water?.userData?.water?.update({
      time: wall / 1000,
      night: weatherInfo.nightK,
      boat: { x: world.boat.position.x, z: world.boat.position.z, speed: 0 },
      boat2: world.merchantShip
        ? { x: world.merchantShip.position.x, z: world.merchantShip.position.z, visible: !!world.merchantShip.visible }
        : { visible: false },
    });
    // 驱动广场喷泉涌动水柱、水弧与涟漪动画
    world.stepFountains?.(wall);

    // 船只随波浪起伏
    const seaSwell = swellHeight(world.boat.position.x, world.boat.position.z, wall / 1000);
    world.boat.position.y = world.boatHome.y + seaSwell * 0.55;
    if (world.merchantShip?.visible) {
      world.merchantShip.position.y = world.merchantShipHome.y + seaSwell * 0.48;
      world.merchantShip.rotation.z = Math.sin(wall / 1400) * 0.035;
    }

    // 线索光环轻微旋转起伏
    for (const clue of world.clueProps.values()) {
      const ring = clue.object.userData.glowRing;
      if (ring) {
        ring.rotation.z = wall / 700;
        ring.position.y = 0.14 + Math.sin(wall / 400) * 0.05;
      }
    }

    // 2. 30 秒开场播片 or 玩家自由操控
    const inIntro = introDirector?.step(wall, {
      quayZ: layout.quayZ,
      playerPos,
      placeCamera,
      camera: R.camera,
      controls,
    });

    if (!inIntro) {
      stepPlayer(dt, wall);
      // 固定跟随角色视角（辩论期间平滑对准双讲台与玩家之间的中点，确保正反两方与讲台完整同框）
      const k = 1 - Math.exp(-dt * 8);
      const focusX = debate?.active && stageInfo?.stage ? (playerPos.x * 0.45 + stageInfo.stage.x * 0.55) : playerPos.x;
      const focusZ = debate?.active && stageInfo?.stage ? (playerPos.z * 0.45 + stageInfo.stage.z * 0.55) : playerPos.z;
      const dx = (focusX - controls.target.x) * k;
      const dz = (focusZ - controls.target.z) * k;
      controls.target.x += dx;
      controls.target.z += dz;
      R.camera.position.x += dx;
      R.camera.position.z += dz;
      controls.update();
    }

    // 3. 统一全城人物 A/B/C 分档与完整因果链战斗/街头冲突/押送入狱步进
    const combatState = combat.step({
      wall,
      dtMs,
      conflicts: worldDoc?.conflicts ?? [],
      world,
      streetCitizens: world.citizens,
      getTier: (id, x, z) => citizenTiers.get(id) ?? (inView(x, z) ? 'B' : 'C'),
    });
    const streetOverrides = combatState.streetOverrides ?? new Map();
    stepAthena(wall, dt);
    const pastureInView = world.pasture ? inView(world.pasture.x, world.pasture.z, 0.8) : false;
    world.stepSheep(wall, pastureInView);
    stepCitizensAndTiers(wall, dt, weatherInfo, streetOverrides);
    stepResidents(wall);
    // 驱动北/西/东三座城门自动感应开关动画（有海盗袭城时自动关闭守城，和平期人物靠近平滑敞开）
    if (world.stepCityGates) {
      const gateActors = [playerPos, world.athena.position];
      for (const c of world.citizens.values()) {
        if (c.figure?.root?.visible) gateActors.push(c.figure.root.position);
      }
      for (const g of combat.guards.values()) {
        if (g.pos.y < 1.5) gateActors.push(g.pos);
      }
      const hasRaid = (worldDoc?.conflicts ?? []).some((c) => !c.resolved && String(c.kind ?? '').toLowerCase() === 'raid');
      world.stepCityGates(dt, gateActors, hasRaid);
    }
    updateOnboardingBeacon(wall);

    // 4. 定期触发多路并发街头闲聊（最多 MAX_CONCURRENT_AMBIENT 对同时由快模型生成对话）
    if (!inIntro && wall >= nextChatPickAt && activeAmbients.size < MAX_CONCURRENT_AMBIENT) {
      nextChatPickAt = Math.max(nextChatAfter('ok', wall), wall + 5000);
      tryTriggerAmbientChat(wall);
    }

    // 5. 辩论围观人群起哄队列
    for (let i = crowdQueue.length - 1; i >= 0; i--) {
      if (wall >= crowdQueue[i].at) {
        const item = crowdQueue.splice(i, 1)[0];
        sayings.set(item.id, { text: item.text, typing: false, at: wall, doneAt: wall });
      }
    }

    // 6. 阴影对齐、矩阵同步、屏幕投影与 2D 叠加层
    R.placeSun(controls.target);
    R.syncMatrices();

    nearestTarget = inIntro ? null : findNearestInteractable();
    const labels = [];
    const bubbles = [];

    if (!inIntro) {
      for (const lbl of world.labels) {
        if (lbl.hidden) continue;
        if (lbl.kind === 'citizen') {
          const cit = world.citizens.get(lbl.key.slice('citizen:'.length));
          if (!cit?.figure?.root?.visible) continue;
          if (Math.hypot(cit.figure.root.position.x - playerPos.x, cit.figure.root.position.z - playerPos.z) > TOWN.labelRadius) continue;
        } else if (lbl.kind === 'resident') {
          const rk = lbl.key.slice('resident:'.length);
          const isNearTarget = nearestTarget?.kind === 'resident' && nearestTarget.id === rk;
          const dist = Math.hypot(lbl.anchor.x - playerPos.x, lbl.anchor.z - playerPos.z);
          if (!isNearTarget && dist > 16) continue;
        } else if (lbl.kind === 'building' && lbl.text === '待建空地') {
          const distCam = Math.hypot(lbl.anchor.x - controls.target.x, lbl.anchor.z - controls.target.z);
          const distPlayer = Math.hypot(lbl.anchor.x - playerPos.x, lbl.anchor.z - playerPos.z);
          if (Math.min(distCam, distPlayer) > 26) continue;
        }
        const p = R.projectCss(lbl.anchor);
        if (p.z > 1) continue;
        labels.push({ text: lbl.text, x: p.x, y: p.y, kind: lbl.kind, unmet: !!lbl.unmet });
      }

      if (nearestTarget && !openPanel && !modalOpen()) {
        const pp = R.projectCss(_anchorTmp.set(nearestTarget.x, nearestTarget.y, nearestTarget.z));
        if (pp.z <= 1) labels.push({ text: nearestTarget.label, x: pp.x, y: pp.y, kind: 'prompt', keyCap: ui.interactKey });
      }

      // 头顶气泡分级排版：priority 1（玩家/正在对话/雅典娜/辩论）优先清晰展示；priority 2 紧凑胶囊由防重叠布局裁剪
      if (mine) {
        const alpha = speechAlpha(mine, wall, false);
        if (alpha > 0) {
          const mp = R.projectCss(_anchorTmp.set(playerPos.x, playerPos.y + 2.05, playerPos.z));
          bubbles.push({ text: mine.text, x: mp.x, y: mp.y, alpha, priority: 1 });
        } else {
          mine = null;
        }
      }
      for (const [who, s] of [...sayings.entries()]) {
        const isPrimary = who === 'athena' || convo?.id === who || !!debate?.active;
        const alpha = speechAlpha(s, wall, convo?.id === who);
        if (alpha <= 0) { sayings.delete(who); continue; }
        const anchor = speakerAnchor(who);
        if (!anchor) continue;
        if (!isPrimary) {
          const dCam = Math.hypot(anchor.x - controls.target.x, anchor.z - controls.target.z);
          const dPl = Math.hypot(anchor.x - playerPos.x, anchor.z - playerPos.z);
          if (Math.min(dCam, dPl) > 24) continue;
        }
        const bp = R.projectCss(anchor);
        if (bp.z <= 1) {
          bubbles.push({
            text: s.typing ? thinkingDots(wall) : bubbleExcerpt(s.text, isPrimary ? 52 : 24),
            x: bp.x,
            y: bp.y,
            alpha,
            typing: !!s.typing,
            priority: isPrimary ? 1 : 2,
            compact: !isPrimary,
          });
        }
      }
      for (const gs of combatState.speechOut) {
        const bp = R.projectCss(gs.anchor);
        if (bp.z <= 1) bubbles.push({ text: bubbleExcerpt(gs.text, 24), x: bp.x, y: bp.y, alpha: 0.94, priority: 2, compact: true });
      }
      for (const [cid, ov] of streetOverrides) {
        if (!ov.bubble || sayings.has(cid)) continue;
        const cit = world.citizens.get(cid);
        if (!cit?.figure?.root?.visible) continue;
        const bp = R.projectCss(_anchorTmp.set(cit.figure.root.position.x, cit.figure.root.position.y + 2.05, cit.figure.root.position.z));
        if (bp.z <= 1) bubbles.push({ text: bubbleExcerpt(ov.bubble, 24), x: bp.x, y: bp.y, alpha: 0.94, priority: 2, compact: true });
      }
      for (const [did, ds] of [...doorSayings.entries()]) {
        const alpha = speechAlpha(ds, wall, false);
        if (alpha <= 0) { doorSayings.delete(did); continue; }
        const d = world.doors.get(did);
        if (!d) continue;
        const bp = R.projectCss(_anchorTmp.set(d.x, d.y + 2.2, d.z));
        if (bp.z <= 1) bubbles.push({ text: bubbleExcerpt(ds.text, 24), x: bp.x, y: bp.y, alpha, priority: 2, compact: true });
      }
    }

    // 固定跟随角色视角：不再绘制雅典娜边缘跟随按钮
    const athenaEdge = null;

    R.render();
    let debateView = null;
    if (debate?.active) {
      const dPhase = String(debate.phase ?? '').toLowerCase();
      const stateText = dPhase === 'waitingforathena'
        ? ui.debateAthenaThinking
        : dPhase === 'waitingforjury'
          ? ui.debateJudging
          : dPhase === 'finished'
            ? ''
            : fillText(ui.debateRound, { round: debate.round ?? 1, rounds: debate.totalRounds ?? 3 });
      const lastRound = (debate.rounds ?? []).slice(-1)[0];
      const lines = [];
      if (lastRound?.you) lines.push({ who: ui.debateYou, text: lastRound.you });
      if (lastRound?.athena) lines.push({ who: ui.debateAthena, text: lastRound.athena });
      const verdict = debate.verdict
        ? {
            headline: debate.verdict.winner === 'you' ? ui.debateYouWin : debate.verdict.winner === 'athena' ? ui.debateAthenaWins : ui.debateTie,
            votes: fillText(ui.debateVotes, { you: debate.verdict.you ?? 0, athena: debate.verdict.athena ?? 0 }),
            reason: debate.verdict.reason ?? '',
          }
        : null;
      debateView = {
        title: debate.motion || ui.debateName,
        state: stateText,
        lines,
        verdict,
        record: fillText(ui.bemaRecord, { wins: debateRecord.wins ?? 0, losses: debateRecord.losses ?? 0, ties: debateRecord.ties ?? 0 }),
        buttons: [{ id: 'debate-close', label: ui.debateClose }],
      };
    }
    overlay.draw({
      time: wall,
      topInset,
      ui,
      labels,
      bubbles,
      edges: [],
      athenaEdge,
      debate: debateView,
      panel: openPanel,
      hud: opts.hud ?? null,
    });
  }

  function stepPlayer(dt, wall) {
    // 辩论期间锁定手动移动：自动沿 A* 路径走上右讲台并面向雅典娜，彻底修复发言未结束即可操控角色走开的 Bug
    if (debate?.active && stageInfo?.you) {
      keys.clear();
      const target = stageInfo.you;
      const distLeft = Math.hypot(target.x - playerPos.x, target.z - playerPos.z);
      let moved = 0;
      if (distLeft > 0.08) {
        if (!debatePlayerPath || debatePlayerPath.length < 2) {
          debatePlayerPath = world.navigator ? world.navigator.findPath(playerPos, target) : [{ x: playerPos.x, z: playerPos.z }, target];
          debatePlayerIdx = 1;
        }
        while (debatePlayerIdx < debatePlayerPath.length - 1) {
          const wp = debatePlayerPath[debatePlayerIdx];
          if (Math.hypot(wp.x - playerPos.x, wp.z - playerPos.z) < 0.3) debatePlayerIdx++;
          else break;
        }
        const wp = debatePlayerPath[Math.min(debatePlayerIdx, debatePlayerPath.length - 1)];
        const dx = wp.x - playerPos.x;
        const dz = wp.z - playerPos.z;
        const d = Math.hypot(dx, dz);
        const stepLen = Math.min(d, 3.6 * dt);
        const next = d > 1e-4 ? slide(playerPos, { x: (dx / d) * stepLen, z: (dz / d) * stepLen }, layout.walkable) : target;
        moved = Math.hypot(next.x - playerPos.x, next.z - playerPos.z);
        if (moved < 0.002 && distLeft < 0.45) {
          playerPos.x = target.x;
          playerPos.z = target.z;
        } else {
          playerPos.x = next.x;
          playerPos.z = next.z;
        }
        playerPos.y = world.groundAt(playerPos.x, playerPos.z) + 0.012;
        if (moved > 0.002) playerYaw = turnToward(playerYaw, Math.atan2(dx, dz), dt * 12);
      } else {
        playerPos.x = target.x;
        playerPos.z = target.z;
        playerPos.y = world.groundAt(playerPos.x, playerPos.z) + 0.012;
        playerYaw = turnToward(playerYaw, target.yaw, dt * 10);
      }
      playerMoving = moved > 0.002;
      if (playerMoving) playerWalkDist += moved;
      world.player.position.copy(playerPos);
      world.player.rotation.y = playerYaw;
      if (playerMoving) {
        world.playerFigure.pose('walk', wall, { clock: wall, moving: true, distance: playerWalkDist, speed: moved / dt });
      } else {
        const speaking = !!mine && speechAlpha(mine, wall, false) > 0.2;
        world.playerFigure.pose('talk', wall, { clock: wall, speaker: speaking });
      }
      return;
    }

    const az = Math.atan2(R.camera.position.x - controls.target.x, R.camera.position.z - controls.target.z);
    const dirs = new Set();
    for (const code of keys) {
      const d = MOVE_KEYS[code];
      if (d) dirs.add(d);
    }
    const dir = moveDirection(dirs, az);
    const running = keys.has('ShiftLeft') || keys.has('ShiftRight');
    const prevX = playerPos.x;
    const prevZ = playerPos.z;
    let moved = 0;
    if (dir !== null) {
      const speed = PLAYER_SPEED * (running ? RUN_FACTOR : 1);
      const next = slide(playerPos, { x: dir.x * speed * dt, z: dir.z * speed * dt }, layout.walkable);
      moved = Math.hypot(next.x - prevX, next.z - prevZ);
      playerPos.x = next.x;
      playerPos.z = next.z;
      playerPos.y = world.groundAt(playerPos.x, playerPos.z) + 0.012;
      playerYaw = turnToward(playerYaw, Math.atan2(dir.x, dir.z), dt * 12);
      playerMovedAt = wall;
      playerDirty = true;
    } else if (playerDirty && wall - playerMovedAt > SAVE_PLAYER_MS && wall - playerSavedAt > SAVE_PLAYER_MS) {
      playerDirty = false;
      playerSavedAt = wall;
      send('save-player', { x: Number(playerPos.x.toFixed(2)), z: Number(playerPos.z.toFixed(2)), zoom: Number(R.camera.zoom.toFixed(2)) });
    }
    const actualSpeed = moved / Math.max(0.001, dt);
    const reallyMoving = actualSpeed > 0.15;
    playerMoving = reallyMoving;
    if (reallyMoving) playerWalkDist += moved;
    world.player.position.copy(playerPos);
    world.player.rotation.y = playerYaw;
    const action = reallyMoving
      ? (actualSpeed > PLAYER_SPEED * 1.25 ? 'run' : 'walk')
      : weatherSys.weather === 'rain' ? 'shelter' : 'idle';
    world.playerFigure.pose(action, wall, {
      clock: wall,
      moving: reallyMoving,
      distance: reallyMoving ? playerWalkDist : undefined,
      speed: reallyMoving ? actualSpeed : undefined,
    });
  }

  function stepAthena(wall, dt = 1 / 60) {
    if (!athenaBrain) return;
    if (debate?.active && stageInfo?.athena) {
      // 辩论开启时雅典娜自动沿 A* 路径走到左讲台并转身面向玩家，绝不瞬移
      const a = stageInfo.athena;
      const cur = world.athena.position;
      const distLeft = Math.hypot(a.x - cur.x, a.z - cur.z);
      let moved = 0;
      if (distLeft > 0.08) {
        if (!debateAthenaPath || debateAthenaPath.length < 2) {
          debateAthenaPath = world.navigator ? world.navigator.findPath(cur, a) : [{ x: cur.x, z: cur.z }, a];
          debateAthenaIdx = 1;
        }
        while (debateAthenaIdx < debateAthenaPath.length - 1) {
          const wp = debateAthenaPath[debateAthenaIdx];
          if (Math.hypot(wp.x - cur.x, wp.z - cur.z) < 0.3) debateAthenaIdx++;
          else break;
        }
        const wp = debateAthenaPath[Math.min(debateAthenaIdx, debateAthenaPath.length - 1)];
        const dx = wp.x - cur.x;
        const dz = wp.z - cur.z;
        const d = Math.hypot(dx, dz);
        const stepLen = Math.min(d, 3.6 * dt);
        const next = d > 1e-4 ? slide(cur, { x: (dx / d) * stepLen, z: (dz / d) * stepLen }, layout.walkable) : a;
        moved = Math.hypot(next.x - cur.x, next.z - cur.z);
        if (moved < 0.002 && distLeft < 0.45) { cur.x = a.x; cur.z = a.z; }
        else { cur.x = next.x; cur.z = next.z; }
        cur.y = world.groundAt(cur.x, cur.z) + 0.012;
        if (moved > 0.002) world.athena.rotation.y = turnToward(world.athena.rotation.y, Math.atan2(dx, dz), dt * 12);
      } else {
        cur.set(a.x, world.groundAt(a.x, a.z) + 0.012, a.z);
        world.athena.rotation.y = turnToward(world.athena.rotation.y, a.yaw, dt * 10);
      }
      if (moved > 0.002) athenaWalkDist += moved;
      const visible = inView(cur.x, cur.z);
      world.athena.visible = visible;
      if (visible) {
        world.athenaFigure.setDetail?.(true);
        if (moved > 0.002) {
          world.athenaFigure.pose('walk', wall, { clock: wall, stride: ATHENA_STRIDE, distance: athenaWalkDist, speed: moved / Math.max(0.001, dt), cloth: true });
        } else {
          const speaking = sayings.has('athena') && !sayings.get('athena').typing;
          world.athenaFigure.pose('talk', wall, { clock: wall, speaker: speaking, cloth: true });
        }
      }
      return;
    }
    const prevX = world.athena.position.x;
    const prevZ = world.athena.position.z;
    const distToPlayer = Math.hypot(prevX - playerPos.x, prevZ - playerPos.z);
    const hold = distToPlayer < NEAR_ATHENA || talkOpen();
    const st = athenaBrain.update(wall, { hold });
    const step = st.step;
    if (step.kind === 'walk' || step.kind === 'run') {
      const pts = layout.route(step.from, step.to);
      const pos = pointAlong(pts, stepProgress(step, wall));
      const moved = Math.hypot(pos.x - prevX, pos.z - prevZ);
      const actualSpeed = moved / Math.max(0.001, dt);
      if (moved > 0.002 && moved < 3.0) athenaWalkDist += moved;
      world.athena.position.set(pos.x, world.groundAt(pos.x, pos.z) + 0.012, pos.z);
      world.athena.rotation.y = pos.dir;
      const visible = inView(pos.x, pos.z);
      world.athena.visible = visible;
      if (visible) {
        world.athenaFigure.setDetail?.(distToPlayer <= 10);
        world.athenaFigure.pose(step.kind, wall, {
          clock: wall,
          stride: ATHENA_STRIDE,
          distance: athenaWalkDist,
          speed: actualSpeed > 0.1 ? actualSpeed : (step.kind === 'run' ? SPEED / ATHENA.runFactor : SPEED),
          cloth: true,
        });
      }
    } else {
      const pt = layout.sitePoint(step.at);
      world.athena.position.set(pt.x, world.groundAt(pt.x, pt.z) + 0.012, pt.z);
      if (distToPlayer < NEAR_ATHENA + 1.5) {
        world.athena.rotation.y = Math.atan2(playerPos.x - pt.x, playerPos.z - pt.z);
      }
      const visible = inView(pt.x, pt.z);
      world.athena.visible = visible;
      if (visible) {
        const speaking = sayings.has('athena') && !sayings.get('athena').typing;
        world.athenaFigure.setDetail?.(distToPlayer <= 10);
        world.athenaFigure.pose(speaking ? 'talk' : 'idle', wall, { clock: wall, seed: 7, cloth: true });
      }
    }
  }

  function stepResidents(wall) {
    for (const r of world.residents.values()) {
      const rid = `resident:${r.kind}`;
      const speaking = sayings.has(rid) || convo?.id === rid || (openPanel?.type === 'resident' && openPanel.targetId === r.kind);
      const tier = citizenTiers.get(rid) ?? (inView(r.figure.root.position.x, r.figure.root.position.z) ? 'B' : 'C');
      if (tier === 'C' && !speaking) {
        r.figure.root.visible = false;
        continue;
      }
      r.figure.root.visible = true;
      const fullDetail = tier === 'A' || speaking;
      r.figure.setDetail?.(fullDetail);
      const action = speaking ? 'talk' : 'work';
      r.figure.pose(action, wall + r.phase, { clock: wall, variant: r.work, seed: r.phase, cloth: fullDetail });
    }
  }

  function stepCitizensAndTiers(wall, dt, weatherInfo, streetOverrides) {
    const night = weatherInfo.nightK > 0.65;
    if (night !== isNightSky) {
      if (night) nightSince = wall;
      else dawnAfter = nightSince;
      isNightSky = night;
    }
    const isRain = weatherInfo.isRain;
    const activePositions = [];
    const prepared = [];
    const tierCandidates = [];
    const doorOpenMax = new Map();
    const stallsActive = new Set();

    // 1. 先计算所有街上市民这一帧的目标位置与状态（纯算术，极快），供统一避让与视锥分档
    for (const c of world.citizens.values()) {
      if (!c.figure || !c.plan) continue;
      const ov = streetOverrides.get(c.id);
      if (ov) {
        prepared.push({ c, kind: 'override', ov, x: ov.x, z: ov.z });
        tierCandidates.push({ id: c.id, distance: Math.hypot(ov.x - playerPos.x, ov.z - playerPos.z), inView: inView(ov.x, ov.z) });
        continue;
      }
      const aud = audienceOf.get(c.id);
      if (debate?.active && aud) {
        const f = Math.min(1, (wall - aud.start) / Math.max(1, aud.ms));
        const x = aud.from.x + (aud.to.x - aud.from.x) * f;
        const z = aud.from.z + (aud.to.z - aud.from.z) * f;
        prepared.push({ c, kind: 'audience', aud, f, x, z });
        tierCandidates.push({ id: c.id, distance: Math.hypot(x - playerPos.x, z - playerPos.z), inView: inView(x, z) });
        continue;
      }
      if (c.data.detained) {
        // 拘留市民由 combat.mjs 的押送 / 城北监牢院内收容覆盖接管；仅当测试夹具无监牢时隐藏
        if (!world.prison) c.figure.root.visible = false;
        continue;
      }
      const tClock = scheduleClock(c.clock, wall);
      const sky = { night, since: nightSince, after: dawnAfter, owl: !!c.data.nightOwl };
      const state = citizenAt(c.plan, tClock, sky);
      if (state.door?.id) {
        doorOpenMax.set(state.door.id, Math.max(doorOpenMax.get(state.door.id) ?? 0, state.door.open ?? 0));
      }
      if (state.sell?.stall != null && !night) {
        stallsActive.add(state.sell.stall);
      }
      if (state.hidden) {
        c.figure.root.visible = false;
        continue;
      }
      const nx = state.x + (c.nudge?.x ?? 0);
      const nz = state.z + (c.nudge?.z ?? 0);
      const safePos = layout.walkable({ x: nx, z: nz }) ? { x: nx, z: nz } : { x: state.x, z: state.z };
      const x = safePos.x;
      const z = safePos.z;
      prepared.push({ c, kind: 'normal', state, x, z });
      activePositions.push({ id: c.id, x: state.x, z: state.z, nudge: c.nudge, movable: state.at !== 'door' });
      tierCandidates.push({ id: c.id, distance: Math.hypot(x - playerPos.x, z - playerPos.z), inView: inView(x, z) });
    }

    // 把 10 位职业居民、卫兵与海盗纳入同一套 A/B/C 分档池：全城任意时刻最多仅 4 位近身角色跑完整布料与手指细节
    for (const r of world.residents.values()) {
      const rx = r.figure.root.position.x, rz = r.figure.root.position.z;
      tierCandidates.push({ id: `resident:${r.kind}`, distance: Math.hypot(rx - playerPos.x, rz - playerPos.z), inView: inView(rx, rz) });
    }
    for (const g of combat.guards.values()) {
      tierCandidates.push({ id: g.id, distance: Math.hypot(g.pos.x - playerPos.x, g.pos.z - playerPos.z), inView: inView(g.pos.x, g.pos.z, g.pos.y + 1) });
    }
    for (const ra of combat.raiders.values()) {
      tierCandidates.push({ id: ra.id, distance: Math.hypot(ra.pos.x - playerPos.x, ra.pos.z - playerPos.z), inView: inView(ra.pos.x, ra.pos.z) });
    }

    citizenTiers = assignTiers(tierCandidates, citizenTiers);

    // 2. 按分档渲染市民：C 档（画面外）直接隐藏且跳过骨骼/布料更新，B 档停布料并隐藏手指细节，A 档全细节
    for (const item of prepared) {
      const { c, x, z } = item;
      const engaged = convo?.id === c.id || sayings.has(c.id) || (openPanel?.type === 'citizen' && openPanel.targetId === c.id);
      const tier = citizenTiers.get(c.id) ?? 'C';
      c.tier = tier;
      if (tier === 'C' && !engaged) {
        c.figure.root.visible = false;
        continue;
      }
      c.figure.root.visible = true;
      const fullDetail = tier === 'A' || engaged;
      c.figure.setDetail?.(fullDetail);
      // 关押在监牢院内统一换上粗麻囚衣，获释或日常状态穿回原市民服饰
      const wearPrisonGarb = item.kind === 'override' ? !!item.ov.inPrison : !!c.data.detained;
      c.inPrison = wearPrisonGarb;
      c.figure.setPrisonUniform?.(wearPrisonGarb, M.prisonerCloth, M.prisonerTrim);

      if (item.kind === 'override') {
        const { ov } = item;
        const y = ov.y ?? (world.groundAt(ov.x, ov.z) + 0.012);
        c.figure.root.position.set(ov.x, y, ov.z);
        c.prevX = ov.x;
        c.prevZ = ov.z;
        const chattingInJail = !!ov.inPrison && (convo?.id === c.id || sayings.has(c.id));
        c.figure.root.rotation.y = chattingInJail
          ? Math.atan2(playerPos.x - ov.x, playerPos.z - ov.z)
          : Math.atan2(ov.faceX - ov.x, ov.faceZ - ov.z);
        c.figure.pose(
          chattingInJail ? 'talk' : ov.action,
          chattingInJail ? wall : (ov.poseT ?? wall),
          { clock: wall, ...(ov.style ?? {}), ...(chattingInJail ? { speaker: !sayings.get(c.id)?.typing } : {}), cloth: fullDetail },
        );
        c.label.anchor.set(ov.x, y + 2.05, ov.z);
        continue;
      }
      if (item.kind === 'audience') {
        const { aud, f } = item;
        const y = world.groundAt(x, z) + 0.012;
        const moved = c.prevX != null ? Math.hypot(x - c.prevX, z - c.prevZ) : 0;
        if (moved > 0.001 && moved < 2.0) c.walkDist = (c.walkDist ?? 0) + moved;
        c.prevX = x; c.prevZ = z;
        c.figure.root.position.set(x, y, z);
        c.figure.root.rotation.y = f < 1 ? Math.atan2(aud.to.x - aud.from.x, aud.to.z - aud.from.z) : aud.to.yaw;
        c.figure.pose(f < 1 ? 'walk' : 'cheer', wall, { clock: wall, distance: f < 1 ? c.walkDist : undefined, speed: f < 1 ? moved / dt : undefined, seed: c.data.seed, cloth: fullDetail });
        c.label.anchor.set(x, y + 2.05, z);
        continue;
      }

      const { state } = item;
      const y = world.groundAt(x, z) + 0.012;
      const moved = c.prevX != null ? Math.hypot(x - c.prevX, z - c.prevZ) : 0;
      const actualSpeed = moved / Math.max(0.001, dt);
      if (moved > 0.001 && moved < 2.5) c.walkDist = (c.walkDist ?? 0) + moved;
      c.prevX = x; c.prevZ = z;
      c.figure.root.position.set(x, y, z);
      let yaw = state.yaw ?? 0;
      let action = state.action ?? 'idle';
      const style = {
        clock: wall,
        seed: c.data.seed,
        variant: state.work,
        moving: action === 'walk' && actualSpeed > 0.1,
        distance: action === 'walk' ? c.walkDist : undefined,
        speed: action === 'walk' && actualSpeed > 0.1 ? actualSpeed : undefined,
        cloth: fullDetail,
      };

      if (convo?.id === c.id || sayings.has(c.id)) {
        holdSchedule(c.clock, wall);
        if (convo?.id === c.id) yaw = Math.atan2(playerPos.x - x, playerPos.z - z);
        action = 'talk';
        style.speaker = !sayings.get(c.id)?.typing;
      } else if (listeners.has(c.id) && wall < listeners.get(c.id).until) {
        holdSchedule(c.clock, wall);
        const l = listeners.get(c.id);
        if (FACING_REACTIONS.includes(l.kind)) yaw = Math.atan2(playerPos.x - x, playerPos.z - z);
        action = l.kind === 'wave' ? 'wave' : 'idle';
      } else {
        resumeSchedule(c.clock, wall);
        if (isRain) action = 'shelter';
        else if (c.aiMood === 'joyful' && action === 'idle' && ((wall + c.data.seed) % 9000) < 2200) action = 'cheer';
        else if (c.aiMood === 'angry' && action === 'idle' && ((wall + c.data.seed) % 8500) < 2400) action = 'protest';
      }

      c.yawNow = c.yawNow == null ? yaw : turnToward(c.yawNow, yaw, dt * 8);
      c.figure.root.rotation.y = c.yawNow;
      c.figure.pose(action, action === 'walk' ? (state.walkT ?? wall) : wall, style);
      c.label.anchor.set(x, y + 2.05, z);
    }

    for (const [did] of world.doors) world.setDoorOpen(did, doorOpenMax.get(did) ?? 0);
    if (marketGeo) {
      for (const st of marketGeo) world.setStallOpen(st.index, stallsActive.has(st.index));
    }

    const nudges = separate(activePositions, playerPos, layout.walkable);
    for (const [id, n] of nudges) {
      const cit = world.citizens.get(id);
      if (cit) cit.nudge = n;
    }
  }

  function tryTriggerAmbientChat(wall) {
    const busyIds = new Set();
    for (const a of activeAmbients.values()) { busyIds.add(a.a); busyIds.add(a.b); }
    if (convo?.id) busyIds.add(convo.id);

    const idlePool = [];
    for (const c of world.citizens.values()) {
      if (!c.figure?.root?.visible || busyIds.has(c.id)) continue;
      const inView = (citizenTiers.get(c.id) ?? 'B') !== 'C';
      idlePool.push({ id: c.id, x: c.figure.root.position.x, z: c.figure.root.position.z, idleLeft: 12_000, inView });
    }
    if (idlePool.length < 2) return;

    const pair = pickChat(idlePool, playerPos, chatCooldown, wall, {
      allowed: (a, b) => canChat(relations, a, b),
      score: (a, b, d) => chatPreference(relations, a, b, d),
    });
    if (!pair) return;
    const key = [pair.a, pair.b].sort().join('|');
    if (activeAmbients.has(key)) return;
    activeAmbients.set(key, { a: pair.a, b: pair.b, start: wall });
    chatCooldown.set(key, wall);
    send('ambient-chat', { a: pair.a, b: pair.b });
  }

  function updateOnboardingBeacon(wall) {
    if (!world || !worldDoc?.onboarding || worldDoc.onboarding.completed) {
      world?.setBeacon(0, 0, false, wall);
      return;
    }
    const step = worldDoc.onboarding.step ?? 0;
    if (step === 0) {
      world.setBeacon(world.athena.position.x, world.athena.position.z, true, wall);
    } else if (step === 1) {
      const targetPlot = (worldDoc.plots ?? []).find((p) => p.condition === 'ruin')
        ?? (worldDoc.plots ?? []).find((p) => p.condition === 'empty');
      if (targetPlot) world.setBeacon(targetPlot.x * 18, targetPlot.z * 18 + 5.0, true, wall);
      else world.setBeacon(0, 0, false, wall);
    } else if (step === 2) {
      const firstCit = [...world.citizens.values()].find((c) => c.figure?.root?.visible);
      if (firstCit) world.setBeacon(firstCit.figure.root.position.x, firstCit.figure.root.position.z, true, wall);
      else world.setBeacon(0, 0, false, wall);
    } else if (step === 3 && stageInfo?.interact) {
      world.setBeacon(stageInfo.interact.x, stageInfo.interact.z, true, wall);
    } else {
      world.setBeacon(0, 0, false, wall);
    }
  }

  function speakerAnchor(who) {
    if (who === 'athena' && world?.athena) return _anchorTmp.set(world.athena.position.x, world.athena.position.y + 2.2, world.athena.position.z);
    if (who.startsWith('resident:')) {
      const r = world?.residents?.get(who.slice('resident:'.length));
      if (r) return _anchorTmp.set(r.figure.root.position.x, r.figure.root.position.y + 2.1, r.figure.root.position.z);
    }
    const cit = world?.citizens?.get(who);
    if (cit?.figure?.root?.visible) return _anchorTmp.set(cit.figure.root.position.x, cit.figure.root.position.y + 2.05, cit.figure.root.position.z);
    return null;
  }

  function setFollow() {
    // 固定跟随角色视角，屏蔽外部切换自由/雅典娜视角
    onViewChange?.('player');
  }

  function cycleView() {
    onViewChange?.('player');
  }

  function dismiss() {
    if (openPanel) {
      openPanel = null;
      syncUiBlocked();
      return true;
    }
    if (debate?.active) {
      send('debate-end');
      debate = null;
      audienceOf.clear();
      debatePlayerPath = null;
      debateAthenaPath = null;
      onLendEnd?.('debate');
      syncUiBlocked();
      return true;
    }
    return false;
  }

  function relationsPeople() {
    const out = [];
    for (const r of residentsData) out.push({ id: `resident:${r.kind}`, name: r.name, bust: r.kind, kind: 'resident', indoors: false });
    for (const c of citizensData.street) {
      const w = world?.citizens?.get(c.id);
      out.push({ id: c.id, name: c.name, bust: w?.look?.bust ?? null, kind: 'citizen', indoors: false });
    }
    for (const c of citizensData.indoors) {
      out.push({ id: c.id, name: c.name, bust: null, kind: 'citizen', indoors: true });
    }
    return out;
  }

  return {
    R,
    overlay,
    placeCamera,
    resize() { R.resize(); overlay.resize(); },
    frame,
    loadWorld,
    applyWorldTick,
    applyNpcPlans,
    setCitizensPayload,
    setRelations,
    setTalk,
    endAmbient,
    endChorus,
    setKnockReply,
    setCallOutReply,
    setDebate,
    setDebateCrowd,
    speak,
    lentEvent,
    setFollow,
    cycleView,
    dismiss,
    releaseKeys,
    relationsPeople,
    setTables(tables) {
      if (tables?.ui) ui = { ...UI_ZH, ...tables.ui };
      if (tables?.public) publicNames = { ...PUBLIC_NAMES, ...tables.public };
      if (tables?.citizen) citizenWords = { ...CITIZEN_ZH, ...tables.citizen };
    },
    async setAssetManifest(manifest) {
      assets = createAssetLibrary(M, { manifest });
      status.assets = assets.report;
      await assets.prepare();
    },
    policy(isVisible) {
      return framePolicy({
        visible: isVisible,
        step: athenaBrain?.state?.()?.step?.kind ?? null,
        playerMoving: playerMoving || keys.size > 0,
        transitioning: !!introDirector?.active,
        now: performance.now(),
        lastInputAt,
      });
    },
    stateOf(who) {
      const cit = world?.citizens?.get(who);
      if (!cit) return {};
      if (cit.data?.detained || cit.inPrison) return { where: 'prison', doing: 'detained' };
      return { where: cit.aiTarget ?? 'agora', doing: cit.aiGoal ?? 'idle' };
    },
    get ui() { return ui; },
    get world() { return world; },
    get worldDoc() { return worldDoc; },
    get follow() { return follow; },
    get camera() { return R.camera; },
    get controls() { return controls; },
    get relations() { return relations; },
    get playerMoving() { return playerMoving; },
    get hasOpenPanel() { return !!openPanel; },
  };
}
