// 独立城邦页面的纯逻辑：帧率策略（frame-policy.mjs）、纯游戏意图的封闭集合与 C# 对齐（intents.mjs）、
// 无 innerHTML/eval 注入面、以及旧工作区/直播/阅读器/海图模块彻底下线断言。
// 运行：node --test Tools/GameMode/web/test/
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import { framePolicy, transitionArrival, TRANSITION, FRAME } from '../../../../Assets/Polis/src/frame-policy.mjs';
import { intent, INTENT_TYPES } from '../../../../Assets/Polis/src/intents.mjs';

const SRC = fileURLToPath(new URL('../../../../Assets/Polis/src/', import.meta.url));

test('frame policy: hidden stops, Athena walking or active input and transitions use 60 FPS', () => {
  assert.equal(framePolicy({ visible: false, step: 'walk' }), 0, '不可见时停（窗口最小化或遮罩打开）');
  assert.equal(framePolicy({ visible: true, step: 'walk' }), FRAME.busyFps);
  assert.equal(framePolicy({ visible: true, step: 'run' }), FRAME.idleFps);
  assert.equal(framePolicy({ visible: true, step: 'idle', now: 10_000 }), FRAME.idleFps, '她待着是空闲');
  assert.equal(framePolicy({ visible: true, step: 'idle', transitioning: true }), FRAME.busyFps, '过场在动');
  assert.equal(framePolicy({ visible: true, step: 'idle', now: 1000, lastInputAt: 500 }), FRAME.busyFps, '刚拖过镜头');
  assert.equal(framePolicy({ visible: true, step: 'idle', playerMoving: true, now: 10_000 }), FRAME.busyFps, '你在走');
  for (const old of ['act', 'meditate', 'await', 'deliver', 'teleport']) {
    assert.equal(framePolicy({ visible: true, step: old, now: 10_000 }), FRAME.idleFps, `旧编排器的 ${old} 已经没有了，不算在动`);
  }
});

test('transition arrival: respects min duration and cap', () => {
  assert.deepEqual(transitionArrival(1000, 1200, 1300), { arriveAt: 1000 + TRANSITION.minMs, partial: false });
  assert.deepEqual(transitionArrival(1000, 5000, 5000), { arriveAt: 5000, partial: false });
  assert.deepEqual(transitionArrival(1000, null, 3000), { arriveAt: null, partial: false });
  assert.deepEqual(transitionArrival(1000, null, 1000 + TRANSITION.capMs), { arriveAt: 1000 + TRANSITION.capMs, partial: true });
});

test('intents: the closed set has no approval, debate, intro, or legacy workspace intents, and unknown types throw before leaving the page', () => {
  assert.ok(!INTENT_TYPES.some((t) => /approv|allow|grant|deny|debate|intro/i.test(t)), '网页没有批准/辩论/开场播片意图');
  for (const forbidden of ['approve', 'say', 'draft', 'open-file', 'attach-file', 'select-island', 'select-conversation', 'debate-start', 'debate-say', 'debate-end', 'intro-complete']) {
    assert.throws(() => intent(forbidden, {}), /not a page intent/, `旧工作区/辩论/播片意图 ${forbidden} 必须在页面侧即刻拒绝`);
  }
  assert.deepEqual(intent('build-plot', { plotId: 'p_2_1', kind: 'tavern' }), { v: 1, type: 'build-plot', plotId: 'p_2_1', kind: 'tavern' });
});

test('intents: the page and C# PolisIntents.TypeNames name the exact same 37 pure-game intents', () => {
  const cs = readFileSync(new URL('../../../../Services/GameMode/PolisIntents.cs', import.meta.url), 'utf8');
  const start = cs.indexOf('TypeNames { get; } = new[]');
  assert.ok(start > 0, '找到 C# PolisIntents.TypeNames 定义');
  const block = cs.slice(start, cs.indexOf('};', start));
  const names = [...block.matchAll(/"([a-z-]+)"/g)].map((m) => m[1]).sort();
  assert.equal(names.length, 37, `读到 C# 的 37 条纯游戏意图（实际 ${names.length}）`);
  assert.deepEqual([...INTENT_TYPES].sort(), names);
});

function pageSources() {
  const files = [];
  const walk = (dir) => {
    for (const name of readdirSync(dir)) {
      const full = path.join(dir, name);
      if (statSync(full).isDirectory()) walk(full);
      else if (name.endsWith('.mjs')) files.push(full);
    }
  };
  walk(SRC);
  return files;
}

test('page source never assigns markup: no innerHTML, outerHTML, insertAdjacentHTML, document.write, or eval', () => {
  const files = pageSources();
  assert.ok(files.length >= 40, `读到了页面的全部源文件（${files.length} 个）`);
  for (const file of files) {
    const text = readFileSync(file, 'utf8').replace(/\/\/.*$/gm, '').replace(/\/\*[\s\S]*?\*\//g, '');
    for (const sink of ['innerHTML', 'outerHTML', 'insertAdjacentHTML', 'document.write', 'eval(', 'new Function']) {
      assert.ok(!text.includes(sink), `${path.basename(file)} 不能用 ${sink}：所有文本必须走 textContent 或 Canvas`);
    }
  }
});

test('legacy workspace, debate & intro modules are completely removed', () => {
  const names = new Set(pageSources().map((f) => path.basename(f)));
  for (const gone of ['orchestrator.mjs', 'replay.mjs', 'narration.mjs', 'live.mjs', 'reader.mjs', 'voyage.mjs', 'civic-layout.mjs', 'debate.mjs', 'intro.mjs']) {
    assert.ok(!names.has(gone), `${gone} 已彻底移除`);
  }
  for (const file of pageSources()) {
    const text = readFileSync(file, 'utf8');
    assert.ok(!/from '\.\/(orchestrator|replay|narration|live|reader|voyage|civic-layout|debate|intro)\.mjs'/.test(text), `${path.basename(file)} 不得引用已移除模块`);
  }
});
