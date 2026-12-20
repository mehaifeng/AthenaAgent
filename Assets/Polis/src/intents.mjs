// 页面 → C# 的纯游戏意图封闭集合（与 Services/GameMode/PolisIntents.cs 一一对应）。
// 彻底不含任何工作区、文件、会话委托或工具审批意图。

export const INTENT_TYPES = Object.freeze([
  'ready',
  'failed',
  'save-player',
  'open-settings',
  'save-settings',
  'open-app-providers',
  'open-saves',
  'open-portal',
  'set-time-scale',
  'intro-complete',
  'onboarding-advance',
  'chat',
  'athena-chat',
  'ambient-chat',
  'chorus',
  'knock',
  'call-out',
  'meet-resident',
  'debate-start',
  'debate-say',
  'debate-end',
  'clear-ruin',
  'build-plot',
  'upgrade-plot',
  'repair-plot',
  'enact-decree',
  'trade-ship',
  'interact-prop',
  'resolve-event',
  'resolve-conflict',
  'rally-defense',
  'enter-endless',
  'request-chronicle',
]);

export function intent(type, fields = {}) {
  if (!INTENT_TYPES.includes(type)) throw new Error(`polis: '${type}' is not a page intent`);
  return { v: 1, type, ...fields };
}
