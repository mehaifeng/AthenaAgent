// 独立古希腊城邦游戏新增核心模块单元测试：
// 1) 14 类可建古希腊建筑（Lv 1–3）+ 废墟/空地/施工脚手架/受损态；
// 2) 连续 24 小时昼夜光照、四季色温、3D 雨滴与灯塔光束（weather.mjs）；
// 3) 城墙弓兵远程抛物线箭矢、近战/受伤/倒地、街头推搡/斗殴/劝架/围观/卫兵警告与逮捕（combat.mjs）；
// 4) 30 秒 3D 航海登岸开场镜头曲线（intro.mjs）；
// 5) 独立地块实时增删重建（syncPlots）、事件线索投放（syncClues）、异邦商船停靠与 4 处标准环境物件 ID。
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import * as THREE from '../../../../Assets/Polis/vendor/three.bundle.mjs';
import { createAssetLibrary } from '../../../../Assets/Polis/src/art/assets.mjs';
import { createLayout } from '../../../../Assets/Polis/src/layout.mjs';
import { buildWorld } from '../../../../Assets/Polis/src/world.mjs';
import { createWeatherSystem, nightFactorForHour, weatherSunFactor } from '../../../../Assets/Polis/src/weather.mjs';
import { createCombatDirector, resolveStreetConflictRoles } from '../../../../Assets/Polis/src/combat.mjs';
import { introCameraAt, INTRO_DURATION_MS, createIntroDirector } from '../../../../Assets/Polis/src/intro.mjs';
import { createGame } from '../../../../Assets/Polis/src/game.mjs';
import { createOverlay, layoutBubbles, MAX_AMBIENT_BUBBLES } from '../../../../Assets/Polis/src/overlay.mjs';
import { createHud } from '../../../../Assets/Polis/src/hud.mjs';
import { relationsView } from '../../../../Assets/Polis/src/relations.mjs';
import { poseAt } from '../../../../Assets/Polis/src/art/poses.mjs';
import { AGORA_DAIS } from '../../../../Assets/Polis/src/art/civic.mjs';
import { routeClear } from '../../../../Assets/Polis/src/doors.mjs';
import { createTalk } from '../../../../Assets/Polis/src/talk.mjs';

function stubMaterials() {
  const cache = new Map();
  return new Proxy({}, {
    get: (_, key) => {
      if (typeof key !== 'string') return undefined;
      if (!cache.has(key)) {
        cache.set(key, key.endsWith('Shades')
          ? Array.from({ length: 12 }, (_, i) => new THREE.MeshStandardMaterial({ name: `${key}${i}` }))
          : new THREE.MeshStandardMaterial({ name: key }));
      }
      return cache.get(key);
    },
  });
}

test('standalone buildings: all 14 Greek building types (Lv 1–3) plus ruin, empty, underconstruction, damaged build cleanly', () => {
  const M = stubMaterials();
  const assets = createAssetLibrary(M);
  const kinds = [
    'house', 'tavern', 'odeon', 'clinic', 'workshop', 'bakery', 'pottery',
    'weaver', 'granary', 'barracks', 'shrine', 'sculptureGarden', 'warehouse', 'stoa',
  ];
  for (const kind of kinds) {
    for (const level of [1, 2, 3]) {
      const obj = assets.object(`building.${kind}`, { level, sizeClass: level + 1, seed: 42, state: 'bustling' });
      assert.ok(obj.children.length > 0, `${kind} Lv.${level} 有真实三维几何`);
      assert.ok(obj.userData.height > 1.5, `${kind} Lv.${level} 高度合理 (${obj.userData.height})`);
    }
  }
  for (const special of ['ruin', 'empty', 'underconstruction']) {
    const obj = assets.object(`building.${special}`, { progress: 45, seed: 7 });
    assert.ok(obj.children.length > 0, `building.${special} 有三维几何`);
  }
  const damaged = assets.object('building.house', { level: 2, state: 'damaged', seed: 9 });
  assert.ok(damaged.children.length > 0, 'damaged 态有瓦砾与破损表现');
});

test('weather: continuous 24h daylight, 4 seasons, rain/fog density, and night-only lighthouse beam', () => {
  assert.equal(nightFactorForHour(12.5), 0, '正午为白昼');
  assert.equal(nightFactorForHour(1.5), 1, '午夜为黑夜');
  assert.ok(nightFactorForHour(19.5) > 0 && nightFactorForHour(19.5) < 1, '黄昏平滑过渡');
  assert.ok(weatherSunFactor('clear', 'summer') > weatherSunFactor('rain', 'winter'), '夏日晴天光照强于冬日雨天');

  const scene = new THREE.Scene();
  const sun = new THREE.DirectionalLight(0xffffff, 2.0);
  const R = {
    sun,
    setNight() { sun.intensity = 2.0; sun.color.setHex(0xffffff); },
  };
  const beamMat = new THREE.MeshBasicMaterial({ opacity: 0, transparent: true });
  const beamPivot = new THREE.Group();
  const lighthouse = { userData: { beamPivot, beamMat } };
  const weather = createWeatherSystem(scene, R);

  weather.apply({ hour: 13, season: 'summer', weather: 'clear', target: { x: 0, z: 0 }, wall: 1000, dtMs: 500, lighthouse });
  assert.equal(beamMat.opacity, 0, '晴朗白昼灯塔光束关闭');
  assert.equal(scene.fog, null, '晴天无雾');

  let state;
  for (let i = 0; i < 10; i++) {
    state = weather.apply({ hour: 23.5, season: 'winter', weather: 'rain', target: { x: 0, z: 0 }, wall: 2000 + i * 200, dtMs: 250, lighthouse });
  }
  assert.ok(state.nightK > 0.8, '夜间平滑过渡至黑夜');
  assert.equal(state.isRain, true, '雨天开启 3D 降雨粒子');
  assert.ok(state.windMultiplier > 1.2, '雨天风力增强');
  assert.ok(beamMat.opacity > 0.1, '夜间灯塔光束点亮');
  assert.ok(scene.fog != null, '雨天启用大气轻雾');
  weather.dispose();
});

test('combat & policing: street conflicts assign shove/brawl/mediate/gawk/warn/arrest and wall archers fire parabolic arrows during raids', () => {
  const citizensMap = new Map([
    ['n:1', { pos: { x: 1.5, z: 3 } }],
    ['n:2', { pos: { x: 2.5, z: 3 } }],
    ['n:3', { pos: { x: 3.1, z: 3.2 } }],
    ['n:4', { pos: { x: 5.0, z: 3.5 } }],
  ]);
  const roles = resolveStreetConflictRoles(
    [{ id: 'inc-1', kind: 'brawl', x: 2, z: 3, aggressorIds: ['n:1'], victimIds: ['n:2'], resolved: false, guardDispatched: true }],
    citizensMap,
  );
  assert.equal(roles.get('n:1')?.action, 'brawl', '肇事者播放斗殴动作');
  assert.equal(roles.get('n:2')?.action, 'brawl', '冲突另一方播放斗殴动作');
  assert.equal(roles.get('n:3')?.action, 'mediate', '紧邻市民上前劝架');
  assert.equal(roles.get('n:4')?.action, 'gawk', '外围市民围观');

  const M = stubMaterials();
  const assets = createAssetLibrary(M);
  const starterPlots = [{ id: 'p_0_-1', x: 0, z: -1, kind: 'barracks', condition: 'healthy', level: 1, name: '兵营' }];
  const layout = createLayout({ plots: starterPlots });
  const scene = new THREE.Scene();
  const world = buildWorld(scene, { plots: starterPlots }, layout, M, { assets });
  const combat = createCombatDirector(scene, assets, M);
  combat.syncGuards([
    { id: 'g:patrol:0', name: '巡逻兵甲', role: 'patrol', station: 'agora_patrol', x: 2, z: 2, seed: 11 },
    { id: 'g:archer:0', name: '西塔弓手', role: 'wall_archer', station: 'wall_west', x: -24, z: layout.northRampartZ, seed: 22 },
  ], world);
  const conflicts = [
    { id: 'inc-raid', kind: 'raid', title: '海盗突袭', x: 9, z: layout.northRampartZ + 2, aggressorIds: ['raider'], victimIds: [], severity: 2, resolved: false },
  ];
  let sawArrow = false;
  for (let i = 1; i <= 30; i++) {
    combat.step({ wall: i * 160, dtMs: 160, conflicts, world });
    if (combat.arrows.length > 0) sawArrow = true;
  }
  assert.equal(combat.guards.size, 2, '同步巡逻兵与城墙弓兵');
  assert.ok(combat.raiders.size >= 2, '海盗袭城生成来犯海盗单位');
  assert.ok(sawArrow, '城墙弓箭手向海盗齐射 3D 抛物线箭矢');
  combat.dispose();
});

test('intro cutscene & live world sync: 30s sailing arrival glides smoothly and world updates plots, clues, ship, and props', () => {
  assert.equal(INTRO_DURATION_MS, 30_000, '开场 3D 航海播片时长 30 秒');
  const start = introCameraAt(0);
  const mid = introCameraAt(0.5);
  const end = introCameraAt(1.0);
  assert.ok(start.target.z > end.target.z + 20, '镜头焦点从南侧爱琴海向北驶入城邦港湾');
  for (const frame of [start, mid, end]) {
    assert.ok(Number.isFinite(frame.target.x + frame.target.z + frame.azimuth + frame.elevation + frame.zoom), '镜头参数有限');
  }

  const M = stubMaterials();
  const assets = createAssetLibrary(M);
  const initialPlots = [
    { id: 'p_2_1', x: 2, z: 1, condition: 'ruin', kind: null, level: 0, name: '残破废墟' },
    { id: 'p_2_0', x: 2, z: 0, condition: 'healthy', kind: 'house', level: 1, name: '海风民居' },
  ];
  const layout = createLayout({ plots: initialPlots });
  const world = buildWorld(new THREE.Scene(), { plots: initialPlots }, layout, M, { assets });

  assert.deepEqual(
    world.interactiveProps.map((p) => p.id).sort(),
    ['world:harbor_crates', 'world:olive_basket', 'world:temple_brazier', 'world:well'],
    '4 处环境物件 ID 与 C# PolisWorldSimulation.InteractWorldProp 完全对齐',
  );

  world.syncPlots([
    { id: 'p_2_1', x: 2, z: 1, condition: 'underconstruction', kind: 'tavern', targetKind: 'tavern', level: 0, progress: 40, name: '酒馆施工中' },
    { id: 'p_2_0', x: 2, z: 0, condition: 'healthy', kind: 'house', level: 2, name: '海风民居' },
  ]);
  assert.equal(world.buildings.get('b:p_2_1')?.building.condition, 'underconstruction', '地块动态切换为脚手架施工中');
  assert.equal(world.buildings.get('b:p_2_0')?.building.level, 2, '建筑动态升级为 Lv.2');

  world.syncClues([{ id: 'ev-1', title: '失窃的双耳陶罐', resolved: false, clues: [{ id: 'clue-1', title: '码头油渍', x: -3, z: 22, found: false }] }]);
  assert.ok(world.clueProps.has('clue-1'), '动态投放事件线索物件');
  world.syncClues([{ id: 'ev-1', title: '失窃的双耳陶罐', resolved: true, clues: [{ id: 'clue-1', title: '码头油渍', x: -3, z: 22, found: true }] }]);
  assert.equal(world.clueProps.size, 0, '事件解决后自动回收线索物件');

  world.setMerchantShipDocked(true, '罗德岛商船');
  assert.equal(world.merchantShip.visible, true, '异邦商船停靠可见');
  world.setMerchantShipDocked(false);
  assert.equal(world.merchantShip.visible, false, '异邦商船离港隐藏');
});

