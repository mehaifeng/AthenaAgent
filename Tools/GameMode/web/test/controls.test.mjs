// 操作（2026-10-11 实测之后）：键盘走路相对镜头、撞墙沿墙滑，三种视角与拖动转镜头，对话栏能不能托付。纯逻辑。
// 运行：node --test Tools/GameMode/web/test/
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
  VIEW, VIEW_MODES, MOVE_KEYS, nextView, moveDirection, slide, orbitAngles, deadZoneShift, turnToward, isTypingTarget,
} from '../../../../Assets/Polis/src/controls.mjs';
import { speakView, athenaLend, chatLend, lentView, MAX_LINE_CHARS } from '../../../../Assets/Polis/src/talk.mjs';
import { createLayout, BLOCK } from '../../../../Assets/Polis/src/layout.mjs';
import { UI_ZH } from '../../../../Assets/Polis/src/game.mjs';

const fixture = JSON.parse(readFileSync(new URL('../fixtures/synthetic.json', import.meta.url), 'utf8'));
const near = (a, b, msg) => assert.ok(Math.abs(a - b) < 1e-9, `${msg}：${a} ≠ ${b}`);

test('keys: WASD and the arrows, by physical position', () => {
  assert.deepEqual(new Set(Object.values(MOVE_KEYS)), new Set(['up', 'down', 'left', 'right']));
  for (const [code, dir] of [['KeyW', 'up'], ['ArrowUp', 'up'], ['KeyA', 'left'], ['ArrowLeft', 'left'], ['KeyS', 'down'], ['ArrowDown', 'down'], ['KeyD', 'right'], ['ArrowRight', 'right']]) {
    assert.equal(MOVE_KEYS[code], dir, code);
  }
});

test('walking is relative to the camera: W goes up the screen, D goes right', () => {
  // 镜头在正南（方位角 0）朝北看：W 往北（-z），D 往东（+x）
  let d = moveDirection(new Set(['up']), 0);
  near(d.x, 0, 'W 的 x'); near(d.z, -1, 'W 的 z');
  d = moveDirection(new Set(['right']), 0);
  near(d.x, 1, 'D 的 x'); near(d.z, 0, 'D 的 z');
  // 缺省镜头在东南（45°）：W 朝西北、D 朝东北——画面上方与画面右边
  d = moveDirection(new Set(['up']), Math.PI / 4);
  near(d.x, -Math.SQRT1_2, '45° 时 W 的 x'); near(d.z, -Math.SQRT1_2, '45° 时 W 的 z');
  d = moveDirection(new Set(['right']), Math.PI / 4);
  near(d.x, Math.SQRT1_2, '45° 时 D 的 x'); near(d.z, -Math.SQRT1_2, '45° 时 D 的 z');
  // 斜着走不比直着走快
  d = moveDirection(new Set(['up', 'right']), 0.7);
  near(Math.hypot(d.x, d.z), 1, '斜向是单位长度');
  assert.equal(moveDirection(new Set(), 0), null, '没按就不走');
  assert.equal(moveDirection(new Set(['up', 'down']), 0), null, '相反的两个键互相抵消');
});

