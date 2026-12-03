# AthenaAgent Computer Use 原型

主对话使用 `run_computer_task` 执行当前桌面或内置网页任务。桌面默认允许跨应用操作。GNOME Wayland 通过桌面门户获取共享显示器和输入权限，macOS、Windows 与 X11 使用随包的 Cua Driver，内置浏览器通过 CDP。

## Cua Driver 与 .NET 接入

Cua Driver 是 trycua/cua 的原生桌面操作驱动。它封装各平台的窗口枚举、截图、无障碍树和输入能力。上游提供 Python、TypeScript 和 MCP 等使用方式，也发布可直接集成的 C ABI。原型固定使用 **0.58.1**，以发布版的 `cua_driver_abi.h` 为接口依据。不同操作系统、窗口系统和目标应用的输入与叠层能力见上游平台说明。[0.58.1 发布页](https://github.com/trycua/cua/releases/tag/cua-driver-rs-v0.58.1) · [固定版本 C ABI](https://github.com/trycua/cua/blob/cua-driver-rs-v0.58.1/libs/cua-driver/rust/include/cua_driver_abi.h) · [平台支持](https://cua.ai/docs/cua-driver/concepts/platform-support)

Athena 以 C ABI 调用固定版本的 Cua Driver。构建时校验发行 wheel 的 SHA-256，提取目标架构的动态库与许可证，复制到构建和发布目录。macOS、Windows 与 X11 使用主显示器画面及前台输入。用户明确选择单个窗口后，每一轮观察与输入才绑定到对应进程和窗口。[驱动接入](../Services/ComputerUse/NativeDesktopSession.cs) · [构建脚本](../Scripts/stage-cua-driver.py)

## 原型设计

```mermaid
flowchart LR
    Chat["主对话"] --> Tool["run_computer_task"]
    Tool --> Loop["Athena 观察、决策、执行、复查"]
    Loop --> Desktop["GNOME 共享显示器 / Cua Driver 桌面或指定窗口"]
    Loop --> Browser["CEF 原生子窗口与私有 CDP"]
    Desktop --> NativePreview["桌面操作预览"]
    Browser --> TaskPreview["右栏原生浏览器视图"]
    Loop -->|结果或取消| Chat
```

- **模型与执行**。在「应用设置 → 内置浏览器 → 网页任务」或「供应商与模型 → 业务模型分工」选择和测试 Computer Use 视觉模型。两处编辑同一角色，桌面和网页共用。能力未知时用合成图验证模型能读图并返回动作。
- **网页多轮规划、跨供应商推理协商与批量动作（`BrowserUsePlanner`）**。网页任务使用独立的多轮规划器，保留会话内增量历史并采用 grow-only 成批图片清理（累积 6 帧截图后一次性清理最旧 4 帧，保留前缀稳定以命中 Prompt Cache）。协议优先使用原生 Function Calling（`browser_act` / `browser_handoff` / `browser_finish`），单轮可下发 **1–8 个顺序动作**，涵盖 `navigate`、`click`、`type_text`（支持 `clear` / `press_enter`）、`press_key`（含 `Ctrl+A` 等组合键）、`select_option`、`hover`、`scroll`、`wait`（支持延时或 CSS 选择器/文本条件轮询）、`extract`（结构化抽取 `table` / `list` / `links` / `text`）与 `tab`（任务内多标签页 `new` / `switch` / `close` / `back` / `forward`，上限 4 个）。**跨供应商推理强度自动协商**：不同供应商对同一模型支持的 `reasoning.effort` 枚举差异极大（如腾讯云 TokenHub 对 Responses 返回 HTTP 200 空 `status="incomplete"` 或 Chat Completions 返回 HTTP 400 `internal MaaS component`）；规划器按 `ModelRoleProbeService.BuildEffortFallbackChain` 自动阶梯降级并在探测缓存记录生效档位，同时对 HTTP 200 `status="failed"` 与协议拒绝（`FunctionCalling → JsonSchema → PlainJson`）做无感降级、保留官方 DeepSeek Responses 的 `MaxOutputTokens` 重试契约，并为每次模型请求施加 30–120s 上界。主对话侧通过 `RepeatedToolFailureGuard` 按「同工具 + 规范化同错误」3 连击熔断，防止上游参数故障诱发主模型死循环。
- **活 DOM 语义感知、交互真伪判定与拦截弹窗识别（`BrowserPage.js` v3）**。隔离世界脚本扫描开放 Shadow DOM 与同源 iframe（涵盖可见控件、`collectVisibleText`、`extract` 与 `checkCondition`），输出最多 160 个带语义状态（`value` / `selected` / `checked` / `expanded`）的 `[eN]` 交互控件及最多 6000 字结构化可见文本。严格区分真交互控件与静态图片：过滤装饰性 `<img>`/`<svg>`/`<canvas>`/`<video>` 及大型图文宣传卡，修正父级 `cursor:pointer` 继承陷阱（同时保留 `<a>` 与带独立 CTA 表面样式的 SPA 搜索按钮与带 `aria-label` 的关闭图标），并以视口内可见节点计数取代早期全局 DOM 截断。每次点击/滚动前后采集 `athenaPage.fingerprint()` 与 `athenaPage.inspectPoint(x, y)`，准确回报 DOM 控件数变化、弹窗开关、输入值/焦点变更，或在无效果点击图片时直接提示 `NO EFFECT / NON-INTERACTIVE` 并给出最近合法 `[eN]` 控件。内置 `detectBlockingGate()` 精确识别覆盖视口的登录/扫码/短信/滑块/人机验证遮罩及其是否含关闭按钮；配套 `BrowserStagnationGuard` 跟踪同目标无效果点击、跨 `extract`/`wait` 停滞的相同页面指纹与持续拦截弹窗（持续 3 轮未解除自动升格为 `AgentHandoff`）。`BrowserComputerUseSession` 还对 >1280px Retina 截图做 SkiaSharp 缩放与 JPEG 压缩（>180KB，q=84），并将步骤级 CDP 超时（如 `Page.navigate` 20s 超时）优雅转为可恢复的步骤失败而非中止整个任务。
- **极简极客多状态虚拟光标与贴合浮层**。`ComputerUseCursor` 与 `ComputerUseCursorDrawing` 采用极简极客低对比度单色美学（哑光黑曜石 `#181B20` + 磨砂银边 `#EAF0F6` + 低饱和冷钢蓝 `#86A0B2` 交互点缀 + 柔暖石色 `#B89B72` 暂停态），支持 9 种状态（`Observing` 四角取景框、`Thinking` 单发丝轨道脉冲、`Moving` 平滑滑行、`Clicking` 单层精确扩散环、`Typing` 终端竖线光标、`Scrolling` 极简方向微标、`Waiting` 细轨弧、`Extracting` 建筑折角框选与 `Paused` 暖石双竖暂停标），顶部采用瑞士网格 `athena | <状态>` 胶囊。`BrowserCursorOverlay` 以贴合 `BrowserSurface` 区域的点击穿透透明浮层绘制 60 FPS 动画与四角折角 DOM 高亮框，面板缩放时同步更新区域、不闪灭、不污染页面 DOM 与 CDP 截图。
- **网页文字输入**。`type_text` 先点中可编辑控件（支持 `clear: true` 先清空受控输入），再通过 Chrome DevTools 以快速可信逐字事件（22ms 间隔、450ms 预算上限）发送按下与释放事件，既能触发 12306/航司站点的自动补全候选，又避免长文本输入卡顿。由多个 Unicode 码点组合成的字符及控制字符按原样插入。[Chrome DevTools Input](https://github.com/ChromeDevTools/devtools-protocol/blob/master/pdl/domains/Input.pdl)
- **网页横向滚动**。每轮截图覆盖当前视口。整页存在横向溢出时，观察会提供还可以滚动的方向。模型用 `scroll` 的 `left` 或 `right` 横向滚动，可指定截图中表格或轮播内的坐标。每次横移取滚动区域可见宽度的约 80%，下一次截图保留一段重叠，便于连续阅读和定位。滚动后按新截图上的坐标操作。
- **内置 CEF 原生浏览器与右栏**。发布包包含固定版本的 CEF Minimal（`158.0.6+g23f1736+chromium-158.0.8127.89`）与极薄自研原生 C ABI 桥接层（[athena_cef_abi.h](../Native/CefBridge/athena_cef_abi.h)）及轻量原生子进程（`athena_cef_helper`）。主窗口通过 Avalonia `NativeControlHost`（[CefBrowserHostControl.cs](../Controls/CefBrowserHostControl.cs)）以 `CEF_RUNTIME_STYLE_ALLOY` 真原生子视图嵌入网页（macOS `NSView`、Windows `HWND`、Linux X11 `XID`），支持原生高刷滚动、触控板惯性回弹、指针样式与输入法；macOS 下 4 个 Helper `.app` 均配置 `LSUIElement=true` 与 `LSBackgroundOnly=true`，Dock 仅保留唯一 Athena 图标。CDP 通过 CEF 纯内存通道 `send_dev_tools_message` 执行，不开启 TCP 调试端口。「浏览」和「任务」有各自的页签，共用 Athena 的持久 Cookie 和站点存储，并保留页签排序、静音与批量关闭领域能力。人工输入提示条与登录/权限/JS 对话框置于画布上方独立非重叠行以避免原生子窗口 Airspace 遮挡；任务运行期间通过点击穿透透明浮窗（[DesktopCursorDisplay.cs](../Controls/DesktopCursorDisplay.cs) 中的 `BrowserCursorOverlay`）在网页区域上方绘制 Athena 光标，不会污染 `Page.captureScreenshot` 观察截图。无头测试环境下自动以 `SetAsWindowless` 运行同一真 Chromium 158 回归。关闭或收起右栏会停放原生子视图并保持后台任务继续运行。
- **目标选择**。仅传 `instruction` 即可操作当前桌面。显式传 `target="desktop"` 始终控制整块显示器。若用户在预览中限定了窗口，省略目标时遵循该选择。`startingUrl` 启动 HTTP(S) 网页任务，`target="browser"` 可沿用右栏当前页面。[工具入口](../Services/Functions/ComputerUseFunctions.cs)
- **结果、有界暂停横幅与防卡死保障**。任务通过主对话工具调用进入原有审批流程。网页任务开始时读取时限和重试次数，最长运行时间可设为 1–60 分钟，默认 3 分钟。用户直接滚动、点击、输入或切换任务标签时，任务继续运行，右栏短暂提醒用户操作可能影响结果。用户点「接管」或由 Agent 调用 `browser_handoff` 交回控制权时，原生浏览器上方非重叠行（Row 2）持续展示带柔暖石色圆点的 **暂停横幅（`BrowserPauseBanner`）**，完整说明需要用户完成的操作（登录/滑块验证/支付确认）并提供直接的 **「继续」** 与 **「停止」** 按钮（状态栏亦新增常驻「停止」按钮）。**严禁无限悬挂**：`BrowserTaskControl` 对 `AgentHandoff` 施默认 3 分钟闲置超时、对人工接管施 5 分钟闲置超时（用户点击/滚动/键盘交互会刷新闲置计时），并设硬性墙钟上限 `max(2 × activeLimit, activeLimit + 5 min)`；`CefNativeBridge.SendDevToolsAsync` 对单条 CDP 命令设 20 秒超时。macOS 窗口化关页方面，`PlatformCloseNativeView` 通过弱引用在下一主队列 `@autoreleasepool` 周期执行 `[child removeFromSuperview]`，令 CEF 158 Alloy 的 `CefBrowserHostView -dealloc` 立刻触发 `WindowDestroyed()` → `OnBeforeClose`（实测 12ms，彻底消除旧版 5 秒关页超时）。
- **多模型持续评测流水线（`Tools/BrowserUseBench`）**。独立的真 CEF 158 多模型评测驱动（`Tools/BrowserUseBench/`，不随主程序分发），内建 8 个高难本地仿真场景（`S1_ImageTrap` 宣传图与 `cursor:pointer` 继承陷阱、`S2_PinyinAutocompleteAsync` 12306 风格拼音候选与异步表、`S3_SpaFlightsModalResize` SPA 弹窗与任务中实时缩放、`S4_HandoffBoundedTimeout` 登录与滑块验证有界交接、`S5_MultiTabCompare` 多标签页跨页比价、`S6_EffortIncompatStress` 错误 `reasoning.effort` 强注入自愈、`S7_DeadImageLoopGuard` 死胡同静态图防死循环、`S8_ShadowIframeStickyTable` Shadow DOM 宽表与同源 iframe）及 4 个真实公网验收场景（`L1_Live_IANA`、`L2_Live_12306`、`L3_Live_CtripTrain`、`L4_Live_CtripFlight`），输出 JSON/Markdown 评分卡。
- **网站权限**。自动执行期间出现的新权限请求立即收到拒绝结果，右栏提示用户可在接管后重试。已有站点授权仍由浏览器的权限检查处理。手动浏览或暂停时，新请求由用户确认。登录、文件选择和需要回答的网页对话继续交给用户。

## 使用与复现

### 桌面操作

GNOME Wayland 使用系统的 RemoteDesktop 和 ScreenCast 门户，在同一会话取得键鼠与显示器流。PipeWire、GStreamer 的 pipewire、videoconvert、videoscale、videorate、jpegenc 和 appsink 组件需可用。在源代码环境运行单窗口表单演示可执行以下命令。

```bash
bash Scripts/run-computer-use-demo.sh
```

演示在独立进程的表单中输入中文并点击确认，通过目标进程回报校验结果。日志记录 `Computer Use demo verified: true` 表示表单确认成功。[演示脚本](../Scripts/run-computer-use-demo.sh)

正常启动或执行 `dotnet run --project Athena.UI.csproj` 后，直接在主对话下达跨应用任务。在「桌面操作」可以预览并停止输入。系统拒绝共享、停止共享、工具取消和任务结束都会关闭桌面会话。[GNOME 接入](../Services/ComputerUse/PortalDesktopSession.cs) · [XDG RemoteDesktop](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.RemoteDesktop.html)

当前桌面任务在系统前台应用上显示带「Athena」标签的青色箭头。桌面预览和网页任务共用箭头、移动动画、点击波纹和输入提示的绘制逻辑。独立光标窗口允许点击穿透，键盘焦点仍在被操作的应用。Athena 取桌面观察帧时临时隐藏该窗口，任务完成、取消或失败后关闭它。桌面任务的实际键鼠操作由系统前台会话接收。[光标绘制](../Controls/ComputerUseCursorDrawing.cs) · [桌面显示](../Controls/DesktopCursorDisplay.cs)

GNOME 的 RemoteDesktop v2 支持记住选择。首次共享显示器时保留系统对话框中的记住选项，之后 Athena 在每个新任务开始时向系统恢复此前批准的显示器和键鼠权限。任务之间屏幕共享处于关闭状态。恢复凭据按用户保存在本机状态目录，每次使用后保存系统返回的新凭据。用户撤销授权、显示器无法恢复或使用旧版门户时，系统会再次询问。[门户会话持久化](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.RemoteDesktop.html#session-persistence)

在 Wayland 桌面会话中，`type_text` 若带有屏幕坐标会先点击目标输入框并等待焦点稳定，随后通过 `org.freedesktop.portal.Clipboard` 写入 UTF-8 剪贴板并发送 `Ctrl+V` 粘贴（支持暂存并恢复原有纯文本剪贴板），绕过 IBus/Rime 等输入法组合并兼容原生 Wayland 与 XWayland 应用；若没有控件读取剪贴板，会明确回报给规划器。不支持剪贴板门户的旧环境继续使用门户键位事件。快捷键和切换窗口均通过门户发送。[剪贴板粘贴实现](../Services/ComputerUse/PortalClipboard.cs) · [GNOME 接入](../Services/ComputerUse/PortalDesktopSession.cs)

### 内置浏览器与网页任务

正式包自带浏览器运行时。普通浏览可点击聊天链接或打开右栏地球入口；首次打开面板时即自动选中一个空白新标签页（若已配置起始页则直接加载该主页，支持不显式输入 `https://` 直接输入域名或本地地址）。右侧浏览器采用统一横向并列标签栏（普通浏览与网页任务页签以专属图标区分），支持拖拽排序、右键菜单（单独关闭 / 关闭其他 / 关闭右侧 / 关闭全部 / 静音与取消静音 / 在外部浏览器打开 / 复制 URL）、窄宽溢出时右缘 `OpacityMask` 渐变虚化与滚轮/触控板横向滑动；标签栏右侧常驻「进入/退出完整视图」与关闭按钮，也支持在分屏下将右分割栏越过 540px 主对话最小宽度继续拖动 ≥ 200 DIP 触发完整视图。完整视图占据「中间 + 右侧」两列并保留左侧会话列表栏，顶部最左侧固定不可关闭的「主对话」标签与 `>` 分屏恢复按钮（点击「主对话」标签暂停 CEF 预览并将主对话扩展至全宽，点击任意网页标签或 `+` 切回全宽浏览器，点击 `>` 或退出按钮恢复分屏；当最后一个网页标签页被关闭时，分屏下自动关闭浏览器面板切回工作台/日志，完整视图下自动退出完整视图并恢复分屏）。模型角色中的图标可测试连接与能力，绿色数字是完整测试耗时。起始页、下载目录与资料清理由「应用设置 → 内置浏览器」管理。浏览资料保存在操作系统的 AthenaAgent 用户数据目录下，持久 Cookie 的过期与注销遵循网站规则。下面这条指令可用于验证跨站导航。

> 用 Computer Use 从 https://example.org/ 开始。点击地址栏，输入 https://www.iana.org/help/example-domains 并回车。打开后读取网页标题，在对话里告诉我。

网页任务页签带专属图标徽章并显示实际打开的网址与网页。要结束正在运行的任务，点击聊天输入框右侧的「停止」。

准备脚本（[stage-browser-runtime.py](../Scripts/stage-browser-runtime.py)）按目标 RID 读取 [BrowserRuntime.json](../Services/ComputerUse/BrowserRuntime.json) 中锁定的 CEF Minimal 版本与哈希，完成下载校验、零 CMake 原生编译（macOS `xcrun clang++`、Linux `clang++`/`g++`、Windows MSVC `cl.exe`）与精简打包，输出至 `<output>/BrowserRuntime/`。macOS 发布包在 `release.sh` 组装 `Athena.app` 时将 `Chromium Embedded Framework.framework` 与 4 个 `Athena Helper*.app` 规范放入 `Contents/Frameworks/` 并由内而外执行 ad-hoc 签名。浏览资料保存在操作系统的独立用户数据目录下，版本升级替换运行时后仍沿用原资料。

`dotnet build -c Release` 会自动准备对应平台的 CEF 运行时与桥接库；准备失败会使 Release 构建报错。源码调试使用 `dotnet run --project Athena.UI.csproj` 或手动执行准备脚本：

```bash
python3 Scripts/stage-browser-runtime.py osx-arm64 bin/Debug/net10.0
```

> 历史注记：早期版本曾采用 Electron 离屏渲染及 macOS IOSurface / Linux DMA-BUF 共享纹理原型，现已全量移除并由原生 CEF Windowed 架构取代。

### 回归测试

从仓库根目录构建 Release，再让浏览器专项测试使用该构建携带的 CEF 运行时：

```bash
dotnet build -c Release
ATHENA_HEADLESS_ONLY=computer-use ATHENA_BROWSER_SMOKE=1 \
  ATHENA_BROWSER_RUNTIME_DIRECTORY="$PWD/bin/Release/net10.0/BrowserRuntime" \
  bash Scripts/run-headless-tests.sh /tmp/athena-computer-use.png
bash Scripts/run-headless-tests.sh /tmp/athena-main-window.png
```

## 验证记录

本轮提交前验证环境为 Fedora Linux 45 x64、.NET SDK 10.0.113、Chrome 156.0.8078.79。Cua Driver 桌面演示记录使用 0.58.1。同一测试环境的 X11 虚拟桌面叠层试验与原型的应用内预览分别验收。

| 项目 | 实测结果 |
| --- | --- |
| GNOME Wayland 跨应用与授权恢复，2026-11-27 | Fedora 45、内屏 3072 × 1920、150% 缩放。主工具 `run_computer_task` 只接收任务说明，MiniMax-M3.1-Flash 点击 GNOME 计算器等号读得 845，再点击文本编辑器，在第二行输入 `GNOME result = 845` 并用 Ctrl+S 保存。独立读取文件确认标题与结果行均正确。关闭共享后新建连接，654 毫秒重新取得 1440 × 900 的授权显示器帧，系统直接复用首次选择。 |
| GNOME 桌面虚拟光标，2026-11-27 | 在本机 GNOME Wayland、150% 缩放和原生 GTK 文本窗口上，通过独立显示器画面验证了 Athena 箭头、点击波纹与输入标签。窗口收到实际点击和指定文字，并持续持有焦点。两张供规划器使用的观察图和任务结束后的桌面局部均无光标或标签。 |
| 桌面光标清理，2026-11-27 | 在只有一块显示器、未指定主屏的隔离 X11 会话中，分别停止任务和触发规划错误。两次都先观察到光标窗口出现，任务返回后确认光标窗口已消失。 |
| GNOME 指针实际落点，2026-11-27 | 对共享屏幕右部和右下部的两个位置做只移动指针的实测。在 1440 × 900 的观察图上，请求 (1010, 258) 和 (1260, 675)，独立读回 (1009.69, 257.70) 和 (1260, 675)。整条输入链路的两个落点误差均小于一个观察图像素。 |
| 桌面坐标定位，2026-11-27 | 在同一张 1440 × 900 的隔离桌面截图上，让 MiniMax-M3.1-Flash 分别定位 GNOME 计算器的数字 7 和等号，以及 GNOME 文本编辑器的主菜单和正文。每个目标独立请求两次，8 个坐标均在预先确定的控件边界内。34 × 35 像素的主菜单按钮两次落点距中心约 3–4 像素。此项只衡量指定控件的静态定位。 |
| Cua Driver 桌面表单，2026-11-25 | 驱动找到独立表单，录入中文并点击确认。目标窗口回报内容与预期一致。 |
| 系统级光标叠层，2026-11-25 | 隔离 X11 桌面截图捕捉到上游 Cua Driver 光标。GNOME Wayland 的系统级叠层未验收。当时的 Athena 只在应用内预览绘制光标。 |
| 窗口缩窄与多页任务，早期浏览器原型 | 英文 Wikipedia 的测试将实际视口从 1176 × 786 缩到 546 × 601，页面重排后仍完成了站内搜索并核对 Ada Lovelace 条目。另一次长任务依次访问 Ada Lovelace、Charles Babbage、Difference engine 与 Analytical engine，约 100 秒；早期尝试也有中途结束的记录。 |
| 12306 未登录查询，早期浏览器原型 | 测试脚本查询 2026-11-25 广州至苏州，核对了登录入口、日期和查询请求。当时页面显示 0 条直达结果。采集后约 186 毫秒退出该次测试的浏览器会话，并核查临时配置已删除。 |
| 官方 DeepSeek Flash 与真实网页 | 从 Example Domain 页面开始，执行地址栏导航，浏览器确实到达 IANA。工具返回成功，主模型接着回复了目的页标题 “Example Domains”。[IANA 测试目的页](https://www.iana.org/help/example-domains) |
| 早期原型的浏览器回归 | 验证聊天链接路由、网页链接和前进后退、拒绝非网页导航。窗口宽高变化后，「浏览」和「任务」两页都填满页面区域。任务视口从 468 × 685 调整为 358 × 925，旧坐标被作废，模型的新截图包含下方提交按钮。关掉右栏后真实 Chrome 仍提交了表单，下一次主模型请求带有匹配的工具结果。点击聊天停止按钮能取消正在等待的网页决策，主对话留下配对的中断结果。 |
| 网页动作解析，2026-11-26 | 专项测试注入了输出截断、空正文及非数字 `element`，三次均在同一观察上各重试一次并恢复，拆成多个文本片段的动作也能读取。另用真实 Chrome 和官方 `deepseek-flash` 在 358 × 925 和 468 × 685 两种视口填表和提交，两轮都读回了与服务端一致的回执。在 12306 公开查询页只读识别控件时，模型有一次返回不完整的动作，重试后识别成功。 |
| 网页自动补全，2026-11-26 | 旧的文本插入在 12306 输入「苏州」时未生成候选或站点码。改用逐字键盘事件后，出现「苏州北」「苏州」「苏州南」等候选。官方 `deepseek-flash` 在 468 × 850 视口选中「苏州」并转移焦点，页面仍保留站点码 `SZH`。本地 Chrome 回归覆盖逐字事件、候选选择、失焦保留和表单提交。 |
| 随包运行时和共享资料，2026-11-26 | Linux x64 从发布包提取 Electron 45.5.0，并在仅有回环网络、系统 Chrome 不可见的环境验收本地站点。浏览与任务共享同一登录，Cookie、站点存储和历史跨运行时重启及安装位置变更保留。验证上传、下载、对话框、权限与接管后重新观察。官方 DeepSeek 在 12306 完成真实视觉测试和选站，失焦后保留 `SZH`。 |
| 提交前复验，2026-11-26 | 浏览器专项测试与完整 Avalonia 无头测试通过。构建为 0 警告、0 错误。 |
| 网页原生弹层，2026-11-26 | 在真实 MDN 中文首页点击搜索并输入 `Array.prototype.map()`。搜索候选正常出现，Avalonia 预览截图在输入点显示 Athena 光标。随包运行时回归覆盖弹层上的光标合成，以及开放 Shadow DOM 内的输入焦点。 |
| 动作字段与任务页恢复，2026-11-26 | 模拟供应商验证了未使用字段的类型错误、字符串坐标和布尔值，以及非法控件编号和不完整坐标的拒绝。随包 Electron 45.5.0 的实际视口被强制改动后，「任务」页在原页签显示新帧，任务重新观察并完成提交。换模型后的同一会话第二次任务将截图发给了新模型。另用官方 `deepseek-flash` 在 358 × 850 的本地测试页填写并提交中文，页面回显和工具结果均已验证。 |
| 网页任务设置 | 在设置界面修改视觉模型、运行时限和重试次数后重载配置，验证了两处共用的模型角色与保存值。随包 Electron 专项验证了同一观察重试两次、接管暂停计时，以及继续后到时返回明确的超时结果。 |
| 右栏清晰度和帧率，2026-11-26 | Fedora 桌面在 2× 下对同一 466 × 509 CSS 像素动画页采样实际窗口。旧版约 7.4–7.8 FPS。修改后首次短测约 23.6 FPS，两次 5 秒复测均为约 59.5 FPS。原始帧从 466 × 509 提高到 932 × 1018。随包 Electron 专项核对了物理像素位置、人工及模型点击、网页弹层上的光标、缩放后重新观察，以及收起面板继续执行并回传结果。 |
| 浏览器代理架构重构，2026-11-29 | macOS arm64、.NET 10、CEF 158.0.6 / Chromium 158.0.8127.89。`ATHENA_HEADLESS_ONLY=computer-use ATHENA_BROWSER_SMOKE=1` 全项通过：macOS 窗口化关页经 ObjC 运行时诊断改为弱引用异步 `removeFromSuperview` 触发 `CefBrowserHostView -dealloc`（真窗口关页实测 **12 ms**，彻底消除 5 秒超时）；`BrowserPage.js` v3 严格过滤装饰图片与继承 `cursor:pointer` 陷阱、穿透 Shadow DOM 与同源 iframe、内置 `fingerprint()`/`inspectPoint()`/`detectBlockingGate()`；`BrowserUsePlanner` 自动协商不兼容 `reasoning.effort`（含 HTTP 200 空 `incomplete` 与 Chat 400）并缓存；`BrowserTaskControl` 有界暂停超时 + 非重叠 `BrowserPauseBanner`；极简极客 9 态低对比度矢量光标；`Tools/BrowserUseBench` 多模型实测（严格使用 TencentTokenHub / Deepseek / Minimax）：8 模型本地高难套件 57/58 → 复测 15/15 (**100%**，含 `MiniMax-M3` `S7` 由 11 轮降至 3 轮），4 模型真实公网验收（`IANA` / `12306.cn` / `trains.ctrip.com` / `flights.ctrip.com`）16/16 (**100%**，`deepseek-flash` 平均 15.6s / 4.2 轮，`flights.ctrip.com` 强制登录弹窗全部干净触发有界 `AgentHandoff` 零悬挂)。 |

已在 Fedora 交叉构建 Windows x64 和 macOS arm64，并核验随包的 PE、Mach-O 原生驱动。

---

## 桌面端 Computer Use 2.0 架构与实机验证套件（2026-11-29）

桌面端（全桌面跨应用 + 单窗口模式）已与浏览器端重构架构全面对齐：

1. **多轮会话规划器 `DesktopUsePlanner`**：
   - 主路径使用原生 Function Calling（`desktop_act` 每次 1–5 步、`desktop_handoff`、`desktop_finish`），自动兼容降级至 `JsonSchema` → `PlainJson`。
   - 复用跨供应商 `reasoning.effort` 自动降阶与缓存、Responses HTTP 200 空 `incomplete` 兜底、不发送 `temperature`、每 6 帧仅增长式清理最旧 4 帧截图以保持 Prompt Cache 命中。
2. **原生驱动能力释放与 Retina 压缩（`DesktopFrameAnalyzer` + `NativeDesktopSession` + `WindowSession` + `PortalDesktopSession`）**：
   - `DesktopFrameAnalyzer` 自动将超大图/高体积 Retina PNG 压缩为更小的 JPEG/PNG（≤1440px，保持精确像素坐标），并提供 16×16 真块均值感知指纹（抗顶栏时钟与光标闪烁，可检测细滑块与单行文本变化）及密码/安全认证窗检测（`AXSecureTextField`、`SecurityAgent`、Keychain、Touch ID、UAC）。
   - `NativeDesktopSession` 在观测中注入可见窗口列表（`list_windows`）与前台窗口 400ms 限时无障碍控件（`[eN]`），支持 `click`、`hover`、`drag`、`type_text`（含 `clear`、`press_enter`、Unicode 安全剪贴板粘贴并在 120ms 后还原，自动避开 `privacy_sensitive` 密码管理器剪贴板）、`press_key`、`scroll`、`focus_window`（`bring_to_front`，触发后立即终止本批剩余陈旧坐标步骤）、`launch_app`、`wait`、`clipboard_read`。
3. **运行控制、防死循环与部分进度保留**：
   - `DesktopTaskControl` 提供人工「接管 / 继续」与有界挂起超时（Handoff 3 分钟 / Takeover 5 分钟 + 硬墙钟上限）。
   - `DesktopStagnationGuard` 阻断同目标无变化死循环与静止帧死循环，并对持续 2 轮的系统安全/密码弹窗自动升级为 `AgentHandoff`。
   - `DesktopRunProgressTracker` 在超时、停滞、停止或报错时通过 `FunctionResult.Data` 回传结构化 `partialProgress`（已观测窗口、记录笔记、剪贴板读取、动作轨迹与末帧摘要）。
   - macOS 在任务启动前通过 `check_permissions(prompt=false)` 预检屏幕录制与辅助功能权限；`ComputerUseWindow` 新增权限提示条（一键打开系统设置隐私面板）与接管/继续控制条。
4. **独立桌面测试与基准工具 `Tools/DesktopUseBench`**（开发态工具，不随安装包分发）：
   - 检测当前终端/宿主 macOS TCC 权限：
     ```bash
     dotnet Tools/DesktopUseBench/bin/Release/net10.0/DesktopUseBench.dll --check-permissions
     ```
   - 无 TCC 权限环境下的真实多模型端到端验证（内置 SkiaSharp 视觉模拟桌面，覆盖 D1 中文表单、D2 跨窗切焦点与传值、D3 滑块拖拽与内部滚动、D4 密码认证 Handoff、D5 静态死锁与 `partialProgress`）：
     ```bash
     dotnet Tools/DesktopUseBench/bin/Release/net10.0/DesktopUseBench.dll --mock --models deepseek-flash,glm-5.3-flashx,MiniMax-M3.1-Flash --scenarios sandbox
     ```
   - 在已授予「屏幕录制 + 辅助功能」权限的 `Terminal.app` 中执行真实 macOS 桌面与真实 Avalonia 多窗口实机验收（可选追加 `--scenarios all` 含真实 `Calculator.app`）：
     ```bash
     dotnet Tools/DesktopUseBench/bin/Release/net10.0/DesktopUseBench.dll --models deepseek-flash,glm-5.3-flashx,MiniMax-M3.1-Flash --scenarios sandbox
     ```