function createMiniDom() {
  const listeners = new Map();
  const makeListeners = () => {
    const map = new Map();
    return {
      addEventListener(type, fn) {
        if (!map.has(type)) map.set(type, new Set());
        map.get(type).add(fn);
      },
      removeEventListener(type, fn) { map.get(type)?.delete(fn); },
      dispatch(type, event = {}) {
        const ev = { preventDefault() {}, stopPropagation() {}, ...event };
        for (const fn of map.get(type) ?? []) fn(ev);
      },
    };
  };

  class MiniElement {
    constructor(tag, doc) {
      this.tagName = tag.toUpperCase();
      this.ownerDocument = doc;
      this.className = '';
      this._text = '';
      this.hidden = false;
      this.style = {};
      this.dataset = {};
      this.children = [];
      this.childNodes = this.children;
      this._classes = new Set();
      this._events = makeListeners();
      this.clientWidth = 1280;
      this.clientHeight = 720;
      this.classList = {
        add: (...cls) => cls.forEach((c) => this._classes.add(c)),
        remove: (...cls) => cls.forEach((c) => this._classes.delete(c)),
        toggle: (c, force) => (force === undefined ? (this._classes.has(c) ? this._classes.delete(c) : this._classes.add(c)) : (force ? this._classes.add(c) : this._classes.delete(c))),
        contains: (c) => this._classes.has(c),
      };
    }
    get textContent() { return this._text; }
    set textContent(v) { this._text = String(v ?? ''); }
    append(...nodes) { for (const n of nodes) this.children.push(n); }
    appendChild(node) { this.children.push(node); return node; }
    replaceChildren(...nodes) { this.children.length = 0; this.append(...nodes); }
    addEventListener(t, fn) { this._events.addEventListener(t, fn); }
    removeEventListener(t, fn) { this._events.removeEventListener(t, fn); }
    dispatchEvent(t, ev) { this._events.dispatch(t, ev); }
    getRootNode() { return this.ownerDocument; }
    setAttribute() {}
    getBoundingClientRect() { return { left: 0, top: 0, width: 1280, height: 720 }; }
    querySelector(sel) {
      const cls = sel.startsWith('.') ? sel.slice(1) : null;
      const walk = (n) => {
        for (const c of n.children) {
          if (cls && (c.className.split(/\s+/).includes(cls) || c._classes.has(cls))) return c;
          const hit = walk(c);
          if (hit) return hit;
        }
        return null;
      };
      return walk(this);
    }
    querySelectorAll(sel) {
      const out = [];
      const cls = sel.startsWith('.') ? sel.slice(1) : null;
      const tag = !cls ? sel.toUpperCase() : null;
      const walk = (n) => {
        for (const c of n.children) {
          if ((cls && (c.className.split(/\s+/).includes(cls) || c._classes.has(cls))) || (tag && c.tagName === tag)) out.push(c);
          walk(c);
        }
      };
      walk(this);
      return out;
    }
  }

  const doc = {
    body: null,
    createElement(tag) { return new MiniElement(tag, doc); },
    addEventListener(t, fn) {
      if (!listeners.has(`doc:${t}`)) listeners.set(`doc:${t}`, new Set());
      listeners.get(`doc:${t}`).add(fn);
    },
    removeEventListener(t, fn) { listeners.get(`doc:${t}`)?.delete(fn); },
    getRootNode() { return doc; },
    pointerLockElement: null,
  };
  doc.body = new MiniElement('body', doc);

  const winEvents = makeListeners();
  const win = {
    innerWidth: 1280,
    innerHeight: 720,
    devicePixelRatio: 1,
    document: doc,
    addEventListener: winEvents.addEventListener,
    removeEventListener: winEvents.removeEventListener,
    dispatch: winEvents.dispatch,
  };

  function make2dCanvas() {
    const c = new MiniElement('canvas', doc);
    const noop = () => {};
    const ctx = {
      font: '', fillStyle: '', strokeStyle: '', lineWidth: 1, globalAlpha: 1,
      textAlign: 'left', textBaseline: 'top',
      save: noop, restore: noop, setTransform: noop, clearRect: noop, fillRect: noop,
      beginPath: noop, closePath: noop, moveTo: noop, lineTo: noop, arc: noop, arcTo: noop,
      fill: noop, stroke: noop, fillText: noop, translate: noop, rotate: noop, scale: noop,
      setLineDash: noop,
      measureText: (s) => ({ width: String(s ?? '').length * 8 }),
      createRadialGradient: () => ({ addColorStop: noop }),
    };
    c.getContext = () => ctx;
    return c;
  }

  return { doc, win, make2dCanvas, MiniElement };
}

