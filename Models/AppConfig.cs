using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;

namespace Athena.UI.Models;

public enum VirtualPetRoamArea
{
    // Preserve the values persisted by the v6 configuration format:
    // EntireMessageArea (0) is normalized to LowerHalf, while LowerHalf (1)
    // and BottomEdge (2) retain their intended semantics after the rename.
    LowerHalf = 1,
    LogTerminalBottom = 2,
    SessionListBottom = 3
}

/// <summary>
/// 应用配置模型
/// </summary>
public partial class AppConfig : ObservableObject
{
    public const int CurrentSchemaVersion = 8;

    [ObservableProperty]
    private int _configSchemaVersion = CurrentSchemaVersion;

    [ObservableProperty]
    private AppContextPolicy _contextPolicy = new();

    [ObservableProperty]
    private AiModelConfiguration _aiModels = new();

    [ObservableProperty]
    private EmbeddedBrowserSettings _embeddedBrowser = new();

    [ObservableProperty]
    private int _mainConversationMaxParallel = 8;

    // 流中途被上游掐断时的自动重试。字段缺省即默认值，老配置无需迁移。
    [ObservableProperty]
    private ProviderRetryOptions _providerRetry = new();

    [ObservableProperty]
    private MainLayoutSettings _mainLayout = new();

    // 外观设置
    [ObservableProperty]
    private string _theme = "Dark";

    // 配色方案：AppPalettes.Names（与明暗主题正交；旧方案名保持兼容）。
    [ObservableProperty]
    private string _colorScheme = "Default";

    [ObservableProperty]
    private string _language = "zh-CN";
    // 全局字号档位：Tiny / Small / Medium / Large / Maximum，驱动 App.FontSize.* 语义字号整体缩放。
    [ObservableProperty]
    private string _fontScale = "Medium";

    [ObservableProperty]
    private bool _streamingReplyAnimationEnabled = true;

    [ObservableProperty]
    private double _topP = 1.0;

    [ObservableProperty]
    private int _timeout = 60;

    [ObservableProperty]
    private bool _chatAudioEnabled;

    [ObservableProperty]
    private string _chatAudioProvider = "OpenAI";

    [ObservableProperty]
    private bool _chatAudioAutoPlay;

    [ObservableProperty]
    private bool _imageGenerationEnabled = true;

    [ObservableProperty]
    private string _imageGenerationProvider = "OpenAI";

    // 知识库定期整理（后台合并去重）
    [ObservableProperty]
    private bool _knowledgeMaintenanceEnabled = true;

    [ObservableProperty]
    private int _knowledgeMaintenanceIntervalDays = 7;

    // 记忆配置
    [ObservableProperty]
    private int _maxContextTokens = 1000000;

    [ObservableProperty]
    private int _compressionThreshold = 160000;

    [ObservableProperty]
    private bool _autoCompress = true;

    // 文件系统控制策略
    [ObservableProperty]
    private FileSystemPolicyConfig _fileSystemPolicy = new();

    // Web Search 配置
    [ObservableProperty]
    private bool _webSearchEnabled = false;

    [ObservableProperty]
    private string _webSearchProvider = "Tavily";

    // Each extension provider keeps its own credentials and protocol-specific options.
    [ObservableProperty]
    private ObservableCollection<ExtensionProviderSettings> _webSearchProviderSettings = [];

    [ObservableProperty]
    private ObservableCollection<ExtensionProviderSettings> _imageProviderSettings = [];

    [ObservableProperty]
    private ObservableCollection<ExtensionProviderSettings> _audioProviderSettings = [];

    // 子代理配置（dispatch_subagents：主模型并行派生隔离上下文的子代理）
    [ObservableProperty]
    private bool _enableSubAgents = true;

    // 同时并行运行的子代理上限（超出排队）。
    [ObservableProperty]
    private int _subAgentMaxParallel = 12;

    [ObservableProperty]
    private int _subAgentTimeoutSeconds = 180;

