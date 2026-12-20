// Phase 1 Playwright 真实 WebGL 视觉验收脚本：
// 启动静态服务，在真实无头 Chrome WebGL2 中打开 V2 洪灾开局城邦，断言零 console/page 错误，
// 截取全景（洪灾破败广场/积水/零道路/2完好民宅/藤蔓豁口城墙）与建造预览+动态道路实景供 read_file 审查。
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from './serve.mjs';
import { launch, openPage } from './playwright.mjs';

const REPO = path.resolve(fileURLToPath(new URL('../../../../', import.meta.url)));
const OUT_DIR = path.join(REPO, 'Tools', 'GameMode', '.local', 'v2-shots', 'P1');
mkdirSync(OUT_DIR, { recursive: true });

const server = await startServer(0);
const browser = await launch('chromium');
try {
  const { page, problems } = await openPage(browser, `${server.origin}/polis/index.html?shot=1`, { width: 1440, height: 900 });
  try {
    await page.waitForFunction(() => window.__polis?.ready === true, null, { timeout: 12_000 });
  } catch (err) {
    const diag = await page.evaluate(() => ({ polis: window.__polis, title: document.title, errText: document.querySelector('#error .detail')?.textContent }));
    console.error('Boot failed diag:', JSON.stringify({ diag, problems }, null, 2));
    throw err;
  }
  // 等待多帧让 6 位幸存居民骨架实例化并进入自主步行
  await page.waitForTimeout(1600);

  const info = await page.evaluate(() => ({
    errors: window.__polis?.errors ?? [],
    city: window.__polis?.city ?? null,
    cameraMode: window.__polisGame?.cameraMode ?? null,
    citizensBuilt: window.__polisGame?.world?.citizens?.size ?? 0,
    roadsCount: window.__polisGame?.worldDoc?.mapV2?.roads?.length ?? -1,
    puddlesCount: window.__polisGame?.worldDoc?.mapV2?.floodPuddles?.length ?? -1,
    buildingsCount: window.__polisGame?.worldDoc?.mapV2?.buildings?.length ?? -1,
  }));

  await page.screenshot({ path: path.join(OUT_DIR, '01_flooded_starter.png') });

  // 演示：拉近看破败广场、积水洼地、临时救灾仓棚与 2 间完好民宅
  await page.evaluate(() => {
    window.__polisGame?.focusPoint(-6, 0, 0.72);
  });
  await page.waitForTimeout(400);
  await page.screenshot({ path: path.join(OUT_DIR, '02_flooded_closeup.png') });

  // 演示：自由建造菜单 + 选址虚影 + 动态铺设道路验证
  await page.evaluate(() => {
    const g = window.__polisGame;
    const map = g.worldDoc.mapV2;
    // 模拟自由铺设 10 格石板路连接高坡老宅与广场
    for (let x = -8; x <= 2; x++) map.roads.push({ gx: x, gz: -3, kind: 'stone', wrecked: false });
    for (let z = -3; z <= 4; z++) map.roads.push({ gx: 2, gz: z, kind: 'dirt', wrecked: false });
    g.world.syncMapV2(map);
    g.focusPoint(-8, -6, 0.65);
  });
  // 打开底部「住宅」面板并点选「民宅」
  await page.locator('.v2-dock-btn', { hasText: '住宅' }).click();
  await page.waitForTimeout(200);
  await page.locator('.v2-pal-card', { hasText: '民宅' }).click();
  await page.mouse.move(620, 340);
  await page.waitForTimeout(350);
  await page.screenshot({ path: path.join(OUT_DIR, '03_free_build_and_roads.png') });

  // 检查零错误
  const allProblems = [...problems, ...info.errors];
  console.log('P1 WebGL Audit Info:', JSON.stringify({ ...info, problemCount: allProblems.length, outDir: OUT_DIR }, null, 2));
  if (allProblems.length > 0) {
    console.error('Problems:', allProblems);
    process.exitCode = 1;
  }
} finally {
  await browser.close();
  await server.close();
}