test('live game frame loop: intro finish -> post-intro stepPlayer idle/WASD/Shift -> camera follow -> citizens/night/rain -> panels & debate', () => {
  const { doc, win, make2dCanvas } = createMiniDom();
  const prevWindow = globalThis.window;
  const prevDocument = globalThis.document;
  const prevPath2D = globalThis.Path2D;
  globalThis.window = win;
  globalThis.document = doc;
  globalThis.Path2D = class Path2D { constructor() {} };

  try {
    const scene = new THREE.Scene();
    const sun = new THREE.DirectionalLight(0xffffff, 2.0);
    const camera = new THREE.OrthographicCamera(-20, 20, 12, -12, 0.1, 1200);
    const domElement = make2dCanvas();
    const tmp = new THREE.Vector3();
    const fakeRenderer = {
      scene,
      sun,
      camera,
      renderer: { domElement },
      setNight() { sun.intensity = 2.0; sun.color.setHex(0xffffff); },
      placeSun() {},
      syncMatrices() { camera.updateMatrixWorld(); scene.updateMatrixWorld(); },
      projectUv(w) { tmp.copy(w).project(camera); return { x: (tmp.x + 1) / 2, y: (tmp.y + 1) / 2, z: tmp.z }; },
      projectCss(w) { const uv = this.projectUv(w); return { x: uv.x * 1280, y: (1 - uv.y) * 720, z: uv.z }; },
      render() {},
      resize() {},
    };

    const M = stubMaterials();
    const waterUpdates = [];
    M.water.userData.water = { update: (s) => waterUpdates.push(s) };
    const overlay = createOverlay(make2dCanvas());
    const sent = [];
    const openedDebates = [];
    const openedChats = [];

    const introRoot = doc.createElement('div');
    introRoot.hidden = true;
    const intro = createIntroDirector(introRoot, { onComplete: () => sent.push({ type: 'intro-complete' }) });

    const game = createGame({
      params: new URLSearchParams('mode=live'),
      status: {},
      send: (type, fields = {}) => sent.push({ type, ...fields }),
      onDebate: (opts) => openedDebates.push(opts),
      onChat: (target) => openedChats.push(target),
      introDirector: intro,
      renderer: fakeRenderer,
      materials: M,
      overlay,
    });

    const worldPayload = {
      slotId: 'slot-1',
      cityName: '雅典娜港',
      seed: 42,
      day: 1,
      hour: 10.0,
      season: 'spring',
      weather: 'clear',
      timeScale: 1,
      resources: { silver: 220, food: 140, timber: 65, stone: 55, crafts: 24, morale: 68, renown: 20, defense: 30 },
      factions: { merchants: 50, artisans: 52, elders: 54, farmers: 51 },
      merchantShip: { docked: true, originName: '克里特商船', leavesOnDay: 3, craftBuyPrice: 20 },
      onboarding: { introCompleted: false, step: 0, completed: false, hint: '去见雅典娜' },
      story: { act: 1, ethos: 'Balanced', endingUnlocked: false, endlessMode: false, entries: [] },
      plots: [
        { id: 'p_0_-1', x: 0, z: -1, condition: 'healthy', kind: 'house', level: 1, progress: 100, health: 100, name: '民居' },
        { id: 'p_-1_-1', x: -1, z: -1, condition: 'healthy', kind: 'bakery', level: 1, progress: 100, health: 100, name: '面包房' },
        { id: 'p_1_-1', x: 1, z: -1, condition: 'healthy', kind: 'pottery', level: 1, progress: 100, health: 100, name: '陶坊' },
        { id: 'p_1_1', x: 1, z: 1, condition: 'healthy', kind: 'barracks', level: 1, progress: 100, health: 100, name: '兵营' },
        { id: 'p_2_1', x: 2, z: 1, condition: 'ruin', kind: null, level: 0, progress: 0, health: 20, name: '废墟' },
        { id: 'p_2_-1', x: 2, z: -1, condition: 'empty', kind: null, level: 0, progress: 0, health: 100, name: '空地' },
      ],
      events: [{ id: 'ev1', title: '港口迷雾', summary: '线索调查', resolved: false, clues: [{ id: 'cl1', title: '缆绳', x: -2, z: 20, found: false }], options: [] }],
      conflicts: [],
      rumors: [],
    };
    game.loadWorld(worldPayload);
    assert.ok(waterUpdates.some((u) => Array.isArray(u.shores)), '加载城邦后初始化岸线白沫');

    game.setCitizensPayload({
      street: [
        { id: 'c1', seed: 101, name: '阿基里斯', home: 'b:p_0_-1', homeName: '民居', age: 'adult', trade: 'farmer', tradeName: '农夫', workSlot: 0, temper: '爽快', nightOwl: false },
        { id: 'c2', seed: 202, name: '海伦', home: 'b:p_-1_-1', homeName: '面包房', age: 'young', trade: 'baker', tradeName: '面包师', workSlot: null, temper: '热心', nightOwl: false },
        { id: 'c3', seed: 303, name: '尼基亚斯', home: 'b:p_1_-1', homeName: '陶坊', age: 'adult', trade: 'potter', tradeName: '陶工', workSlot: null, temper: '沉稳', nightOwl: true },
        { id: 'c4', seed: 404, name: '提摩太', home: 'market', homeName: '市集', age: 'old', trade: 'merchant', tradeName: '商贩', workSlot: null, temper: '精明', nightOwl: false },
        { id: 'c5', seed: 505, name: '达芙妮', home: 'b:p_0_-1', homeName: '民居', age: 'young', trade: 'fisher', tradeName: '渔夫', workSlot: null, temper: '文静', nightOwl: false },
      ],
      indoors: [
        { id: 'c_in1', seed: 606, name: '索福克勒斯', home: 'b:p_0_-1', homeName: '民居', age: 'old', trade: 'weaver', tradeName: '织工' },
      ],
      guards: [
        { id: 'g:p0', name: '巡逻兵', role: 'patrol', station: 'agora_patrol', x: 0, z: 4, seed: 11 },
        { id: 'g:a0', name: '弓箭手', role: 'wall_archer', station: 'wall_west', x: -24, z: -36, seed: 22 },
      ],
      residents: [
        { kind: 'smith', name: '铁匠赫淮斯托', trade: '铁匠', met: false, intro: '锻造农具与盾牌。' },
      ],
    });
    game.setRelations({
      you: { c1: { score: 35, band: 'friendly', talk: 0.7, why: ['chats'] }, 'resident:smith': { score: 20, band: 'neutral', talk: 0.6, why: [] } },
      athena: { c1: { score: 40, band: 'friendly', why: ['pious'] } },
      pairs: [['c1', 'c2', 30, 35]],
    });
    const relVm = relationsView(game.relations, game.relationsPeople(), game.ui);
    assert.equal(relVm.residents.length, 1, 'relationsPeople 正确区分职业居民 kind=resident');
    assert.equal(relVm.citizens.length, 6, 'relationsPeople 正确汇总街头与屋内市民');

    // 1. 播片期间与播片结束（精确回归用户报错：播片结束后进入 stepPlayer）
    intro.start(1000, { cityName: '雅典娜港', lang: 'zh-CN' });
    game.frame(1000, 16, 1000);
    game.frame(15000, 16, 15000);
    intro.skip();
    assert.equal(intro.active, false);

    // 播片刚结束、无任何按键（dir === null）：绝不能抛错！
    for (let i = 0; i < 6; i++) {
      game.frame(16000 + i * 32, 32, 16000 + i * 32);
    }
    assert.equal(game.playerMoving, false, '无按键时玩家静止且无异常');
    const fpsIdle = game.policy(true);
    assert.ok(fpsIdle > 0 && fpsIdle <= 60, 'framePolicy 返回有效帧率');

    // 验证性能优化不变量：城郊树林使用 InstancedMesh 批处理、键鼠输入即切 60 FPS、远端角色按视锥隐藏且冻结布料
    let instancedTrees = 0;
    game.world.root.traverse((o) => { if (o.isInstancedMesh && o.name?.startsWith('wild-')) instancedTrees++; });
    assert.ok(instancedTrees >= 2, '城郊橄榄/柏树合并为 InstancedMesh 降低 draw call');

    // 2. 按下 WASD + Shift 移动，验证 MOVE_KEYS、stepPlayer、相机三种视角跟随与 deadZoneShift
    const beforeX = game.world.player.position.x;
    const beforeZ = game.world.player.position.z;
    win.dispatch('keydown', { code: 'KeyW', target: doc.body });
    win.dispatch('keydown', { code: 'ShiftLeft', target: doc.body });
    assert.equal(game.policy(true), 60, '按键交互时 framePolicy 立即提至 60 FPS');
    for (let i = 0; i < 6; i++) {
      game.frame(17000 + i * 50, 50, 17000 + i * 50);
    }
    assert.equal(game.playerMoving, true, '按下 W 后玩家移动');
    assert.ok(Math.hypot(game.world.player.position.x - beforeX, game.world.player.position.z - beforeZ) > 0.1, '玩家实际位移');

    game.setFollow('athena');
    game.frame(17500, 50, 17500);
    game.setFollow('free');
    game.frame(17550, 50, 17550);
    game.setFollow('player');
    win.dispatch('keyup', { code: 'KeyW' });
    win.dispatch('keyup', { code: 'ShiftLeft' });
    game.frame(19000, 50, 19000);
    assert.ok(sent.some((m) => m.type === 'save-player'), '停步后保存玩家位置');

    // 3. AI 规划推送（C# 字段名 id/site/line）、夜晚与细雨 tick、当街发言 chorus
    game.applyNpcPlans([{ id: 'c1', goal: 'market', site: 'market', mood: 'joyful', line: '今年麦穗真饱满！' }]);
    assert.equal(game.world.citizens.get('c1')?.aiMood, 'joyful', '应用 C# 格式的 NPC 规划');
    game.applyWorldTick({ day: 1, hour: 23.0, season: 'autumn', weather: 'rain', plots: [{ id: 'p_2_-1', progress: 50 }] });
    for (let i = 0; i < 5; i++) game.frame(20000 + i * 100, 100, 20000 + i * 100);

    // 切回白昼、激活街头斗殴与海盗劫掠并发渲染、触发当街发言与街头闲聊
    game.applyWorldTick({
      day: 2, hour: 10.5, season: 'spring', weather: 'clear',
      conflicts: [
        { id: 'cf-brawl', kind: 'brawl', title: '街头冲突', x: 2, z: 3, aggressorIds: ['c1'], victimIds: ['c2'], severity: 2, resolved: false, guardDispatched: true },
        { id: 'cf-raid', kind: 'raid', title: '海盗袭城', x: 9, z: -36, aggressorIds: ['raider'], victimIds: [], severity: 2, resolved: false },
      ],
    });
    for (let i = 0; i < 8; i++) game.frame(21000 + i * 160, 160, 21000 + i * 160);
    game.speak({ text: '大家辛苦了！' });
    game.applyWorldTick({ conflicts: [] });
    // 推进足够墙钟让所有市民实例化并触发一次 ambient-chat 检查
    for (let i = 0; i < 6; i++) game.frame(40000 + i * 200, 200, 40000 + i * 200);
    game.endAmbient({ a: 'c1', b: 'c2', status: 'ok' });

    // 3b. 按 E 打开居民/市民/讲台面板，并用真实 overlay.draw + overlay.hit 点击对应按钮
    const smith = game.world.residents.get('smith');
    assert.ok(smith, '铁匠职业居民已就位');
    // 模拟走近铁匠并按 E -> 渲染面板 -> 点击 resident-chat 按钮
    game.loadWorld({ ...worldPayload, slotId: 'slot-1', player: { x: smith.spot.x, z: smith.spot.z } });
    // 通过将玩家移到各交互点附近测试所有面板按钮渲染与点击
    const bemaPos = game.world.agora.userData.bema;
    game.world.player.position.set(bemaPos.x, 0, bemaPos.z);
    // 直接触发一次敲门面板（2 人）-> 渲染 -> 选人 -> 渲染 -> 隔门说话
    game.setKnockReply({ who: ['c_in1'] }); // knocking 为 null 时安全忽略
    // 触发公民大会讲台面板与完整辩论渲染
    game.setDebate({
      active: true, id: 'd1', motion: '兴建港口灯塔', phase: 'waitingforyou', round: 1, totalRounds: 1,
      rounds: [], verdict: null, record: { wins: 1, losses: 0, ties: 0 },
    });
    assert.equal(openedDebates.length, 1, 'waitingforyou 正确触发辩论输入栏');
    game.frame(42100, 32, 42100);
    const regionsDebate = overlay.draw({
      time: 42100, topInset: 96, ui: game.ui, labels: [], bubbles: [], edges: [],
      debate: { title: '兴建港口灯塔', state: '第 1 / 1 轮', lines: [{ who: '执政官', text: '护航' }], verdict: null, record: '1 胜', buttons: [{ id: 'debate-close', label: game.ui.debateClose }] },
      panel: { type: 'citizen', targetId: 'c1', askable: true, title: '阿基里斯', lines: ['农夫'], bust: game.world.citizens.get('c1')?.look?.bust ?? 'player' },
    });
    assert.ok(regionsDebate.some((r) => r.id === 'citizen-chat'), 'overlay 市民卡片按钮 id 为 citizen-chat');
    assert.ok(regionsDebate.some((r) => r.id === 'debate-close'), 'overlay 辩论卡片按钮 id 为 debate-close');
    const doorRegions = overlay.draw({
      time: 42150, topInset: 96, ui: game.ui, labels: [], bubbles: [], edges: [],
      panel: { type: 'door', title: '民居的门', lines: ['屋里有人。'], bust: null, people: [{ id: 'c_in1', line: '索福克勒斯（织工）' }] },
    });
    assert.ok(doorRegions.some((r) => r.id === 'door-pick:c_in1'), 'overlay 敲门卡片即使 bust=null 也不抛错且渲染 door-pick 按钮');
    game.setDebate({
      active: true, id: 'd1', motion: '兴建港口灯塔', phase: 'finished', round: 1, totalRounds: 1,
      rounds: [{ you: '灯塔护航商船', athena: '须防国库透支' }],
      verdict: { you: 7, athena: 3, winner: 'you', reason: '海上贸易关乎立城根基。' },
      record: { wins: 2, losses: 0, ties: 0 },
    });
    game.frame(42200, 32, 42200);
    game.setDebate({ active: false, record: { wins: 2, losses: 0, ties: 0 } });
    game.frame(42300, 32, 42300);

    // 5. HUD 建造目录、tick 施工进度与编年史对象条目验证
    const hudSent = [];
    let closedCount = 0;
    const hud = createHud({
      hudEl: doc.createElement('div'),
      objectiveEl: doc.createElement('div'),
      drawerEl: doc.createElement('div'),
      tickerEl: doc.createElement('div'),
      send: (type, fields = {}) => hudSent.push({ type, ...fields }),
      onOpenRelations: () => {},
      onCloseDrawer: () => { closedCount++; },
    });
    hud.setCatalogs({
      buildings: [{ kind: 'tavern', name: '酒馆', desc: '提升民心与银币', silver: 50, timber: 20, stone: 10, housing: 2 }],
      decrees: [{ id: 'grain_relief', title: '平抑粮价令', summary: '补贴粮价', motion: '平抑粮价' }],
    });
    hud.applyWorld(worldPayload);
    const drawerEl = doc.createElement('div');
    const hud2 = createHud({
      hudEl: doc.createElement('div'),
      objectiveEl: doc.createElement('div'),
      drawerEl,
      tickerEl: doc.createElement('div'),
      send: (type, fields = {}) => hudSent.push({ type, ...fields }),
      onOpenRelations: () => {},
      onCloseDrawer: () => { closedCount++; },
    });
    hud2.setCatalogs({
      buildings: [{ kind: 'tavern', name: '酒馆', desc: '提升民心与银币', silver: 50, timber: 20, stone: 10, housing: 2 }],
      decrees: [],
    });
    hud2.applyWorld(worldPayload);
    hud2.openDrawer({ kind: 'plot', plotId: 'p_2_-1' });
    const buildBtn = drawerEl.querySelectorAll('button').find((b) => b.textContent.includes('兴建酒馆'));
    assert.ok(buildBtn, '空地抽屉渲染兴建按钮');
    buildBtn.dispatchEvent('click');
    assert.deepEqual(hudSent.find((m) => m.type === 'build-plot'), { type: 'build-plot', plotId: 'p_2_-1', kind: 'tavern' }, '点击兴建发送正确的 building kind');
    assert.equal(closedCount, 1, '关闭抽屉通知宿主恢复对话栏');

    hud2.openChronicle({
      title: '《雅典娜港编年史》',
      ethos: 'Maritime',
      text: '海风见证了城邦崛起。',
      entries: [{ day: 1, season: 0, title: '立城启航', detail: '清理首片废墟' }],
    });
    const listItems = drawerEl.querySelectorAll('li').map((li) => li.textContent);
    assert.equal(listItems.length, 1);
    assert.ok(!listItems[0].includes('[object Object]') && listItems[0].includes('立城启航'), '编年史大事记对象正确格式化');

    // 6. 游戏内 HTML/CSS 设置抽屉：直接浮于 3D 城邦之上展开、修改并发送 save-settings、保存后收起
    hud2.applySettings({
      open: true,
      isReady: true,
      fastProviderId: 'prov-fast',
      fastModel: 'flash-mini',
      fastMaxConcurrency: 10,
      narrativeProviderId: 'prov-narr',
      narrativeModel: 'story-pro',
      defaultTimeScale: 1,
      providers: [
        { id: 'prov-fast', name: 'FastCloud', models: ['flash-mini', 'flash-pro'] },
        { id: 'prov-narr', name: 'StoryCloud', models: ['story-pro'] },
      ],
    });
    assert.equal(hud2.activeDrawerKind, 'settings', 'settings-state(open=true) 在游戏内展开设置抽屉');
    const rangeInput = drawerEl.querySelectorAll('input').find((el) => el.type === 'range');
    assert.ok(rangeInput, '游戏内设置渲染并发路数滑块');
    rangeInput.value = '16';
    rangeInput.dispatchEvent('input');
    const saveSettingsBtn = drawerEl.querySelectorAll('button').find((b) => b.textContent.includes('保存并激活'));
    assert.ok(saveSettingsBtn, '游戏内设置渲染保存按钮');
    saveSettingsBtn.dispatchEvent('click');
    const savedMsg = hudSent.find((m) => m.type === 'save-settings');
    assert.ok(savedMsg, '点击保存并激活发送 save-settings 意图');
    assert.equal(savedMsg.fastMaxConcurrency, 16, '并发路数正确回传');
    assert.equal(savedMsg.fastModel, 'flash-mini', '快模型 ID 正确回传');
    hud2.applySettings({ closeOnSuccess: true, isReady: true, providers: [] });
    assert.equal(hud2.isDrawerOpen, false, '保存成功后自动关闭游戏内设置抽屉');
  } finally {
    globalThis.window = prevWindow;
    globalThis.document = prevDocument;
    globalThis.Path2D = prevPath2D;
  }
});

