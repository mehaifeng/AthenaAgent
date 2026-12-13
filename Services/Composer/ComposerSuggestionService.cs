using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using Athena.UI.Models.Composer;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Serilog;

namespace Athena.UI.Services.Composer;

/// <summary>只读推理强度候选项投影（纯数据，不引用 ViewModel）。</summary>
public sealed record ComposerEffortOption(ReasoningEffort Value, string Label, bool IsSelected);

/// <summary>只读审批模式候选项投影（纯数据，不引用 ViewModel）。</summary>
public sealed record ComposerApprovalOption(ToolApprovalMode Mode, string Key, string Title, string Description, bool IsSelected);

/// <summary>补全查询上下文（纯值 DTO，严守服务层零 ViewModel / Avalonia 依赖）。</summary>
public sealed record ComposerQueryContext(
    string Text,
    int CaretIndex,
    string? WorkspaceDirectoryPath,
    bool IsSending,
    bool IsGameModeActive,
    bool IsEffortAvailable,
    IReadOnlyList<ComposerEffortOption> EffortOptions,
    IReadOnlyList<ComposerApprovalOption> ApprovalOptions,
    IReadOnlyList<string>? MountedDirectories = null);

public sealed record ComposerSuggestionResult(
    ComposerTriggerMatch? Trigger,
    IReadOnlyList<ComposerSuggestionItem> Items,
    string HeaderText);

public interface IComposerSuggestionService
{
    Task<ComposerSuggestionResult> QueryAsync(ComposerQueryContext context, CancellationToken cancellationToken);
}

/// <summary>
/// 统一补全聚合服务：处理 / 内置命令、二级参数补全、$ / 技能、/mcp Prompts、
/// 以及 @ 工作区文件/目录、Git Diff、知识库、MCP Resources 的模糊搜索与排序。
/// </summary>
public sealed class ComposerSuggestionService : IComposerSuggestionService
{
    private const int MaxSuggestions = 24;

    private readonly IConfigService _configService;
    private readonly ISkillCatalogService _skillCatalog;
    private readonly IMcpPromptHost _mcpPrompts;
    private readonly IMcpResourceHost _mcpResources;
    private readonly WorkspaceMentionIndexService _workspaceIndex;
    private readonly IKnowledgeBaseService _knowledgeBase;
    private readonly ILocalizationService _localization;
    private readonly ILogger _logger;

