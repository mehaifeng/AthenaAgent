# Phase 8 验收战报：六大 LLM 智能中枢深度接入 & 全项目四层终验实拍

## 1. 六大 LLM 智能中枢落地（打破“只用于对话”）
所有中枢均严格走双层供应商模型门控（Fast 并发池 / Narrative 强叙事层，统一 `temperature = null` 兼容推理模型），全量 JSON 严格校验与安全保底回退，全部大白话自然中文呈现：
1. **AI 敌军战术指挥官（[`Services/GameMode/AI/PolisEnemyCommanderService.cs`](../../../Services/GameMode/AI/PolisEnemyCommanderService.cs) · Fast 层）**
   - 实时侦察 `PolisWorldMapV2` 城墙缺口、二级箭塔数量、海军船坞与爱琴海舰队强弱，自主制定 `land | naval | combined` 进攻方案。
   - 严格校验 `targetWallId`（过滤幻觉 ID 纠偏至真实墙段）、按难度（`gentle/standard/siege`）安全钳位兵力，并通过 `ExecuteTacticalPlan` 直接调用 `LandCombatEngine.LaunchLandSiege` 与 `NavalCombatEngine.LaunchPirateFleet` 落地执行。
2. **雅典娜战略顾问（[`Services/GameMode/AI/PolisAdvisorService.cs`](../../../Services/GameMode/AI/PolisAdvisorService.cs) · Narrative 层）**
   - `BuildLiveV2Briefing` 注入真实物理仓储明细、仓容占用与满仓停产预警、实住人口/岗位、未修城墙缺口、未排积水、起火与舰队动态，让玩家随时问计雅典娜都能获得有据可查的大白话建城指引。
3. **政策民意预演与市民陈情（`PolisAdvisorService.BuildPolicyPreviewPrompt` / `ParsePolicyPreview` · Fast 层）**
   - 在颁布政策前结合在城市民名单与阶层立场，预演正面收益、反对阻力与具名市民街头陈情。
4. **动态外交与灾后危机导演（[`Services/GameMode/AI/PolisStoryAndChronicleService.cs`](../../../Services/GameMode/AI/PolisStoryAndChronicleService.cs) · Fast 层）**
   - 紧扣城邦真实洪灾重建、仓容、城墙缺口与海上局势动态生成带双/三选项取舍的邻邦外交或灾后风波事件（零辩论/零工作区词条）。
5. **V2 活体市民心智与个人记忆（`BuildLivingCitizenMindPrompt` / `ParseLivingCitizenMind` · Fast 并发层）**
   - 按 `AiAutonomyLevel`（低/中/高）并发调度真实活体居民，驱动 `work/haul/build/douse_fire/patrol/tavern/pray/protest/gossip` 行为并将简短心声沉淀入 `PolisLivingCitizen.Memories`。
6. **史诗战报快讯与 V2《城邦编年史》（`BuildBattleReportPrompt` / `BuildV2ChroniclePrompt` · Narrative 层）**
   - 陆海战事结算后自动由史官撰写战报并记入城邦大事记；终局/查阅编年史时从大洪水两间幸存民宅起步一路书写至城邦复兴与海陆卫城。

## 2. 全项目终验四重门禁结果（全部一次性通过）
- **门禁 1 · C# 解决方案编译**：`dotnet build Athena.UI.sln -c Debug` → **0 警告 / 0 错误**
- **门禁 2 · C# 核心仿真、守恒、战争与 AI 单测**：`ATHENA_ARCHIVE_ONLY=polis dotnet run --no-build --project Athena.Archive.Tests` → **13/13 PASS**（新增 `polis v2 ai hubs` 全覆盖 6 大中枢）
- **门禁 3 · Avalonia 桌面宿主无头测试**：`ATHENA_HEADLESS_ONLY=game-mode dotnet run --no-build --project Athena.UI.HeadlessTests` → **PASS**（3 模式手风琴传送门、模型门控、设置抽屉、6 槽位损坏存档只删不载、WebView 防穿透）
- **门禁 4 · 前端 Node 几何/寻路/动画/协议单测**：`node --test Tools/GameMode/web/test/*.test.mjs` → **166/166 PASS**（43 套动作骨骼边界、44 项意图 1:1 齐平、0 `innerHTML`/`eval`、地图三视角与小地图坐标精确往返）
- **门禁 5 · 真实 WebGL2 6 幕终验实拍巡检**：`node Tools/GameMode/web/test/v2-visual-audit.mjs` → **0 报错 / 0 控制台异常**，全部 6 张终验截图已逐张人工目视复核：
  - `Tools/GameMode/.local/v2-shots/P8_final/01_flooded_starter.png`（洪灾废墟开局实景）
  - `Tools/GameMode/.local/v2-shots/P8_final/02_city_building_roads.png`（自由建造与石板大道、近距建筑名牌）
  - `Tools/GameMode/.local/v2-shots/P8_final/03_walls_rampart_siege.png`（4m 城墙、开放箭塔拱道、石阶马道、双人并排守兵与北墙攻城锤激战）
  - `Tools/GameMode/.local/v2-shots/P8_final/04_trireme_naval_battle.png`（爱琴海三列桨战舰 vs 海盗黑帆海战与火箭齐射）
  - `Tools/GameMode/.local/v2-shots/P8_final/05_strategic_economy_lens.png`（全岛战略俯瞰 + 经济仓储物流视角 + 交互小地图）
  - `Tools/GameMode/.local/v2-shots/P8_final/06_civic_policy_drawer.png`（城邦政务与法典抽屉、四阶层民意条与 12 项政令）