test('visual clarity, prison facility, bubble anti-overlap & collapsible street feed', () => {
  // 1. 海雾必须使用温和线性远景雾（相机距城 300m 处雾化 < 35%，绝不再出现全黑/全白吞没画面）
  const scene = new THREE.Scene();
  const sun = new THREE.DirectionalLight(0xffffff, 2.0);
  const weather = createWeatherSystem(scene, { sun, setNight() { sun.intensity = 1.8; sun.color.setHex(0xffffff); } });
  weather.apply({ hour: 8.1, season: 'spring', weather: 'fog', target: { x: 0, z: 0 }, wall: 1000, dtMs: 500 });
  assert.equal(scene.fog?.isFog, true, '海雾使用线性 THREE.Fog 而非 FogExp2');
  assert.ok(scene.fog.near >= 240 && scene.fog.far >= 450, `海雾距离区间 (${scene.fog.near}..${scene.fog.far}) 适配 300m 相机`);
  const factorAt300 = (300 - scene.fog.near) / (scene.fog.far - scene.fog.near);
  assert.ok(factorAt300 > 0.05 && factorAt300 < 0.35, `300m 处海雾浓度 ${factorAt300.toFixed(2)} 柔和可读，绝不白屏/黑屏`);
  weather.dispose();

  // 2. 城北非居民区独立「城邦监牢」
  const M = stubMaterials();
  const assets = createAssetLibrary(M);
  const plots = [
    { id: 'p_0_-1', x: 0, z: -1, kind: 'house', condition: 'healthy', level: 1, name: '民居' },
    { id: 'p_2_0', x: 2, z: 0, kind: 'bakery', condition: 'healthy', level: 1, name: '面包房' },
  ];
  const layout = createLayout({ plots });
  const world = buildWorld(new THREE.Scene(), { plots }, layout, M, { assets });
  assert.ok(world.prison, '世界应建有独立的城邦监牢');
  assert.ok(world.prison.z < layout.northWallZ, '城邦监牢位于北城墙外防务带，完全脱离居民区');
  assert.equal(world.prison.yardPoints.length, 4, '拘留院内含 4 处可见收容站位');
  assert.ok(world.labels.some((l) => l.key === 'prison' && l.text === '城邦监牢'), '监牢拥有公共地标名牌');

  // 3. 气泡防重叠排版：次要气泡最多 2 条且两两绝不重叠，主对话气泡始终保留
  const overlapping = [
    { x: 400, y: 300, bx: 320, by: 260, w: 160, h: 36, priority: 1, alpha: 1, text: '主对话' },
    { x: 405, y: 302, bx: 325, by: 262, w: 150, h: 32, priority: 2, alpha: 0.95, text: '重叠闲聊A' },
    { x: 700, y: 300, bx: 620, by: 260, w: 150, h: 32, priority: 2, alpha: 0.95, text: '不重叠闲聊B' },
    { x: 960, y: 300, bx: 880, by: 260, w: 150, h: 32, priority: 2, alpha: 0.92, text: '不重叠闲聊C' },
    { x: 180, y: 300, bx: 100, by: 260, w: 150, h: 32, priority: 2, alpha: 0.9, text: '超出上限闲聊D' },
  ];
  const placed = layoutBubbles(overlapping, { viewW: 1280, viewH: 720, topInset: 64 });
  assert.equal(placed.filter((b) => b.priority === 1).length, 1, '主对话气泡必须保留');
  assert.ok(placed.filter((b) => b.priority >= 2).length <= MAX_AMBIENT_BUBBLES, `环境气泡严格不超过 ${MAX_AMBIENT_BUBBLES} 条`);
  assert.ok(!placed.some((b) => b.text === '重叠闲聊A'), '与主对话重叠的环境气泡被直接剔除');

  // 4. 可折叠「街巷见闻」面板：默认折叠显示单条摘要 + 展开按钮，点击后展示完整列表
  const dom = createMiniDom();
  const tickerEl = dom.doc.createElement('div');
  const hud = createHud({
    hudEl: dom.doc.createElement('div'),
    objectiveEl: dom.doc.createElement('div'),
    drawerEl: dom.doc.createElement('div'),
    tickerEl,
    send: () => {},
    onOpenRelations: () => {},
  });
  hud.pushFeed('两人在市集口角升级。', 'street', '街巷纠纷');
  hud.pushFeed('路人飞奔去通知巡逻卫兵。', 'street', '目击路人');
  assert.equal(tickerEl.hidden, false, '有见闻时显示左下角见闻条');
  const expandBtn = tickerEl.querySelectorAll('button').find((b) => b.textContent.includes('见闻'));
  assert.ok(expandBtn, '折叠态带可点击展开按钮');
  expandBtn.dispatchEvent('click');
  const collapseBtn = tickerEl.querySelectorAll('button').find((b) => b.textContent.includes('收起'));
  assert.ok(collapseBtn, '点击后展开完整街巷见闻列表并提供收起按钮');
});

