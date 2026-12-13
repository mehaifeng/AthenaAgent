using System.Collections.Generic;

namespace Athena.UI.Models.Composer;

/// <summary>输入框支持的快捷触发符号种类。</summary>
public enum ComposerTriggerKind
{
    Slash,
    Dollar,
    At
}

/// <summary>光标处解析出的当前激活触发片段。</summary>
public sealed record ComposerTriggerMatch(
    ComposerTriggerKind Kind,
    string Query,
    int StartIndex,
    int Length,
    string? ArgumentCommandId = null);

/// <summary>补全候选项分组。</summary>
public enum ComposerSuggestionCategory
{
    Mode,
    Command,
    Skill,
    McpPrompt,
    WorkspaceFile,
    WorkspaceFolder,
    GitDiff,
    KnowledgeBase,
    McpResource,
    ModelOption,
    EffortOption,
    ApprovalOption,
    InspectorTabOption
}

/// <summary>补全列表中的单条建议项（纯领域模型，无 UI 依赖）。</summary>
public sealed record ComposerSuggestionItem(
    string Id,
    ComposerSuggestionCategory Category,
    string PrimaryText,
    string SecondaryText,
    string Description,
    string IconKey,
    string? InsertText = null,
    bool RequiresArguments = false,
    bool IsDisabled = false,
    string? DisabledReason = null,
    string? TargetKey = null,
    string? ExtraPayload = null);

/// <summary>输入框上方待发送芯片的语义类型。</summary>
public enum ComposerChipKind
{
    TurnMode,
    Skill,
    McpPrompt,
    WorkspaceFile,
    WorkspaceFolder,
    GitDiff,
    KnowledgeBase,
    McpResource
}

/// <summary>待发送的结构化模式/技能/上下文引用芯片。</summary>
public sealed record ComposerChipItem(
    string Id,
    ComposerChipKind Kind,
    string Label,
    string Detail,
    string IconKey,
    string TargetKey,
    IReadOnlyDictionary<string, string>? Arguments = null);

/// <summary>单回合工具权限约束策略。</summary>
public enum TurnToolPolicy
{
    Default = 0,
    ReadOnlyWithClarification = 1
}

/// <summary>不进入消息历史、不触发模型请求的本地元命令类型。</summary>
public enum ComposerLocalActionKind
{
    None = 0,
    GameModeToggle,
    CompactNow,
    NewConversation,
    ForkConversation,
    SwitchModel,
    SetReasoningEffort,
    SetApprovalMode,
    OpenInspector,
    MountDirectory,
    UnmountDirectory
}

/// <summary>本地元命令执行载荷。</summary>
public sealed record ComposerLocalAction(
    ComposerLocalActionKind Kind,
    string? Argument = null,
    string? SecondaryArgument = null,
    bool? Flag = null);

/// <summary>
/// 一次发送提交经过 <c>IComposerTurnResolver</c> 校验与解析后的统一产物：
/// 要么是本地命令（直接消费、不建气泡），要么是校验错误（保留输入），要么是可发送回合计划。
/// </summary>
public sealed record ComposerTurnPlan(
    ComposerLocalAction? LocalAction = null,
    string? ValidationError = null,
    string CleanUserMessage = "",
    string DisplayUserMessage = "",
    string? ActiveTurnDirective = null,
    TurnToolPolicy TurnToolPolicy = TurnToolPolicy.Default,
    IReadOnlyList<string>? ExplicitSkillNames = null,
    string? ActiveTurnUserAppendix = null)
{
    public bool IsLocalAction => LocalAction is not null && LocalAction.Kind != ComposerLocalActionKind.None;
    public bool IsError => !string.IsNullOrWhiteSpace(ValidationError);

    public static ComposerTurnPlan ForLocalAction(ComposerLocalAction action) => new(LocalAction: action);
    public static ComposerTurnPlan ForError(string error) => new(ValidationError: error);
}
