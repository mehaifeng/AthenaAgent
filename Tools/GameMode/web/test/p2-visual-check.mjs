// Phase 2 Playwright 真实 WebGL 城墙/城门/箭塔/马道 + 多兵城头双排巡防视觉验收脚本
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from './serve.mjs';
import { launch, openPage } from './playwright.mjs';

const REPO = path.resolve(fileURLToPath(new URL('../../../../', import.meta.url)));
const OUT_DIR = path.join(REPO, 'Tools', 'GameMode', '.local', 'v2-shots', 'P2');
mkdirSync(OUT_DIR, { recursive: true });

const server = await startServer(0);
const browser = await launch('chromium');
try {
  const { page, problems } = await openPage(browser, `${server.origin}/polis/index.html?shot=1`, { width: 1440, height: 900 });
  await page.waitForFunction(() => window.__polis?.ready === true, null, { timeout: 15_000 });
  await page.waitForTimeout(1800);

  // 1. 聚焦北门 + 登城石马道 + 北箭塔 + 城头双人并排士兵巡逻
  await page.evaluate(() => {
    window.__polisGame?.focusPoint(-4, -50, 1.15);
  });
  await page.waitForTimeout(900);
  await page.screenshot({ path: path.join(OUT_DIR, '01_north_wall_gate_stair_soldiers.png') });

  // 2. 展示修缮升级至 Lv.2 箭塔（含扭力弩炮）+ 关闭青铜吊闸北门 + 旁边西北洪水缺口对比
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    const t1 = map.walls.find((w) => w.id === 'wall_tower_n1');
    const gate = map.walls.find((w) => w.id === 'wall_gate_n');
    const seg2 = map.walls.find((w) => w.id === 'wall_seg_n2');
    if (t1) { t1.condition = 'intact'; t1.level = 2; t1.health = 279; }
    if (gate) { gate.condition = 'intact'; gate.level = 2; gate.gateClosed = true; }
    if (seg2) { seg2.condition = 'intact'; seg2.level = 2; }
    g.world.syncMapV2(map);
    g.focusPoint(-14, -51, 1.1);
  });
  await page.waitForTimeout(700);
  await page.screenshot({ path: path.join(OUT_DIR, '02_lv2_ballista_closed_gate_breach.png') });

  const diag = await page.evaluate(() => ({
    errors: window.__polis?.errors ?? [],
    garrisonCount: window.__polisGame?.world?.garrison?.size ?? 0,
    garrisonSample: [...(window.__polisGame?.world?.garrison?.values() ?? [])].map((s) => ({
      id: s.id,
      name: s.name,
      layer: s.layer,
      y: Number(s.figure.root.position.y.toFixed(2)),
    })),
  }));

  const allProblems = [...problems, ...diag.errors];
  console.log('P2 WebGL Audit:', JSON.stringify({ ...diag, problemCount: allProblems.length }, null, 2));
  if (allProblems.length > 0) {
    console.error('Problems:', allProblems);
    process.exitCode = 1;
  }
} finally {
  await browser.close();
  await server.close();
}
