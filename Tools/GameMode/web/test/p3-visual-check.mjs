// Phase 3 Playwright 真实 WebGL 六态与五大类核心建筑视觉画廊验收脚本
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from './serve.mjs';
import { launch, openPage } from './playwright.mjs';

const REPO = path.resolve(fileURLToPath(new URL('../../../../', import.meta.url)));
const OUT_DIR = path.join(REPO, 'Tools', 'GameMode', '.local', 'v2-shots', 'P3');
mkdirSync(OUT_DIR, { recursive: true });

const server = await startServer(0);
const browser = await launch('chromium');
try {
  const { page, problems } = await openPage(browser, `${server.origin}/polis/index.html?shot=1`, { width: 1440, height: 900 });
  await page.waitForFunction(() => window.__polis?.ready === true, null, { timeout: 15_000 });

  // 在平坦中城摆放 Phase 3 经典建筑展示阵列：
  // 排 1（z=-26）：民宅 6 态对比（ruin -> construction -> standing Lv1 -> Lv2 -> Lv3 -> burned）
  // 排 2（z=-8）：五大类标志建筑（雅典娜神庙、露天剧场、公共浴场、大图书馆、议政厅）
  // 排 3（z=+12）：资源与军事代表（麦田农庄 Lv2 风车、冶铁矿炉、重装兵营、海军船坞、海港灯塔 Lv3）
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    map.floodPuddles = [];
    map.floodLevel = 0;
    map.buildings = [
      // 排 1：同一类民宅 6 态演进（从废墟→施工→Lv1→Lv2→Lv3→火焚黑烟！）
      { id: 'g_ruin', type: 'cottage', category: 'housing', name: '民宅·废墟', x: -30, z: -24, rotationDeg: 0, width: 6, depth: 6, condition: 'ruin', level: 0, targetLevel: 1, progress: 0, health: 15 },
      { id: 'g_con', type: 'cottage', category: 'housing', name: '民宅·施工', x: -18, z: -24, rotationDeg: 0, width: 6, depth: 6, condition: 'construction', level: 0, targetLevel: 1, progress: 0.55, health: 55 },
      { id: 'g_lv1', type: 'cottage', category: 'housing', name: '民宅 Lv.1', x: -6, z: -24, rotationDeg: 0, width: 6, depth: 6, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100 },
      { id: 'g_lv2', type: 'cottage', category: 'housing', name: '民宅 Lv.2', x: 6, z: -24, rotationDeg: 0, width: 6, depth: 6, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_lv3', type: 'cottage', category: 'housing', name: '民宅 Lv.3', x: 18, z: -24, rotationDeg: 0, width: 6, depth: 6, condition: 'standing', level: 3, targetLevel: 3, progress: 1, health: 100 },
      { id: 'g_burn', type: 'cottage', category: 'housing', name: '民宅·火焚', x: 30, z: -24, rotationDeg: 0, width: 6, depth: 6, condition: 'burned', level: 1, targetLevel: 1, progress: 0, health: 0 },

      // 排 2：地标与娱乐（神庙、剧场、浴场、大图书馆、修复市政广场）
      { id: 'g_temple', type: 'acropolisTemple', category: 'landmark', name: '雅典娜神庙', x: -30, z: -4, rotationDeg: 0, width: 11, depth: 13, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_theater', type: 'theater', category: 'entertainment', name: '露天剧场', x: -14, z: -4, rotationDeg: 0, width: 11, depth: 10, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_agora', type: 'agora', category: 'landmark', name: '市政广场', x: 2, z: -4, rotationDeg: 0, width: 14, depth: 14, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_bath', type: 'bathhouse', category: 'entertainment', name: '公共浴场', x: 18, z: -4, rotationDeg: 0, width: 9, depth: 8, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_lib', type: 'library', category: 'landmark', name: '大图书馆', x: 32, z: -4, rotationDeg: 0, width: 10, depth: 10, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },

      // 排 3：经济、仓储、军事与海防
      { id: 'g_farm', type: 'farm', category: 'resource', name: '麦田农庄 Lv.2', x: -28, z: 16, rotationDeg: 0, width: 10, depth: 10, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_mine', type: 'ironMine', category: 'resource', name: '冶铁矿场', x: -14, z: 16, rotationDeg: 0, width: 8, depth: 8, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_wh', type: 'warehouse', category: 'resource', name: '综合仓库', x: 0, z: 16, rotationDeg: 0, width: 8, depth: 7, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100, storage: { food: 120, timber: 80, stone: 60, metal: 20 } },
      { id: 'g_bar', type: 'barracks', category: 'military', name: '重装兵营', x: 14, z: 16, rotationDeg: 0, width: 9, depth: 8, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_ship', type: 'shipyard', category: 'military', name: '海军船坞', x: 28, z: 16, rotationDeg: 0, width: 10, depth: 9, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'g_lh', type: 'lighthouse', category: 'landmark', name: '海港灯塔 Lv.3', x: 40, z: 16, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 3, targetLevel: 3, progress: 1, health: 100 },
    ];
    g.world.syncMapV2(map);
    g.focusPoint(2, -4, 0.56);
  });
  await page.waitForTimeout(1600);
  await page.screenshot({ path: path.join(OUT_DIR, '01_p3_building_gallery_and_6states.png') });

  // 近景看 6 态对比（废墟→施工→Lv1/2/3→火焚黑烟颗粒）
  await page.evaluate(() => {
    window.__polisGame?.focusPoint(4, -22, 0.92);
  });
  await page.waitForTimeout(1000);
  await page.screenshot({ path: path.join(OUT_DIR, '02_p3_6states_closeup.png') });

  const info = await page.evaluate(() => ({
    errors: window.__polis?.errors ?? [],
    buildingsRendered: window.__polisGame?.world?.buildings?.size ?? 0,
  }));
  const allProblems = [...problems, ...info.errors];
  console.log('P3 WebGL Audit:', JSON.stringify({ ...info, problemCount: allProblems.length }, null, 2));
  if (allProblems.length > 0) {
    console.error('Problems:', allProblems);
    process.exitCode = 1;
  }
} finally {
  await browser.close();
  await server.close();
}
