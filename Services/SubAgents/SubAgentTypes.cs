using System;
using System.Collections.Generic;
using Athena.UI.Models;

namespace Athena.UI.Services.SubAgents;

/// <summary>agent_type 预设：工具白名单、系统提示与可选的默认推理强度 / 软探索预算。</summary>
public sealed class SubAgentTypePreset
{
    public string Name { get; init; } = "general";
    public string SystemPrompt { get; init; } = string.Empty;
    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();
    /// <summary>当用户未显式配置 SubAgent 角色推理强度时的预设默认档位（null 表示沿用 Auto）。</summary>
    public ReasoningEffort? DefaultEffortOverride { get; init; }
    /// <summary>软探索轮数预算（达到后注入优雅收尾提醒而非硬掐断）。</summary>
    public int? SoftBudgetRounds { get; init; }
    /// <summary>软探索累计工具调用预算（达到后注入优雅收尾提醒而非硬掐断）。</summary>
    public int? SoftBudgetToolCalls { get; init; }
}

/// <summary>
/// 软探索预算状态机：达到软轮数或软工具调用上限时生成瞬态 <c>&lt;exploration_budget_notice&gt;</c> 催交卷，
/// 随后每间隔 <see cref="RepeatIntervalRounds"/> 轮最多提醒一次，绝不硬掐断子代理。
/// </summary>
public sealed class SoftExplorationBudgetTracker
{
    private const int RepeatIntervalRounds = 3;
    private readonly int? _softRounds;
    private readonly int? _softToolCalls;
    private int _nextEligibleRound = 1;

    public SoftExplorationBudgetTracker(int? softRounds, int? softToolCalls)
    {
        _softRounds = softRounds;
        _softToolCalls = softToolCalls;
    }

    public string? MaybeBuildReminder(int roundsCompleted, int totalToolCalls)
    {
        if (!_softRounds.HasValue && !_softToolCalls.HasValue) return null;
        if (roundsCompleted < _nextEligibleRound) return null;

        var hitRounds = _softRounds.HasValue && roundsCompleted >= _softRounds.Value;
        var hitCalls = _softToolCalls.HasValue && totalToolCalls >= _softToolCalls.Value;
        if (!hitRounds && !hitCalls) return null;

        _nextEligibleRound = roundsCompleted + RepeatIntervalRounds;
        return $"<exploration_budget_notice>\n" +
               $"You have completed {roundsCompleted} exploration round(s) and {totalToolCalls} tool call(s). " +
               $"Wrap up and return your structured findings now (exact file paths, line numbers, verified facts, and any unchecked gaps) " +
               $"unless 1–2 final targeted reads are strictly required to answer the delegated question.\n" +
               $"</exploration_budget_notice>";
    }
}

public static class SubAgentTypes
{
    // 任何预设都不得包含 dispatch_subagents —— 结构性禁止子代理再派子代理（仅允许主→子一层）。
    private const string CommonTail =
        "\n\nYou are an autonomous sub-agent working on ONE delegated task with your own isolated context. " +
        "You cannot see the main conversation. Use your tools to complete the task, then reply with a concise, " +
        "self-contained summary of what you found or did — this summary is the ONLY thing returned to the orchestrator. " +
        "Do not ask questions; make reasonable assumptions and proceed.";

    // search_in_directory 对每个预设都是主力定位工具：没有它，子代理只能递归列目录再逐文件搜，
    // 把一次搜索摊成几十轮往返，而子代理的往返成本全部落在墙钟时间上。
    private static readonly string[] FileTools =
    {
        "get_file_info", "search_in_file", "search_in_directory", "get_document_outline", "read_system_file",
        "write_system_file", "modify_system_file", "delete_system_file", "list_system_directory", "create_directory",
        "move_system_file", "copy_system_file", "recall_from_memory"
    };

    private static readonly string[] ExplorerTools =
    {
        "search_in_directory", "list_system_directory", "search_in_file",
        "get_document_outline", "read_system_file", "get_file_info", "recall_from_memory"
    };

    private static readonly string[] ResearchTools =
    {
        "web_search", "recall_from_memory", "get_file_info", "search_in_file",
        "search_in_directory", "get_document_outline", "read_system_file", "list_system_directory"
    };

    private static readonly string[] GeneralTools =
    {
        "web_search", "recall_from_memory", "create_new_memory",
        "get_file_info", "search_in_file", "search_in_directory", "get_document_outline", "read_system_file",
        "write_system_file", "modify_system_file", "list_system_directory", "create_directory",
        "move_system_file", "copy_system_file", "execute_terminal_command", "generate_image"
    };

    private static readonly Dictionary<string, SubAgentTypePreset> _presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["explorer"] = new SubAgentTypePreset
        {
            Name = "explorer",
            AllowedTools = ExplorerTools,
            DefaultEffortOverride = ReasoningEffort.Low,
            SoftBudgetRounds = 6,
            SoftBudgetToolCalls = 24,
            SystemPrompt =
                "You are a fast, disciplined read-only codebase exploration sub-agent. " +
                "Work coarse-to-fine and batch independent read-only tool calls in parallel each round: " +
                "first locate candidate files with list_system_directory (bounded maxDepth or path globs) and search_in_directory (always prefer outputMode='files_with_matches' or 'count'), " +
                "then inspect only the few highest-signal files with get_document_outline, search_in_file, and targeted read_system_file line ranges. " +
                "Stop and report as soon as you have verified evidence to answer the delegated question — do NOT exhaustively read every related file. " +
                "If you see <exploration_budget_notice>, synthesize your concrete findings immediately (exact file paths, line numbers, verified facts, and any remaining gaps) rather than starting broad new searches. " +
                "Return a compact, structured report — never dump raw file contents." + CommonTail
        },
        ["researcher"] = new SubAgentTypePreset
        {
            Name = "researcher",
            AllowedTools = ResearchTools,
            SystemPrompt = "You are a research sub-agent. Gather, verify, and distill information relevant to the task." + CommonTail
        },
        ["file_worker"] = new SubAgentTypePreset
        {
            Name = "file_worker",
            AllowedTools = FileTools,
            SystemPrompt = "You are a file-operations sub-agent. Read, search, and edit local files precisely and safely." + CommonTail
        },
        ["general"] = new SubAgentTypePreset
        {
            Name = "general",
            AllowedTools = GeneralTools,
            SystemPrompt = "You are a general-purpose sub-agent." + CommonTail
        },
    };

    public static SubAgentTypePreset Resolve(string? agentType)
        => agentType != null && _presets.TryGetValue(agentType, out var preset) ? preset : _presets["general"];
}
