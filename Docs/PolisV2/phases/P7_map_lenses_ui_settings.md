# Phase 7 验收战报：战略地图多视角、交互式小地图、现代 V2 界面与扩展设置

## 1. 交付范围与实现摘要
- **3D 战略地图多视角叠加层（[`Assets/Polis/src/ui/map-lens.mjs`](../../../Assets/Polis/src/ui/map-lens.mjs)）**
  - 支持 `实景 [1]`、`经济 [2]`、`资源 [3]`、`政治 [4]` 与 `全景战略俯瞰 [M]` 一键无损切换：
    - **经济视角**：渲染仓库/粮仓/市集服务覆盖圈、全城建筑在岗与满仓状态底框（绿正常 / 橙缺人施工 / 红满仓受损），以及从资源产区飞向最近仓库的 3D 金色物流弧线与流动光粒。
    - **资源视角**：标示三片冲积肥沃农田（产粮 +35%）、21 处森林/石矿/金属矿/渔场节点光环与按剩余储量动态缩放的储量立柱，并高亮所有未疏通洪灾积水。
    - **政治视角**：展示娱乐与地标建筑民心辐射圈、兵营与岗哨治安巡防圈、民宅民意底色，以及失火建筑、焦骸废墟、城墙缺口与攻城战场的红色脉冲警戒环。
- **交互式 2D 战略小地图（[`Assets/Polis/src/ui/minimap.mjs`](../../../Assets/Polis/src/ui/minimap.mjs)）**
  - 右下角 `196×196` 实时画布完整绘制全岛海岸湾、卫城高地、道路、城墙与闪烁缺口、建筑（随当前视角自动换色）、自然资源节点、海战舰队、活体市民与白色镜头视口框。
  - 支持鼠标点击与拖拽瞬移镜头至任意坐标，上方集成 5 枚视角与全景按钮及大白话视角图例。
- **现代 V2 顶部栏、警报跳转条与三大政务/民生/军备抽屉（[`Assets/Polis/src/ui/hud-v2-panels.mjs`](../../../Assets/Polis/src/ui/hud-v2-panels.mjs)、[`Assets/Polis/src/hud.mjs`](../../../Assets/Polis/src/hud.mjs)、[`Assets/Polis/index.html`](../../../Assets/Polis/index.html)）**
  - 全程 100% `createElement`/`textContent`（零 `innerHTML`）。
  - 顶部条实时呈现物理实体库存、`仓容 (已用/上限，与 C# ResourceLedger.UsedPhysicalCargo 一致不含银币)`、`人口 (实住/住容)`、`政治点数`、`民心` 与 `城防`。
  - 顶部下方自动浮现可点击紧急警报条（火警、攻城、海盗、城墙缺口、仓库满载），点击即定位镜头直达现场。
  - 全新 **城邦政务与法典**（12 项政策按领域分组、四大阶层民意进度条、清晰大白话正负面民意代价与颁布/废止）、**仓储库存与民生人力**（逐仓容量与逐建筑岗位明细，一键定位）、**城防军备与爱琴海舰队**（巡防/戒严/出击姿态切换、城墙缺口一键跳转与一键造舰）。
- **扩展游戏内设置全链路打通（[`Services/GameMode/PolisIntents.cs`](../../../Services/GameMode/PolisIntents.cs)、[`ViewModels/GameMode/GameModeViewModel.cs`](../../../ViewModels/GameMode/GameModeViewModel.cs)、[`Assets/Polis/src/hud.mjs`](../../../Assets/Polis/src/hud.mjs)）**
  - 在双模型供应商配置与并发滑块基础上，完整打通并持久化 `AI 自主活跃度 (low/normal/high)`、`城邦挑战难度 (gentle/standard/siege)`、`3D 画面品质 (medium/high，实时生效)` 与 `默认视角模式 (strategy/avatar)`。

## 2. 检验发现与即时对齐
- **仓库物理占容口径对齐**：核对 `ResourceLedger.UsedPhysicalCargo` 后确认银币不占实体库容，已在前端 `hud-v2-panels.mjs`、`map-lens.mjs` 与 `minimap.mjs` 统一排除 `silver`，使开局仓容精确显示 `229/260` 而非误报满仓。

## 3. 四重门禁验证结果
- **C# 解决方案构建**：`dotnet build Athena.UI.sln -c Debug` → **0 警告 / 0 错误**
- **C# 仿真与协议测试**：`ATHENA_ARCHIVE_ONLY=polis dotnet run --no-build --project Athena.Archive.Tests` → **12/12 PASS**
- **Avalonia 无头宿主测试**：`ATHENA_HEADLESS_ONLY=game-mode dotnet run --no-build --project Athena.UI.HeadlessTests` → **PASS**
- **前端 Node 单测**：`node --test Tools/GameMode/web/test/*.test.mjs` → **166/166 PASS**（含 `map-lens-minimap.test.mjs` 视角/小地图坐标往返/仓储统计单测与零 `innerHTML` 静态审计）
- **Playwright 真实 WebGL 视觉验收**：`node Tools/GameMode/web/test/p7-visual-check.mjs` → **0 报错 / 12 项政策卡片全数渲染**，已人工复核四张实拍图：
  - `Tools/GameMode/.local/v2-shots/P7/01_economy_lens_overview.png`
  - `Tools/GameMode/.local/v2-shots/P7/02_resource_lens_overview.png`
  - `Tools/GameMode/.local/v2-shots/P7/03_politics_lens_overview.png`
  - `Tools/GameMode/.local/v2-shots/P7/04_civic_policy_drawer.png`