    // 文档解析配置（MinerU）
    [ObservableProperty]
    private bool _documentParserEnabled = false;

    [ObservableProperty]
    private DocumentParserMode _documentParserMode = DocumentParserMode.AgentLightweight;

    [ObservableProperty]
    private string _documentParserToken = string.Empty;

    // 工具审批（Tool-Use Approval）
    // 默认自动评审模式：由审批模型裁决工具调用；需要人工确认时在原会话弹窗询问。
    [ObservableProperty]
    private ToolApprovalMode _toolApprovalMode = ToolApprovalMode.Automatic;

    // 用户勾选「永久允许」后记录的工具函数名（跳过后续审批）。
    [ObservableProperty]
    private ObservableCollection<string> _autoAllowedTools = new();

    // 用户信任、可自动放行的终端命令名（如 git、node）。
    [ObservableProperty]
    private ObservableCollection<string> _terminalAllowlist = new();

    // 终端命令单次返回的 stdout/stderr 各自的最大字符数。超出上限的输出会先做智能压缩
    // （清 ANSI 码、折叠重复行/空行、保留首尾），再在结果中标注省略量——
    // 防止 git grep 这类全仓搜索把百万级 token 的原始输出直接灌入上下文。
    [ObservableProperty]
    private int _maxTerminalOutputChars = 16_000;

    // 任意单次工具调用写回上下文的结果上限。终端之外的工具此前完全没有上限——
    // parse_office_document 的整份 Markdown、list_system_directory 的千条目录项、
    // search_in_file 的上万行上下文都会全量入上下文。闸门在 FunctionRegistry.ExecuteAsync
    // 统一生效：先砍数组尾部、再对长文本做水位填充，并在结果里显式标注省略量。
    // 默认 32000 字符（约 1 万 token），超限时完整原文先溢写至会话临时文件并在结果内提供 fullOutputPath 供按需切片读取。
    [ObservableProperty]
    private int _maxToolResultChars = 32_000;

    // Office（OOXML）工具集的披露方式。这 15 个工具的声明约占整个工具列表 35% 的体量，
    // 而多数会话从不碰 Office 文件。Auto（默认）先只暴露 enable_office_tools 这一个入口，
    // 模型真的要处理表格/文档/演示时自行解锁；Always 始终全开；Off 完全停用。
    [ObservableProperty]
    private OfficeToolsMode _officeToolsMode = OfficeToolsMode.Auto;

    // 模型一轮发出多个工具调用时，同时执行的最大数量。只有连续的只读调用会被成批并发
    // （写/删/终端仍严格串行，且严格/自动审批模式下一律串行，避免并发弹窗）。
    // 1 = 完全关闭并发，恢复此前的逐个执行行为。
    [ObservableProperty]
    private int _maxParallelToolCalls = 4;

    // 子代理等无人值守路径是否沿用永久放行清单（true）。破坏性操作无论如何都拒绝。
    [ObservableProperty]
    private bool _subAgentsInheritApproval = true;

    // User-only setting (default on). Deliberately absent from the model-writable ConfigFieldCatalog.
    // V0 permits five read-only filesystem tools through the ordinary approval gate.
    [ObservableProperty]
    private bool _ptcEnabled = true;

    // User-only local execution diagnostics. The model-writable config catalog does not expose it.
    [ObservableProperty]
    private bool _executionAnalysisEnabled;

    // MCP 扩展（Model Context Protocol）—— 外部工具服务器接入
    // EnableMcp 关闭时，FunctionRegistry 隐藏三个 meta-tool，配置项亦不参与生命周期。
    [ObservableProperty]
    private bool _enableMcp = false;

    [ObservableProperty]
    private ObservableCollection<McpServerConfig> _mcpServers = new();

    // Agent Skills — local, progressively disclosed workflow instructions.
    // 默认开启：全新安装随包预装内置 Skills（见 BuiltInSkills/），开箱即用。
    [ObservableProperty]
    private bool _enableSkills = true;

