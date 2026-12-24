// Phase 8 终验全场景 Playwright 真实 WebGL2 视觉验收脚本（覆盖洪灾开局、自由建造铺路、城墙立体寻路、海陆大战、战略地图视角与无辩论法典）。
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from './serve.mjs';
import { launch, openPage } from './playwright.mjs';

const REPO = path.resolve(fileURLToPath(new URL('../../../../', import.meta.url)));
const OUT_DIR = path.join(REPO, 'Tools', 'GameMode', '.local', 'v2-shots', 'P8_final');
mkdirSync(OUT_DIR, { recursive: true });

const server = await startServer(0);
const browser = await launch('chromium');
try {
  const { page, problems } = await openPage(browser, `${server.origin}/polis/index.html?shot=1`, { width: 1440, height: 900 });
  await page.waitForFunction(() => window.__polis?.ready === true, null, { timeout: 15_000 });

  // 1. 洪灾废墟开局实景（0 初始道路、破败广场、6 处积水、2 完好民宅 6 幸存者、7 处废墟、长满藤蔓的缺口城墙）
  await page.evaluate(() => {
    window.__polisGame.focusPoint(-4, 4, 0.72);
  });
  await page.waitForTimeout(800);
  await page.screenshot({ path: path.join(OUT_DIR, '01_flooded_starter.png') });

  // 2. 自由建造与铺路重建社区（含石板路/夯土路、麦田农庄、伐木营、综合仓库、治安岗哨、露天剧场与近距建筑名牌）
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    map.buildings.push(
      { id: 'f_farm', type: 'farm', category: 'resource', name: '冲积麦田', x: 34, z: -2, rotationDeg: 0, width: 10, depth: 10, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100, workerSlots: 3, assignedWorkers: 3, storageCap: 40, storage: { food: 22 } },
      { id: 'f_lumber', type: 'lumberCamp', category: 'resource', name: '西林伐木营', x: -42, z: -24, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100, workerSlots: 2, assignedWorkers: 2, storageCap: 40, storage: { timber: 16 } },
      { id: 'f_guard', type: 'guardPost', category: 'military', name: '北街岗哨', x: -6, z: -26, rotationDeg: 0, width: 6, depth: 6, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100, workerSlots: 2, assignedWorkers: 2, storage: {} },
      { id: 'f_theater', type: 'theater', category: 'entertainment', name: '城邦剧场', x: -24, z: -32, rotationDeg: 0, width: 11, depth: 10, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100, workerSlots: 2, assignedWorkers: 2, storage: {} },
      { id: 'f_temple', type: 'acropolisTemple', category: 'landmark', name: '雅典娜神庙', x: 0, z: -78, rotationDeg: 0, width: 11, depth: 13, condition: 'standing', level: 3, targetLevel: 3, progress: 1, health: 100, workerSlots: 2, assignedWorkers: 2, storage: {} },
      { id: 'f_yard', type: 'shipyard', category: 'military', name: '海军船坞', x: 10, z: 46, rotationDeg: 0, width: 10, depth: 9, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100, workerSlots: 3, assignedWorkers: 3, storage: {} },
      { id: 'f_lh', type: 'lighthouse', category: 'landmark', name: '法洛斯灯塔', x: -34, z: 50, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100, workerSlots: 1, assignedWorkers: 1, storage: {} },
    );
    // 铺设真实石板大道连接民宅、广场、仓库与北门
    for (let gx = -12; gx <= 12; gx++) map.roads.push({ gx, gz: -7, kind: 'stone', condition: 'intact' });
    for (let gz = -22; gz <= 8; gz++) map.roads.push({ gx: -3, gz, kind: 'stone', condition: 'intact' });
    for (let gx = 4; gx <= 16; gx++) map.roads.push({ gx, gz: 0, kind: 'dirt', condition: 'intact' });
    g.world.syncMapV2(map);
    window.__polisHud.applyWorld(g.worldDoc);
    g.focusPoint(-8, -14, 0.92);
  });
  await page.waitForTimeout(800);
  await page.screenshot({ path: path.join(OUT_DIR, '02_city_building_roads.png') });

  // 3. 立体城墙、开放箭塔/城门拱道、石砌登城马道与双人并排城头守兵 + 攻城锤激战
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    const gate = map.walls.find((w) => w.id === 'wall_gate_n');
    if (gate) { gate.condition = 'intact'; gate.level = 2; gate.gateClosed = true; }
    const siege = {
      id: 'final_siege',
      title: '北墙破城血战',
      phase: 'breaching',
      entryX: 0,
      entryZ: -52,
      enemyRams: 1,
      enemyRaiders: 5,
      enemyArchers: 2,
      enemyArsonists: 2,
      resolved: false,
    };
    g.worldDoc.activeSiege = siege;
    g.world.syncMapV2(map);
    g.world.syncWarfare(g.worldDoc.fleet ?? [], siege);
    window.__polisHud.applyWorld(g.worldDoc);
    g.focusPoint(6, -54, 1.05);
  });
  await page.waitForTimeout(1000);
  await page.screenshot({ path: path.join(OUT_DIR, '03_walls_rampart_siege.png') });

  // 4. 爱琴海三列桨战舰 vs 海盗黑帆海战实景
  await page.evaluate(() => {
    const g = window.__polisGame;
    const fleet = [
      { id: 'tri_1', name: '雅典娜', side: 'polis', kind: 'trireme', x: -12, z: 68, yaw: 0.35, hp: 132, maxHp: 140, onFire: false, state: 'ramming' },
      { id: 'tri_2', name: '波塞冬', side: 'polis', kind: 'trireme', x: 14, z: 72, yaw: -0.25, hp: 140, maxHp: 140, onFire: false, state: 'engaging' },
      { id: 'pir_1', name: '黑礁号', side: 'pirate', kind: 'galley', x: -2, z: 86, yaw: Math.PI + 0.2, hp: 58, maxHp: 105, onFire: true, state: 'engaging' },
      { id: 'pir_2', name: '血鲨号', side: 'pirate', kind: 'galley', x: 20, z: 90, yaw: Math.PI - 0.15, hp: 85, maxHp: 105, onFire: false, state: 'engaging' },
    ];
    g.worldDoc.fleet = fleet;
    g.world.syncWarfare(fleet, g.worldDoc.activeSiege);
    window.__polisHud.applyWorld(g.worldDoc);
    g.focusPoint(0, 74, 0.78);
  });
  await page.waitForTimeout(1100);
  await page.screenshot({ path: path.join(OUT_DIR, '04_trireme_naval_battle.png') });

  // 5. 全岛战略俯瞰 + 经济物流视角 + 交互式小地图与警报定位条
  await page.evaluate(() => {
    const g = window.__polisGame;
    g.toggleStrategicOverview(true);
    g.setMapLens('economy');
  });
  await page.waitForTimeout(700);
  await page.screenshot({ path: path.join(OUT_DIR, '05_strategic_economy_lens.png') });

  // 6. 新版城邦政务与法典抽屉（政治点数 + 仓库物资直接颁布 + 四阶层民意进度条）
  await page.evaluate(() => {
    const g = window.__polisGame;
    g.toggleStrategicOverview(false);
    g.setMapLens('normal');
    window.__polisHud.openDrawer({ kind: 'civic' });
  });
  await page.waitForTimeout(500);
  await page.screenshot({ path: path.join(OUT_DIR, '06_civic_policy_drawer.png') });

  const diag = await page.evaluate(() => ({
    errors: window.__polis?.errors ?? [],
    shipsRendered: window.__polisGame?.world?.battle?.shipMeshes?.size ?? 0,
    minimapPresent: !!document.querySelector('.v2-minimap-canvas'),
    policyCards: document.querySelectorAll('#polis-drawer .catalog-item').length,
    alertsCount: document.querySelectorAll('.v2-alert-pill').length,
  }));
  const allProblems = [...problems, ...diag.errors];
  console.log('P8 Final WebGL Audit:', JSON.stringify({ ...diag, problemCount: allProblems.length }, null, 2));
  if (allProblems.length > 0 || diag.shipsRendered < 4 || diag.policyCards < 12 || !diag.minimapPresent) {
    console.error('Final Audit Failed:', allProblems, diag);
    process.exitCode = 1;
  }
} finally {
  await browser.close();
  await server.close();
}
