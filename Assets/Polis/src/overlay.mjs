// 2D 叠加层：头顶气泡、近距名牌、交互提示与敲门面板（全程 Canvas 绘制，严禁 innerHTML）。
import { drawBust } from './art/busts.mjs';

/** 头顶的话最多几行（再多最后一行带省略号）。 */
export const BUBBLE_LINES = 3;
/** 同一帧里允许同时显示的次要/环境气泡上限，避免遮挡建筑与人物。 */
export const MAX_AMBIENT_BUBBLES = 2;

/** 将过长语句截断到单气泡可读长度（避免头顶遮挡城邦画面）。 */
export function bubbleExcerpt(text, max = 56) {
  const s = String(text ?? '').replace(/\s+/g, ' ').trim();
  if (!s) return '';
  const chars = [...s];
  if (chars.length <= max) return s;
  return `${chars.slice(0, Math.max(1, max - 1)).join('')}…`;
}

function rectsOverlap(a, b, gap = 6) {
  return !(a.bx + a.w + gap <= b.bx || b.bx + b.w + gap <= a.bx || a.by + a.h + gap <= b.by || b.by + b.h + gap <= a.by);
}

/**
 * 纯几何屏幕防重叠排版：
 * - priority 1（玩家发言、正在对话者、雅典娜、辩论发言者）优先保留，若彼此碰撞则轻柔上错最多两级；
 * - priority >= 2（环境闲聊、街头冲突/卫兵喊话）最多同屏显示 MAX_AMBIENT_BUBBLES 条，凡重叠或出屏直接跳过（改由左下角街巷见闻承载）。
 */
export function layoutBubbles(measured, { viewW = 1280, viewH = 720, topInset = 64 } = {}) {
  if (!Array.isArray(measured) || measured.length === 0) return [];
  const sorted = measured
    .map((m, idx) => ({ ...m, priority: m.priority ?? 1, alpha: m.alpha ?? 1, _idx: idx }))
    .sort((a, b) => (a.priority - b.priority) || (b.alpha - a.alpha) || (a._idx - b._idx));

  const placed = [];
  let ambientCount = 0;
  const minY = topInset + 4;
  const maxBottom = Math.max(minY + 40, viewH - 68);

  for (const item of sorted) {
    const bx = Math.min(Math.max(10, item.bx), Math.max(10, viewW - item.w - 10));
    let by = item.by;
    const candidate = { ...item, bx, by };

    if (candidate.priority >= 2) {
      if (ambientCount >= MAX_AMBIENT_BUBBLES) continue;
      if (candidate.by < minY || candidate.by + candidate.h > maxBottom) continue;
      if (placed.some((p) => rectsOverlap(candidate, p, 6))) continue;
      placed.push(candidate);
      ambientCount++;
    } else {
      for (let attempt = 0; attempt < 2; attempt++) {
        const blocker = placed.find((p) => rectsOverlap(candidate, p, 6));
        if (!blocker) break;
        const shifted = blocker.by - candidate.h - 6;
        if (shifted >= minY) candidate.by = shifted;
        else break;
      }
      candidate.by = Math.max(minY, Math.min(candidate.by, maxBottom - candidate.h));
      placed.push(candidate);
    }
  }
  // 次要气泡先画，主要气泡压在最上层
  return placed.sort((a, b) => b.priority - a.priority);
}

const FONT = '"PingFang SC", "Hiragino Sans GB", "Noto Sans CJK SC", "Microsoft YaHei", sans-serif';
const ACCENT = '#b9572f';

