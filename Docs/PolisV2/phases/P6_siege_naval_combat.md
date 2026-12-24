# Phase 6 验收战报：全自动陆地城防攻城战、三列桨海战与两栖登陆

## 1. 交付范围与实现摘要
- **后端海陆战争引擎**
  - [`Services/GameMode/Military/PolisMilitaryModels.cs`](../../../Services/GameMode/Military/PolisMilitaryModels.cs)：定义动态战舰实体 `PolisWarship`（船名严格 ≤ 4 字、区分 `polis|pirate` 与 `trireme|galley|transport` 及实时航向/血量/起火/状态）与陆地攻城战状态 `PolisSiegeBattle`。
  - [`Services/GameMode/Military/LandCombatEngine.cs`](../../../Services/GameMode/Military/LandCombatEngine.cs)：实现 `LaunchLandSiege` / `StepLandSiege` 全自动陆地攻城结算——依托真实城墙/箭塔/弩炮等级与城头高程实施远程削减，攻城锤实打实扣减城墙/城门耐久并触发 `damaged`/`breached` 破城，纵火兵点火并损毁路面（`wrecked`），守城重步兵与驻军自主反击并在有限步内必然自动决出胜负，绝不死锁。
  - [`Services/GameMode/Military/NavalCombatEngine.cs`](../../../Services/GameMode/Military/NavalCombatEngine.cs)：实现 `BuildWarTrireme`（严格检查完好海军船坞槽位并按守恒账本真实扣除木材/金属/银币）、`LaunchPirateFleet` 与 `StepNavalWarfare`（三列桨战舰自主出港迎敌、火箭/青铜撞角/跳帮三段海战、法洛斯灯塔命中加成，制海权失守后敌运兵船抢滩登陆并自动触发陆地攻城战）。
  - [`Services/GameMode/PolisWorldSimulation.cs`](../../../Services/GameMode/PolisWorldSimulation.cs)、[`Services/GameMode/PolisSave.cs`](../../../Services/GameMode/PolisSave.cs)、[`ViewModels/GameMode/GameModeViewModel.cs`](../../../ViewModels/GameMode/GameModeViewModel.cs)：接入 `AdvanceTime` 每帧自主推演并实时同步 `militaryStance`、`fleet`、`activeSiege` 到前端。
  - [`Services/GameMode/PolisIntents.cs`](../../../Services/GameMode/PolisIntents.cs) & [`Assets/Polis/src/intents.mjs`](../../../Assets/Polis/src/intents.mjs)：新增 `build-warship` 与 `set-military-stance` 意图，C#↔JS 封闭意图集保持 1:1 齐平（共 44 项）。
- **3D 战舰、攻城器械与实时战场表现**
  - [`Assets/Polis/src/art/ships.mjs`](../../../Assets/Polis/src/art/ships.mjs)：程序化希腊三列桨战舰（青铜撞角、辟邪船眼、鼓风蓝白方帆、船舷青铜圆盾、双层同步划桨动画）与海盗黑帆战船/登陆运输船。
  - [`Assets/Polis/src/art/siege.mjs`](../../../Assets/Polis/src/art/siege.mjs)：带倾斜防箭木棚与青铜包头往复摆锤的轮式攻城锤。
  - [`Assets/Polis/src/sim/battle-v2.mjs`](../../../Assets/Polis/src/sim/battle-v2.mjs)：实况同步海战舰队海浪起伏/起火浓烟/火箭抛物线齐射与落水水花，以及陆地攻城锤冲撞碎屑、深绯红战袍劫掠者阵列与箭塔弩矢反击。
  - [`Assets/Polis/src/ui/v2-toolbar.mjs`](../../../Assets/Polis/src/ui/v2-toolbar.mjs)：选中海军船坞支持一键建造三列桨战舰，点击海面战舰可查看实时船况。

## 2. 实拍视觉复核发现与即时修复
- **发现 1（攻城锤压到卫城坡道）**：北门坐标 `x=0, z=-52` 外侧恰好衔接卫城石阶坡道，原位置导致攻城锤骑上阶梯。已在 `battle-v2.mjs` 增加卫城坡道避让偏移，使攻城锤与劫掠者阵列稳稳落位在北墙平地侧翼正面冲撞墙体。
- **发现 2（劫掠者与雅典市民衣色混淆）**：原 `raider` 复用灰蓝市民衣料，难以一眼分辨敌我。已在 `materials.mjs` 新增 `raiderCloth`（深绯红织布），战场敌我辨识度显著提升。

## 3. 四重门禁验证结果
- **C# 解决方案构建**：`dotnet build Athena.UI.sln -c Debug` → **0 警告 / 0 错误**
- **C# 仿真与战争测试**：`ATHENA_ARCHIVE_ONLY=polis dotnet run --no-build --project Athena.Archive.Tests` → **12/12 PASS**（含 `polis v2 warfare` 完整三列桨海战 + 失守抢滩登陆 + 攻城锤破城与自动结算）
- **Avalonia 无头宿主测试**：`ATHENA_HEADLESS_ONLY=game-mode dotnet run --no-build --project Athena.UI.HeadlessTests` → **PASS**
- **前端 Node 单测**：`node --test Tools/GameMode/web/test/*.test.mjs` → **163/163 PASS**（含 `warfare-v2.test.mjs` 战舰/攻城锤/弹道单测与 44 项意图对齐校验）
- **Playwright 真实 WebGL 视觉验收**：`node Tools/GameMode/web/test/p6-visual-check.mjs` → **0 报错 / 5 艘战舰同屏渲染**，已人工复核两张实拍图：
  - `Tools/GameMode/.local/v2-shots/P6/01_trireme_naval_battle.png`
  - `Tools/GameMode/.local/v2-shots/P6/02_land_siege_battering_ram.png`