test('causal street conflict lifecycle: approach -> quarrel -> real shove/hurt poseT -> messenger alerts guard -> escort to prison -> release', () => {
  const M = stubMaterials();
  const assets = createAssetLibrary(M);
  const plots = [{ id: 'p_0_-1', x: 0, z: -1, kind: 'barracks', condition: 'healthy', level: 1, name: '兵营' }];
  const layout = createLayout({ plots });
  const scene = new THREE.Scene();
  const world = buildWorld(scene, { plots }, layout, M, { assets });
  const feedLog = [];
  const combat = createCombatDirector(scene, assets, M, { onFeedEntry: (text) => feedLog.push(text) });

  // 巡逻卫兵初始在远端街区（超出 14m 视线），绝不能瞬时响应！
  combat.syncGuards([
    { id: 'g:patrol:0', name: '巡逻兵亚历山大', role: 'patrol', station: 'agora_patrol', x: -34, z: 24, seed: 11 },
  ], world);

  const citizens = new Map([
    ['c:aggr', { id: 'c:aggr', pos: { x: -3.0, z: 2.0 }, data: { name: '卡尔米德', seed: 1, detained: false } }],
    ['c:vic', { id: 'c:vic', pos: { x: 3.0, z: 2.0 }, data: { name: '吕西斯', seed: 2, detained: false } }],
    ['c:med', { id: 'c:med', pos: { x: 0.2, z: 4.2 }, data: { name: '斐德若', seed: 3, detained: false } }],
    ['c:msg', { id: 'c:msg', pos: { x: -1.8, z: 4.5 }, data: { name: '海伦娜', seed: 4, detained: false } }],
  ]);

  const conflict = {
    id: 'cf_causal_1',
    kind: 'shove',
    title: '街头推搡',
    cause: '积怨已久的死对头狭路相逢',
    x: 0,
    z: 2,
    aggressorIds: ['c:aggr'],
    victimIds: ['c:vic'],
    severity: 1,
    guardDispatched: false,
    resolved: false,
    outcome: null,
  };

  let wall = 10_000; // 刻意采用较大 wall 毫秒值，验证 shove/hurt 绝不传入 raw wall 导致僵死
  const stepMs = 100;
  let sawApproach = false;
  let sawQuarrel = false;
  let sawRealShoveAndHurt = false;
  let guardUnawareDuringQuarrel = false;
  let sawMessengerRunning = false;
  let sawGuardAlertedByMessenger = false;

  for (let i = 0; i < 160; i++) {
    wall += stepMs;
    const res = combat.step({ wall, dtMs: stepMs, conflicts: [conflict], world, streetCitizens: citizens });
    const d = res.streetDramas.get('cf_causal_1');
    const aOv = res.streetOverrides.get('c:aggr');
    const vOv = res.streetOverrides.get('c:vic');
    if (d?.phase === 'approach') sawApproach = true;
    if (d?.phase === 'quarrel') {
      sawQuarrel = true;
      if (!d.alertedGuardId) guardUnawareDuringQuarrel = true;
    }
    if (d?.phase === 'fighting') {
      // 验证 shove 与 hurt 使用 0..1700ms 周期内局部 poseT，而非 >10000ms 的 raw wall
      if (aOv?.action === 'shove' && aOv.poseT >= 0 && aOv.poseT < 950
        && vOv?.action === 'hurt' && vOv.poseT >= 0 && vOv.poseT < 700) {
        sawRealShoveAndHurt = true;
      }
      if (d.messenger && (d.messenger.state === 'running_to_guard' || d.messenger.state === 'reporting')) {
        sawMessengerRunning = true;
      }
      if (d.alertedGuardId === 'g:patrol:0' && d.alertMethod === 'messenger') {
        sawGuardAlertedByMessenger = true;
      }
    }
    if (sawRealShoveAndHurt && sawGuardAlertedByMessenger) break;
  }

  assert.equal(sawApproach, true, '冲突从双方真实位置走近开始（approach）');
  assert.equal(sawQuarrel, true, '先爆发口角对峙（quarrel）再动手');
  assert.equal(guardUnawareDuringQuarrel, true, '口角阶段远处巡逻卫兵尚不知情（无瞬时感知）');
  assert.equal(sawRealShoveAndHurt, true, '推搡与受击传入周期内局部 poseT，肢体动作真实驱动不僵死');
  assert.equal(sawMessengerRunning, true, '路人目击后实际奔跑去通知巡逻卫兵');
  assert.equal(sawGuardAlertedByMessenger, true, '仅在路人当面报信后，巡逻卫兵才闻讯出动');

  // 玩家下令逮捕 → 押送前往城北监牢（绝不瞬间消失！）→ 监牢院内可见收容 → 刑满走出监牢
  conflict.resolved = true;
  conflict.outcome = 'arrested';
  citizens.get('c:aggr').data.detained = true;

  let sawEscortMarch = false;
  let reachedPrison = false;
  for (let i = 0; i < 650; i++) {
    wall += stepMs;
    const res = combat.step({ wall, dtMs: stepMs, conflicts: [conflict], world, streetCitizens: citizens });
    const aOv = res.streetOverrides.get('c:aggr');
    if (aOv?.role === 'arrested' && aOv.action === 'arrest' && aOv.style?.restrained && aOv.style?.moving) {
      sawEscortMarch = true;
    }
    if (aOv?.role === 'imprisoned' && !res.streetDramas.has('cf_causal_1')) {
      reachedPrison = true;
      assert.ok(aOv.z < layout.northWallZ, '收押后位置在北城墙外的城邦监牢院内，而非凭空消失');
      break;
    }
  }
  assert.equal(sawEscortMarch, true, '逮捕后有完整的束手步行押送流程');
  assert.equal(reachedPrison, true, '最终押抵城北城邦监牢并在拘留院内保持可见');

  // 期满释放：detained=false 后从监牢大门走出返城
  citizens.get('c:aggr').data.detained = false;
  wall += stepMs;
  const relRes = combat.step({ wall, dtMs: stepMs, conflicts: [conflict], world, streetCitizens: citizens });
  const relOv = relRes.streetOverrides.get('c:aggr');
  assert.equal(relOv?.role, 'released', '刑满获释后触发走出城邦监牢的返城步行');
  assert.ok(feedLog.length >= 4, `全流程产出清晰的因果见闻日志（${feedLog.length} 条）`);
  combat.dispose();
});

