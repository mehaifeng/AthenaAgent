# Phase 5 完成报告：无辩论政治点数法典、派系与个体正负民意、全自主城内治安/救火与近距名牌

- **状态**：已完成并全量验收通过（2026-12-21）
- **核心交付**：
  1. **无辩论政治点数政策系统（`Services/GameMode/Politics/PolisPolicyCatalog.cs` & `PoliticsEngine.cs`）**：
     - 彻底告别辩论，提供四大领域共 12 项古希腊政策（救济粮、征役令、自由商港、战时重税、重步征召、宵禁巡夜、泛雅典节、工匠法典、解负安民、三列桨专款、平价粮、邻里救火制）。
     - 严格受政治点数、仓库实体资源与政策槽上限（2→6，由广场与议政厅扩展；大图书馆降耗 20%）制约，并即时产生有好有坏的四大派系与活体居民个体正负民意波动。
     - 同步扩展封闭纯游戏意图集至 42 条（新增 `enact-policy` / `repeal-policy`），C# 与 JS 1:1 严格对齐。
  2. **全自主城内治安、暴乱破路、纵火与自动救火引擎（`Services/GameMode/Politics/DomesticOrderEngine.cs`）**：
     - 失火建筑在无人扑救时火势蔓延并最终烧毁为 `Burned` 焦骸（实体仓货一并损毁）；在城居民与守卫 100% 无需主角介入自动提水扑灭保住建筑（邻里救火令翻倍提速）。
     - 城内暴乱真实破坏邻近铺装道路使其变为狼藉道路（`Wrecked = true`），巡逻卫兵全自主介入平息并逮捕领头者押入城邦监牢，刑满跨日自动释放返岗。
  3. **精校近距建筑名牌与防重叠引擎（`Assets/Polis/src/overlay.mjs` & `game.mjs`）**：
     - 建筑名牌仅在悬停/选中或靠近焦点（≤ 22m）时按距离平滑淡入且最多同时展示 3 个；人物名牌严格 ≤ 4 字；`placeLabelsWithoutOverlap` 对屏幕投影名牌做二维防重叠避让。
- **验收证据**：
  - `dotnet build Athena.UI.sln -c Debug`：0 warnings, 0 errors。
  - `ATHENA_ARCHIVE_ONLY=polis`：11/11 PASS（新增 `TestPolisV2PoliciesAndDomesticOrderAsync`）。
  - `ATHENA_HEADLESS_ONLY=game-mode`：PASS。
  - `node --test Tools/GameMode/web/test/*.test.mjs`：161/161 PASS。