    // Source scope + canonical directory. This avoids disabling a same-named Skill from another scope.
    [ObservableProperty]
    private ObservableCollection<string> _disabledSkillKeys = new();

    // 用户偏好设置
    [ObservableProperty]
    private bool _skipRewindConfirm;

    // 模型开始输出新一轮推理内容时，自动展开助手气泡中的思考区域。
    [ObservableProperty]
    private bool _autoExpandReasoning = true;

    // 应用不在前台时，用操作系统的通知把用户叫回来。默认开启：目前唯一的使用者是
    // 工具审批，而一个没人看见的审批请求会让整个回合一直卡到超时——
    // 这类「不提示就等于卡死」的场景默认静音没有道理。
    // 通知只负责叫人回来，回来之后靠会话树上的未读标记找现场。
    [ObservableProperty]
    private bool _systemNotificationsEnabled = true;

    // 启动及运行期间自动在后台静默检查应用更新（默认开启）。字段缺省即默认值，老配置无需迁移。
    [ObservableProperty]
    private bool _autoCheckUpdates = true;

    // 窗口内常驻的 PetDex 宠物；Owl Village 保持独立的原始精灵资源。
    [ObservableProperty]
    private bool _virtualPetEnabled;

    // 当前使用的 PetDex 包；可以是随应用提供的宠物，也可以是下载到 AthenaData/Pets 的宠物。
    [ObservableProperty]
    private string _virtualPetSlug = "boba";

    // PetDex 原生单帧为 192x208；0.5 对应约 96x104 的窗口内展示尺寸。
    [ObservableProperty]
    private double _virtualPetScale = 0.5;

    // 减少宠物的逐帧动画，但保留确定性的状态提示。
    [ObservableProperty]
    private bool _virtualPetReducedMotion;

    // 空闲时允许宠物在消息区域自主移动；手动拖动始终可用。
    [ObservableProperty]
    private bool _virtualPetRoamingEnabled = true;

    // 松手后的抛掷速度、下落与轻微回弹。
    [ObservableProperty]
    private bool _virtualPetGravityEnabled = true;

    // 自动漫游的活动/可落脚范围；开启重力时宠物最终落在区域底边。
    [ObservableProperty]
    private VirtualPetRoamArea _virtualPetRoamArea = VirtualPetRoamArea.LowerHalf;

    // 互动闭环：摸头/投喂/陪玩、成长数值、以及宠物主动提出的需求。
    // 关掉它，宠物退回纯粹的状态指示器（拖动与漫游不受影响）。
    [ObservableProperty]
    private bool _virtualPetInteractionEnabled = true;

    // 由 Companion 角色模型生成宠物台词（默认开启）。这会把宠物状态和一小段当前话题
    // 发给模型端点。关闭时使用本地台词库。
    [ObservableProperty]
    private bool _virtualPetChatterEnabled = true;

    // 首次启动引导是否已完成（完成或跳过均置 true，之后不再弹出）。
    [ObservableProperty]
    private bool _onboardingCompleted;

    // 启动模式门廊：记录用户是否已手动选择过模式（false 表示初次启动或老配置首次升级，将触发一次门廊选择）。
    [ObservableProperty]
    private bool _modePortalCompleted;

    // 当前应用所处主模式：Ergasterion（工坊，围绕工作区）或 Peripatos（漫游，会话中心 + 动态上下文挂载）。
    [ObservableProperty]
    private AppMode _activeAppMode = AppMode.Ergasterion;

    // 游戏模式（Polis）默认隐藏，仅支持在 config.json 中手动修改开启/关闭；
    // 应用设置界面与模型可写配置目录（ConfigFieldCatalog）均不暴露此项。
    [ObservableProperty]
    private bool _gameModeEnabled;

    // Peripatos 漫游模式个人画像（AthenaData/KnowledgeBase/UserProfile.md）字符预算上限。
    public const int DefaultUserProfileCharBudget = 4000;
    public const int MaxUserProfileCharBudget = 60_000;

    [ObservableProperty]
    private int _userProfileCharBudget = DefaultUserProfileCharBudget;