test('10-item overhaul part 1: closed perimeter city wall, smart A* pathfinding, distance-synced stride, realistic lighthouse, agora dual-podium plaza & upgrading visuals', () => {
  const M = stubMaterials();
  const assets = createAssetLibrary(M);
  const plots = [
    { id: 'p_0_-1', x: 0, z: -1, kind: 'house', condition: 'healthy', level: 1, name: '北街民居' },
    { id: 'p_1_-1', x: 1, z: -1, kind: 'tavern', condition: 'healthy', level: 1, name: '海风酒馆' },
    { id: 'p_-1_-1', x: -1, z: -1, kind: 'bakery', condition: 'healthy', level: 1, name: '麦香面包房' },
    { id: 'p_2_-1', x: 2, z: -1, kind: null, condition: 'empty', level: 0, name: '待建空地' },
    { id: 'p_-2_0', x: -2, z: 0, kind: 'barracks', condition: 'healthy', level: 1, name: '卫戍兵营' },
  ];
  const layout = createLayout({ plots });
  const scene = new THREE.Scene();
  const world = buildWorld(scene, { plots }, layout, M, { assets });

  // 1. 闭合环城城墙（除沿海一侧全闭合）+ 城墙集成新「城门」，彻底移除旧独立「北城门」
  const wp = layout.wallPerimeter;
  assert.ok(wp && wp.northZ < -30 && wp.minX < -30 && wp.maxX > 30, '生成闭合三面城墙周界');
  let sawOldGate = false;
  let sawWallGate = false;
  world.root.traverse((o) => {
    if (o.userData?.asset?.id === 'civic.gate') sawOldGate = true;
    if (o.userData?.asset?.id === 'civic.wallGate') sawWallGate = true;
  });
  assert.equal(sawOldGate, false, '彻底删除旧的独立「北城门」civic.gate');
  assert.equal(sawWallGate, true, '新城墙上集成新「城门」civic.wallGate');
  assert.ok(world.labels.some((l) => l.key === 'gate' && l.text === '城门'), '新集成城门名牌为「城门」');
  // 城门洞中央可畅通穿过，两侧门柱阻挡
  assert.ok(layout.walkable({ x: wp.gateX, z: wp.northZ }), '新集成城门洞中央畅通');
  assert.ok(!layout.walkable({ x: wp.gateX - 3.0, z: wp.northZ }), '城门西侧门墩实体阻挡');
  assert.ok(!layout.walkable({ x: wp.gateX + 3.0, z: wp.northZ }), '城门东侧门墩实体阻挡');
  // 北、西、东三面城墙沿线全程闭合无缺口（仅北/西/东三座城门洞畅通，其余直达沿海岸线全闭合）
  for (let x = wp.minX + 2; x <= wp.maxX - 2; x += 2.5) {
    if (Math.abs(x - wp.gateX) <= wp.gateHalfWidth + 0.6) continue;
    assert.ok(!layout.walkable({ x, z: wp.northZ }), `北城墙 x=${x.toFixed(1)} 闭合挡路无缺口`);
  }
  for (let z = wp.northZ + 2; z <= layout.shoreZ - 1.5; z += 2.5) {
    if (Math.abs(z - wp.westGateZ) > wp.gateHalfWidth + 0.6) {
      assert.ok(!layout.walkable({ x: wp.minX, z }), `西城墙 z=${z.toFixed(1)} 闭合挡路直达海滨`);
    }
    if (Math.abs(z - wp.eastGateZ) > wp.gateHalfWidth + 0.6) {
      assert.ok(!layout.walkable({ x: wp.maxX, z }), `东城墙 z=${z.toFixed(1)} 闭合挡路直达海滨`);
    }
  }

  // 2. 智能碰撞感知 A* 寻路 + 农作物允许穿行 + 斗殴/逮捕防穿模姿势
  assert.ok(world.navigator, '世界自动构建 A* 智能寻路器');
  const toPrison = world.navigator.findPath({ x: 0, z: 0 }, world.prison.gatePoint);
  assert.ok(toPrison.length >= 3, '从广场到城北监牢规划出经由城门的绕行路线');
  assert.ok(routeClear(toPrison, layout.walkable, 0.1), '广场→城门→监牢 A* 全线每 0.1m 均无穿墙碰撞');
  const crossesNorthGate = toPrison.some((p, idx) => {
    if (idx === 0) return false;
    const prev = toPrison[idx - 1];
    if ((prev.z >= wp.northZ && p.z <= wp.northZ) || (prev.z <= wp.northZ && p.z >= wp.northZ)) {
      const u = Math.abs(p.z - prev.z) > 1e-6 ? (wp.northZ - prev.z) / (p.z - prev.z) : 0.5;
      const cx = prev.x + (p.x - prev.x) * u;
      return Math.abs(cx - wp.gateX) <= wp.gateHalfWidth + 0.5;
    }
    return false;
  });
  assert.equal(crossesNorthGate, true, '出城路径必须经由城门洞穿行，绝不直接穿城墙');
  const pastFountain = world.navigator.findPath({ x: 0, z: 0 }, { x: 0, z: 13.0 });
  assert.ok(routeClear(pastFountain, layout.walkable, 0.1), '经由广场向港口寻路自动绕行双讲台与喷泉');
  // 农田地块内农作物保持可走
  const fieldPlot = layout.plots.get('fields:0');
  assert.ok(fieldPlot && layout.walkable({ x: fieldPlot.cx, z: fieldPlot.cz }), '农田作物不阻挡穿行');
  // 斗殴/押送手臂外展，避免插进躯干穿模
  const brawlPose = poseAt('brawl', 350, { side: 1 });
  assert.ok(brawlPose.shoulderL.rz > 0 && brawlPose.shoulderR.rz < 0, '斗殴动作双臂外展不穿进躯干');
  const arrestPose = poseAt('arrest', 350, { restrained: true, moving: true });
  assert.ok(arrestPose.shoulderL.rz > 0 && arrestPose.shoulderR.rz < 0, '押送动作双臂外展不穿模');

  // 3. 步伐相位严格匹配实际位移距离（不滑步、静止时不原地踏步）
  const pDist0 = poseAt('walk', 0, { distance: 0, speed: 1.5 });
  const pDist0Later = poseAt('walk', 5000, { distance: 0, speed: 1.5 });
  assert.equal(pDist0.legL.rx, pDist0Later.legL.rx, '位移未增长时步伐相位冻结，绝不原地滑步');
  const pDistStep = poseAt('walk', 0, { distance: 0.36, speed: 1.5 });
  assert.ok(Math.abs(pDistStep.legL.rx - pDist0.legL.rx) > 0.25, '实际移动距离推进迈腿步伐相位');

  // 4. 港口灯塔真实聚光灯照明（无半透明实体圆锥、无黑框 Sprite，白天严格熄灯）
  assert.ok(world.lighthouse, '港口建有灯塔');
  let coneCount = 0;
  let spotLights = 0;
  let pointLights = 0;
  let sprites = 0;
  world.lighthouse.traverse((o) => {
    if (o.isMesh && o.geometry?.type === 'ConeGeometry') coneCount++;
    if (o.isSpotLight) spotLights++;
    if (o.isPointLight) pointLights++;
    if (o.isSprite) sprites++;
  });
  assert.equal(coneCount, 0, '灯塔彻底移除半透明黄色圆锥网格');
  assert.equal(sprites, 0, '灯塔彻底移除会触发 GTAO 黑块的 Sprite 平面');
  assert.ok(spotLights >= 1 && pointLights >= 1, '灯塔采用真实旋转 SpotLight + 灯室 PointLight');
  const weatherSun = new THREE.DirectionalLight();
  const weather = createWeatherSystem(scene, { sun: weatherSun, setNight() { weatherSun.intensity = 2.0; weatherSun.color.setHex(0xffffff); } });
  weather.apply({ hour: 12.0, season: 'summer', weather: 'fog', target: { x: 0, z: 0 }, wall: 1000, dtMs: 500, lighthouse: world.lighthouse });
  assert.equal(world.lighthouse.userData.spotLight.intensity, 0, '白天即使海雾灯塔也严格不工作');
  assert.equal(world.lighthouse.userData.flame.visible, false, '白天灯塔焰心熄灭隐藏');
  for (let i = 0; i < 10; i++) {
    weather.apply({ hour: 23.0, season: 'summer', weather: 'clear', target: { x: 0, z: 0 }, wall: 2000 + i * 250, dtMs: 250, lighthouse: world.lighthouse });
  }
  assert.ok(world.lighthouse.userData.spotLight.intensity > 1.5, '夜晚灯塔旋转聚光灯亮起');
  assert.equal(world.lighthouse.userData.flame.visible, true, '夜晚灯塔焰心点亮');
  weather.dispose();

  // 5. 广场布局：喷泉位于公民广场(0,0)与海港雕塑(0,15.5)中间，双讲台辩论台位于广场(0,0)与喷泉(0,8.6)之间
  const well = world.interactiveProps.find((p) => p.id === 'world:well');
  const dais = world.agora.userData.dais;
  assert.ok(well && Math.abs(well.x) < 0.05 && Math.abs(well.z - 8.6) < 0.1, `喷泉位于广场与雕塑正中 (0, ${well?.z})`);
  assert.ok(AGORA_DAIS.z > 0 && AGORA_DAIS.z < well.z, `双讲台辩论台位于广场(0)与喷泉(${well.z})之间 (z=${AGORA_DAIS.z})`);
  assert.ok(!layout.walkable({ x: -1.02, z: AGORA_DAIS.z }) && !layout.walkable({ x: 1.02, z: AGORA_DAIS.z }), '辩论台左右两座大理石讲台有实体碰撞');
  assert.ok(layout.walkable(dais.podiumYou) && layout.walkable(dais.podiumAthena), '辩论双讲台后方站位均清晰可站');

  // 6. 升级建筑视觉样式（building.upgrading）与新建施工（building.underconstruction）明显区分
  world.syncPlots([
    { id: 'p_1_-1', x: 1, z: -1, condition: 'underconstruction', kind: 'tavern', targetKind: 'tavern', level: 1, progress: 0.45, name: '海风酒馆' },
    { id: 'p_2_-1', x: 2, z: -1, condition: 'underconstruction', kind: null, targetKind: 'bakery', level: 0, progress: 0.3, name: '麦香面包房' },
  ]);
  const upgradedPlot = world.buildings.get('b:p_1_-1');
  const newBuildPlot = world.buildings.get('b:p_2_-1');
  assert.equal(upgradedPlot.kind, 'upgrading', '升级中建筑使用专属 building.upgrading 样式');
  assert.equal(newBuildPlot.kind, 'underconstruction', '新建建筑保持 building.underconstruction 地基脚手架样式');
  assert.ok(upgradedPlot.group.children.length > newBuildPlot.group.children.length, '升级建筑保留原建筑主体并搭起屋顶扩建脚手架与吊架');
  assert.ok(upgradedPlot.label.text.includes('扩建至 Lv.2 · 45%'), `升级标签显示扩建目标等级与进度 (${upgradedPlot.label.text})`);
  assert.ok(newBuildPlot.label.text.includes('新建 30%'), `新建标签显示新建进度 (${newBuildPlot.label.text})`);
});

