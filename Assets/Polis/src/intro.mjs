// 30 秒 3D 实时引擎内开场播片（首次载入新存档触发，随时可按 Esc / Space 跳过）。
// 镜头自爱琴海浪涛上掠过商船与灯塔，依次俯瞰港湾、市集、公民广场与卫城神庙，最终平稳落回玩家执政官身后。
import * as THREE from '../vendor/three.bundle.mjs';

export const INTRO_DURATION_MS = 30_000;

const CAPTIONS_ZH = [
  { start: 0, end: 10000, title: '驶向新生港湾', body: '历经爱琴海的狂风巨浪，你的木船终于驶近这座震后沉寂的古希腊海港。' },
  { start: 10000, end: 20000, title: '雅典娜的期许', body: '卫城神庙之上，雅典娜正静候新任执政官——清理废墟、筑起坊市、重燃全城烟火。' },
  { start: 20000, end: 30000, title: '执政官的使命', body: '倾听街巷流言、调停街头争端、抵御北境劫掠，并在公民大会上与女神辩论城邦未来。' },
];

const CAPTIONS_EN = [
  { start: 0, end: 10000, title: 'Arrival on the Aegean', body: 'After days of heavy seas, your galley glides toward a quiet Greek harbor waiting to awaken.' },
  { start: 10000, end: 20000, title: 'The Watch of Athena', body: 'Athena awaits upon the agora—ready to see an archon clear the ruins and raise a thriving polis.' },
  { start: 20000, end: 30000, title: 'Your Polis Awaits', body: 'Listen to citizens, settle disputes, defend the northern walls, and debate Athena in the Assembly.' },
];

function smooth(t) {
  const x = Math.max(0, Math.min(1, t));
  return x * x * (3 - 2 * x);
}

/** 根据进度 f ∈ [0..1] 插值镜头焦点与视角，纯函数可单测。 */
export function introCameraAt(f, { quayZ = 27, playerPos = { x: 0, z: 12 } } = {}) {
  const t = Math.max(0, Math.min(1, f));
  if (t < 0.34) {
    const u = smooth(t / 0.34);
    return {
      target: { x: -12 * (1 - u) + 0 * u, z: (quayZ + 22) * (1 - u) + (quayZ + 4) * u },
      azimuth: 28 + 20 * u,
      elevation: 24 + 8 * u,
      zoom: 0.78 + 0.14 * u,
    };
  }
  if (t < 0.68) {
    const u = smooth((t - 0.34) / 0.34);
    return {
      target: { x: 0, z: (quayZ + 4) * (1 - u) + (-22) * u },
      azimuth: 48 - 12 * u,
      elevation: 32 + 6 * u,
      zoom: 0.92 - 0.1 * u,
    };
  }
  const u = smooth((t - 0.68) / 0.32);
  return {
    target: { x: 0 * (1 - u) + playerPos.x * u, z: -22 * (1 - u) + playerPos.z * u },
    azimuth: 36 + 9 * u,
    elevation: 38 - 5 * u,
    zoom: 0.82 + 0.24 * u,
  };
}

export function createIntroDirector(rootEl, { onComplete }) {
  let active = false;
  let startedAt = 0;
  let cityName = '';
  let lang = 'zh-CN';

  const titleEl = rootEl?.querySelector('.intro-title');
  const bodyEl = rootEl?.querySelector('.intro-body');
  const cityEl = rootEl?.querySelector('.intro-city');
  const skipBtn = rootEl?.querySelector('.intro-skip');
  const barFill = rootEl?.querySelector('.intro-bar-fill');

  skipBtn?.addEventListener('click', () => finish());

  function start(now, opts = {}) {
    active = true;
    startedAt = now;
    cityName = String(opts.cityName ?? '雅典娜的城邦');
    lang = String(opts.lang ?? 'zh-CN');
    if (rootEl) rootEl.hidden = false;
    if (cityEl) cityEl.textContent = cityName;
    if (skipBtn) skipBtn.textContent = lang.startsWith('en') ? 'Skip Intro (Esc / Space)' : '跳过开场（Esc / 空格）';
  }

  function finish() {
    if (!active) return;
    active = false;
    if (rootEl) rootEl.hidden = true;
    onComplete?.();
  }

  function step(now, { quayZ, playerPos, placeCamera, camera, controls }) {
    if (!active) return false;
    const elapsed = Math.max(0, now - startedAt);
    if (elapsed >= INTRO_DURATION_MS) {
      finish();
      return false;
    }
    const f = elapsed / INTRO_DURATION_MS;
    const pose = introCameraAt(f, { quayZ, playerPos });
    controls.target.set(pose.target.x, 0, pose.target.z);
    camera.zoom = pose.zoom;
    camera.updateProjectionMatrix();
    placeCamera(controls.target, pose.azimuth, pose.elevation);

    const caps = lang.startsWith('en') ? CAPTIONS_EN : CAPTIONS_ZH;
    const cur = caps.find((c) => elapsed >= c.start && elapsed < c.end) ?? caps[caps.length - 1];
    if (titleEl && titleEl.textContent !== cur.title) titleEl.textContent = cur.title;
    if (bodyEl && bodyEl.textContent !== cur.body) bodyEl.textContent = cur.body;
    if (barFill) barFill.style.width = `${Math.round(f * 100)}%`;
    return true;
  }

  return {
    start,
    skip: finish,
    step,
    get active() { return active; },
  };
}
