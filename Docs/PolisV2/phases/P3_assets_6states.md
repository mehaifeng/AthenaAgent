# Phase 3 完成报告：精制程序化材质、GPU 粒子池与五大类 28 种建筑 × Lv.1–3 × 6 状态

- **状态**：已完成并全部四层验收通过（2026-12-21）
- **核心交付**：
  1. **精制程序化材质（`Assets/Polis/src/art/materials.mjs`）**：
     - 扩展 9 套 V2 PBR 材质：`ashlar`（雕琢石砌）、`charredWood`（火焚焦木）、`sootStone`（烟熏黑石）、`mossStone`（湿苔古石）、`bronzePatina`（铜绿青铜）、`emberGlow`（发光余烬）、`poolWater`（碧水浴池/喷泉）、`sailCloth`（战舰白帆）、`pirateSail`（海盗黑帆）。
  2. **统一实例化 GPU 粒子池（`Assets/Polis/src/art/particles.mjs`）**：
     - 单 `InstancedMesh`（上限 320 粒子，零 draw-call 爆发），支持 `fire`（明火）、`smoke`（黑烟/炊烟）、`dust`（施工扬尘）、`waterSplash`（灭火/海浪水花）、`splinter`（碎木石屑）5 类动态物理特效。
  3. **五大类 28 种建筑 × Lv.1–3 × 6 态专属目录（`Assets/Polis/src/art/buildings-catalog.mjs`）**：
     - 住宅（2）：民宅（单层→双层木阳台→大理石门廊金饰）、雅致府邸（U 形柱廊庭院喷泉）。
     - 资源与仓储（10）：麦田农庄（Lv.2+ 风车谷仓）、橄榄果园（榨油石碾）、渔港（木栈桥/晒鱼架/渔艇）、伐木营（锯木棚/圆木垛）、采石场（A 型木吊架/石方）、冶铁矿场（支护坑口/冒烟双冶炼炉）、工艺作坊、面包坊（圆顶砖窑炊烟）、城邦粮仓（防潮石墩与按存量可见的粮袋）、综合仓库（门口实体木/石/粮/铜货堆按真实 `storage` 动态呈现）。
     - 军事与治安（6）：重装兵营、射箭场（三草靶）、军械锻炉、海军船坞（倾斜滑道/战舰船肋/青铜撞角/大吊车）、治安岗哨、城邦监牢（清晰垂直铁栅院）。
     - 娱乐民生（4）：葡萄酒馆（葡萄藤凉棚）、露天剧场（古希腊半圆阶梯看台）、公共浴场（穹顶+碧水浴池）、角力竞技场。
     - 地标政务（6）：市政广场（双柱廊+双层青铜喷泉，彻底无辩论台）、雅典娜神庙（三层台基围柱式多立克圣殿）、议政厅（双三足鼎+门廊）、远洋商港、海港灯塔（法洛斯八角铜绿穹顶+明火灯室 Lv.1–3 增高）、大图书馆（Tholos 圆形列柱穹顶）。
     - 全部 28 种建筑均支持 `ruin` / `construction` / `standing` / `upgrading` / `damaged` / `burned` 六态与粒子发射点自动挂载；同步扩展 `PolisAssetManifest.cs` 支持 `fortification`/`ship`/`siege` 外部 glTF 覆盖。
- **验收证据**：
  - `dotnet build Athena.UI.sln -c Debug`：0 warnings, 0 errors。
  - `ATHENA_ARCHIVE_ONLY=polis`：9/9 PASS。
  - `ATHENA_HEADLESS_ONLY=game-mode`：PASS。
  - `node --test Tools/GameMode/web/test/*.test.mjs`：161/161 PASS（新增 `buildings-states.test.mjs` 覆盖 28 类 × 6 态 × 粒子池）。
  - Playwright WebGL 画廊实拍审阅（`Tools/GameMode/.local/v2-shots/P3/01..02.png`）：0 errors；6 态对比、Lv.1–3 阶梯演化、冶炼炉黑烟与火焚余烬均肉眼清晰可读。