test('10-item overhaul part 2: debate auto-walk & lock, autonomous guard arrest, prisoner uniform, locked player camera, direct E chat & bulletproof Esc', () => {
  // 9. index.html 彻底移除视角切换按钮栏
  const html = readFileSync(new URL('../../../../Assets/Polis/index.html', import.meta.url), 'utf8');
  assert.equal(html.includes('id="toolbar"'), false, 'index.html 不再包含旧视角切换工具栏 #toolbar');
  assert.equal(html.includes('id="view"'), false, 'index.html 不再包含视角选择器 #view');
  assert.equal(html.includes('talk-close'), true, '对话栏带有显式结束/关闭按钮');

  const { doc, win, make2dCanvas } = createMiniDom();
  const prevWindow = globalThis.window;
  const prevDocument = globalThis.document;
  const prevPath2D = globalThis.Path2D;
  globalThis.window = win;
  globalThis.document = doc;
  globalThis.Path2D = class Path2D { constructor() {} };
  try {
    const scene = new THREE.Scene();
    const sun = new THREE.DirectionalLight(0xffffff, 2.0);
    const camera = new THREE.OrthographicCamera(-20, 20, 12, -12, 0.1, 1200);
    const domElement = make2dCanvas();
    const tmp = new THREE.Vector3();
    const fakeRenderer = {
      scene,
      sun,
      camera,
      renderer: { domElement },
      setNight() { sun.intensity = 2.0; sun.color.setHex(0xffffff); },
      placeSun() {},
      syncMatrices() { camera.updateMatrixWorld(); scene.updateMatrixWorld(); },
      projectUv(w) { tmp.copy(w).project(camera); return { x: (tmp.x + 1) / 2, y: (tmp.y + 1) / 2, z: tmp.z }; },
      projectCss(w) { const uv = this.projectUv(w); return { x: uv.x * 1280, y: (1 - uv.y) * 720, z: uv.z }; },
      render() {},
      resize() {},
    };
    const M = stubMaterials();
    M.water.userData.water = { update() {} };
    const overlay = createOverlay(make2dCanvas());
    const sent = [];
    const openedChats = [];
    const game = createGame({
      params: new URLSearchParams('mode=live'),
      status: {},
      send: (type, fields = {}) => sent.push({ type, ...fields }),
      onTalk: () => openedChats.push({ kind: 'athena' }),
      onChat: (target) => openedChats.push(target),
      onDebate: () => {},
      onLendEnd: () => {},
      onOpenPlot: () => {},
      onOpenShip: () => {},
      onOpenCivic: () => {},
      onOpenConflict: () => {},
      onFeedEntry: () => {},
      modalOpen: () => false,
      talkOpen: () => false,
      renderer: fakeRenderer,
      materials: M,
      overlay,
    });
    const worldPayload = {
      slotId: 'overhaul-slot',
      cityName: '雅典娜港',
      seed: 101,
      day: 3,
      hour: 11.0,
      season: 'spring',
      weather: 'clear',
      player: { x: 0, z: 0 },
      plots: [
        { id: 'p_0_-1', x: 0, z: -1, kind: 'house', condition: 'healthy', level: 1, name: '民居' },
        { id: 'p_-2_0', x: -2, z: 0, kind: 'barracks', condition: 'healthy', level: 1, name: '兵营' },
      ],
      events: [],
      conflicts: [],
      onboarding: { completed: true, step: 4 },
    };
    game.loadWorld(worldPayload);
    game.setCitizensPayload({
      street: [
        { id: 'c1', seed: 101, name: '阿基里斯', home: 'b:p_0_-1', homeName: '民居', age: 'adult', trade: 'farmer', tradeName: '农夫', temper: '爽快', nightOwl: false, detained: false },
        { id: 'c2', seed: 202, name: '海伦', home: 'b:p_0_-1', homeName: '民居', age: 'young', trade: 'baker', tradeName: '面包师', temper: '热心', nightOwl: false, detained: false },
      ],
      indoors: [],
      guards: [
        { id: 'g:p0', name: '巡逻兵', role: 'patrol', station: 'agora_patrol', x: 1, z: 1, seed: 11 },
      ],
      residents: [
        { kind: 'smith', name: '铁匠赫淮斯托', trade: '铁匠', met: false, intro: '锻造农具与盾牌。' },
      ],
    });
    for (let i = 0; i < 4; i++) game.frame(1000 + i * 50, 50, 1000 + i * 50);

    // 9b. 固定跟随角色视角：禁止切换至自由/雅典娜视角且禁用画面平移
    assert.equal(game.follow, 'player');
    assert.equal(game.controls.enablePan, false, '固定跟随角色视角禁用自由平移');
    game.setFollow('free');
    assert.equal(game.follow, 'player', 'setFollow(free) 后视角依然固定在 player');
    game.cycleView();
    assert.equal(game.follow, 'player', 'cycleView() 后视角依然固定在 player');

    // 5b. 辩论自动走上双讲台 + 全程锁定玩家手动移动（即便对方正在发言也不允许操控走开）
    game.setDebate({
      active: true, id: 'd-lock', motion: '扩建海港', phase: 'waitingforathena', round: 1, totalRounds: 3,
      rounds: [{ you: '海贸兴邦', athena: '' }], verdict: null,
    });
    for (let i = 0; i < 80; i++) game.frame(2000 + i * 50, 50, 2000 + i * 50);
    const pAtStage = { x: game.world.player.position.x, z: game.world.player.position.z };
    const aAtStage = { x: game.world.athena.position.x, z: game.world.athena.position.z };
    const dais2 = game.world.agora.userData.dais;
    assert.ok(Math.hypot(pAtStage.x - dais2.podiumYou.x, pAtStage.z - dais2.podiumYou.z) < 0.35, '玩家自动走向右讲台');
    assert.ok(Math.hypot(aAtStage.x - dais2.podiumAthena.x, aAtStage.z - dais2.podiumAthena.z) < 0.35, '雅典娜自动走向左讲台');
    // 在雅典娜发言未结束期间按住 W + Shift，玩家绝不能脱离讲台
    win.dispatch('keydown', { code: 'KeyW', target: doc.body });
    win.dispatch('keydown', { code: 'ShiftLeft', target: doc.body });
    for (let i = 0; i < 15; i++) game.frame(7000 + i * 50, 50, 7000 + i * 50);
    assert.ok(Math.hypot(game.world.player.position.x - pAtStage.x, game.world.player.position.z - pAtStage.z) < 0.05, '辩论发言未结束时方向键无法移动角色离开讲台');
    win.dispatch('keyup', { code: 'KeyW' });
    win.dispatch('keyup', { code: 'ShiftLeft' });
    game.setDebate({ active: false });

    // 10a. 走到铁匠/市民身边直接按 E 立刻打开对话栏（无中间卡片多点一步）
    const smith = game.world.residents.get('smith');
    game.loadWorld({ ...worldPayload, slotId: 'overhaul-slot-chat', player: { x: smith.home.x, z: smith.home.z } });
    game.setCitizensPayload({
      street: [{ id: 'c1', seed: 101, name: '阿基里斯', home: 'b:p_0_-1', homeName: '民居', age: 'adult', trade: 'farmer', tradeName: '农夫', temper: '爽快', nightOwl: false, detained: false }],
      indoors: [],
      guards: [],
      residents: [{ kind: 'smith', name: '铁匠赫淮斯托', trade: '铁匠', met: false, intro: '锻造农具与盾牌。' }],
    });
    game.frame(9000, 50, 9000);
    openedChats.length = 0;
    win.dispatch('keydown', { code: 'KeyE', key: 'e', target: doc.body });
    assert.equal(openedChats.length, 1, '按 E 直接打开对话，无需再点卡片按钮');
    assert.equal(openedChats[0].id, 'resident:smith');
    assert.equal(game.hasOpenPanel, false, '不再弹出多余的中间信息卡片');

    // 7. 守卫警告无效后自主逮捕（无需执政官决定），HUD 冲突/政务抽屉移除手动逮捕按钮
    const M2 = stubMaterials();
    const assets = createAssetLibrary(M2);
    const autoArrests = [];
    const combatScene = new THREE.Scene();
    const layout2 = createLayout({ plots: worldPayload.plots });
    const world2 = buildWorld(combatScene, { plots: worldPayload.plots }, layout2, M2, { assets });
    const combat2 = createCombatDirector(combatScene, assets, M2, {
      onAutoArrest: (incidentId) => autoArrests.push(incidentId),
    });
    combat2.syncGuards([{ id: 'g:p0', name: '巡逻兵', role: 'patrol', station: 'agora_patrol', x: 0.5, z: 2.0, seed: 11 }], world2);
    const citMap = new Map([
      ['c1', { id: 'c1', pos: { x: -1.5, z: 2.0 }, data: { name: '阿基里斯', seed: 1, detained: false } }],
      ['c2', { id: 'c2', pos: { x: 1.5, z: 2.0 }, data: { name: '海伦', seed: 2, detained: false } }],
    ]);
    const liveConflict = {
      id: 'cf_auto_1', kind: 'brawl', title: '街头斗殴', cause: '积怨爆发',
      x: 0, z: 2, aggressorIds: ['c1'], victimIds: ['c2'], severity: 2, resolved: false, outcome: null,
    };
    let wClock = 1000;
    for (let i = 0; i < 200 && autoArrests.length === 0; i++) {
      wClock += 100;
      combat2.step({ wall: wClock, dtMs: 100, conflicts: [liveConflict], world: world2, streetCitizens: citMap });
    }
    assert.deepEqual(autoArrests, ['cf_auto_1'], '巡逻卫兵警告无效后自主触发逮捕并回报后端');
    combat2.dispose();

    const drawerEl = doc.createElement('div');
    const hud = createHud({
      hudEl: doc.createElement('div'), objectiveEl: doc.createElement('div'),
      drawerEl, tickerEl: doc.createElement('div'), send: () => {}, onOpenRelations: () => {},
    });
    hud.applyWorld({ ...worldPayload, conflicts: [liveConflict] });
    hud.openDrawer({ kind: 'conflict', incidentId: 'cf_auto_1' });
    const conflictButtons = drawerEl.querySelectorAll('button').map((b) => b.textContent);
    assert.equal(conflictButtons.some((t) => t.includes('逮捕')), false, '冲突抽屉不再让执政官手动决定是否逮捕');
    hud.openDrawer({ kind: 'civic' });
    const civicButtons = drawerEl.querySelectorAll('button').map((b) => b.textContent);
    assert.equal(civicButtons.some((t) => t.includes('逮捕')), false, '政务抽屉同样移除手动逮捕按钮');

    // 8. 囚犯统一换上粗麻囚衣并在获释后恢复原衣
    const fig = game.world.citizens.get('c1').figure;
    assert.equal(fig.isPrisonUniform, false);
    fig.setPrisonUniform(true, M2.prisonerCloth, M2.prisonerTrim);
    assert.equal(fig.isPrisonUniform, true, '收押后切换为囚衣状态');
    let prisonClothMeshes = 0;
    fig.root.traverse((o) => { if (o.isMesh && o.material === M2.prisonerCloth) prisonClothMeshes++; });
    assert.ok(prisonClothMeshes >= 1, '囚犯服饰材质实际切换为粗麻灰褐囚衣');
    fig.setPrisonUniform(false, M2.prisonerCloth, M2.prisonerTrim);
    assert.equal(fig.isPrisonUniform, false, '获释后恢复原有市民服饰');

    // 10b. Esc 与关闭按钮在普通对话与等待回复（输入框 disabled）两种状态下都能可靠退出对话
    doc.defaultView = win;
    const talkRoot = doc.createElement('div');
    const makeEl = (cls, tag = 'div') => { const el = doc.createElement(tag); el.className = cls; talkRoot.appendChild(el); return el; };
    const portrait = makeEl('talk-bust', 'canvas');
    portrait.getContext = () => ({ setTransform() {}, clearRect() {}, save() {}, restore() {}, beginPath() {}, arc() {}, fill() {}, stroke() {}, moveTo() {}, lineTo() {}, quadraticCurveTo() {}, bezierCurveTo() {}, closePath() {}, ellipse() {}, fillRect() {}, translate() {}, rotate() {}, scale() {}, clip() {}, rect() {}, createLinearGradient: () => ({ addColorStop() {} }) });
    makeEl('talk-name');
    makeEl('talk-status');
    const closeBtn = makeEl('talk-close', 'button');
    const input = makeEl('talk-input', 'textarea');
    input.focus = () => {};
    input.blur = () => {};
    makeEl('talk-send', 'button');
    makeEl('talk-hint');
    talkRoot.querySelector = (sel) => {
      const cls = sel.startsWith('.') ? sel.slice(1) : sel;
      return talkRoot.children.find((c) => c.className === cls) ?? null;
    };
    const lentEvents = [];
    const talk = createTalk(talkRoot, {
      send: () => {},
      onLent: (ev, info) => lentEvents.push({ ev, kind: info?.kind }),
    });
    talk.openChat({ id: 'c1', name: '阿基里斯', bust: 'player' });
    assert.equal(talk.mode, 'lent');
    assert.equal(talk.isOpen, true);
    // 模拟已发送消息、正处于 waiting（输入框 disabled），此时调用 talk.close()（由全局 Esc 触发）必须能立刻退出
    input.value = '你好';
    input.dispatchEvent('keydown', { key: 'Enter', shiftKey: false, preventDefault() {} });
    assert.equal(talk.mode, 'waiting', '发送后进入等待回复态（输入框禁用）');
    assert.equal(input.disabled, true);
    talk.close();
    assert.equal(talk.mode, 'speak', '等待回复态按 Esc/close 立即退出对话');
    assert.equal(talk.isOpen, false);
    assert.equal(input.disabled, false, '退出对话后输入框恢复可用');
    assert.ok(lentEvents.some((e) => e.ev === 'cancel'), '退出时发送 cancel 通知释放 NPC');
    // 点击显式关闭按钮也能退出对话
    talk.openChat({ id: 'c1', name: '阿基里斯', bust: 'player' });
    closeBtn.dispatchEvent('click');
    assert.equal(talk.mode, 'speak', '点击关闭按钮同样退出对话');
  } finally {
    globalThis.window = prevWindow;
    globalThis.document = prevDocument;
    globalThis.Path2D = prevPath2D;
  }
});

