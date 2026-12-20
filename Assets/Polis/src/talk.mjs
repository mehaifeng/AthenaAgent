// 独立城邦对话栏（彻底解绑主对话输入框、Agent 任务托付、草稿同步与工具审批红封印）。
// 仅承载纯游戏内交流：
//   - speak：平时你在街上开口说话，附近多位市民听见后并发依次接话（chorus）；
//   - athena：走到雅典娜跟前按 E，与作为城邦守护女神兼顾问的雅典娜交谈（athena-chat，由强叙事模型流式回应）；
//   - chat：与市民/职业居民/门内人闲聊（chat，由高并发快模型流式回应）；
//   - debate：公民大会讲台辩论（debate-start / debate-say）。
// 全程只用 textContent 和 .value，零 HTML 拼接。
import { drawBust } from './art/busts.mjs';

export const MAX_LINE_CHARS = 300;
export const MAX_MOTION_CHARS = 200;
export const MAX_ARGUMENT_CHARS = 600;

const PORTRAIT = Object.freeze({
  collapsed: { w: 36, h: 36, bustH: 80, dx: -16, dy: -13 },
  open: { w: 74, h: 92, bustH: 92, dx: 0, dy: 0 },
});

const fill = (template, vars) => String(template ?? '').replace(/\{(\w+)\}/g, (_, k) => vars[k] ?? '');

export function parseBarInput(text) {
  const t = String(text ?? '').trim();
  return { kind: 'say', text: t };
}

export function speakView(text, ui) {
  const t = String(text ?? '').trim();
  return {
    name: ui.speakName ?? '执政官',
    status: ui.speakIdle ?? '在街上说点什么，附近市民会听见并接话',
    placeholder: ui.speakPlaceholder ?? '对街上的市民说点什么……',
    send: ui.speakSend ?? '说',
    hint: ui.speakHint ?? 'Enter 发言 · Esc 收起 · 走到雅典娜或市民身边按 E 单独交谈',
    canSend: t.length > 0 && t.length <= MAX_LINE_CHARS,
  };
}

export function athenaLend(ui) {
  return {
    kind: 'athena',
    waitingKind: 'athena-waiting',
    id: 'athena',
    name: ui.talkName ?? '雅典娜',
    bust: 'athena',
    status: ui.talkIdle ?? '守护女神正倾听你的治理方略（纯城邦顾问对话）',
    waitingStatus: ui.athenaThinking ?? '雅典娜正在思索回音……',
    placeholder: ui.talkPlaceholder ?? '向雅典娜请教城邦局势、民心或建城建议……',
    sendLabel: ui.talkSend ?? '交谈',
    hint: ui.talkHint ?? 'Enter 发送 · Esc 告辞',
    maxChars: MAX_LINE_CHARS,
    intent: (text) => ['athena-chat', { text }],
  };
}

export function chatLend(target, ui) {
  const name = String(target?.name ?? '');
  const id = target?.id ? String(target.id) : null;
  const door = !!target?.door;
  return {
    kind: 'chat',
    waitingKind: 'chatting',
    id,
    name,
    bust: target?.bust ?? null,
    door,
    status: fill(door ? (ui.doorChatStatus ?? '隔着门和{name}说话') : (ui.chatStatus ?? '和{name}聊天'), { name }),
    waitingStatus: fill(door ? (ui.doorChatWaiting ?? '门里的{name}在想……') : (ui.chatWaiting ?? '{name}在想……'), { name }),
    placeholder: fill(door ? (ui.doorChatPlaceholder ?? '隔着门对{name}说……') : (ui.chatPlaceholder ?? '对{name}说……'), { name }),
    sendLabel: ui.chatSend ?? '说',
    hint: ui.chatHint ?? 'Enter 说 · Esc 告辞',
    maxChars: MAX_LINE_CHARS,
    intent: (text) => ['chat', door ? { who: id, text, door: true } : { who: id, text }],
  };
}