    // Peripatos 漫游模式单次全局记忆检索默认上限（高于常规模式的 5）。
    [ObservableProperty]
    private int _peripatosMemoryRecallMaxResults = 10;

    // 后台异步对话反思例程：定期/空闲时复盘历次会话并更新个人画像与长期知识。
    [ObservableProperty]
    private bool _conversationReflectionEnabled = true;

    // 累计未反思的新增用户消息轮次达到该阈值后允许触发一轮后台反思。
    [ObservableProperty]
    private int _conversationReflectionMinTurns = 6;

    // 工作区知识文件全量注入 system prompt 时的字符预算上限。用字符而不是 token：这个预算控制的是材料大小，
    // 不是用量统计，而本地已经没有任何按字符猜 token 的东西。旧配置的 token 预算迁移时按 ×3 换算。
    public const int DefaultWorkspaceKnowledgeCharBudget = 6000;
    public const int MaxWorkspaceKnowledgeCharBudget = 300_000;

    [ObservableProperty]
    private int _workspaceKnowledgeCharBudget = DefaultWorkspaceKnowledgeCharBudget;

    /// <summary>Glaux 独立配置（回收站保留天数、静默探索预算、勿扰与简报节拍、快捷键等）。</summary>
    [ObservableProperty]
    private GlauxConfig _glaux = new();

}

public partial class MainLayoutSettings : ObservableObject
{
    [ObservableProperty]
    private double _leftWidth = 292;

    [ObservableProperty]
    private double _rightWidth = 470;

    [ObservableProperty]
    private double _reviewWidth = 280;

    [ObservableProperty]
    private double _editorWidth = 280;

    [ObservableProperty]
    private double _fileTreeWidth = 180;

    // 语义左栏（会话树与导航栏）收起状态。收起后最左可见标题栏接管 AthenaAgent 与展开入口。
    [ObservableProperty]
    private bool _leftPanelCollapsed;

    // 语义右栏（统一标签工作台）整体收起。
    // 用户主动要看文件/diff/网页时会自动展开并写回这里。
    [ObservableProperty]
    private bool _rightPanelCollapsed;

    // Peripatos（漫游模式）独立布局记忆：切换模式时不污染 Ergasterion 的三栏宽度与右栏展开态。
    [ObservableProperty]
    private double _peripatosLeftWidth = 268;

    [ObservableProperty]
    private bool _peripatosLeftPanelCollapsed;

    [ObservableProperty]
    private double _peripatosRightWidth = 440;

    // 漫游模式右栏默认收起（仅在预览 Artifact/网页/挂载文件时按需滑出）。
    [ObservableProperty]
    private bool _peripatosRightPanelCollapsed = true;

    // 三块 shell-panel 的背景透明度：0 = 完全不透明（图像被压住，与原观感一致），
    // 0.8 = 80% 透明（雅典娜图像从面板后透出）。标题栏与设置窗口不受影响。
    // 这里存的是"透明度"分率（0–0.8），VM 会转成 `Opacity = 1 - PanelTransparency` 给 XAML。
    [ObservableProperty]
    private double _panelTransparency;

    partial void OnPanelTransparencyChanged(double value)
    {
        // 越界值直接夹回区间 [0, 0.8]，避免外部写入导致 Shell-panel 完全消失或过度穿透。
        if (value < 0.0)
            PanelTransparency = 0.0;
        else if (value > 0.8)
            PanelTransparency = 0.8;
    }

    // 毛玻璃材质：面板从"实心/半透明"切换为"模糊底图透出 + 浅色描边 + 投影"。
    // 与 PanelTransparency 正交——滑块仍然决定通透程度，开关只决定材质；
    // 但玻璃模式会把面板不透明度夹到 ShellMaterial.GlassTintOpacity 以下，
    // 否则滑块停在 0（面板完全不透明）时玻璃会被面板自身彻底盖住，开关看起来失效。
    [ObservableProperty]
    private bool _panelGlassEnabled;
}