test('sliding: blocked steps slide along the wall; standing somewhere unwalkable lets you walk out', () => {
  const wall = (p) => p.x < 10;   // x ≥ 10 是墙
  assert.deepEqual(slide({ x: 9.5, z: 0 }, { x: 1, z: 1 }, wall), { x: 9.5, z: 1 }, '斜着撞墙：沿墙滑');
  const approach = slide({ x: 9.5, z: 0 }, { x: 1, z: 0 }, wall);
  assert.ok(approach.x < 10 && approach.x >= 9.5 && approach.z === 0, `正面撞墙：只会贴近，不横移（${approach.x}, ${approach.z}）`);
  assert.deepEqual(slide({ x: 9.99, z: 0 }, { x: 1, z: 0 }, wall), { x: 9.99, z: 0 }, '贴着墙正面按：不动');
  assert.deepEqual(slide({ x: 5, z: 0 }, { x: 1, z: 0 }, wall), { x: 6, z: 0 }, '没撞上：整步走');
  assert.deepEqual(slide({ x: 12, z: 0 }, { x: 1, z: 0 }, wall), { x: 13, z: 0 }, '站在墙里（城变了）：放行');
  // M3：斜着撞上一根圆柱（半径 0.6），只走 x、只走 z 都进柱子，就偏着滑过去；正对着柱心走则不动
  const post = (p) => Math.hypot(p.x, p.z) > 0.6;
  const start = { x: -0.5, z: -0.5 };
  const slid = slide(start, { x: 0.3, z: 0.3 }, post);
  assert.ok(post(slid) && Math.hypot(slid.x - start.x, slid.z - start.z) > 0.1, `偏着滑过去了（${slid.x.toFixed(2)}, ${slid.z.toFixed(2)}）`);
  assert.ok(Math.hypot(slid.x - start.x, slid.z - start.z) <= Math.hypot(0.3, 0.3) + 1e-9, '偏着走的一步不比原来的长');
  let p = { x: -1.5, z: 0 };
  for (let i = 0; i < 40; i++) p = slide(p, { x: 0.1, z: 0 }, post);
  assert.ok(Math.abs(p.z) < 0.15 && Math.hypot(p.x, p.z) <= 0.62 && p.x < 0, `正对着柱心按住：贴到柱子上，不绕着它蹭出去（${p.x.toFixed(2)}, ${p.z.toFixed(2)}）`);
});

test('sliding on a real city: holding a key against a house never walks you into it', () => {
  const layout = createLayout(fixture);
  const b = fixture.buildings[0];
  // 从房子南边的街上一直往北走（朝房子），走 200 步
  let pos = { x: b.plot.x * BLOCK + 2, z: b.plot.z * BLOCK + 9 };
  assert.ok(layout.walkable(pos), '起点在街上');
  for (let i = 0; i < 200; i++) pos = slide(pos, { x: 0, z: -0.1 }, layout.walkable);
  assert.ok(layout.walkable(pos), `停在墙外（${pos.x.toFixed(2)}, ${pos.z.toFixed(2)}）`);
  assert.ok(pos.z > b.plot.z * BLOCK + 5, '没穿进房子');
  // 斜着往西北走：贴着墙滑到街口去，不会卡死
  const before = pos.x;
  for (let i = 0; i < 200; i++) pos = slide(pos, { x: -0.07, z: -0.07 }, layout.walkable);
  assert.ok(pos.x < before - 5, '沿墙滑出去了');
});

test('views: three of them, free first; dragging turns and tilts within limits', () => {
  assert.deepEqual([...VIEW_MODES], ['free', 'player', 'athena'], '自由视角排第一（缺省）');
  assert.equal(nextView('free'), 'player');
  assert.equal(nextView('player'), 'athena');
  assert.equal(nextView('athena'), 'free');
  const right = orbitAngles(45, 33, 100, 0);
  near(right.azimuth, 45 - 100 * VIEW.degPerPx, '向右拖：方位角减小（景物跟着手转）');
  near(right.elevation, 33, '横拖不改仰角');
  assert.equal(orbitAngles(45, 33, 0, 10_000).elevation, VIEW.maxElevation, '往下拖到头：俯视有上限');
  assert.equal(orbitAngles(45, 33, 0, -10_000).elevation, VIEW.minElevation, '往上拖到头：不会贴地平视');
  assert.ok(VIEW.dragPx >= 4, '点击时手抖几像素不算拖动');
});

test('free view keeps you in the frame: nudges only when you walk out of the middle', () => {
  assert.equal(deadZoneShift({ x: 0.2, y: -0.4 }), null, '在中间的方框里：不动');
  const s = deadZoneShift({ x: 0.9, y: -0.7 });
  near(s.x, 0.9 - VIEW.deadZone, '右边出框多少挪多少');
  near(s.y, -0.7 + VIEW.deadZone, '下边出框多少挪多少');
});

test('turning takes the short way round', () => {
  const t = turnToward(Math.PI - 0.1, -Math.PI + 0.1, 1);
  near(Math.atan2(Math.sin(t), Math.cos(t)), -Math.PI + 0.1, '跨过 ±π 也转到位');
  near(turnToward(0, 1, 0.5), 0.5, '按比例转');
});

