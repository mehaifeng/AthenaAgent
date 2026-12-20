# Phase 4 完成报告：严格物理守恒经济账本、实体仓库、人口雇佣与真实搬料施工

- **状态**：已完成并全量验收通过（2026-12-21）
- **核心交付**：
  1. **严格守恒物理资源账本（`Services/GameMode/Economy/ResourceLedger.cs`）**：
     - 全城物资总恒等式 `Total(r) == Σ Building.LocalStorage[r] + Σ Building.SiteMaterials[r] + Σ Citizen.Carrying(r)`。
     - 实现 `HarvestToBuilding`（受建筑本地容积与自然节点余量双重约束，满仓或采空自动停产）、`TransformInBuilding`（作坊/面包坊先真实扣料再产出）、`LoadOntoCitizen` / `UnloadFromCitizen`（搬运总量零变动）、`ConsumeFromAllOperational`（居民吃粮/竣工耗料）及 `VerifyConservation` 硬断言。
  2. **实体仓储物流、住宅绑定雇佣与现场施工引擎（`Services/GameMode/Economy/LogisticsAndLaborEngine.cs`）**：
     - 人口严格受完好住宅容量制约；全城工人/搬运工/建筑工均严格雇佣自活体居民，无雇员建筑产出严格为 `0`。
     - 搬运工将资源建筑堆积的产出品实体装车运回综合仓库/粮仓；建筑工在工地推进建造与升级，竣工时真实消耗工地备料。
     - 每日按人口物理消耗粮食，饱足且有空房时自然吸引新居民（姓名严格 ≤ 4 字）迁入定居。
     - 全面接入 `PolisWorldSimulation.AdvanceTime` 与 `GameModeViewModel.BuildMapV2Payload`（透传实时 `economy` 摘要、每建筑在岗工人数与市民手持货物状态）。
  3. **20 种 V2 扩展人物动作与 3D 实物搬运渲染**：
     - 在 `poses.mjs`、`asset-manifest.mjs`、`PolisAssetManifest.cs` 与 `animation.test.mjs` 统一新增全部 20 种 V2 骨骼动画（含 `carryTimber` / `carryStone` / `carrySack` / `pushCart` / `demolish` / `chopWood` / `mineStone` / `repairWall` 等，全部通过生物力学关节角有界校验）。
     - 在 `world-v2.mjs` 中为手持物资的居民实时挂载 3D 圆木、石块、粮袋道具，并驱动搬运与工地挥锤施工姿势。
- **验收证据**：
  - `dotnet build Athena.UI.sln -c Debug`：0 warnings, 0 errors。
  - `ATHENA_ARCHIVE_ONLY=polis`：10/10 PASS（新增 `TestPolisV2ConservationEconomyAndLaborAsync` 连续 30 游戏日物理守恒误差严格等于 0）。
  - `ATHENA_HEADLESS_ONLY=game-mode`：PASS。
  - `node --test Tools/GameMode/web/test/*.test.mjs`：161/161 PASS（43 种动作全量生物力学验证通过）。
