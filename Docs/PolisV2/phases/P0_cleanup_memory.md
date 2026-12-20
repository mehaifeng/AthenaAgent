# Phase 0 战报：记忆基建、旧机制彻底清拆与 Save v5 骨架

- **完成时间**：2026-12-21
- **目标**：建立 `Docs/PolisV2/` 持久化项目记忆体系；彻底删除辩论系统、30 秒开场播片、广场辩论台与讲台、旧工作区本地化污染与前端死代码；升级 Save Schema v5，确保旧版/损坏存档明确提示「文件损坏」且仅允许删除；修复 Narrative 模型推理兼容性并确保中文名 ≤4 字基线落地。

## 改动清单
- **新增记忆文档**：`Docs/PolisV2/MEMORY.md`、`ARCHITECTURE.md`、`DECISIONS.md`、`phases/P0_cleanup_memory.md`。
- **物理删除**：`Services/GameMode/PolisDebate.cs`、`Services/GameMode/PolisDebateService.cs`、`Assets/Polis/src/debate.mjs`、`Assets/Polis/src/intro.mjs`、`Tools/GameMode/web/test/debate.test.mjs`。
- **C# 后端与宿主**：
  - `App.axaml.cs`：移除 `IPolisDebateService` 注册与注入。
  - `Services/GameMode/PolisSettings.cs`：Narrative 层改为 `temperature: null`（兼容推理模型），新增 V2 游戏设置字段（`AiAutonomyLevel`/`Difficulty`/`GraphicsQuality`/`DefaultCameraMode`）。
  - `Services/GameMode/PolisSave.cs` & `PolisSaveStore.cs`：升至 `SchemaVersion = 5`，移除 `Debates`/`IntroCompleted`；`ListSlotsAsync` 只读扫描全目录，将所有 `< 5`、未来版本或损坏槽位标为 `IsCorrupted = true`（`CanLoad = false`），支持直接删除。
  - `Services/GameMode/PolisWorldModels.cs`、`PolisWorldSimulation.cs`、`PolisTalk.cs`、`PolisTalkService.cs`、`PolisAiDirector.cs`、`PolisIntents.cs`、`PolisCitizens.cs`：移除辩论/播片逻辑与意图（封闭意图集收束为 29 条，硬拒绝旧辩论/播片意图），卫兵与弓手中文名全部精简至 ≤4 字。
  - `ViewModels/GameMode/GameModeViewModel.cs`、`PolisLocale.cs`、`Views/GameMode/PolisView.axaml`：移除辩论/播片流转与时钟阻塞门控；存档大厅新增红色「文件损坏」徽标与仅删除交互；市民/贤达全库名称严格 ≤4 字。
  - `Assets/Locales/Locale.zh-CN.axaml` & `Locale.en-US.axaml`：清除 334 行旧工作区/辩论覆盖词条，替换为 160 行纯净 Polis V2 词条。
- **Web 3D 前端**：
  - `Assets/Polis/index.html`、`intents.mjs`、`main.mjs`、`game.mjs`、`hud.mjs`、`talk.mjs`、`overlay.mjs`、`art/civic.mjs`：迁移 `bubbleExcerpt` 至 `overlay.mjs`，移除 `#polis-intro`、辩论面板、广场 `AGORA_DAIS` 与 `bema` 讲台，以及 `overlay.mjs` ~380 行死代码。
  - 更新 `Assets/Polis/CLAUDE.md` 指向 `Docs/PolisV2/`。

## 验收结果
| 门禁 | 命令 | 结果 |
|---|---|---|
| 解决方案编译 | `dotnet build Athena.UI.sln -c Debug` | **通过（0 警告 0 错误）** |
| C# 领域单测 | `ATHENA_ARCHIVE_ONLY=polis dotnet run --no-build --project Athena.Archive.Tests` | **7/7 PASS**（含 v4/坏 JSON 损坏提示与删除、推理模型免 temperature、≤4 字姓名硬断言、29 封闭意图） |
| Avalonia 宿主集成 | `ATHENA_HEADLESS_ONLY=game-mode dotnet run --no-build --project Athena.UI.HeadlessTests` | **PASS**（含无 `play-intro`、无 `debate`、大厅旧 v4 损坏拒载与删除） |
| Node 前端单测 | `node --test Tools/GameMode/web/test/*.test.mjs` | **152/152 PASS**（零 `innerHTML`、29 意图 1:1 齐平、广场无讲台/辩论台） |
