using System;
using System.Collections.Generic;
using System.Linq;
using Athena.UI.Models.Composer;

namespace Athena.UI.Services.Composer;

/// <summary>内置命令的静态定义。</summary>
public sealed record BuiltInCommandDefinition(
    string Id,
    string Name,
    string[] Aliases,
    ComposerSuggestionCategory Category,
    string ArgumentHint,
    string DescriptionLocKey,
    string DefaultDescription,
    string IconKey,
    bool AllowWhileSending,
    bool AllowInGameMode,
    bool IsTurnMode);

/// <summary>
/// 10 个公开内置斜杠命令与既有隐藏本地命令（#GAMEMODE ON# / #GAMEMDOE OFF#）的单一真源目录。
/// </summary>
public static class ComposerBuiltInCommands
{
    public const string PlanId = "plan";
    public const string AskId = "ask";
    public const string ReviewId = "review";
    public const string CompactId = "compact";
    public const string NewId = "new";
    public const string ForkId = "fork";
    public const string ModelId = "model";
    public const string EffortId = "effort";
    public const string ApprovalId = "approval";
    public const string InspectorId = "inspector";
    public const string MountId = "mount";
    public const string UnmountId = "unmount";

    public static IReadOnlyList<BuiltInCommandDefinition> All { get; } =
    [
        new(
            PlanId, "/plan", [], ComposerSuggestionCategory.Mode, "[需求]",
            "Composer.Command.Plan.Desc", "先只读调研并经结构化澄清对齐，输出可执行方案（禁止改动）",
            "AthenaIconPlanMode", AllowWhileSending: false, AllowInGameMode: true, IsTurnMode: true),
        new(
            AskId, "/ask", [], ComposerSuggestionCategory.Mode, "[问题]",
            "Composer.Command.Ask.Desc", "纯只读问答与分析，本回合禁止写入文件或执行命令",
            "AthenaIconAskMode", AllowWhileSending: false, AllowInGameMode: true, IsTurnMode: true),
        new(
            ReviewId, "/review", [], ComposerSuggestionCategory.Mode, "[范围/焦点]",
            "Composer.Command.Review.Desc", "只读代码与 Git 变更审查，按严重度指出风险与改进建议",
            "AthenaIconReviewMode", AllowWhileSending: false, AllowInGameMode: true, IsTurnMode: true),
        new(
            CompactId, "/compact", ["summarize"], ComposerSuggestionCategory.Command, "[侧重点]",
            "Composer.Command.Compact.Desc", "立即压缩当前会话上下文，可附带需保留的侧重点",
            "AthenaIconArchive", AllowWhileSending: false, AllowInGameMode: true, IsTurnMode: false),
        new(
            NewId, "/new", ["clear"], ComposerSuggestionCategory.Command, "",
            "Composer.Command.New.Desc", "在当前工作区新建空白会话（原会话归档保留）",
            "AthenaIconConversationAdd", AllowWhileSending: true, AllowInGameMode: true, IsTurnMode: false),
        new(
            ForkId, "/fork", [], ComposerSuggestionCategory.Command, "",
            "Composer.Command.Fork.Desc", "从当前会话创建一个独立分支会话",
            "AthenaIconBranch", AllowWhileSending: false, AllowInGameMode: true, IsTurnMode: false),
        new(
            ModelId, "/model", [], ComposerSuggestionCategory.Command, "[模型]",
            "Composer.Command.Model.Desc", "快速切换主对话模型",
            "AthenaIconModelProvider", AllowWhileSending: false, AllowInGameMode: true, IsTurnMode: false),
        new(
            EffortId, "/effort", [], ComposerSuggestionCategory.Command, "[档位]",
            "Composer.Command.Effort.Desc", "切换当前模型的推理强度（仅限目录支持档位）",
            "AthenaIconReasoning", AllowWhileSending: false, AllowInGameMode: true, IsTurnMode: false),
        new(
            ApprovalId, "/approval", ["permissions"], ComposerSuggestionCategory.Command, "[模式]",
            "Composer.Command.Approval.Desc", "切换工具审批模式（Balanced / Strict / Automatic / Allow all）",
            "AthenaIconToolApproval", AllowWhileSending: true, AllowInGameMode: true, IsTurnMode: false),
        new(
            InspectorId, "/inspector", ["context"], ComposerSuggestionCategory.Command, "[overview|summary|compact|raw]",
            "Composer.Command.Inspector.Desc", "打开当前会话上下文检查器",
            "AthenaIconContextInspector", AllowWhileSending: true, AllowInGameMode: false, IsTurnMode: false),
        new(
            MountId, "/mount", ["cd"], ComposerSuggestionCategory.Command, "<本地目录路径>",
            "Composer.Command.Mount.Desc", "动态追加一个本地目录到当前会话上下文（支持 ~/ 相对主目录）",
            "AthenaIconWorkspaceAdd", AllowWhileSending: true, AllowInGameMode: false, IsTurnMode: false),
        new(
            UnmountId, "/unmount", [], ComposerSuggestionCategory.Command, "[目录名或路径]",
            "Composer.Command.Unmount.Desc", "卸载当前会话的动态挂载目录（留空则清空全部挂载）",
            "AthenaIconRemove", AllowWhileSending: true, AllowInGameMode: false, IsTurnMode: false),
    ];

    public static BuiltInCommandDefinition? FindByToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var clean = token.TrimStart('/');
        return All.FirstOrDefault(cmd =>
            string.Equals(cmd.Id, clean, StringComparison.OrdinalIgnoreCase)
            || cmd.Aliases.Any(alias => string.Equals(alias, clean, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 既有隐藏本地指令（精确整行匹配，保留原始拼写以完全向后兼容）。
    /// </summary>
    public static bool TryMatchHiddenGameModeCommand(string? inputText, out bool enabled)
    {
        switch (inputText?.Trim())
        {
            case "#GAMEMODE ON#":
                enabled = true;
                return true;
            case "#GAMEMDOE OFF#": // User-facing command spelling is intentional.
                enabled = false;
                return true;
            default:
                enabled = false;
                return false;
        }
    }
}
