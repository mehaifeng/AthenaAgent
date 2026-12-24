# Phase 1 完成报告：洪灾废墟开局、多层次地形、自由建造/铺路与自由战略镜头

- **状态**：已完成并全部四层验收通过（2026-12-21）
- **核心交付**：
  1. **C# V2 世界数据模型与目录**：
     - `Services/GameMode/World/PolisBuildingCatalog.cs`：五大类（住宅、资源与仓储、军事城防、娱乐、地标）共 32 项数据驱动规格（6 态 + Lv.1–3 成本/产能/库容/防务公式）。
     - `Services/GameMode/World/PolisTerrain.cs`：确定性高度场（卫城 `+3.2m` 高台 + 5m 宽可通行斜坡、东西矿脉山麓、不规则港湾与灯塔岬角、肥沃冲积带）。
     - `Services/GameMode/World/PolisWorldEntities.cs`、`Services/GameMode/Citizens/PolisNameCatalog.cs`：自由坐标建筑实体、动态道路砖块、城墙拓扑、积水洼地、真实自然资源节点与 320 个 `<= 4` 字中文市民名库。
     - `Services/GameMode/World/PolisStarterWorld.cs`：洪灾开局生成器（0 道路、6 积水洼地、破败市政广场无辩论台、1 受损救灾仓棚、2 完好民宅 + 6 名活体幸存者、7 处可拆除废墟、长满藤蔓且带 3 处洪水缺口的古城墙、21 处自然资源节点）。
     - `Services/GameMode/World/PlacementValidator.cs` & `PolisMapMutations.cs`：六重选址校验、物理仓库扣减/回收守恒、自由建造/拆除/升级/修缮、免费土路与耗石板路、洪灾排水与工地进度推进。
     - 接入 `PolisSave.cs`（Schema v5 必含 `Map`、`PoliticalPower`、`CameraMode`）、`PolisSaveStore.cs`、`PolisCitizens.cs`、`PolisWorldSimulation.cs`、`PolisIntents.cs`（37 条纯游戏意图前后端 1:1 封闭对齐）与 `GameModeViewModel.cs`。
  2. **前端 V2 3D 世界、动态道路与自由建造**：
     - `Assets/Polis/src/world/terrain-v2.mjs`（数学与 C# 逐项对齐）、`flood-v2.mjs`（有机积水洼地与漂木，修复透明排序 `renderOrder`）、`roads-v2.mjs`（开局 0 道路，动态渲染土路/石板路/狼藉路）、`world-v2.mjs`（增量同步建筑与城墙、6 名活体幸存者自主寻路活动）、`demo-v2.mjs`。
     - `Assets/Polis/src/nav/footprint-v2.mjs`：自由旋转矩形占用栅格、道路速度加权、Dirty-Rect 局部刷新与全图 A* 寻路。
     - `Assets/Polis/src/sim/picking-placement.mjs` & `ui/v2-toolbar.mjs`：3D 射线拾取、60fps 六重前端预检、绿红虚影 + `R` 旋转 + 门口朝向锥、拖拽铺路、拆墟/排水工具、右侧实体详情卡与默认**自由战略镜头**（`Tab` 一键切换执政官漫步）。
     - `game.mjs` 实现建筑名称仅近景/选中时显示（最多 4 个）与人物名严格 `<= 4` 字。
- **验收证据**：
  - `dotnet build Athena.UI.sln -c Debug`：0 warnings, 0 errors。
  - `ATHENA_ARCHIVE_ONLY=polis dotnet run --project Athena.Archive.Tests`：8/8 PASS（含 `TestPolisV2FloodStarterAndFreePlacementAsync`）。
  - `ATHENA_HEADLESS_ONLY=game-mode dotnet run --project Athena.UI.HeadlessTests`：PASS。
  - `node --test Tools/GameMode/web/test/*.test.mjs`：156/156 PASS（含 `world-v2.test.mjs`）。
  - Playwright 真实 WebGL 截图审阅（`Tools/GameMode/.local/v2-shots/P1/01..03.png`）：0 console/page errors；实测发现并立即修复了 4 处真机视觉与交互缺陷（`oliveGeometries` 签名、`waterShores` 矩形数组、`#talk` 遮挡底部工具栏、积水洼地多边形锯齿与 `renderOrder` 叠加）。
