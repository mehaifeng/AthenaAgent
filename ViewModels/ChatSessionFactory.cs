using Athena.UI.Services;
using Athena.UI.Services.Composer;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.ExecutionTimeline;
using Athena.UI.Services.Mcp;

namespace Athena.UI.ViewModels;

/// <summary>
/// 会话 ViewModel 的生产装配点。它做的是组合根的活儿——把整套服务拼成一个
/// MainConversationViewModel——所以属于展示层，不属于 Services：服务层的签名里
/// 不该出现 ViewModel（见 CLAUDE.md「Review Rules」第 4 条）。
/// 这里传进去的每个依赖都是非空的，因此产物的
/// <see cref="MainConversationViewModel.MissingCriticalDependencies"/> 必须为空集。
/// </summary>
public sealed class ChatSessionFactory
{
    private readonly IChatService _chatService;
    private readonly IConfigService _configService;
    private readonly IPromptService _promptService;
    private readonly IFunctionRegistry _functionRegistry;
    private readonly ILocalizationService _localizationService;
    private readonly IAttachmentStoreService _attachmentStoreService;
    private readonly ISystemAudioService _systemAudioService;
    private readonly IConversationArchiveService _archiveService;
    private readonly IImageGenerationSessionService _imageSessionService;
    private readonly IScreenCaptureService _screenCaptureService;
    private readonly ISubAgentOrchestrator _subAgentOrchestrator;
    private readonly IWorkspaceService _workspaceService;
    private readonly IConversationSessionAccessor _sessionAccessor;
    private readonly IUserInteractionService _userInteractionService;
    private readonly ConversationExecutionCoordinator _executionCoordinator;
    private readonly IContextPolicyProvider _contextPolicyProvider;
    private readonly ICompressionPlanner _compressionPlanner;
    private readonly ICompressionCandidateGenerator _compressionCandidateGenerator;
    private readonly ICompressionValidator _compressionValidator;
    private readonly IVirtualPetProgressionService _petProgressionService;
    private readonly IPetChatterService _petChatterService;
    private readonly ISystemNotificationService _notifications;
    private readonly IAppForegroundProbe _foregroundProbe;
    private readonly ExecutionTimelineService _executionTimelines;
    private readonly EmbeddedBrowserViewModel _browser;
    private readonly IComposerSuggestionService _composerSuggestionService;
    private readonly IComposerTurnResolver _composerTurnResolver;
    private readonly IMcpPromptHost _mcpPromptHost;
    private readonly AppConfigurationSession _configurationSession;
    private readonly ToolApprovalModePickerViewModel _approvalModePicker;
    private readonly IBackgroundJobService _backgroundJobService;
    private readonly ITaskPlanService _taskPlanService;
    private readonly IUserProfileService? _userProfileService;
    private readonly IConversationReflectionService? _reflectionService;
    private readonly IMcpToolHost? _mcpToolHost;
    private readonly ILiveTaskStreamService? _liveTaskStreams;