test('keys typed into the talk bar are letters, not footsteps', () => {
  assert.ok(isTypingTarget({ tagName: 'TEXTAREA' }));
  assert.ok(isTypingTarget({ tagName: 'input' }));
  assert.ok(isTypingTarget({ tagName: 'DIV', isContentEditable: true }));
  assert.ok(!isTypingTarget({ tagName: 'CANVAS' }));
  assert.ok(!isTypingTarget({ tagName: 'BODY' }));
  assert.ok(!isTypingTarget(null));
});

test('talk bar: standalone polis uses Athena civic advisor chat and street speak (zero Agent delegation or approval seal)', () => {
  const ui = UI_ZH;
  const speakReady = speakView('各位市民日安！', ui);
  assert.equal(speakReady.canSend, true, '写了街上发言：能说');
  assert.equal(speakView('   \n ', ui).canSend, false, '只有空白：不能说');

  const athena = athenaLend(ui);
  assert.equal(lentView('lent', athena, '城防该先建兵营还是剧场？').canSend, true, '空闲时可向雅典娜顾问请教');
  assert.equal(lentView('waiting', athena, '城防该先建兵营还是剧场？').disabled, true, '雅典娜思索时输入框禁用');
  assert.deepEqual(athena.intent('今晚城防如何？'), ['athena-chat', { text: '今晚城防如何？' }], '发的是纯游戏 athena-chat，绝不发 Agent say');
});

test('chatting with a citizen: the bar is lent to him — his name and words, a line of 1–300 characters that goes out as chat, disabled while he thinks', () => {
  const ui = UI_ZH;
  const target = { id: 'c-9', name: '阿里斯通', bust: {} };
  const lend = chatLend(target, ui);
  const typing = lentView('lent', lend, '  今天风大吗？ ');
  assert.equal(typing.canSend, true, '写了一句：能说');
  assert.equal(typing.name, target.name, '栏上是他的名字，不是雅典娜');
  assert.ok(typing.placeholder.includes(target.name), `占位字带着他的名字：${typing.placeholder}`);
  assert.ok(typing.status.includes(target.name), `状态行写着在和谁聊：${typing.status}`);
  assert.equal(typing.send, ui.chatSend, '按钮是"说"，不是"托付"');
  assert.equal(lentView('lent', lend, '   ').canSend, false, '只有空白：不能说');
  assert.equal(lentView('lent', lend, '话'.repeat(MAX_LINE_CHARS)).canSend, true, '300 字正好');
  assert.equal(lentView('lent', lend, '话'.repeat(MAX_LINE_CHARS + 1)).canSend, false, '301 字：不能说（C# 也会整条拒绝）');
  const thinking = lentView('waiting', lend, '');
  assert.equal(thinking.disabled, true, '说出去了：输入框停用，等他答');
  assert.equal(thinking.canSend, false);
  assert.ok(thinking.status.includes(target.name), `状态行写着他在想：${thinking.status}`);
  assert.deepEqual(lend.intent('你好'), ['chat', { who: 'c-9', text: '你好' }], '发的是 chat，不是 say');
  assert.equal(MAX_LINE_CHARS, 300, '与 C# 的 PolisTalk.MaxLineChars 一致');
});

test('the page labels the standalone controls in its own table (C# overrides them per language)', () => {
  for (const key of ['viewLabel', 'viewFree', 'viewPlayer', 'viewAthena', 'controlsHint', 'focusHint', 'athenaHere',
    'talkName', 'talkPlaceholder', 'talkSend', 'talkHint', 'talkIdle', 'athenaThinking',
    'speakName', 'speakIdle', 'speakPlaceholder', 'speakSend', 'speakHint',
    'interactKey', 'interactTalk', 'interactResident', 'interactCitizen', 'interactBema', 'interactBoard',
    'interactShip', 'interactProp', 'interactClue', 'interactConflict', 'interactRuin', 'interactEmpty', 'interactPlot', 'interactKnock',
    'citizenInfoTrade', 'citizenInfoHome', 'citizenInfoNightOwl', 'ageYoung', 'ageAdult', 'ageOld',
    'citizenChat', 'chatStatus', 'chatPlaceholder', 'chatWaiting', 'chatSend', 'chatHint', 'askTimeout']) {
    assert.ok(typeof UI_ZH[key] === 'string' && UI_ZH[key].length > 0, `UI_ZH.${key}`);
  }
  assert.ok(!('followAthena' in UI_ZH), '旧的"镜头："按钮词条不用了');
});