/** 叠加层的颜色：白天一套、夜里一套（setNight；跟着应用的深 / 浅色主题）。纸色的面板夜里换成暗色的羊皮纸，字反过来。 */
export const OVERLAY_PALETTES = Object.freeze({
  day: Object.freeze({
    accent: ACCENT, button: 'rgba(40,37,34,0.86)', buttonText: '#fbf8f3', ink: '#26221f', inkSoft: '#4a433d', inkFaint: '#6b625a',
    paper: 'rgba(250,247,241,0.97)', paperEdge: 'rgba(60,55,50,0.25)', label: 'rgba(250,248,244,0.82)', labelInk: '#2b2724',
    labelDark: 'rgba(38,35,32,0.78)', labelDarkInk: '#f3efe8', tree: 'rgba(46,52,40,0.8)', bubble: 'rgba(252,250,246,0.95)', bubbleEdge: 'rgba(60,55,50,0.35)', bubbleInk: '#26221f',
    chartSea: '#d9d4ca', chartContour: 'rgba(80,72,64,0.12)', chartIsle: '#e7e1d5', chartSanctuary: '#efe9de', chartMissing: 'rgba(200,196,188,0.85)', chartInk: '#3a322c', chartBoat: '#2f2b28',
    fogInner: 'rgba(232,229,224,0.78)', fogOuter: 'rgba(214,210,203,0.95)',
  }),
  night: Object.freeze({
    accent: '#c8653a', button: 'rgba(214,204,186,0.9)', buttonText: '#1d1b19', ink: '#ece5d6', inkSoft: '#c9c0b0', inkFaint: '#a39a8c',
    paper: 'rgba(36,34,32,0.95)', paperEdge: 'rgba(236,229,214,0.18)', label: 'rgba(40,38,35,0.84)', labelInk: '#ece5d6',
    labelDark: 'rgba(222,214,198,0.86)', labelDarkInk: '#1d1b19', tree: 'rgba(196,204,180,0.84)', bubble: 'rgba(42,40,37,0.95)', bubbleEdge: 'rgba(236,229,214,0.25)', bubbleInk: '#ece5d6',
    chartSea: '#14171b', chartContour: 'rgba(170,182,196,0.1)', chartIsle: '#2b2a27', chartSanctuary: '#35322d', chartMissing: 'rgba(60,58,54,0.85)', chartInk: '#c9c0b0', chartBoat: '#ece5d6',
    fogInner: 'rgba(24,27,31,0.8)', fogOuter: 'rgba(14,16,19,0.95)',
  }),
});

/** 不放在行首的标点（避头）。 */
const NO_LINE_START = '。，、；：！？）」』”’》〉．,.;:!?)]';