    public ChatSessionFactory(
        IChatService chatService,
        IConfigService configService,
        IPromptService promptService,
        IFunctionRegistry functionRegistry,
        ILocalizationService localizationService,
        IAttachmentStoreService attachmentStoreService,
        ISystemAudioService systemAudioService,
        IConversationArchiveService archiveService,
        IImageGenerationSessionService imageSessionService,
        IScreenCaptureService screenCaptureService,
        ISubAgentOrchestrator subAgentOrchestrator,
        IWorkspaceService workspaceService,
        IConversationSessionAccessor sessionAccessor,
        IUserInteractionService userInteractionService,
        ConversationExecutionCoordinator executionCoordinator,
        IContextPolicyProvider contextPolicyProvider,
        ICompressionPlanner compressionPlanner,
        ICompressionCandidateGenerator compressionCandidateGenerator,
        ICompressionValidator compressionValidator,
        IVirtualPetProgressionService petProgressionService,
        IPetChatterService petChatterService,
        ISystemNotificationService notifications,
        IAppForegroundProbe foregroundProbe,
        ExecutionTimelineService executionTimelines,
        EmbeddedBrowserViewModel browser,
        IComposerSuggestionService composerSuggestionService,
        IComposerTurnResolver composerTurnResolver,
        IMcpPromptHost mcpPromptHost,
        AppConfigurationSession configurationSession,
        ToolApprovalModePickerViewModel approvalModePicker,
        IBackgroundJobService backgroundJobService,
        ITaskPlanService taskPlanService,
        IUserProfileService? userProfileService = null,
        IConversationReflectionService? reflectionService = null,
        IMcpToolHost? mcpToolHost = null,
        ILiveTaskStreamService? liveTaskStreams = null)
    {
        _chatService = chatService;
        _configService = configService;
        _promptService = promptService;
        _functionRegistry = functionRegistry;
        _localizationService = localizationService;
        _attachmentStoreService = attachmentStoreService;
        _systemAudioService = systemAudioService;
        _archiveService = archiveService;
        _imageSessionService = imageSessionService;
        _screenCaptureService = screenCaptureService;
        _subAgentOrchestrator = subAgentOrchestrator;
        _workspaceService = workspaceService;
        _sessionAccessor = sessionAccessor;
        _userInteractionService = userInteractionService;
        _executionCoordinator = executionCoordinator;
        _contextPolicyProvider = contextPolicyProvider;
        _compressionPlanner = compressionPlanner;
        _compressionCandidateGenerator = compressionCandidateGenerator;
        _compressionValidator = compressionValidator;
        _petProgressionService = petProgressionService;
        _petChatterService = petChatterService;
        _notifications = notifications;
        _foregroundProbe = foregroundProbe;
        _executionTimelines = executionTimelines ?? throw new System.ArgumentNullException(nameof(executionTimelines));
        _browser = browser;
        _composerSuggestionService = composerSuggestionService ?? throw new System.ArgumentNullException(nameof(composerSuggestionService));
        _composerTurnResolver = composerTurnResolver ?? throw new System.ArgumentNullException(nameof(composerTurnResolver));
        _mcpPromptHost = mcpPromptHost ?? throw new System.ArgumentNullException(nameof(mcpPromptHost));
        _configurationSession = configurationSession ?? throw new System.ArgumentNullException(nameof(configurationSession));
        _approvalModePicker = approvalModePicker ?? throw new System.ArgumentNullException(nameof(approvalModePicker));
        _backgroundJobService = backgroundJobService ?? throw new System.ArgumentNullException(nameof(backgroundJobService));
        _taskPlanService = taskPlanService ?? throw new System.ArgumentNullException(nameof(taskPlanService));
        _userProfileService = userProfileService;
        _reflectionService = reflectionService;
        _mcpToolHost = mcpToolHost;
        _liveTaskStreams = liveTaskStreams;
    }

    public MainConversationViewModel Create()
    {
        var tokenService = new TokenService();
        return new MainConversationViewModel(
            _chatService,
            _configService,
            _promptService,
            _functionRegistry,
            tokenService,
            _localizationService,
            _attachmentStoreService,
            _systemAudioService,
            _archiveService,
            _imageSessionService,
            _screenCaptureService,
            _subAgentOrchestrator,
            _workspaceService,
            _sessionAccessor,
            _userInteractionService,
            _executionCoordinator,
            _contextPolicyProvider,
            _compressionPlanner,
            _compressionCandidateGenerator,
            _compressionValidator,
            _petProgressionService,
            _petChatterService,
            _notifications,
            _foregroundProbe,
            _executionTimelines,
            _browser,
            _composerSuggestionService,
            _composerTurnResolver,
            _mcpPromptHost,
            _configurationSession,
            _approvalModePicker,
            _backgroundJobService,
            _userProfileService,
            _reflectionService,
            _mcpToolHost,
            _taskPlanService,
            _liveTaskStreams);
    }
}
