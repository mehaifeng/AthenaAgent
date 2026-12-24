# Phase 2 完成报告：城墙/箭塔/城门/马道重做 & 双层立体寻路与城头多兵 RVO

- **状态**：已完成并全部四层验收通过（2026-12-21）
- **核心交付**：
  1. **C# 城防拓扑与动作系统**：
     - `Services/GameMode/World/PolisWallTopology.cs`：清藤修缮与堵复豁口（`RepairWallPiece`）、城防 Lv.1→3 升级（`UpgradeWallPiece`，箭塔 Lv.2+ 架设扭力弩炮）、城门手动开关（`ToggleWallGate`）、战损与攻城轰塌（`ApplyWallDamage`，触发 `Breached`）。
     - 同步扩展封闭纯游戏意图集至 40 条（新增 `repair-wall` / `upgrade-wall` / `toggle-wall-gate`），C# 与 JS 1:1 严格对齐。
     - `PolisStarterWorld.cs` & `demo-v2.mjs` 配备 3 座精准对接完好城墙段的实体登城石马道（北、西、东）。
  2. **模块化精制城防资产（`Assets/Polis/src/art/fortifications.mjs`）**：
     - 统一 `4.0m` 墙厚、`2.8m` 双人并排净宽栈道、`4.2m` 统一贯通标高。
     - 城墙段（加宽石基、外墙扶壁柱、垛口与斜石盖帽、Lv.2 火把架、Lv.3 盾饰、立体藤蔓垂帘与阶梯状轰塌断垣）。
     - 城门楼（双堡墩 + `3.6m×3.85m` 拱门 + 4.2m 贯通穿行拱廊不穿模 + 青铜铁箍双扇木门 + 吊闸栅栏 + 门前火盆与战旗）。
     - 箭塔（6×6m 完美包覆 90° 转角衔接、4.2m 四向贯通拱口、7m 顶层瞭望战台 + 烽火盆 + 战旗 + Lv.2 扭力弩炮）。
     - 实体登城石马道（宽 `2.4m`、14 级实体石阶与顶层转角衔接桥，零踏空缝隙）。
  3. **双层立体寻路与城头双排避让**：
     - `Assets/Polis/src/nav/pathfinder-3d.mjs`：融合 Layer 0（地面）+ Layer 1（4.2m 城头栈道）+ 实体马道 Off-Mesh 坡道平滑插值（相邻航点高差 ≤ 1.0m，彻底杜绝瞬移），城门关闭仅阻挡 Layer 0 而不影响 Layer 1 城楼通行，墙体豁口动态打通地面并截断城头直连。
     - `Assets/Polis/src/nav/crowd-rvo.mjs`：同层局部避让与 2.8m 城头 `±0.65m` 左右双车道行军，经 `clampToRampart` 严格锁在栈道安全区内。
     - 接入 `world-v2.mjs`（6 名 ≤4 字守军实时在城头双人并排巡防 + 经石马道登城增援）与 `v2-toolbar.mjs`（点击城墙/城门/箭塔一键修缮、升级、开关门）。
- **验收证据**：
  - `dotnet build Athena.UI.sln -c Debug`：0 warnings, 0 errors。
  - `ATHENA_ARCHIVE_ONLY=polis`：9/9 PASS（新增 `TestPolisV2WallTopologyAsync`）。
  - `ATHENA_HEADLESS_ONLY=game-mode`：PASS。
  - `node --test Tools/GameMode/web/test/*.test.mjs`：159/159 PASS（新增 `fortifications-nav.test.mjs`）。
  - Playwright WebGL 实拍审阅（`Tools/GameMode/.local/v2-shots/P2/01..02.png`）：0 console/page errors；实测看图修复了城门楼墩 4.2m 贯通穿行拱廊与卫城石阶防悬空嵌入。