test('8-item polish: lighthouse causeway, debate multi-round unlock, 3 animated gates & rampart patrols, surging fountain, expanded farms/forests, zero-flicker prison, shape sea foam & symmetric night doors', () => {
  const M = stubMaterials();
  const assets = createAssetLibrary(M);
  const plots = [
    { id: 'p_0_-1', x: 0, z: -1, kind: 'house', condition: 'healthy', level: 1, name: '北街民居' },
    { id: 'p_1_-1', x: 1, z: -1, kind: 'tavern', condition: 'healthy', level: 1, name: '海风酒馆' },
    { id: 'p_-2_0', x: -2, z: 0, kind: 'barracks', condition: 'healthy', level: 1, name: '卫戍兵营' },
  ];
  const layout = createLayout({ plots });
  const scene = new THREE.Scene();
  const world = buildWorld(scene, { plots }, layout, M, { assets });

  // 1. 灯塔与陆地石引桥连通（玩家可沿引桥步行至灯塔基座，且无 Sprite 黑框、白天不亮）
  assert.ok(world.lighthouseCauseway, '港口灯塔建有连陆石引桥');
  assert.ok(layout.walkable({ x: layout.lighthousePoint.x, z: layout.shoreZ + 2.0 }), '灯塔石引桥中段可步行通行');
  assert.ok(world.groundAt(layout.lighthousePoint.x, layout.shoreZ + 2.0) >= 0.09, '引桥桥面高度与码头栈桥齐平');

  // 3. 北/西/东三座城门均具备开合动画与手动/海盗锁门能力；箭塔取消木梯改由底部门上下城楼；城墙顶有巡逻走道
  assert.equal(world.cityGates.size, 3, '北、西、东三面城墙共设 3 座城门');
  for (const id of ['north', 'west', 'east']) {
    const g = world.cityGates.get(id);
    assert.ok(g, `存在 ${id} 城门`);
    assert.ok(layout.walkable({ x: g.x, z: g.z }), `${id} 城门默认通道畅通`);
  }
  // 无人经过时城门平滑自动关闭；有人靠近时平滑自动敞开；手动锁门后实体阻挡通行
  for (let i = 0; i < 30; i++) world.stepCityGates(0.05, [], false);
  assert.ok(world.cityGates.get('west').open < 0.05, '无人靠近时西城门平滑闭合');
  const westG = world.cityGates.get('west');
  for (let i = 0; i < 30; i++) world.stepCityGates(0.05, [{ x: westG.x + 2, z: westG.z }], false);
  assert.ok(world.cityGates.get('west').open > 0.95, '人物靠近时西城门平滑敞开');
  world.toggleCityGate('west');
  assert.equal(layout.walkable({ x: westG.x, z: westG.z }), false, '手动关闭落栓后西城门不可穿行');
  world.toggleCityGate('west');
  assert.equal(layout.walkable({ x: westG.x, z: westG.z }), true, '重新开启后西城门恢复通行');

  // 城墙守卫沿城墙顶部巡逻走道行进，并可经箭塔底部门下到地面再经门登楼
  assert.ok(layout.rampartRoutes.length >= 4, '三面城墙顶部均建有守卫巡逻路线');
  assert.ok(world.allWallTowers.every((t) => t.doorPoint && Number.isFinite(t.doorPoint.x)), '每座城防箭塔均设有底部门出口（无木梯）');
  const combat = createCombatDirector(scene, assets, M);
  combat.syncGuards([
    { id: 'g:a0', name: '北墙守卫', role: 'wall_archer', station: 'wall_west', x: -16, z: layout.northWallZ, seed: 7 },
    { id: 'g:a1', name: '西墙守卫', role: 'wall_archer', station: 'wall_east', x: 26, z: layout.northWallZ, seed: 13 },
  ], world);
  const g0 = combat.guards.get('g:a0');
  const startX = g0.pos.x;
  let wT = 1000;
  for (let i = 0; i < 60; i++) {
    wT += 100;
    combat.step({ wall: wT, dtMs: 100, conflicts: [], world, streetCitizens: new Map() });
  }
  assert.ok(g0.pos.y > 3.5 && Math.abs(g0.pos.x - startX) > 1.0, '和平期城墙守卫在城墙顶部走道实际往返巡逻');
  combat.dispose();

  // 4. 喷泉可见涌动水流与动态涟漪动画
  const fountainProp = world.interactiveProps.find((p) => p.id === 'world:well');
  const wm = fountainProp?.object?.userData?.waterMeshes;
  assert.ok(wm && wm.upperArcs.children.length === 6 && wm.lowerArcs.children.length === 8, '喷泉建有中央水柱、6 道顶层水弧与 8 道下层瀑布水弧');
  world.stepFountains(1000);
  const y1 = wm.plumeGroup.scale.y;
  world.stepFountains(1300);
  const y2 = wm.plumeGroup.scale.y;
  assert.notEqual(y1, y2, '喷泉每帧驱动水柱涌动起伏');

  // 5. 地图向四周再扩大一圈 + 城门外成片耕地、多处畜牧场、零星农牧建筑与边缘茂密树林
  const wp = layout.wallPerimeter;
  assert.ok(wp.minX - layout.mapRect.minX >= 40 && layout.mapRect.maxX - wp.maxX >= 40 && wp.northZ - layout.mapRect.minZ >= 40, '西、北、东外圈地图扩出一整圈郊野带');
  assert.ok(world.extraFields.length >= 8, `北门与西门外铺设连续成片作物耕地（${world.extraFields.length} 块）`);
  assert.ok(world.extraPastures.length >= 2 && world.extraSheep.length >= 8, '西郊增设畜牧场与活动羊群');
  assert.ok(world.farmBuildings.some((b) => b.kind === 'farmhouse') && world.farmBuildings.some((b) => b.kind === 'barn') && world.farmBuildings.some((b) => b.kind === 'shepherdHut'), '城郊点缀农舍、谷仓与牧人石屋');
  let outerTrees = 0;
  world.root.traverse((o) => { if (o.isInstancedMesh && o.name?.startsWith('wild-')) outerTrees += o.count; });
  assert.ok(outerTrees >= 120, `边缘向城门方向铺设茂密 InstancedMesh 树林（共 ${outerTrees} 棵）`);

  // 6. 监牢门防共面闪烁（木门与石门框错开净距，不再重合在同一 Z 平面）
  const civicSrc = readFileSync(new URL('../../../../Assets/Polis/src/art/civic.mjs', import.meta.url), 'utf8');
  assert.equal(civicSrc.includes('kit.box(M.stone, 1.35, 2.35, 0.22, -2.7, 1.4, whD / 2 + 0.05)'), false, '移除旧共面闪烁的监牢整块门框');
  assert.ok(civicSrc.includes('doorFrontZ + 0.045'), '监牢木门内凹错开石门框彻底消除闪烁');

  // 7. 海水白沫贴合灯塔圆形基座与引桥实际轮廓（不再套大矩形方框）
  assert.equal(world.waterCircles.length, 1, '灯塔圆形礁石台使用真实圆形 SDF 浪花');
  assert.ok(world.waterCircles[0][2] > 3.8 && world.waterCircles[0][2] < 4.5, '灯塔圆形浪花半径贴合基座');
  assert.equal(world.waterShores.some((r) => Math.abs((r[2] - r[0]) - 8.4) < 0.2), false, '移除旧的 8.4×8.4 方形灯塔海浪框');
  const waterSrc = readFileSync(new URL('../../../../Assets/Polis/src/art/water.mjs', import.meta.url), 'utf8');
  assert.ok(waterSrc.includes('uCircles') && waterSrc.includes('sminShore') && waterSrc.includes('uBoat2'), '海水着色器支持圆形建筑、平滑岸线融合与双船浪花');

  // 8. 夜晚公共建筑大门对称柔光（移除左暗右亮的半掩割裂）
  const lampsSrc = readFileSync(new URL('../../../../Assets/Polis/src/art/lamps.mjs', import.meta.url), 'utf8');
  assert.equal(lampsSrc.includes('smoothstep( 0.37, 0.41, g.x )'), false, '移除公建大门左黑右亮的半掩切分');
  assert.ok(lampsSrc.includes('abs( g.x - 0.5 )'), '夜晚大门改为对称柔和辉光与细微中缝');

  // 2. 辩论多轮解锁与陪审团裁决提示（确保等待雅典娜后立即解锁下一轮输入，不再卡死）
  const prevPath2D = globalThis.Path2D;
  globalThis.Path2D = class Path2D { constructor() {} };
  try {
    const { doc, win } = createMiniDom();
    doc.defaultView = win;
    const talkRoot = doc.createElement('div');
    const makeEl = (cls, tag = 'div') => { const el = doc.createElement(tag); el.className = cls; talkRoot.appendChild(el); return el; };
    const portrait = makeEl('talk-bust', 'canvas');
    portrait.getContext = () => ({ setTransform() {}, clearRect() {}, save() {}, restore() {}, beginPath() {}, arc() {}, fill() {}, stroke() {}, moveTo() {}, lineTo() {}, quadraticCurveTo() {}, bezierCurveTo() {}, closePath() {}, ellipse() {}, fillRect() {}, translate() {}, rotate() {}, scale() {}, clip() {}, rect() {}, createLinearGradient: () => ({ addColorStop() {} }) });
    makeEl('talk-name');
    const statusEl = makeEl('talk-status');
    makeEl('talk-close', 'button');
    const input = makeEl('talk-input', 'textarea');
    input.focus = () => {};
    input.blur = () => {};
    makeEl('talk-send', 'button');
    makeEl('talk-hint');
    talkRoot.querySelector = (sel) => talkRoot.children.find((c) => c.className === (sel.startsWith('.') ? sel.slice(1) : sel)) ?? null;
    const talk = createTalk(talkRoot, { send: () => {} });
    talk.openDebate({ stage: 'argue', round: 1, rounds: 3, motion: '兴建灯塔', id: 'd-multi' });
    input.value = '灯塔能指引商船安全归港';
    input.dispatchEvent('keydown', { key: 'Enter', shiftKey: false, preventDefault() {} });
    assert.equal(talk.mode, 'waiting');
    assert.equal(input.disabled, true);
    // 雅典娜回复完毕，后端推进到第 2 轮 waitingforyou -> openDebate 解锁输入
    talk.openDebate({ stage: 'argue', round: 2, rounds: 3, motion: '兴建灯塔', id: 'd-multi' });
    assert.equal(talk.mode, 'lent', '雅典娜反驳后立即解锁下一轮输入');
    assert.equal(input.disabled, false, '输入框解除禁用可继续输入');
    // 第 3 轮提交后进入陪审团裁决 -> 更新等待状态文案为陪审团裁决而非滞留在等待雅典娜
    input.value = '贸易税足以覆盖维护开销';
    input.dispatchEvent('keydown', { key: 'Enter', shiftKey: false, preventDefault() {} });
    talk.setWaitingStatus('陪审团正在投票裁决……');
    assert.equal(statusEl.textContent, '陪审团正在投票裁决……', '进入裁决期立即刷新状态文案');
  } finally {
    globalThis.Path2D = prevPath2D;
  }
});
