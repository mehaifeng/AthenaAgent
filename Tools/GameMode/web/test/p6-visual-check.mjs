// Phase 6 Playwright 真实 WebGL 海战（三列桨 vs 海盗黑帆）与陆地攻城锤+箭塔齐射视觉验收脚本
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from './serve.mjs';
import { launch, openPage } from './playwright.mjs';

const REPO = path.resolve(fileURLToPath(new URL('../../../../', import.meta.url)));
const OUT_DIR = path.join(REPO, 'Tools', 'GameMode', '.local', 'v2-shots', 'P6');
mkdirSync(OUT_DIR, { recursive: true });

const server = await startServer(0);
const browser = await launch('chromium');
try {
  const { page, problems } = await openPage(browser, `${server.origin}/polis/index.html?shot=1`, { width: 1440, height: 900 });
  await page.waitForFunction(() => window.__polis?.ready === true, null, { timeout: 15_000 });

  // 场景 1：南部爱琴海三列桨战舰 vs 海盗黑帆战船 + 海军船坞与法洛斯灯塔
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    map.buildings.push(
      { id: 'w_yard', type: 'shipyard', category: 'military', name: '海军船坞', x: 10, z: 46, rotationDeg: 0, width: 10, depth: 9, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'w_lh', type: 'lighthouse', category: 'landmark', name: '法洛斯灯塔', x: -34, z: 50, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
    );
    const fleet = [
      { id: 'tri_1', name: '雅典娜', side: 'polis', kind: 'trireme', x: -12, z: 68, yaw: 0.35, hp: 130, maxHp: 140, onFire: false, state: 'ramming' },
      { id: 'tri_2', name: '波塞冬', side: 'polis', kind: 'trireme', x: 14, z: 72, yaw: -0.25, hp: 140, maxHp: 140, onFire: false, state: 'engaging' },
      { id: 'pir_1', name: '黑礁号', side: 'pirate', kind: 'galley', x: -2, z: 86, yaw: Math.PI + 0.2, hp: 62, maxHp: 105, onFire: true, state: 'engaging' },
      { id: 'pir_2', name: '血鲨号', side: 'pirate', kind: 'galley', x: 20, z: 90, yaw: Math.PI - 0.15, hp: 85, maxHp: 105, onFire: false, state: 'engaging' },
      { id: 'pir_3', name: '掠夺者', side: 'pirate', kind: 'transport', x: -26, z: 82, yaw: Math.PI, hp: 80, maxHp: 80, onFire: false, state: 'landing' },
    ];
    const siege = {
      id: 'siege_demo',
      title: '北门攻城激战',
      phase: 'breaching',
      entryX: 0,
      entryZ: -52,
      enemyRams: 1,
      enemyRaiders: 5,
      enemyArchers: 2,
      enemyArsonists: 2,
      resolved: false,
    };
    g.world.syncMapV2(map);
    g.world.syncWarfare(fleet, siege);
    g.focusPoint(0, 74, 0.78);
  });
  await page.waitForTimeout(1400);
  await page.screenshot({ path: path.join(OUT_DIR, '01_trireme_naval_battle.png') });

  // 场景 2：北门陆地攻城锤猛攻城门 + 城头士兵与箭塔齐射
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    const gate = map.walls.find((w) => w.id === 'wall_gate_n');
    if (gate) { gate.condition = 'intact'; gate.level = 2; gate.gateClosed = true; }
    g.world.syncMapV2(map);
    g.focusPoint(6, -55, 1.05);
  });
  await page.waitForTimeout(1100);
  await page.screenshot({ path: path.join(OUT_DIR, '02_land_siege_battering_ram.png') });

  const diag = await page.evaluate(() => ({
    errors: window.__polis?.errors ?? [],
    shipsRendered: window.__polisGame?.world?.battle?.shipMeshes?.size ?? 0,
  }));
  const allProblems = [...problems, ...diag.errors];
  console.log('P6 WebGL Audit:', JSON.stringify({ ...diag, problemCount: allProblems.length }, null, 2));
  if (allProblems.length > 0) {
    console.error('Problems:', allProblems);
    process.exitCode = 1;
  }
} finally {
  await browser.close();
  await server.close();
}
