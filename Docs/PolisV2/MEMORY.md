# Athena's Polis V2 — 持久项目记忆总控索引（MEMORY）

> **每次上下文压缩或新会话续跑时，第一件事只读本文件即可完整恢复全局进度与工程不变量。**
> 详细协议与常量见 [`ARCHITECTURE.md`](./ARCHITECTURE.md)；设计决策见 [`DECISIONS.md`](./DECISIONS.md)；各阶段战报见 `phases/`。

## 1. 当前状态快照
- **当前分支**：`feat/standalone-polis-game`（严禁触碰仓库既有无关未提交文件：`Tools/AgentBench/*`、`terminal-bench-sample/`）
- **当前阶段**：`P0–P8 全部完成 ✅`（Athena's Polis V2 重构 9 阶段全量交付并通过四重门禁与 6 幕真实 WebGL2 实拍终验）
- **下一里程碑**：可随时按需迭代或合并发布

## 2. 九阶段里程碑总表

| 阶段 | 主题 | 状态 | Commit | 验证记录 | 战报文件 |
|---|---|---|---|---|---|
| **P0** | 记忆基建、清拆辩论/播片/旧污染、Save v5 骨架 | ✅ 完成 | `3c34660` | Build 0/0, C# 7/7, Headless PASS, Node 152/152 | `phases/P0_cleanup_memory.md` |
| **P1** | 洪灾废墟开局、多层次地势与自由建造/铺路引擎 | ✅ 完成 | `f126cab` | Build 0/0, C# 8/8, Headless PASS, Node 156/156, WebGL 3 shots PASS | `phases/P1_flood_freebuild.md` |
| **P2** | 城墙/箭塔/城门/马道重做 & Layer0/1 立体寻路 | ✅ 完成 | `099abb8` | Build 0/0, C# 9/9, Headless PASS, Node 159/159, WebGL 2 shots PASS | `phases/P2_walls_multilayer_nav.md` |
| **P3** | 程序化高清材质 & 22 类建筑 × 6 状态 + 粒子资产 | ✅ 完成 | `eb6c986` | Build 0/0, C# 9/9, Headless PASS, Node 161/161, WebGL 2 shots PASS | `phases/P3_assets_6states.md` |
| **P4** | 严格守恒资源账本、物理仓库、人口雇佣与实体施工 | ✅ 完成 | `d011266` | Build 0/0, C# 10/10 (30d error=0), Headless PASS, Node 161/161 | `phases/P4_economy_labor_logistics.md` |
| **P5** | 无辩论政治点数法典、派系民意、治安内乱与近距名牌 | ✅ 完成 | `f39ad41` | Build 0/0, C# 11/11, Headless PASS, Node 161/161 | `phases/P5_politics_order_labels.md` |
| **P6** | 全自动陆地城防攻城战、三列桨海战与两栖登陆 | ✅ 完成 | `b3cce99` | Build 0/0, C# 12/12, Headless PASS, Node 163/163, WebGL 2 shots PASS | `phases/P6_siege_naval_combat.md` |
| **P7** | 战略地图（经济/资源/政治视角）、小地图与现代 UI/设置 | ✅ 完成 | `17eae1f` | Build 0/0, C# 12/12, Headless PASS, Node 166/166, WebGL 4 shots PASS | `phases/P7_map_lenses_ui_settings.md` |
| **P8** | 六大 LLM 智能中枢深度接入 & 四层验收/实拍打磨 | ✅ 完成 | `a5151a4` | Build 0/0, C# 13/13, Headless PASS, Node 166/166, WebGL 6 final shots PASS | `phases/P8_llm_hub_final_acceptance.md` |
| **P8.1** | 首轮实玩 5 项体验精修（居民衣色/3D选中框/消耗明细/全局生效/资源建筑分级产业动画） | ✅ 完成 | `f635b07` | Build 0/0, C# 13/13, Headless PASS, Node 169/169, WebGL 5+6 shots PASS | `Tools/GameMode/web/test/p8-playtest-check.mjs` |
| **P8.2** | 第二轮实玩 5 项体验精修（每15游戏分连续提速产出+等级倍率/简洁建筑说明/零穿模广场楼梯与工坊动画/实时跟随极简选中环/升级实时扣减顶部资源栏） | ✅ 完成 | *(本轮提交)* | Build 0/0, C# 14/14, Headless PASS, Node 172/172, WebGL 6 shots PASS | `Tools/GameMode/web/test/playtest-fixes.test.mjs` |

## 3. 全局硬不变量（任何阶段都不可破坏！）
1. **完整替代、零兼容残留**：已彻底移除辩论（Debate）、广场讲台（Bema/Dais）、30 秒开场播片（Intro）与旧工作区耦合词条；严禁回流或留死代码。
2. **存档规则（用户确认）**：`Save Schema v5`；所有存档均支持删除；旧版（v1–v4）或损坏存档在大厅明确提示「存档文件已损坏」，**禁止加载，只能删除**。
3. **资源严格守恒（P4 起由单测硬校验）**：`Total(r) == Σ(建筑本地存量) + Σ(在途搬运手持) + Σ(工地已送达备料)`，严禁凭空产生或凭空消失。
4. **人口与劳动力硬绑定**：总人口 ≡ 完好住宅实住居民数；建筑无人到岗产出 = 0；建造/升级需真实搬料与现场工人施工。
5. **人物姓名 ≤ 4 字 & 建筑名称靠近显示**：所有市民/官吏/士兵/水手中文名严格 `1..4` 字且不拼职业前缀；建筑名牌非战略视角仅在靠近/悬停时淡入（最多 3 个且防重叠）。
6. **城墙与多层寻路规格**：城墙厚 `4.0m`、净走道 `2.8m`（轻松两人并排）、全构件统一 `y = 4.2m` 标高、实体登城马道告别瞬移；Layer 0 地面 + Layer 1 城楼 + 坡道 A* 联动城门闸门与墙体豁口（`breached`）。
7. **全城 100% 自主运转**：物流、施工、救火、守卫巡逻与逮捕、陆海城防作战无需主角介入自动运行并结算（绝不死锁）；默认自由策略镜头 + 一键切换执政官化身巡城。
8. **安全与宿主底线**：零 `innerHTML`/`eval`、封闭意图集 C#↔JS 1:1 齐平、双模型门控（Fast + Narrative 均推理模型安全无硬编码 `temperature`）、NativeWebView 防穿透隐藏。

## 4. 验证命令速查
- **构建**：`dotnet build Athena.UI.sln -c Debug`
- **C# 仿真/守恒/AI 单测**：`ATHENA_ARCHIVE_ONLY=polis dotnet run --project Athena.Archive.Tests`
- **Avalonia 宿主无头测试**：`ATHENA_HEADLESS_ONLY=game-mode dotnet run --project Athena.UI.HeadlessTests`
- **前端 Node 几何/寻路/协议单测**：`node --test Tools/GameMode/web/test/*.test.mjs`
- **Playwright WebGL 实拍巡检**：`node Tools/GameMode/web/test/v2-visual-audit.mjs`（终验 6 幕截图归档于 `Tools/GameMode/.local/v2-shots/P8_final/`，各阶段截图归档于 `P1/`–`P7/`）