export function createOverlay(canvas) {
  const ctx = canvas.getContext('2d');
  let dpr = 1;
  let regions = [];
  let palette = OVERLAY_PALETTES.day;
  let night = false;

  function resize() {
    dpr = Math.min(window.devicePixelRatio || 1, 2);
    canvas.width = Math.round(window.innerWidth * dpr);
    canvas.height = Math.round(window.innerHeight * dpr);
    canvas.style.width = `${window.innerWidth}px`;
    canvas.style.height = `${window.innerHeight}px`;
  }
  resize();

  function roundRect(x, y, w, h, r) {
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.arcTo(x + w, y, x + w, y + h, r);
    ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r);
    ctx.arcTo(x, y, x + w, y, r);
    ctx.closePath();
  }

  function label({ text, x, y, kind, flash = 0, unmet = false, keyCap = 'E', alpha = 1 }) {
    if (kind === 'prompt') { prompt(text, x, y, keyCap); return; }
    const a = Math.max(0.05, Math.min(1, alpha ?? 1));
    const size = kind === 'public' ? 13 : kind === 'resident' || kind === 'tree' || kind === 'lost' ? 11.5 : 12;
    ctx.font = `${kind === 'public' || kind === 'athena' ? 600 : 500} ${size}px ${FONT}`;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    const shown = kind === 'resident' && unmet ? `${text} …` : kind === 'lost' ? `▢ ${text}` : text;
    const w = ctx.measureText(shown).width + 12;
    ctx.globalAlpha = 0.86 * a;
    ctx.fillStyle = kind === 'public' ? palette.labelDark : kind === 'tree' ? palette.tree : palette.label;
    roundRect(x - w / 2, y - 10, w, 20, 4);
    ctx.fill();
    if (kind === 'lost') {
      ctx.globalAlpha = 0.7 * a;
      ctx.setLineDash([3, 3]);
      ctx.strokeStyle = palette.labelInk;
      ctx.lineWidth = 1;
      ctx.stroke();
      ctx.setLineDash([]);
    }
    if (flash > 0) {
      ctx.globalAlpha = 0.5 * flash * a;
      ctx.strokeStyle = palette.labelInk;
      ctx.lineWidth = 1.5;
      ctx.stroke();
    }
    ctx.globalAlpha = a;
    ctx.fillStyle = kind === 'public' ? palette.labelDarkInk : kind === 'tree' ? (palette === OVERLAY_PALETTES.day ? '#f3efe8' : '#1d1b19') : palette.labelInk;
    ctx.fillText(shown, x, y + 0.5);
    ctx.globalAlpha = 1;
  }

  /** 对屏幕投影后的建筑/人物名牌执行轻量二维防重叠排布（避免相邻人物或建筑牌互相压字）。 */
  function placeLabelsWithoutOverlap(rawLabels) {
    const boxes = [];
    const out = [];
    for (const item of rawLabels ?? []) {
      if (item.kind === 'prompt') { out.push(item); continue; }
      const estW = Math.max(40, [...String(item.text ?? '')].length * 13 + 16);
      const estH = 22;
      let y = item.y;
      for (let tries = 0; tries < 4; tries++) {
        const hit = boxes.some((b) => Math.abs(item.x - b.x) < (estW + b.w) * 0.5 + 4 && Math.abs(y - b.y) < estH + 3);
        if (!hit) break;
        y -= estH + 4;
      }
      boxes.push({ x: item.x, y, w: estW });
      out.push(y === item.y ? item : { ...item, y });
    }
    return out;
  }

  /**
   * 走近按 E 的提示（M3 第三轮）：画在那一样东西脚下——一枚键帽、一行说明。不用点缀色（点缀色只给"轮到你了"）。
   * (x, y) 是脚下那一点按当帧矩阵投影到屏幕上的位置；整块往下挪 14 像素，不压在人的脚上。
   */
  function prompt(text, x, y, keyCap) {
    ctx.save();
    ctx.font = `600 12.5px ${FONT}`;
    const tw = ctx.measureText(text).width;
    const cap = 20, gap = 7, padX = 6;
    const w = padX + cap + gap + tw + 10, h = 26;
    const bx = Math.round(x - w / 2), by = Math.round(y + 14);
    ctx.globalAlpha = 0.93;
    ctx.fillStyle = palette.paper;
    ctx.strokeStyle = palette.paperEdge;
    ctx.lineWidth = 1;
    roundRect(bx, by, w, h, 13);
    ctx.fill();
    ctx.stroke();
    ctx.globalAlpha = 1;
    // 键帽：深底浅字，一眼认得出是"按这个键"
    ctx.fillStyle = palette.button;
    roundRect(bx + padX, by + 3, cap, cap, 5);
    ctx.fill();
    ctx.fillStyle = palette.buttonText;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.font = `700 12px ${FONT}`;
    ctx.fillText(keyCap, bx + padX + cap / 2, by + h / 2 + 0.5);
    ctx.fillStyle = palette.ink;
    ctx.textAlign = 'left';
    ctx.font = `600 12.5px ${FONT}`;
    ctx.fillText(text, bx + padX + cap + gap, by + h / 2 + 0.5);
    ctx.restore();
  }

  /**
   * 测量单条气泡的排版尺寸（区分主对话气泡与紧凑环境胶囊），供 layoutBubbles 做防重叠裁剪。
   */
  function measureBubble(b) {
    const compact = !!b.compact || (b.priority ?? 1) >= 2;
    const fontSize = compact ? 12 : 13.5;
    const maxText = compact ? 172 : 236;
    const maxLines = compact ? 2 : BUBBLE_LINES;
    const lineH = compact ? 16 : 19;
    const padX = compact ? 16 : 20;
    const padY = compact ? 11 : 13;
    const tailGap = compact ? 8 : 11;
    ctx.font = `500 ${fontSize}px ${FONT}`;
    let lines = b.typing ? [String(b.text ?? '')] : wrap(b.text, maxText, maxLines + 1);
    if (lines.length > maxLines) {
      lines = lines.slice(0, maxLines);
      lines[maxLines - 1] = `${lines[maxLines - 1].slice(0, -1)}…`;
    }
    const widest = b.typing ? ctx.measureText('···').width : Math.max(24, ...lines.map((l) => ctx.measureText(l).width));
    const w = Math.min(widest + padX, maxText + padX);
    const h = padY * 2 + (lines.length - 1) * lineH;
    const bx = b.x - w / 2;
    const by = b.y - h - tailGap;
    return { ...b, compact, fontSize, lineH, padY, lines, w, h, bx, by };
  }

  /**
   * 绘制已完成防重叠排版的单条头顶气泡。
   */
  function drawPlacedBubble(b) {
    const { x, y, bx, by, w, h, lines, lineH, fontSize, padY, alpha, compact } = b;
    ctx.font = `500 ${fontSize}px ${FONT}`;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.globalAlpha = compact ? alpha * 0.88 : alpha;
    ctx.fillStyle = palette.bubble;
    ctx.strokeStyle = palette.bubbleEdge;
    ctx.lineWidth = 1;
    roundRect(bx, by, w, h, compact ? 10 : 8);
    ctx.fill();
    ctx.stroke();
    // 只有当气泡未被大幅横向/纵向移位时画小尾尖，避免错位悬空尾巴
    const tailX = Math.min(bx + w - 10, Math.max(bx + 10, x));
    if (y - (by + h) <= 22 && y - (by + h) >= 2) {
      ctx.beginPath();
      ctx.moveTo(tailX - 4.5, by + h - 0.5);
      ctx.lineTo(tailX, Math.min(y - 2, by + h + 7));
      ctx.lineTo(tailX + 4.5, by + h - 0.5);
      ctx.closePath();
      ctx.fill();
    }
    ctx.fillStyle = palette.bubbleInk;
    const cx = bx + w / 2;
    lines.forEach((line, k) => ctx.fillText(line, cx, by + padY + k * lineH + 0.5, w - 12));
    ctx.globalAlpha = 1;
  }

  function hud(lines) {
    ctx.font = `500 12.5px ${FONT}`;
    ctx.textAlign = 'left';
    ctx.textBaseline = 'top';
    let y = 12;
    const w = Math.max(...lines.map((l) => ctx.measureText(l).width)) + 20;
    ctx.fillStyle = 'rgba(30,28,26,0.55)';
    roundRect(10, 8, w, lines.length * 19 + 10, 6);
    ctx.fill();
    ctx.fillStyle = '#f4f1ec';
    for (const l of lines) { ctx.fillText(l, 20, y + 3); y += 19; }
  }

  /**
   * 面板上的一个按钮：画出来并登记可点区域。primary 的按钮带点缀色（只给"轮到你了"的那一个动作）。
   * 画完把 canvas 的状态还原（save / restore）：第一版把对齐方式留成了居中，委托板上第二条起的建议全都以正文的左边线为中心画，
   * 一半伸到半身像上、伸出面板（用户截图：告示排版不齐，文字脱离告示的显示区域）。
   */
  function button(text, x, y, id, { primary = false, minWidth = 84 } = {}) {
    ctx.save();
    ctx.font = `600 13px ${FONT}`;
    const w = Math.max(minWidth, ctx.measureText(text).width + 26);
    const h = 30;
    ctx.fillStyle = primary ? palette.accent : palette.button;
    roundRect(x, y, w, h, 6);
    ctx.fill();
    if (primary) {
      ctx.strokeStyle = '#fff';
      ctx.lineWidth = 1.5;
      ctx.stroke();
    }
    ctx.fillStyle = palette.buttonText;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillText(text, x + w / 2, y + h / 2 + 0.5);
    ctx.restore();
    regions.push({ id, x, y, w, h });
    return w;
  }

  /** 一块纸色面板的底（没有标题与正文，给自己排版的面板用）。 */
  function paper(x, y, w, h) {
    ctx.fillStyle = palette.paper;
    ctx.strokeStyle = palette.paperEdge;
    ctx.lineWidth = 1;
    roundRect(x, y, w, h, 10);
    ctx.fill();
    ctx.stroke();
  }

  /**
   * 把一段话按宽度折成几行（面板里的说明文字；名字与模型写的话一样画在 canvas 上）。
   * 句末与收尾的标点不放到行首（避头）：多出半个字宽也挤在上一行末尾——辩论牌上一行只剩一个"。"的截图审查。
   */
  function wrap(text, maxWidth, maxLines = 4) {
    const out = [];
    let line = '';
    for (const ch of String(text ?? '')) {
      if (ctx.measureText(line + ch).width > maxWidth && line && !NO_LINE_START.includes(ch)) {
        out.push(line);
        line = '';
        if (out.length === maxLines) break;
      }
      line += ch;
    }
    if (line && out.length < maxLines) out.push(line);
    return out;
  }

  /**
   * 对话面板（居民、委托板、神谕、场馆）：左边说话人的半身像，右边标题与正文，下面一排按钮。
   * 面板固定在画面底部中间，和成果卡片在同一处——同一时间只开一块。委托板的建议、场馆里收着的藏品一条一行（太长折成两行，
   * 不再把字压扁），按钮在那一行的右边、竖直居中。所有的字都左对齐、顶对齐，画在正文那一栏里。
   */
  function dialog(view, ui) {
    const W = window.innerWidth, H = window.innerHeight;
    const w = Math.min(620, W - 40);
    const x = (W - w) / 2;
    const bustH = 132, bustW = bustH * 0.8;
    ctx.font = `400 13px ${FONT}`;
    const textX = x + 22 + bustW, textW = w - bustW - 40;
    const body = [];
    for (const l of view.lines ?? []) body.push(...wrap(l, textW, 4));
    if (view.hint) body.push(...wrap(view.hint, textW, 2));
    // 每一行条目：左边一段折好的字，右边一个按钮
    const rowButtonW = view.type === 'board' ? 110 : 100;
    const rowTextW = textW - rowButtonW - 14;
    const rows = view.type === 'board'
      ? view.suggestions.map((s, i) => ({ lines: wrap(`· ${s.line}`, rowTextW, 2), label: ui.takeSuggestion, id: `suggestion:${i}` }))
      : view.type === 'venue'
        ? view.stored.map((item) => ({ lines: wrap(item.title, rowTextW, 2), label: view.placeHere, id: `venue-place:${item.id}` }))
        // 敲门之后（第三轮需求 3）：屋里的人一位一行（名字 · 他对你的态度），右边"找这位"
        : view.type === 'door' && view.people
          ? view.people.map((p) => ({ lines: wrap(p.line, rowTextW, 2), label: ui.doorPick, id: `door-pick:${p.id}` }))
          : [];
    const rowH = (r) => Math.max(36, r.lines.length * 18 + 16);
    const rowsH = rows.reduce((sum, r) => sum + rowH(r), 0) + (view.type === 'venue' ? 30 : 0);
    const h = Math.max(bustH + 28, 48 + body.length * 20 + rowsH + 56);
    const y = H - h - 18;
    paper(x, y, w, h);
    if (view.bust) drawBust(ctx, view.bust, view.expression ?? 'neutral', x + 12, y + 14, bustH);
    const text = (str, tx, ty, maxW, font, color) => {
      ctx.font = font;
      ctx.fillStyle = color;
      ctx.textAlign = 'left';
      ctx.textBaseline = 'top';
      ctx.fillText(str, tx, ty, maxW);
    };
    text(view.title, textX, y + 16, textW, `600 15px ${FONT}`, palette.ink);
    let ly = y + 44;
    for (const l of body) { text(l, textX, ly, textW, `400 13px ${FONT}`, palette.inkSoft); ly += 20; }
    if (view.type === 'venue') {
      text(view.stored.length ? view.storedTitle : view.empty, textX, ly + 6, textW, `600 13px ${FONT}`, palette.ink);
      ly += 30;
    }
    for (const r of rows) {
      const rh = rowH(r);
      const textTop = ly + (rh - r.lines.length * 18) / 2;
      r.lines.forEach((line, k) => text(line, textX, textTop + k * 18, rowTextW, `400 13px ${FONT}`, palette.ink));
      button(r.label, x + w - 18 - rowButtonW, ly + (rh - 30) / 2, r.id, { minWidth: rowButtonW });
      ly += rh;
    }
    const by = y + h - 44;
    let bx = textX;
    // 职业居民（2026-10-13）：聊几句（工具能力撤下了，没有"请雅典娜试试"）
    if (view.type === 'resident' && view.askable) bx += button(ui.citizenChat, bx, by, 'resident-chat', { minWidth: 90 }) + 8;
    // 居民即会话（M-B）：聊几句（对话栏借给他，他的话在他头顶）、看看那场会话。
    // "去看那份委托"拿掉了（2026-10-13 第三轮，用户）：卡片是和这个人打交道的地方，选会话走会话树
    if (view.type === 'citizen') {
      if (view.askable) bx += button(ui.citizenChat, bx, by, 'citizen-chat', { minWidth: 90 }) + 8;
    }
    if (view.type === 'door' && view.picked) {
      if (view.canCall !== false) bx += button(ui.doorCall, bx, by, 'door-call', { minWidth: 100 }) + 8;
      if (view.canTalk) bx += button(ui.doorTalk, bx, by, 'door-talk', { minWidth: 110 }) + 8;
    }
    button(view.type === 'door' ? ui.doorLeave : view.type === 'resident' || view.type === 'citizen' ? ui.dismiss : ui.close, x + w - 16 - 84, by, 'panel-close');
  }

  function draw(frame) {
    regions = [];
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, window.innerWidth, window.innerHeight);
    const top = frame.topInset ?? 0;
    for (const l of placeLabelsWithoutOverlap(frame.labels)) label(l);
    const rawBubbles = [...(frame.bubbles ?? [])];
    if (frame.bubble) rawBubbles.push(frame.bubble);
    if (rawBubbles.length > 0) {
      const measured = rawBubbles.map(measureBubble);
      const placed = layoutBubbles(measured, {
        viewW: window.innerWidth,
        viewH: window.innerHeight,
        topInset: Math.max(54, top - 28),
      });
      for (const b of placed) drawPlacedBubble(b);
    }
    if (frame.hud) hud(frame.hud);
    if (frame.panel) dialog(frame.panel, frame.ui);
    return regions;
  }

  /** 命中测试：返回被点中的按钮 id（或 null）。 */
  function hit(x, y) {
    for (let i = regions.length - 1; i >= 0; i--) {
      const r = regions[i];
      if (x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h) return r.id;
    }
    return null;
  }

  /** 夜里换一套颜色（跟着应用的深色主题）：纸色面板变成暗色的羊皮纸、名牌反过来、过场是夜航。 */
  function setNight(on) {
    night = !!on;
    palette = night ? OVERLAY_PALETTES.night : OVERLAY_PALETTES.day;
  }

  return { resize, draw, hit, setNight, get night() { return night; }, get dpr() { return dpr; } };
}