export function debateLend({ stage, round = 1, rounds = 3, motion = '', decreeId = null, id = 'debate' }, ui) {
  const argue = stage === 'argue';
  return {
    kind: 'debate',
    waitingKind: 'debating',
    id: String(id),
    name: ui.debateName ?? '公民大会辩论',
    bust: 'athena',
    status: argue ? fill(ui.debateArgueStatus ?? '议题：{motion}', { motion }) : (ui.debateMotionStatus ?? '你站正方，雅典娜站反方，市民陪审团投票表决'),
    waitingStatus: argue ? (ui.debateAthenaThinking ?? '雅典娜正在准备反驳……') : '公民大会正在召集陪审团……',
    placeholder: argue ? fill(ui.debateArguePlaceholder ?? '第 {round} / {rounds} 轮：陈述你的论点……', { round, rounds }) : (ui.debateMotionPlaceholder ?? '提出城邦辩论议题……'),
    sendLabel: ui.debateSend ?? '陈述',
    hint: ui.debateHint ?? 'Enter 陈述 · Esc 休会',
    maxChars: argue ? MAX_ARGUMENT_CHARS : MAX_MOTION_CHARS,
    intent: (text) => (argue ? ['debate-say', { text }] : ['debate-start', decreeId ? { motion: text, decreeId } : { motion: text }]),
  };
}

export function lentView(mode, lent, text) {
  const t = String(text ?? '').trim();
  return {
    name: lent?.name ?? '',
    status: mode === 'waiting' ? (lent?.waitingStatus ?? '') : (lent?.status ?? ''),
    placeholder: mode === 'waiting' ? '' : (lent?.placeholder ?? ''),
    send: lent?.sendLabel ?? '说',
    hint: lent?.hint ?? '',
    canSend: mode === 'lent' && !!lent?.id && t.length > 0 && t.length <= (lent.maxChars ?? MAX_LINE_CHARS),
    disabled: mode === 'waiting',
  };
}

