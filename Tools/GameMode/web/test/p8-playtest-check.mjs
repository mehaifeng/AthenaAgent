// 5 项实玩体验修复专项 Playwright 真实 WebGL2 视觉实拍验收脚本：
// 1) 白天与深夜（22:30）初始居民实拍（验证穿着自然植物染古希腊服饰，夜间完全不发白不泛光）
// 2) 选中城墙缺口实拍（验证 3D 亮橙金选中框覆盖整段缺口 + 右侧详情卡显示精确修补资源与仓库余量）
// 3) 选中积水潭 + 底部新建建筑卡片/横幅实拍（验证青金椭圆选中态 + 新建建筑绿红资源消耗与「全城生效」标识）
// 4) 伐木营 / 采石场 / 铜铁矿冶 Lv.1→Lv.2→Lv.3 分级精细产业动画全景特写
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startServer } from './serve.mjs';
import { launch, openPage } from './playwright.mjs';

const REPO = path.resolve(fileURLToPath(new URL('../../../../', import.meta.url)));
const OUT_DIR = path.join(REPO, 'Tools', 'GameMode', '.local', 'v2-shots', 'P8_playtest');
mkdirSync(OUT_DIR, { recursive: true });

const server = await startServer(0);
const browser = await launch('chromium');
try {
  const { page, problems } = await openPage(browser, `${server.origin}/polis/index.html?shot=1`, { width: 1440, height: 900 });
  await page.waitForFunction(() => window.__polis?.ready === true, null, { timeout: 15_000 });

  // 1A. 白天初始 6 位幸存居民特写（检验多彩植物染古希腊衣色，告别纯白）
  await page.evaluate(() => {
    window.__polisGame.focusPoint(-18, -11, 1.45);
  });
  await page.waitForTimeout(800);
  await page.screenshot({ path: path.join(OUT_DIR, '01_citizens_day_colorful.png') });

  // 1B. 深夜 22:30 初始居民与灯火特写（验证夜晚无纯白辉光刺眼！）
  await page.evaluate(() => {
    const g = window.__polisGame;
    g.worldDoc.hour = 22.5;
    window.__polisHud.applyWorld(g.worldDoc);
    g.focusPoint(-18, -11, 1.45);
  });
  await page.waitForTimeout(800);
  await page.screenshot({ path: path.join(OUT_DIR, '02_citizens_night_no_glow.png') });

  // 切回白天 10:00
  await page.evaluate(() => {
    const g = window.__polisGame;
    g.worldDoc.hour = 10.0;
    window.__polisHud.applyWorld(g.worldDoc);
  });

  // 2. 选中北墙洪水缺口：3D 橙金高亮边框覆盖整段缺口 + 右侧详情卡展示精确修补消耗
  await page.evaluate(() => {
    const g = window.__polisGame;
    const breach = g.worldDoc.mapV2.walls.find((w) => w.id === 'wall_seg_n1');
    g.selectEntity({ kind: 'wall', data: { pickKind: 'wall', wall: breach } });
    g.focusPoint(breach.x, breach.z, 0.95);
  });
  await page.waitForTimeout(600);
  await page.screenshot({ path: path.join(OUT_DIR, '03_selected_breach_with_cost.png') });

  // 3. 选中积水洼地 + 展开资源建造面板并预览自由选址建造（展示青金选中光环 + 新建资源消耗与全城生效）
  await page.evaluate(() => {
    const g = window.__polisGame;
    const puddle = g.worldDoc.mapV2.floodPuddles[0];
    g.selectEntity({ kind: 'flood-puddle', data: { pickKind: 'flood-puddle', puddle } });
    g.focusPoint(puddle.x, puddle.z, 1.05);
    // 点开「资源与仓储」卡片，同时展示新建建筑消耗胶囊与「全城生效」标识
    const btns = [...document.querySelectorAll('.v2-dock-btn')];
    const resBtn = btns.find((b) => b.textContent === '资源与仓储');
    resBtn?.click();
  });
  await page.waitForTimeout(600);
  await page.screenshot({ path: path.join(OUT_DIR, '04_selected_puddle_and_build_costs.png') });

  // 4. 资源建筑分级精细产业动画特写（伐木营 Lv.1/2/3、采石场 Lv.1/2/3、铜铁矿冶 Lv.1/2/3 同屏对比）
  await page.evaluate(() => {
    const g = window.__polisGame;
    window.__polisV2Toolbar.closePalette();
    g.clearSelection();
    const map = g.worldDoc.mapV2;
    map.floodPuddles = [];
    map.buildings = [
      // 第一排：伐木营 Lv.1（木马框锯）/ Lv.2（双人高架大拉锯+吊臂）/ Lv.3（飞轮机械锯木厂+自动送木车）
      { id: 'ind_lum_1', type: 'lumberCamp', category: 'resource', name: '伐木营 Lv.1', x: -16, z: -12, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100 },
      { id: 'ind_lum_2', type: 'lumberCamp', category: 'resource', name: '伐木营 Lv.2', x: -4, z: -12, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'ind_lum_3', type: 'lumberCamp', category: 'resource', name: '伐木营 Lv.3', x: 8, z: -12, rotationDeg: 0, width: 7, depth: 7, condition: 'standing', level: 3, targetLevel: 3, progress: 1, health: 100 },
      // 第二排：采石场 Lv.1（手工凿圆石）/ Lv.2（绞盘吊石+往复砂锯）/ Lv.3（巨型脚踏轮起重机吊柱鼓）
      { id: 'ind_qry_1', type: 'quarry', category: 'resource', name: '采石场 Lv.1', x: -16, z: 0, rotationDeg: 0, width: 9, depth: 9, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100 },
      { id: 'ind_qry_2', type: 'quarry', category: 'resource', name: '采石场 Lv.2', x: -4, z: 0, rotationDeg: 0, width: 9, depth: 9, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'ind_qry_3', type: 'quarry', category: 'resource', name: '采石场 Lv.3', x: 8, z: 0, rotationDeg: 0, width: 9, depth: 9, condition: 'standing', level: 3, targetLevel: 3, progress: 1, health: 100 },
      // 第三排：铜铁矿冶 Lv.1（重锤碎矿+洗矿槽）/ Lv.2（鼓风皮囊炼炉）/ Lv.3（木轨矿车+倾倒熔液坩埚）
      { id: 'ind_min_1', type: 'ironMine', category: 'resource', name: '铜铁矿冶 Lv.1', x: -16, z: 12, rotationDeg: 0, width: 8, depth: 8, condition: 'standing', level: 1, targetLevel: 1, progress: 1, health: 100 },
      { id: 'ind_min_2', type: 'ironMine', category: 'resource', name: '铜铁矿冶 Lv.2', x: -4, z: 12, rotationDeg: 0, width: 8, depth: 8, condition: 'standing', level: 2, targetLevel: 2, progress: 1, health: 100 },
      { id: 'ind_min_3', type: 'ironMine', category: 'resource', name: '铜铁矿冶 Lv.3', x: 8, z: 12, rotationDeg: 0, width: 8, depth: 8, condition: 'standing', level: 3, targetLevel: 3, progress: 1, health: 100 },
    ];
    g.world.syncMapV2(map);
    g.focusPoint(-4, 0, 1.02);
  });
  await page.waitForTimeout(1200);
  await page.screenshot({ path: path.join(OUT_DIR, '05_industry_lv1_lv2_lv3_showcase.png') });

  const diag = await page.evaluate(() => ({
    errors: window.__polis?.errors ?? [],
    buildingsCount: window.__polisGame?.world?.buildings?.size ?? 0,
  }));
  const allProblems = [...problems, ...diag.errors];
  console.log('Playtest Fixes WebGL Audit:', JSON.stringify({ ...diag, problemCount: allProblems.length }, null, 2));
  if (allProblems.length > 0) {
    console.error('Problems:', allProblems);
    process.exitCode = 1;
  }
} finally {
  await browser.close();
  await server.close();
}
