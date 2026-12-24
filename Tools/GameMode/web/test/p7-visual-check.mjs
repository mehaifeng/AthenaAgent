// Phase 7 Playwright 真实 WebGL 战略地图多视角（经济 / 资源 / 政治）、小地图与无辩论政务法典抽屉视觉验收脚本
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from './serve.mjs';
import { launch, openPage } from './playwright.mjs';

const REPO = path.resolve(fileURLToPath(new URL('../../../../', import.meta.url)));
const OUT_DIR = path.join(REPO, 'Tools', 'GameMode', '.local', 'v2-shots', 'P7');
mkdirSync(OUT_DIR, { recursive: true });

const server = await startServer(0);
const browser = await launch('chromium');
try {
  const { page, problems } = await openPage(browser, `${server.origin}/polis/index.html?shot=1`, { width: 1440, height: 900 });
  await page.waitForFunction(() => window.__polis?.ready === true, null, { timeout: 15_000 });

  // 注入一座已建麦田农庄、伐木营、治安岗哨与一处起火旧酒馆，全面检验三重视角与警报条
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    map.buildings.push(
      { id: 'p7_farm', type: 'farm', category: 'resource', name: '冲积麦田', x: 34, z: -2, rotationDeg: 0, width: 10, depth: 10, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100, workerSlots: 3, assignedWorkers: 2, storageCap: 40, storage: { food: 18 } },
      { id: 'p7_lumber', type: 'lumberCamp', category: 'resource', name: '西林伐木营', x: -42, z: -24, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100, workerSlots: 2, assignedWorkers: 2, storageCap: 40, storage: { timber: 14 } },
      { id: 'p7_guard', type: 'guardPost', category: 'military', name: '北街岗哨', x: -6, z: -26, rotationDeg: 0, width: 6, depth: 6, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100, workerSlots: 2, assignedWorkers: 2, storage: {} },
      { id: 'p7_theater', type: 'theater', category: 'entertainment', name: '城邦剧场', x: -24, z: -32, rotationDeg: 0, width: 11, depth: 10, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100, workerSlots: 2, assignedWorkers: 2, storage: {} },
    );
    const tavernRuin = map.buildings.find((b) => b.id === 'bld_ruin_4');
    if (tavernRuin) {
      tavernRuin.condition = 'damaged';
      tavernRuin.onFire = true;
      tavernRuin.name = '失火老酒馆';
    }
    g.world.syncMapV2(map);
    window.__polisHud.applyWorld(g.worldDoc);
    g.toggleStrategicOverview(true);
    g.setMapLens('economy');
  });
  await page.waitForTimeout(700);
  await page.screenshot({ path: path.join(OUT_DIR, '01_economy_lens_overview.png') });

  // 2. 资源视角（肥沃冲积平原 + 自然矿脉/森林/渔场立柱 + 未排洪水）
  await page.evaluate(() => {
    window.__polisGame.setMapLens('resource');
  });
  await page.waitForTimeout(500);
  await page.screenshot({ path: path.join(OUT_DIR, '02_resource_lens_overview.png') });

  // 3. 政治与治安视角（民心辐射 + 治安巡防圈 + 火警与城墙缺口脉冲警戒 + 顶部警报跳转条）
  await page.evaluate(() => {
    window.__polisGame.setMapLens('politics');
  });
  await page.waitForTimeout(500);
  await page.screenshot({ path: path.join(OUT_DIR, '03_politics_lens_overview.png') });

  // 4. 打开 V2 无辩论「政务与法典」抽屉
  await page.evaluate(() => {
    window.__polisGame.toggleStrategicOverview(false);
    window.__polisGame.setMapLens('normal');
    window.__polisHud.openDrawer({ kind: 'civic' });
  });
  await page.waitForTimeout(500);
  await page.screenshot({ path: path.join(OUT_DIR, '04_civic_policy_drawer.png') });

  const diag = await page.evaluate(() => ({
    errors: window.__polis?.errors ?? [],
    minimapPresent: !!document.querySelector('.v2-minimap-canvas'),
    alertsCount: document.querySelectorAll('.v2-alert-pill').length,
    policyCards: document.querySelectorAll('#polis-drawer .catalog-item').length,
  }));
  const allProblems = [...problems, ...diag.errors];
  console.log('P7 WebGL Audit:', JSON.stringify({ ...diag, problemCount: allProblems.length }, null, 2));
  if (allProblems.length > 0 || diag.policyCards < 12) {
    console.error('Problems:', allProblems, diag);
    process.exitCode = 1;
  }
} finally {
  await browser.close();
  await server.close();
}