export function createTalk(root, { send, onOpen = null, onLent = null, onSpeak = null }) {
  const doc = root.ownerDocument;
  const win = doc.defaultView;
  const q = (selector) => root.querySelector(selector);
  const portrait = q('.talk-bust');
  const nameEl = q('.talk-name');
  const statusEl = q('.talk-status');
  const input = q('.talk-input');
  const sendButton = q('.talk-send');
  const closeButton = q('.talk-close');
  const hintEl = q('.talk-hint');
  input.maxLength = MAX_LINE_CHARS;

  let ui = {};
  let available = true;
  let suppressed = false;
  let open = false;
  let drawn = '';
  let mode = 'speak'; // 'speak' | 'lent' | 'waiting'
  let lent = null;
  let speakText = '';
  let focusWhenShown = false;

  function drawPortrait(expression) {
    const p = open ? PORTRAIT.open : PORTRAIT.collapsed;
    const dpr = Math.min(win.devicePixelRatio || 1, 2);
    const who = mode === 'speak' ? 'player' : (lent?.bust ?? 'athena');
    const key = `${typeof who === 'object' ? who.key ?? 'citizen' : who}:${expression}:${open}:${dpr}`;
    if (key === drawn) return;
    drawn = key;
    portrait.width = Math.round(p.w * dpr);
    portrait.height = Math.round(p.h * dpr);
    portrait.style.width = `${p.w}px`;
    portrait.style.height = `${p.h}px`;
    const ctx = portrait.getContext('2d');
    if (!ctx) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, p.w, p.h);
    drawBust(ctx, who, expression, p.dx, p.dy, p.bustH);
  }

  function autosize() {
    if (root.hidden) return;
    input.style.height = 'auto';
    const natural = input.scrollHeight;
    if (natural > 0) input.style.height = `${Math.min(natural + input.offsetHeight - input.clientHeight, open ? 120 : 48)}px`;
  }

  function render() {
    if (mode === 'speak') {
      const view = speakView(input.value, ui);
      input.disabled = false;
      nameEl.textContent = view.name;
      statusEl.textContent = view.status;
      input.placeholder = view.placeholder;
      sendButton.textContent = view.send;
      sendButton.disabled = !view.canSend;
      sendButton.hidden = false;
      hintEl.textContent = view.hint;
      root.classList.toggle('open', open);
      root.classList.add('speaking');
      root.classList.remove('asking');
      const hidden = !available || suppressed;
      const appearing = root.hidden && !hidden;
      root.hidden = hidden;
      if (appearing) autosize();
      drawPortrait('smile');
      return;
    }

    const view = lentView(mode, lent, input.value);
    nameEl.textContent = view.name;
    statusEl.textContent = view.status;
    input.placeholder = view.placeholder;
    input.disabled = view.disabled;
    sendButton.textContent = view.send;
    sendButton.disabled = !view.canSend;
    sendButton.hidden = false;
    hintEl.textContent = view.hint;
    root.classList.toggle('open', open);
    root.classList.add('asking');
    root.classList.remove('speaking');
    const hidden = suppressed;
    const appearing = root.hidden && !hidden;
    root.hidden = hidden;
    if (appearing) autosize();
    drawPortrait(mode === 'waiting' ? 'neutral' : 'smile');
  }

  function setOpen(next) {
    if (open === next) return;
    open = next;
    if (open) onOpen?.();
    render();
    autosize();
  }

  function lend(config) {
    if (!config?.id) return false;
    if (mode === 'speak') speakText = input.value;
    mode = 'lent';
    lent = config;
    input.value = '';
    input.disabled = false;
    input.maxLength = config.maxChars ?? MAX_LINE_CHARS;
    drawn = '';
    open = false;
    setOpen(true);
    if (suppressed) focusWhenShown = true;
    else input.focus();
    return true;
  }

  function endLent(cancelled = false) {
    if (mode === 'speak') return;
    const was = lent;
    mode = 'speak';
    lent = null;
    input.disabled = false;
    input.maxLength = MAX_LINE_CHARS;
    input.value = speakText;
    drawn = '';
    if (doc.activeElement === input) input.blur();
    open = true;
    setOpen(false);
    render();
    if (cancelled && was) onLent?.('cancel', { kind: was.kind, id: was.id });
  }

  function resumeLent() {
    if (mode !== 'waiting') return false;
    mode = 'lent';
    input.disabled = false;
    render();
    if (suppressed) focusWhenShown = true;
    else input.focus();
    return true;
  }

  function submit() {
    if (mode === 'speak') {
      const text = input.value.trim();
      if (!speakView(text, ui).canSend) return false;
      input.value = '';
      speakText = '';
      onSpeak?.(parseBarInput(text));
      setOpen(false);
      if (doc.activeElement === input) input.blur();
      return true;
    }
    const text = input.value.trim();
    if (!lentView(mode, lent, text).canSend) return false;
    const [type, fields] = lent.intent(text);
    send(type, fields);
    mode = 'waiting';
    input.value = '';
    render();
    onLent?.('sent', { kind: lent.kind, id: lent.id, text });
    return true;
  }

  function closeBar() {
    if (mode !== 'speak') endLent(true);
    else {
      setOpen(false);
      if (doc.activeElement === input) input.blur();
    }
  }

  input.addEventListener('focus', () => { setOpen(true); });
  input.addEventListener('input', () => { render(); autosize(); });
  input.addEventListener('keydown', (e) => {
    if (e.isComposing || e.keyCode === 229) return;
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      submit();
    } else if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      closeBar();
    }
  });
  sendButton.addEventListener('click', () => submit());
  closeButton?.addEventListener('click', (e) => {
    e.preventDefault();
    e.stopPropagation();
    closeBar();
  });
  root.addEventListener('click', (e) => {
    if (e.target === root || e.target === portrait) {
      setOpen(true);
      input.focus();
    }
  });

  render();

  return {
    setTables(nextUi) {
      ui = { ...ui, ...(nextUi ?? {}) };
      render();
    },
    setSuppressed(next) {
      suppressed = !!next;
      render();
      if (!suppressed && focusWhenShown) {
        focusWhenShown = false;
        input.focus();
      }
    },
    open({ focus = true } = {}) {
      setOpen(true);
      if (focus && !suppressed) input.focus();
    },
    close: closeBar,
    openAthena() {
      return lend(athenaLend(ui));
    },
    openChat(target) {
      return lend(chatLend(target, ui));
    },
    openDebate(opts) {
      return lend(debateLend(opts, ui));
    },
    setWaitingStatus(text) {
      if (!lent || mode !== 'waiting') return false;
      lent = { ...lent, waitingStatus: String(text ?? '') };
      render();
      return true;
    },
    resumeLent,
    endLent,
    get available() { return available; },
    get isOpen() { return open; },
    get mode() { return mode; },
    get lentTo() { return lent; },
  };
}
