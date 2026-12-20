# Athena's Polis V2 — 架构与接口单一真相契约（ARCHITECTURE）

> 本文件锁定跨 C# 后端与 Three.js 前端的所有核心常量、枚举、坐标标高、协议与存档 Schema。任何阶段改动协议或常量时必须同步更新本文件。

---

## 1. 世界坐标系与工程常数（C# 与 JS 严格一致）

| 常数名 | 数值 | 说明 |
|---|---|---|
| `WORLD_MIN_X / WORLD_MAX_X` | `-120.0` / `+120.0` m | 东西向总宽 `240 m` |
| `WORLD_LAND_MIN_Z / SHORE_BASE_Z` | `-110.0` / `+52.0` m | 北至山麓林带，南至不规则海湾岸线（局部波动 `±6 m`） |
| `WORLD_SEA_MAX_Z` | `+130.0` m | 南部深海海域（宽 `240 m × 深 ~78 m`，供海战舰队机动） |
| `BUILD_SNAP_M` | `1.0` m | 自由建造最小对齐步进，支持 `0°/90°/180°/270°` 旋转 |
| `MIN_BUILDING_CLEARANCE_M` | `1.5` m | 非城墙建筑外轮廓最小防火/通行净空 |
| `DOOR_CLEARANCE_M` | `2.5` m | 建筑正门前强制无遮挡出入口深度 |
| `ACROPOLIS_ELEVATION_Y` | `+3.2` m | 北部卫城高地顶面标高（南侧带宽 `5.0 m` 连续坡道） |
| `SEA_SURFACE_Y` | `-0.7` m | 海面基准标高 |
| `WALL_THICKNESS_M` | `4.0` m | 重做城墙总厚度 |
| `WALL_WALKWAY_WIDTH_M` | `2.8` m | 城墙栈道净宽（满足双排重甲士兵轻松并排与错身） |
| `RAMPART_ELEVATION_Y` | `+4.2` m | 直墙段、转角墩、箭塔贯通台、城门楼桥面统一栈道标高 |
| `GATE_ARCH_CLEAR_H / W` | `3.6 m` / `4.2 m` | 城门底层拱洞净空（包铜橡木双门 + 可升降铁闸） |
| `NAV_CELL_M` | `0.5` m | Layer 0 地面与 Layer 1 城楼 A* 统一寻路栅格精度 |
| `MAX_CITIZEN_NAME_CHARS` | `4`（中文） | 所有人物显示名长度硬上限，严禁拼接职业前缀 |

---

## 2. 建筑五大分类与 22 种 Slug 规范

| 分类 (`PolisBuildingCategory`) | Slugs |
|---|---|
| `Housing`（住宅，2） | `cottage`, `villa` |
| `Resource`（资源与仓储，10） | `farm`, `orchard`, `fishery`, `lumberCamp`, `quarry`, `ironMine`, `workshop`, `bakery`, `granary`, `warehouse` |
| `Military`（军事与城防，6 + 4 城防构件） | `barracks`, `archeryRange`, `armory`, `shipyard`, `guardPost`, `prison`；城防构件：`wallSegment`, `wallGate`, `watchTower`, `wallStair` |
| `Entertainment`（娱乐民生，4） | `tavern`, `theater`, `bathhouse`, `gymnasium` |
| `Landmark`（地标政务，6） | `agora`, `acropolisTemple`, `councilHall`, `tradePort`, `lighthouse`, `library` |

### 建筑视觉状态（全建筑统一支持 6 态）
- `Ruin`（初始/灾后废墟，可派工拆除回收残料或重建）
- `Construction`（新建施工中 0–100%，含备料堆与脚手架）
- `Standing`（完好，按 `Level = 1 | 2 | 3` 呈现三代形态演变）
- `Upgrading`（扩建升级中 0–100%，原建筑外包扩建脚手架与吊具）
- `Damaged`（战损/灾害破损，屋顶缺瓦、裂墙、效率折半）
- `Burned`（火焚焦墟，被纵火/劫掠烧毁，焦黑残墙 + 灰烬 + 黑烟余烬，须清理重建）

### 城墙构件 4 状态
- `Overgrown`（开局藤蔓密布，防御力降，需清藤修复）
- `Intact`（完好，Lv.1–Lv.3，Layer 1 贯通）
- `Damaged`（受攻城损伤，裂痕缺垛）
- `Breached`（耐久归零坍塌豁口：**Layer 0 地面打通可通行，Layer 1 栈道断开**）

---

## 3. 六大实体资源与政治指标

- **物理守恒资源 (`PolisResourceType`)**：`Food`（粮食）、`Timber`（木材）、`Stone`（石料）、`Metal`（铜铁金属）、`Crafts`（工艺品）、`Silver`（银币）。
  - 所有库存严格记录在建筑 `LocalInventory`、搬运工 `CarriedCargo` 与工地 `DeliveredMaterials` 中。
- **治理指标**：`PoliticalPower`（政治点数，用于推行与维持政策法典）、`Approval`（全城综合民意 0–100，由全体活体居民个体满意度聚合）。

---

## 4. Save Schema v5 与损坏处理规则
- `PolisSaveFormat.CurrentSchemaVersion = 5`。
- 目录结构沿用 `AthenaData/Game/saves/<slotId>/world.json` + `meta.json`（最多 `6` 槽，原子写入 + `.bak`）。
- **旧版/损坏规则（用户明示）**：
  - 凡 `schemaVersion < 5`、`schemaVersion > 5` 或 JSON 解析失败/缺失关键结构的槽位，在 `ListSlotsAsync` 中返回 `PolisSaveSlotMeta { IsCorrupted = true }`；
  - `LoadSlotAsync` 拒绝加载任何 `schemaVersion != 5` 的存档并明确报损坏错误；
  - 存档大厅卡片展示红色损坏状态与「存档文件已损坏」提示，禁用「进入城邦」按钮，**仅保留「删除」按钮**。

---

## 5. C# ↔ JS 封闭协议演进记录
- **P0 基准（29 个纯净意图，已移除 3 个辩论意图 + 1 个开场播片意图）**：
  - `ready`, `failed`, `save-player`, `open-settings`, `save-settings`, `open-app-providers`, `open-saves`, `open-portal`, `set-time-scale`, `onboarding-advance`, `chat`, `athena-chat`, `ambient-chat`, `chorus`, `knock`, `call-out`, `meet-resident`, `clear-ruin`, `build-plot`, `upgrade-plot`, `repair-plot`, `enact-decree`, `trade-ship`, `interact-prop`, `resolve-event`, `resolve-conflict`, `rally-defense`, `enter-endless`, `request-chronicle`。
- **P1–P8 将陆续演进替换为 V2 自由建造/道路/城防/政策/战略视角/顾问意图**（每次变更均在此表更新，并与 `PolisIntents.cs`、`intents.mjs`、`page.test.mjs` 保持 1:1 严格对齐）。