    public ComposerSuggestionService(
        IConfigService configService,
        ISkillCatalogService skillCatalog,
        IMcpPromptHost mcpPrompts,
        IMcpResourceHost mcpResources,
        WorkspaceMentionIndexService workspaceIndex,
        IKnowledgeBaseService knowledgeBase,
        ILocalizationService localization,
        ILogger logger)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _skillCatalog = skillCatalog ?? throw new ArgumentNullException(nameof(skillCatalog));
        _mcpPrompts = mcpPrompts ?? throw new ArgumentNullException(nameof(mcpPrompts));
        _mcpResources = mcpResources ?? throw new ArgumentNullException(nameof(mcpResources));
        _workspaceIndex = workspaceIndex ?? throw new ArgumentNullException(nameof(workspaceIndex));
        _knowledgeBase = knowledgeBase ?? throw new ArgumentNullException(nameof(knowledgeBase));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _logger = logger.ForContext<ComposerSuggestionService>();
    }

    public async Task<ComposerSuggestionResult> QueryAsync(ComposerQueryContext context, CancellationToken cancellationToken)
    {
        var match = ComposerTriggerScanner.Scan(context.Text, context.CaretIndex);
        if (match is null)
        {
            return new ComposerSuggestionResult(null, Array.Empty<ComposerSuggestionItem>(), string.Empty);
        }

        if (!string.IsNullOrEmpty(match.ArgumentCommandId))
        {
            return QueryCommandArguments(match, context);
        }

        return match.Kind switch
        {
            ComposerTriggerKind.Slash => QuerySlashRoot(match, context),
            ComposerTriggerKind.Dollar => QuerySkillsOnly(match, context),
            ComposerTriggerKind.At => await QueryAtMentionsAsync(match, context, cancellationToken).ConfigureAwait(false),
            _ => new ComposerSuggestionResult(null, Array.Empty<ComposerSuggestionItem>(), string.Empty)
        };
    }

    private ComposerSuggestionResult QuerySlashRoot(ComposerTriggerMatch match, ComposerQueryContext context)
    {
        var config = _configService.Load();
        var scored = new List<(int Score, int Order, ComposerSuggestionItem Item)>();
        var order = 0;

        // 1) 内置 10 个命令
        foreach (var cmd in ComposerBuiltInCommands.All)
        {
            var desc = L(cmd.DescriptionLocKey, cmd.DefaultDescription);
            var score = ComposerFuzzyMatcher.Score(match.Query, cmd.Id, cmd.Name, desc, cmd.Aliases);
            if (score < 0) continue;

            var disabled = false;
            string? disabledReason = null;
            if (context.IsSending && !cmd.AllowWhileSending && !cmd.IsTurnMode)
            {
                disabled = true;
                disabledReason = L("Composer.Disabled.WhileSending", "回复进行中不可执行");
            }
            else if (context.IsSending && cmd.IsTurnMode)
            {
                desc = desc + " " + L("Chat.Queue.ModeHintWhileSending", "（将加入待发队列）");
            }
            else if (context.IsGameModeActive && !cmd.AllowInGameMode)
            {
                disabled = true;
                disabledReason = L("Composer.Disabled.InGameMode", "城邦模式下不可用");
            }
            else if (cmd.Id == ComposerBuiltInCommands.EffortId && !context.IsEffortAvailable)
            {
                disabled = true;
                disabledReason = L("Composer.Disabled.EffortUnavailable", "当前模型目录未提供可调推理档位");
            }

            // 模式类 & 内置命令在空查询时排最前
            var boost = cmd.Category == ComposerSuggestionCategory.Mode ? 1200 : 1000;
            scored.Add((score + boost, order++, new ComposerSuggestionItem(
                Id: $"cmd:{cmd.Id}",
                Category: cmd.Category,
                PrimaryText: cmd.Name,
                SecondaryText: cmd.ArgumentHint,
                Description: disabledReason ?? desc,
                IconKey: cmd.IconKey,
                InsertText: string.IsNullOrEmpty(cmd.ArgumentHint) ? cmd.Name : cmd.Name + " ",
                IsDisabled: disabled,
                DisabledReason: disabledReason,
                TargetKey: cmd.Id)));
        }

        // 2) Agent Skills（合并进 /，提升可发现性）
        if (config.EnableSkills)
        {
            AddSkillSuggestions(match.Query, context.WorkspaceDirectoryPath, "/", 600, scored, ref order);
        }

        // 3) MCP Prompts（/mcp:<server>:<prompt>）
        if (config.EnableMcp)
        {
            foreach (var prompt in _mcpPrompts.ListPrompts())
            {
                var commandText = "/" + prompt.CommandKey;
                var secondary = $"MCP · {prompt.Server}";
                var score = ComposerFuzzyMatcher.Score(match.Query, prompt.CommandKey, prompt.Name, prompt.Description, [prompt.Title ?? string.Empty, prompt.Server]);
                if (score < 0) continue;

                var hasArgs = prompt.Arguments.Count > 0;
                var argSummary = hasArgs
                    ? string.Join(", ", prompt.Arguments.Select(a => a.Required ? $"{a.Name}*" : a.Name))
                    : string.Empty;
                var description = string.IsNullOrWhiteSpace(prompt.Description)
                    ? (hasArgs ? $"参数：{argSummary}" : L("Composer.McpPrompt.DefaultDesc", "MCP 服务器提示词模板"))
                    : prompt.Description;

                scored.Add((score + 500, order++, new ComposerSuggestionItem(
                    Id: $"mcp-prompt:{prompt.Server}:{prompt.Name}",
                    Category: ComposerSuggestionCategory.McpPrompt,
                    PrimaryText: commandText,
                    SecondaryText: string.IsNullOrEmpty(argSummary) ? secondary : $"{secondary} · {argSummary}",
                    Description: description,
                    IconKey: "AthenaIconMcpPrompt",
                    RequiresArguments: hasArgs,
                    TargetKey: prompt.Server,
                    ExtraPayload: prompt.Name)));
            }
        }

        var items = scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Order)
            .Take(MaxSuggestions)
            .Select(x => x.Item)
            .ToArray();

        return new ComposerSuggestionResult(match, items, L("Composer.Popup.Header.Slash", "命令、技能与 MCP 模板"));
    }

    private ComposerSuggestionResult QuerySkillsOnly(ComposerTriggerMatch match, ComposerQueryContext context)
    {
        var config = _configService.Load();
        if (!config.EnableSkills)
        {
            return new ComposerSuggestionResult(
                match,
                [
                    new ComposerSuggestionItem(
                        Id: "skills-disabled",
                        Category: ComposerSuggestionCategory.Skill,
                        PrimaryText: L("Composer.Skills.DisabledTitle", "Skills 未启用"),
                        SecondaryText: string.Empty,
                        Description: L("Composer.Skills.DisabledHint", "请在「技能与扩展」中启用 Skills 后再使用 $ 触发"),
                        IconKey: "AthenaIconSkills",
                        IsDisabled: true,
                        DisabledReason: L("Composer.Skills.DisabledHint", "请在「技能与扩展」中启用 Skills"))
                ],
                L("Composer.Popup.Header.Dollar", "Agent Skills"));
        }

        var scored = new List<(int Score, int Order, ComposerSuggestionItem Item)>();
        var order = 0;
        AddSkillSuggestions(match.Query, context.WorkspaceDirectoryPath, "$", 800, scored, ref order);

        var items = scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Order)
            .Take(MaxSuggestions)
            .Select(x => x.Item)
            .ToArray();

        return new ComposerSuggestionResult(match, items, L("Composer.Popup.Header.Dollar", "Agent Skills"));
    }

    private void AddSkillSuggestions(
        string query,
        string? workspaceDirectory,
        string prefix,
        int baseBoost,
        List<(int Score, int Order, ComposerSuggestionItem Item)> scored,
        ref int order)
    {
        var snapshot = _skillCatalog.GetSnapshot(workspaceDirectory);
        foreach (var skill in snapshot.EffectiveSkills)
        {
            var score = ComposerFuzzyMatcher.Score(query, skill.Name, skill.SourceLabel, skill.Description);
            if (score < 0) continue;

            scored.Add((score + baseBoost, order++, new ComposerSuggestionItem(
                Id: $"skill:{skill.Name}",
                Category: ComposerSuggestionCategory.Skill,
                PrimaryText: prefix + skill.Name,
                SecondaryText: $"Skill · {skill.SourceLabel}",
                Description: skill.Description,
                IconKey: "AthenaIconSkills",
                TargetKey: skill.Name)));
        }
    }

    private ComposerSuggestionResult QueryCommandArguments(ComposerTriggerMatch match, ComposerQueryContext context)
    {
        return match.ArgumentCommandId switch
        {
            ComposerBuiltInCommands.ModelId => QueryModelOptions(match, context),
            ComposerBuiltInCommands.EffortId => QueryEffortOptions(match, context),
            ComposerBuiltInCommands.ApprovalId => QueryApprovalOptions(match, context),
            ComposerBuiltInCommands.InspectorId => QueryInspectorTabs(match),
            _ => new ComposerSuggestionResult(null, Array.Empty<ComposerSuggestionItem>(), string.Empty)
        };
    }

    private ComposerSuggestionResult QueryModelOptions(ComposerTriggerMatch match, ComposerQueryContext context)
    {
        var config = _configService.Load();
        var activeProviderId = config.AiModels.MainConversation.ProviderId;
        var activeModelId = config.AiModels.MainConversation.Model;
        var scored = new List<(int Score, int Order, ComposerSuggestionItem Item)>();
        var order = 0;

        foreach (var provider in config.AiModels.Providers)
        {
            foreach (var model in provider.Models)
            {
                if (!model.IsAvailable) continue;
                if (model.Capability is ModelCapability.Embedding or ModelCapability.Speech) continue;

                var displayName = string.IsNullOrWhiteSpace(model.DisplayName) ? model.Id : model.DisplayName;
                var score = ComposerFuzzyMatcher.Score(match.Query, model.Id, displayName, provider.DisplayName);
                if (score < 0) continue;

                var isCurrent = string.Equals(provider.Id, activeProviderId, StringComparison.Ordinal)
                    && string.Equals(model.Id, activeModelId, StringComparison.Ordinal);
                var currentBoost = isCurrent ? 250 : 0;
                var ctxNote = model.Reported?.ContextLength is > 0
                    ? $" · {model.Reported.ContextLength.Value / 1000:N0}k"
                    : string.Empty;
                var statusLabel = isCurrent
                    ? $"{provider.DisplayName}{ctxNote} · {L("Composer.Model.Current", "当前")}"
                    : $"{provider.DisplayName}{ctxNote}";

                scored.Add((score + currentBoost, order++, new ComposerSuggestionItem(
                    Id: $"model:{provider.Id}:{model.Id}",
                    Category: ComposerSuggestionCategory.ModelOption,
                    PrimaryText: model.Id,
                    SecondaryText: statusLabel,
                    Description: displayName,
                    IconKey: isCurrent ? "AthenaIconConfirm" : "AthenaIconModelProvider",
                    IsDisabled: context.IsSending,
                    DisabledReason: context.IsSending ? L("Composer.Disabled.WhileSending", "回复进行中不可切换模型") : null,
                    TargetKey: provider.Id,
                    ExtraPayload: model.Id)));
            }
        }

        var items = scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Order)
            .Take(MaxSuggestions)
            .Select(x => x.Item)
            .ToArray();

        return new ComposerSuggestionResult(match, items, L("Composer.Popup.Header.Model", "选择主对话模型"));
    }

    private ComposerSuggestionResult QueryEffortOptions(ComposerTriggerMatch match, ComposerQueryContext context)
    {
        if (!context.IsEffortAvailable || context.EffortOptions.Count == 0)
        {
            return new ComposerSuggestionResult(
                match,
                [
                    new ComposerSuggestionItem(
                        Id: "effort:unavailable",
                        Category: ComposerSuggestionCategory.EffortOption,
                        PrimaryText: L("Composer.Effort.UnavailableTitle", "当前模型不支持调节推理强度"),
                        SecondaryText: string.Empty,
                        Description: L("Composer.Disabled.EffortUnavailable", "仅 OpenRouter 目录声明了 supported_efforts 的模型允许设置档位"),
                        IconKey: "AthenaIconReasoning",
                        IsDisabled: true,
                        DisabledReason: L("Composer.Disabled.EffortUnavailable", "当前模型目录未提供可调推理档位"))
                ],
                L("Composer.Popup.Header.Effort", "选择推理强度"));
        }

        var scored = new List<(int Score, int Order, ComposerSuggestionItem Item)>();
        var order = 0;
        foreach (var opt in context.EffortOptions)
        {
            var key = opt.Value.ToString().ToLowerInvariant();
            var score = ComposerFuzzyMatcher.Score(match.Query, key, opt.Label);
            if (score < 0) continue;
            scored.Add((score + (opt.IsSelected ? 100 : 0), order++, new ComposerSuggestionItem(
                Id: $"effort:{key}",
                Category: ComposerSuggestionCategory.EffortOption,
                PrimaryText: key,
                SecondaryText: opt.IsSelected ? L("Composer.Model.Current", "当前") : string.Empty,
                Description: opt.Label,
                IconKey: opt.IsSelected ? "AthenaIconConfirm" : "AthenaIconReasoning",
                IsDisabled: context.IsSending,
                TargetKey: key)));
        }

        return new ComposerSuggestionResult(
            match,
            scored.OrderByDescending(x => x.Score).ThenBy(x => x.Order).Select(x => x.Item).ToArray(),
            L("Composer.Popup.Header.Effort", "选择推理强度"));
    }

    private ComposerSuggestionResult QueryApprovalOptions(ComposerTriggerMatch match, ComposerQueryContext context)
    {
        var scored = new List<(int Score, int Order, ComposerSuggestionItem Item)>();
        var order = 0;
        foreach (var opt in context.ApprovalOptions)
        {
            var score = ComposerFuzzyMatcher.Score(match.Query, opt.Key, opt.Title, opt.Description);
            if (score < 0) continue;
            scored.Add((score + (opt.IsSelected ? 100 : 0), order++, new ComposerSuggestionItem(
                Id: $"approval:{opt.Key}",
                Category: ComposerSuggestionCategory.ApprovalOption,
                PrimaryText: opt.Key,
                SecondaryText: opt.IsSelected ? $"{opt.Title} · {L("Composer.Model.Current", "当前")}" : opt.Title,
                Description: opt.Description,
                IconKey: opt.IsSelected ? "AthenaIconConfirm" : "AthenaIconToolApproval",
                TargetKey: opt.Key)));
        }

        return new ComposerSuggestionResult(
            match,
            scored.OrderByDescending(x => x.Score).ThenBy(x => x.Order).Select(x => x.Item).ToArray(),
            L("Composer.Popup.Header.Approval", "切换工具审批模式"));
    }

    private ComposerSuggestionResult QueryInspectorTabs(ComposerTriggerMatch match)
    {
        var tabs = new (string Key, string Label, string Desc)[]
        {
            ("overview", L("ContextInspector.Tab.Overview", "概览"), L("Composer.Inspector.Tab.Overview", "查看当前模型、策略、用量与工作区归属")),
            ("summary", L("ContextInspector.Tab.Summary", "摘要"), L("Composer.Inspector.Tab.Summary", "查看或撤销当前上下文压缩摘要")),
            ("compact", L("ContextInspector.Tab.Preview", "压缩"), L("Composer.Inspector.Tab.Compact", "查看压缩影响并手动执行压缩")),
            ("raw", L("ContextInspector.Tab.Raw", "原始上下文"), L("Composer.Inspector.Tab.Raw", "检查发给模型的原始消息序列"))
        };

        var scored = new List<(int Score, int Order, ComposerSuggestionItem Item)>();
        var order = 0;
        foreach (var tab in tabs)
        {
            var score = ComposerFuzzyMatcher.Score(match.Query, tab.Key, tab.Label, tab.Desc);
            if (score < 0) continue;
            scored.Add((score, order++, new ComposerSuggestionItem(
                Id: $"inspector:{tab.Key}",
                Category: ComposerSuggestionCategory.InspectorTabOption,
                PrimaryText: tab.Key,
                SecondaryText: tab.Label,
                Description: tab.Desc,
                IconKey: "AthenaIconContextInspector",
                TargetKey: tab.Key)));
        }

        return new ComposerSuggestionResult(
            match,
            scored.OrderByDescending(x => x.Score).ThenBy(x => x.Order).Select(x => x.Item).ToArray(),
            L("Composer.Popup.Header.Inspector", "打开上下文检查器标签页"));
    }

    private async Task<ComposerSuggestionResult> QueryAtMentionsAsync(
        ComposerTriggerMatch match, ComposerQueryContext context, CancellationToken cancellationToken)
    {
        var config = _configService.Load();
        var rawQuery = match.Query;
        var scored = new List<(int Score, int Order, ComposerSuggestionItem Item)>();
        var order = 0;

        // 判断是否有显式命名空间前缀：@kb:... / @mcp:... / @file:... / @folder:...
        var onlyKb = rawQuery.StartsWith("kb:", StringComparison.OrdinalIgnoreCase);
        var onlyMcp = rawQuery.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase);
        var onlyFiles = rawQuery.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        var onlyFolders = rawQuery.StartsWith("folder:", StringComparison.OrdinalIgnoreCase);
        var effectiveQuery = onlyKb ? rawQuery[3..]
            : onlyMcp ? rawQuery[4..]
            : onlyFiles ? rawQuery[5..]
            : onlyFolders ? rawQuery[7..]
            : rawQuery;

        var scopeDirs = CollectScopeDirectories(context.WorkspaceDirectoryPath, context.MountedDirectories);
        var hasScope = scopeDirs.Count > 0;
        var primaryGitDir = scopeDirs.FirstOrDefault();

        // 1) @diff（Git 变更快照：工作区或首个已挂载 Git 目录）
        if (!onlyKb && !onlyMcp && !onlyFiles && !onlyFolders && hasScope)
        {
            var diffScore = ComposerFuzzyMatcher.Score(effectiveQuery, "diff", "git", L("Composer.Mention.Diff.Desc", "附带当前工作区 Git 未提交变更摘要与差异"), ["git-diff", "changes"]);
            if (diffScore >= 0 && await _workspaceIndex.IsGitRepositoryAsync(primaryGitDir, cancellationToken).ConfigureAwait(false))
            {
                scored.Add((diffScore + 950, order++, new ComposerSuggestionItem(
                    Id: "at:diff",
                    Category: ComposerSuggestionCategory.GitDiff,
                    PrimaryText: "@diff",
                    SecondaryText: "Git",
                    Description: L("Composer.Mention.Diff.Desc", "附带当前工作区 Git 未提交变更摘要与差异"),
                    IconKey: "AthenaIconGitDiff",
                    TargetKey: "diff")));
            }
        }

        // 2) 本地绝对路径浏览（支持无工作区/漫游会话输入 @/ 或 @~/ 即时定位任意文件/目录）
        var looksLikeLocalPath = !onlyKb && !onlyMcp && IsLocalPathPrefix(effectiveQuery);
        if (looksLikeLocalPath)
        {
            var sensitive = SensitiveLocations.From(config.FileSystemPolicy, _configService.ConfigFilePath);
            var localEntries = await _workspaceIndex.BrowseLocalPathAsync(effectiveQuery, sensitive, cancellationToken).ConfigureAwait(false);
            foreach (var entry in localEntries)
            {
                if (onlyFiles && entry.IsDirectory) continue;
                if (onlyFolders && !entry.IsDirectory) continue;
                var kindBoost = entry.IsDirectory ? (onlyFolders ? 880 : 760) : 820;
                scored.Add((kindBoost, order++, new ComposerSuggestionItem(
                    Id: (entry.IsDirectory ? "at:folder:" : "at:file:") + entry.FullPath,
                    Category: entry.IsDirectory ? ComposerSuggestionCategory.WorkspaceFolder : ComposerSuggestionCategory.WorkspaceFile,
                    PrimaryText: "@" + entry.RelativePath + (entry.IsDirectory ? "/" : string.Empty),
                    SecondaryText: entry.IsDirectory ? L("Composer.Mention.Folder", "目录") : FormatSize(entry.SizeBytes),
                    Description: entry.FullPath,
                    IconKey: entry.IsDirectory ? "AthenaIconWorkspace" : "AthenaIconOpenFile",
                    TargetKey: entry.FullPath,
                    ExtraPayload: entry.RelativePath)));
            }
        }

        // 3) 工作区与已挂载目录联合索引
        if (!onlyKb && !onlyMcp && hasScope && !looksLikeLocalPath)
        {
            var entries = await _workspaceIndex.GetEntriesForScopesAsync(scopeDirs, cancellationToken).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                if (onlyFiles && entry.IsDirectory) continue;
                if (onlyFolders && !entry.IsDirectory) continue;

                var score = ComposerFuzzyMatcher.Score(effectiveQuery, entry.RelativePath, Path.GetFileName(entry.RelativePath));
                if (score < 0) continue;

                // 文件略优先于目录（除非显式 @folder:）
                var kindBoost = entry.IsDirectory ? (onlyFolders ? 700 : 520) : 640;
                scored.Add((score + kindBoost, order++, new ComposerSuggestionItem(
                    Id: (entry.IsDirectory ? "at:folder:" : "at:file:") + entry.RelativePath,
                    Category: entry.IsDirectory ? ComposerSuggestionCategory.WorkspaceFolder : ComposerSuggestionCategory.WorkspaceFile,
                    PrimaryText: "@" + entry.RelativePath + (entry.IsDirectory ? "/" : string.Empty),
                    SecondaryText: entry.IsDirectory ? L("Composer.Mention.Folder", "目录") : FormatSize(entry.SizeBytes),
                    Description: entry.RelativePath,
                    IconKey: entry.IsDirectory ? "AthenaIconWorkspace" : "AthenaIconOpenFile",
                    TargetKey: entry.FullPath,
                    ExtraPayload: entry.RelativePath)));
            }
        }

        // 3) 知识库条目（@kb 或模糊搜索知识库文件）
        if (!onlyMcp && !onlyFiles && !onlyFolders)
        {
            await AddKnowledgeBaseSuggestionsAsync(effectiveQuery, onlyKb, scored, order, cancellationToken).ConfigureAwait(false);
            order = scored.Count;
        }

        // 4) MCP Resources（@mcp:<server>:<resource>）
        if (!onlyKb && !onlyFiles && !onlyFolders && config.EnableMcp)
        {
            foreach (var resource in _mcpResources.ListResources())
            {
                var display = $"@mcp:{resource.Server}:{resource.Name}";
                var score = ComposerFuzzyMatcher.Score(
                    onlyMcp ? effectiveQuery : rawQuery,
                    $"{resource.Server}:{resource.Name}",
                    resource.Uri,
                    resource.Description,
                    [resource.Title ?? string.Empty, "mcp"]);
                if (score < 0) continue;

                scored.Add((score + (onlyMcp ? 850 : 560), order++, new ComposerSuggestionItem(
                    Id: $"at:mcp:{resource.Server}:{resource.Uri}",
                    Category: ComposerSuggestionCategory.McpResource,
                    PrimaryText: display,
                    SecondaryText: $"MCP · {resource.Server}",
                    Description: string.IsNullOrWhiteSpace(resource.Description) ? resource.Uri : resource.Description,
                    IconKey: "AthenaIconMcpResource",
                    TargetKey: resource.Server,
                    ExtraPayload: resource.Uri)));
            }
        }

        var items = scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Order)
            .Take(MaxSuggestions)
            .Select(x => x.Item)
            .ToArray();

        return new ComposerSuggestionResult(match, items, L("Composer.Popup.Header.At", "引用文件、Git 变更、知识库与 MCP 资源"));
    }

    private async Task AddKnowledgeBaseSuggestionsAsync(
        string query,
        bool explicitKbNamespace,
        List<(int Score, int Order, ComposerSuggestionItem Item)> scored,
        int orderStart,
        CancellationToken cancellationToken)
    {
        var order = orderStart;
        var kbRoot = _knowledgeBase.KnowledgeBasePath;
        var seenRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 当用户显式输入 @kb:<关键词> 且至少 2 字时，优先跑混合检索
        if (explicitKbNamespace && query.Trim().Length >= 2)
        {
            try
            {
                var hits = await _knowledgeBase.SearchAsync(query.Trim(), maxResults: 8).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var hit in hits)
                {
                    var rel = hit.FilePath.Replace('\\', '/');
                    if (Path.IsPathRooted(rel) && !string.IsNullOrEmpty(kbRoot))
                    {
                        rel = Path.GetRelativePath(kbRoot, rel).Replace('\\', '/');
                    }
                    if (!seenRelativePaths.Add(rel)) continue;
                    var fullPath = Path.IsPathRooted(hit.FilePath) ? hit.FilePath : Path.Combine(kbRoot, rel);
                    scored.Add((920 + (int)(hit.RelevanceScore * 100), order++, new ComposerSuggestionItem(
                        Id: $"at:kb:{rel}",
                        Category: ComposerSuggestionCategory.KnowledgeBase,
                        PrimaryText: $"@kb:{rel}",
                        SecondaryText: L("Composer.Mention.KbMatch", "知识库命中"),
                        Description: TruncateOneLine(hit.Snippet, 90),
                        IconKey: "AthenaIconKnowledgeBase",
                        TargetKey: fullPath,
                        ExtraPayload: rel)));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Knowledge base search during @kb autocomplete failed; falling back to filename listing");
            }
        }

        // 文件列表模糊匹配（支持无 Embedding 配置时也可零延迟选择记忆文件）
        if (Directory.Exists(kbRoot))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(kbRoot, "*.md", SearchOption.AllDirectories).Take(400))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(kbRoot, file).Replace('\\', '/');
                    if (!seenRelativePaths.Add(rel)) continue;
                    var matchTarget = explicitKbNamespace ? rel : "kb:" + rel;
                    var score = ComposerFuzzyMatcher.Score(query, matchTarget, Path.GetFileNameWithoutExtension(rel));
                    if (score < 0) continue;

                    scored.Add((score + (explicitKbNamespace ? 820 : 500), order++, new ComposerSuggestionItem(
                        Id: $"at:kb:{rel}",
                        Category: ComposerSuggestionCategory.KnowledgeBase,
                        PrimaryText: $"@kb:{rel}",
                        SecondaryText: L("Composer.Mention.Kb", "知识库"),
                        Description: rel,
                        IconKey: "AthenaIconKnowledgeBase",
                        TargetKey: file,
                        ExtraPayload: rel)));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug(ex, "Failed to enumerate knowledge base files for @kb autocomplete");
            }
        }
    }

    private string L(string key, string fallback) => _localization.GetString(key, fallback);

    private static IReadOnlyList<string> CollectScopeDirectories(string? workspaceDir, IReadOnlyList<string>? mountedDirs)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(workspaceDir) && Directory.Exists(workspaceDir) && seen.Add(workspaceDir))
            list.Add(workspaceDir);
        if (mountedDirs != null)
        {
            foreach (var dir in mountedDirs)
            {
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && seen.Add(dir))
                    list.Add(dir);
            }
        }
        return list;
    }

    private static bool IsLocalPathPrefix(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        var q = query.Trim();
        if (q.StartsWith('/') || q.StartsWith("~/", StringComparison.Ordinal) || q == "~") return true;
        return q.Length >= 3 && char.IsAsciiLetter(q[0]) && q[1] == ':' && (q[2] == '\\' || q[2] == '/');
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    private static string TruncateOneLine(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= maxChars ? single : single[..(maxChars - 1)] + "…";
    }
}
