using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Mcp;
using Athena.UI.Services.SubAgents;
using Serilog;

namespace Athena.UI.Services.Functions;

/// <summary>
/// 统一工具目录元工具实现（完整替代旧 <c>McpDiscoveryFunctions</c> 与 <c>OfficeToolRelevance</c> 启发式）。
/// 主对话静态前缀只声明精简核心工具 + 本类提供的 3 个元工具，跨轮零抖动以最大化 Prompt Cache 命中率：
///   <c>search_tools</c>    — 检索内置低频工具与外部 MCP 工具（仅返回名称、分类、只读标记与一句摘要）
///   <c>get_tool_schema</c> — 一次批量拉取 1–8 个工具的完整 JSON Schema 与详细说明
///   <c>invoke_tool</c>     — 统一调用入口（内置工具在 <c>FunctionRegistry.ExecuteAsync</c> 审批前透明解包）
/// </summary>
public sealed class ToolCatalogFunctions
{
    public const int DefaultSearchLimit = 30;
    public const int MaxSearchLimit = 200;
    public const int MaxBatchSchemaNames = 8;
    public const int SummaryCharLimit = 140;

    public const string SearchToolsName = "search_tools";
    public const string GetToolSchemaName = "get_tool_schema";
    public const string InvokeToolName = "invoke_tool";

    /// <summary>主对话常驻直调的核心内置工具名集合（不含 34 个延迟目录工具）。</summary>
    public static readonly IReadOnlySet<string> CoreBuiltInTools = new[]
    {
        // 统一目录元工具 (3)
        SearchToolsName, GetToolSchemaName, InvokeToolName,
        // 高频文件系统 (9)
        "read_system_file", "write_system_file", "modify_system_file",
        "list_system_directory", "search_in_directory", "search_in_file",
        "get_file_info", "create_directory", "delete_system_file",
        // 终端与后台任务 (2)
        "execute_terminal_command", "manage_background_jobs",
        // 记忆检索与联网搜索 (2)
        "recall_from_memory", "web_search",
        // 编排、技能、人机澄清与多步任务看板 (5)
        "ask_user", "update_steps", "dispatch_subagents", "execute_program", "activate_skill"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>禁止经 invoke_tool 递归包装的目标工具，防止套娃或规避直接协议约束。</summary>
    public static readonly IReadOnlySet<string> ForbiddenInvokeTargets = new[]
    {
        SearchToolsName, GetToolSchemaName, InvokeToolName, "execute_program", "ask_user", "update_steps"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Office OOXML 15 个内置工具名（受 AppConfig.OfficeToolsMode != Off 开关管辖）。</summary>
    public static readonly IReadOnlySet<string> OfficeToolNames = new[]
    {
        "inspect_spreadsheet", "create_spreadsheet", "edit_spreadsheet",
        "modify_spreadsheet_structure", "convert_spreadsheet", "validate_spreadsheet",
        "inspect_document", "create_document", "edit_document",
        "convert_document", "validate_document",
        "inspect_presentation", "create_presentation", "edit_presentation", "validate_presentation"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>延迟内置工具的分类与中英文检索标签（34 个内置工具全覆盖）。</summary>
    public static readonly IReadOnlyDictionary<string, (string Category, string[] Tags)> DeferredBuiltInMetadata =
        new Dictionary<string, (string Category, string[] Tags)>(StringComparer.OrdinalIgnoreCase)
        {
            // Office - Spreadsheet (6)
            ["inspect_spreadsheet"] = ("office", ["excel", "xlsx", "spreadsheet", "workbook", "sheet", "csv", "表格", "工作簿", "工作表", "报表", "read"]),
            ["create_spreadsheet"] = ("office", ["excel", "xlsx", "spreadsheet", "workbook", "表格", "工作簿", "报表", "create"]),
            ["edit_spreadsheet"] = ("office", ["excel", "xlsx", "spreadsheet", "cell", "formula", "表格", "单元格", "公式", "edit"]),
            ["modify_spreadsheet_structure"] = ("office", ["excel", "xlsx", "spreadsheet", "row", "column", "sheet", "表格", "行列", "结构"]),
            ["convert_spreadsheet"] = ("office", ["excel", "xlsx", "csv", "export", "convert", "表格", "导出", "转换"]),
            ["validate_spreadsheet"] = ("office", ["excel", "xlsx", "spreadsheet", "validate", "check", "表格", "校验"]),
            // Office - Document (5)
            ["inspect_document"] = ("office", ["word", "docx", "document", "文档", "文稿", "报告", "简历", "公文", "read"]),
            ["create_document"] = ("office", ["word", "docx", "document", "文档", "文稿", "报告", "简历", "公文", "create"]),
            ["edit_document"] = ("office", ["word", "docx", "document", "文档", "文稿", "修改", "edit"]),
            ["convert_document"] = ("office", ["word", "docx", "document", "markdown", "convert", "文档", "转换", "导出"]),
            ["validate_document"] = ("office", ["word", "docx", "document", "validate", "check", "文档", "校验"]),
            // Office - Presentation (4)
            ["inspect_presentation"] = ("office", ["ppt", "pptx", "powerpoint", "slide", "deck", "幻灯片", "演示文稿", "演示稿", "read"]),
            ["create_presentation"] = ("office", ["ppt", "pptx", "powerpoint", "slide", "deck", "幻灯片", "演示文稿", "演示稿", "create"]),
            ["edit_presentation"] = ("office", ["ppt", "pptx", "powerpoint", "slide", "deck", "幻灯片", "演示文稿", "修改", "edit"]),
            ["validate_presentation"] = ("office", ["ppt", "pptx", "powerpoint", "slide", "validate", "幻灯片", "演示文稿", "校验"]),
            // Document parsing & outline (2)
            ["get_document_outline"] = ("document", ["outline", "toc", "heading", "pdf", "docx", "xlsx", "pptx", "markdown", "大纲", "目录", "结构"]),
            ["parse_office_document"] = ("document", ["parse", "pdf", "doc", "ppt", "xls", "mineru", "文档解析", "提取"]),
            // Low-frequency filesystem (2)
            ["move_system_file"] = ("filesystem", ["move", "rename", "mv", "移动", "重命名", "文件"]),
            ["copy_system_file"] = ("filesystem", ["copy", "cp", "duplicate", "复制", "拷贝", "文件"]),
            // Cron / scheduled tasks (5)
            ["create_task"] = ("cron", ["cron", "schedule", "timer", "recurring", "automation", "定时", "计划任务", "创建"]),
            ["update_task"] = ("cron", ["cron", "schedule", "update", "modify", "定时", "计划任务", "修改"]),
            ["cancel_task"] = ("cron", ["cron", "schedule", "cancel", "delete", "remove", "定时", "计划任务", "取消", "删除"]),
            ["list_tasks"] = ("cron", ["cron", "schedule", "list", "query", "定时", "计划任务", "列表", "查看"]),
            ["run_task_now"] = ("cron", ["cron", "schedule", "run", "trigger", "now", "定时", "计划任务", "立即运行"]),
            // Knowledge write (1)
            ["create_new_memory"] = ("memory", ["memory", "knowledge", "kb", "save", "remember", "note", "记忆", "知识库", "保存"]),
            // Web fetch, image generation, desktop/browser computer use (3)
            ["fetch_url_to_file"] = ("web", ["download", "fetch", "http", "url", "save", "curl", "下载", "抓取", "网页"]),
            ["generate_image"] = ("media", ["image", "picture", "draw", "illustration", "art", "生图", "画图", "图像", "图片"]),
            ["run_computer_task"] = ("desktop", ["computer", "browser", "gui", "click", "desktop", "screen", "window", "桌面", "浏览器", "点击", "自动化"]),
            // Self-configuration (2)
            ["view_self_configuration"] = ("config", ["config", "settings", "preferences", "view", "配置", "设置", "查看"]),
            ["modify_self_configuration"] = ("config", ["config", "settings", "preferences", "modify", "update", "配置", "设置", "修改"]),
            // MCP server admin (3)
            ["mcp_add_server"] = ("mcp-admin", ["mcp", "server", "connector", "add", "install", "连接器", "服务器", "新增"]),
            ["mcp_import_json"] = ("mcp-admin", ["mcp", "server", "connector", "import", "json", "连接器", "导入"]),
            ["mcp_remove_server"] = ("mcp-admin", ["mcp", "server", "connector", "remove", "delete", "连接器", "移除", "删除"]),
            // Skill resources & authoring (2)
            ["read_skill_resource"] = ("skills", ["skill", "resource", "reference", "template", "script", "技能", "资源", "模板"]),
            ["create_or_update_skill"] = ("skills", ["skill", "create", "author", "workflow", "save", "技能", "创建", "保存", "沉淀"]),
            // Cross-mode read-only conversation archive tools (3, Peripatos / Reflection)
            ["list_conversations"] = ("history", ["conversation", "history", "archive", "sessions", "workspace", "peripatos", "历史", "会话", "归档", "列表"]),
            ["search_conversations"] = ("history", ["conversation", "history", "search", "find", "archive", "历史", "会话", "搜索", "查找"]),
            ["read_conversation"] = ("history", ["conversation", "history", "read", "messages", "summary", "历史", "会话", "读取", "摘要"]),
            // Glaux eternal memory, notes & cross-mode orchestration tools (13, GlauxAutonomous only)
            ["glaux_recall_history"] = ("glaux", ["glaux", "recall", "memory", "history", "search", "回忆", "历史", "检索"]),
            ["glaux_read_history_slice"] = ("glaux", ["glaux", "recall", "history", "slice", "verbatim", "回忆", "原文", "切片"]),
            ["glaux_save_note"] = ("glaux", ["glaux", "note", "reminder", "todo", "mapping", "备忘", "提醒", "待办"]),
            ["glaux_list_notes"] = ("glaux", ["glaux", "note", "reminder", "list", "备忘", "提醒", "列表"]),
            ["glaux_manage_note"] = ("glaux", ["glaux", "note", "complete", "delete", "备忘", "完成", "删除"]),
            ["glaux_resolve_workspace"] = ("glaux", ["glaux", "workspace", "intent", "route", "工作区", "项目", "识别"]),
            ["glaux_dispatch_sessions"] = ("glaux", ["glaux", "session", "dispatch", "ergasterion", "peripatos", "调度", "新建会话"]),
            ["glaux_continue_session"] = ("glaux", ["glaux", "session", "continue", "follow-up", "续跑", "跟进会话"]),
            ["glaux_adopt_session"] = ("glaux", ["glaux", "session", "adopt", "mark", "接管", "标记会话"]),
            ["glaux_delete_session"] = ("glaux", ["glaux", "session", "delete", "recycle", "删除会话", "回收站"]),
            ["glaux_create_workspace"] = ("glaux", ["glaux", "workspace", "create", "project", "新建工作区", "新建项目"]),
            ["glaux_delete_workspace"] = ("glaux", ["glaux", "workspace", "delete", "recycle", "删除工作区", "回收站"]),
            ["glaux_restore_recycled"] = ("glaux", ["glaux", "restore", "undo", "recycle", "恢复", "还原", "回收站"]),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly Func<bool, IReadOnlyList<ToolCatalogEntry>> _builtInProvider;
    private readonly IMcpToolHost? _mcpHost;
    private readonly Func<bool> _isMcpEnabled;
    private readonly ILogger _logger;

    public ToolCatalogFunctions(
        Func<bool, IReadOnlyList<ToolCatalogEntry>>? builtInProvider,
        IMcpToolHost? mcpHost,
        Func<bool>? isMcpEnabled,
        ILogger logger)
    {
        _builtInProvider = builtInProvider ?? (_ => []);
        _mcpHost = mcpHost;
        _isMcpEnabled = isMcpEnabled ?? (() => mcpHost != null);
        _logger = logger.ForContext<ToolCatalogFunctions>();
    }

    public static bool IsCoreTool(string name) => CoreBuiltInTools.Contains(name);

    public static bool IsForbiddenInvokeTarget(string name) => ForbiddenInvokeTargets.Contains(name);

    public static bool IsMcpToolName(string name)
        => !string.IsNullOrEmpty(name) && name.StartsWith(McpToolNameEncoder.Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>获取当前可见的全部延迟工具条目（内置低频 + 外部 MCP，按名称稳定排序）。</summary>
    public IReadOnlyList<ToolCatalogEntry> ListAllEntries(bool readOnlyOnly)
    {
        var items = new List<ToolCatalogEntry>(_builtInProvider(readOnlyOnly));
        if (!readOnlyOnly && _mcpHost != null && _isMcpEnabled())
        {
            foreach (var desc in _mcpHost.ListTools())
            {
                items.Add(new ToolCatalogEntry(
                    Name: desc.FullyQualifiedName,
                    Source: "mcp",
                    Category: "mcp",
                    Summary: Summarize(desc.Description),
                    Description: desc.Description,
                    InputSchema: desc.InputSchema,
                    OutputSchema: desc.OutputSchema,
                    ReadOnly: false,
                    Server: desc.Server,
                    Tags: [desc.Server, desc.OriginalName]));
            }
        }
        items.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
        return items;
    }

    /// <summary>构建静态系统提示词用的稳定排序目录摘要。</summary>
    public ToolCatalogSummary BuildSummary(bool readOnlyOnly)
    {
        var builtIn = _builtInProvider(readOnlyOnly);
        var categories = builtIn
            .GroupBy(e => e.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.Count()))
            .ToArray();

        var servers = !readOnlyOnly && _mcpHost != null && _isMcpEnabled()
            ? _mcpHost.ListTools()
                .Select(d => d.Server?.Trim() ?? string.Empty)
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();

        return new ToolCatalogSummary(categories, servers);
    }

    /// <summary>参数：<c>{ query?: string, category?: string, source?: "all"|"builtin"|"mcp", server?: string, limit?: int }</c></summary>
    public Task<FunctionResult> SearchToolsAsync(
        string? query = null,
        string? category = null,
        string? source = null,
        string? server = null,
        int? limit = null)
    {
        var readOnlyOnly = ToolApprovalContext.CurrentIsReadOnlyTurn;
        var all = ListAllEntries(readOnlyOnly);
        IEnumerable<ToolCatalogEntry> filtered = all;

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "all" : source.Trim().ToLowerInvariant();
        if (normalizedSource is not ("all" or "builtin" or "mcp"))
        {
            return Task.FromResult(FunctionResult.FailureResult(
                $"Invalid 'source' value '{source}'. Expected 'all', 'builtin', or 'mcp'."));
        }
        if (normalizedSource != "all")
        {
            filtered = filtered.Where(e => string.Equals(e.Source, normalizedSource, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(category))
        {
            var cat = category.Trim();
            filtered = filtered.Where(e => string.Equals(e.Category, cat, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(server))
        {
            var srv = server.Trim();
            filtered = filtered.Where(e => string.Equals(e.Server, srv, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var tokens = query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            filtered = filtered.Where(e => tokens.All(token => MatchesToken(e, token)));
        }

        var matched = filtered.ToList();
        var effectiveLimit = Math.Clamp(limit ?? DefaultSearchLimit, 1, MaxSearchLimit);
        var page = matched.Take(effectiveLimit).ToList();

        var summary = BuildSummary(readOnlyOnly);
        var payload = new
        {
            readOnlyTurn = readOnlyOnly,
            categories = summary.BuiltInCategories.ToDictionary(c => c.Category, c => c.Count),
            mcpServers = summary.McpServers,
            total = matched.Count,
            catalogTotal = all.Count,
            returned = page.Count,
            tools = page.Select(e => new
            {
                name = e.Name,
                source = e.Source,
                category = e.Category,
                server = e.Server,
                readOnly = e.ReadOnly,
                summary = e.Summary
            }).ToArray(),
            hint = "Call get_tool_schema with one or up to 8 tool names before calling invoke_tool(name, arguments)."
        };

        return Task.FromResult(FunctionResult.SuccessResult(
            $"found {page.Count}/{matched.Count} catalog tool(s)",
            payload));
    }

    /// <summary>参数：<c>{ names?: string | string[], name?: string }</c>，一次批量拉取 1–8 个工具的完整 Schema。</summary>
    public Task<FunctionResult> GetToolSchemaAsync(JsonElement names, string? name = null)
    {
        var requested = new List<string>();
        if (names.ValueKind == JsonValueKind.String)
        {
            var single = names.GetString()?.Trim();
            if (!string.IsNullOrEmpty(single)) requested.Add(single);
        }
        else if (names.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in names.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                {
                    return Task.FromResult(FunctionResult.FailureResult("Every entry in 'names' must be a tool name string."));
                }
                var item = elem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(item)) requested.Add(item);
            }
        }
        else if (names.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            return Task.FromResult(FunctionResult.FailureResult("'names' must be a tool name string or an array of tool name strings."));
        }

        if (requested.Count == 0 && !string.IsNullOrWhiteSpace(name))
        {
            requested.Add(name.Trim());
        }

        if (requested.Count == 0)
        {
            return Task.FromResult(FunctionResult.FailureResult("Provide 'names' (a tool name string or an array of 1–8 tool names)."));
        }

        var distinct = requested.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count > MaxBatchSchemaNames)
        {
            return Task.FromResult(FunctionResult.FailureResult(
                $"At most {MaxBatchSchemaNames} tool schemas may be fetched per call (requested {distinct.Count})."));
        }

        var readOnlyOnly = ToolApprovalContext.CurrentIsReadOnlyTurn;
        var index = ListAllEntries(readOnlyOnly)
            .ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);

        var schemas = new List<object>();
        var notFound = new List<string>();
        foreach (var target in distinct)
        {
            if (index.TryGetValue(target, out var entry))
            {
                schemas.Add(new
                {
                    name = entry.Name,
                    source = entry.Source,
                    category = entry.Category,
                    server = entry.Server,
                    readOnly = entry.ReadOnly,
                    description = entry.Description,
                    inputSchema = entry.InputSchema,
                    outputSchema = entry.OutputSchema
                });
            }
            else
            {
                notFound.Add(target);
            }
        }

        if (schemas.Count == 0)
        {
            return Task.FromResult(FunctionResult.FailureResult(
                $"未找到目录工具：{string.Join(", ", notFound)}。请先调用 search_tools 确认名称与当前回合可用性。"));
        }

        return Task.FromResult(FunctionResult.SuccessResult("ok", new
        {
            schemas,
            notFound = notFound.Count > 0 ? notFound : null
        }));
    }

    /// <summary>执行外部 MCP 工具（必须在 FunctionRegistry 审批闸门放行后调用）。</summary>
    public async Task<FunctionResult> InvokeMcpToolAsync(string fqName, JsonElement normalizedArgs)
    {
        if (_mcpHost == null || !_isMcpEnabled())
        {
            return FunctionResult.FailureResult("MCP 扩展当前未启用。");
        }

        var desc = _mcpHost.Find(fqName);
        if (desc == null)
        {
            return FunctionResult.FailureResult($"未找到 MCP 工具 `{fqName}`。请先调用 search_tools(source=\"mcp\") 确认名称。");
        }

        var ct = ToolExecutionContext.CurrentCancellationToken;
        try
        {
            var result = await _mcpHost.CallToolAsync(fqName, normalizedArgs, ct).ConfigureAwait(false);
            if (result.IsError)
                return FunctionResult.FailureResult($"MCP 工具 `{fqName}` 返回错误：{result.Content}");

            return FunctionResult.SuccessResult("ok", new { content = result.Content });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.Information("MCP tool {Name} interrupted by user stop request", fqName);
            return FunctionResult.FailureResult($"MCP tool '{fqName}' was interrupted by the user.", new
            {
                stopReason = "user_stopped",
                tool = fqName
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "MCP tool {Name} threw", fqName);
            return FunctionResult.FailureResult($"MCP 工具 `{fqName}` 执行异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 解包 <c>invoke_tool</c> 的参数 JSON（单一真源：供 FunctionRegistry、ToolRiskClassifier、
    /// ToolCallParallelism、ApprovalReviewEvidence 与 ToolCallDisplay 共同调用）。
    /// </summary>
    public static bool TryUnwrapInvokeTool(
        string? argumentsJson,
        out string targetName,
        out string normalizedArgsJson,
        out JsonElement normalizedArgs,
        out string? error)
    {
        targetName = string.Empty;
        normalizedArgsJson = "{}";
        normalizedArgs = default;
        error = null;

        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            error = "invoke_tool requires a JSON object with 'name' and 'arguments'.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "invoke_tool arguments must be a JSON object.";
                return false;
            }
            return TryUnwrapInvokeTool(doc.RootElement, out targetName, out normalizedArgsJson, out normalizedArgs, out error);
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON arguments for invoke_tool: {ex.Message}";
            return false;
        }
    }

    public static bool TryUnwrapInvokeTool(
        JsonElement outerArgs,
        out string targetName,
        out string normalizedArgsJson,
        out JsonElement normalizedArgs,
        out string? error)
    {
        targetName = string.Empty;
        normalizedArgsJson = "{}";
        normalizedArgs = default;
        error = null;

        if (outerArgs.ValueKind != JsonValueKind.Object)
        {
            error = "invoke_tool arguments must be a JSON object.";
            return false;
        }

        JsonElement nameElem = default;
        JsonElement innerElem = default;
        var hasName = false;
        var hasInner = false;
        foreach (var prop in outerArgs.EnumerateObject())
        {
            if (string.Equals(prop.Name, "name", StringComparison.OrdinalIgnoreCase))
            {
                nameElem = prop.Value;
                hasName = true;
            }
            else if (string.Equals(prop.Name, "arguments", StringComparison.OrdinalIgnoreCase))
            {
                innerElem = prop.Value;
                hasInner = true;
            }
        }

        if (!hasName || nameElem.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nameElem.GetString()))
        {
            error = "The 'name' parameter is required and must be a non-empty tool name string.";
            return false;
        }

        targetName = nameElem.GetString()!.Trim();
        if (!hasInner)
        {
            error = "The 'arguments' parameter is required. Pass {} for a no-argument tool.";
            return false;
        }

        if (!TryNormalizeArguments(innerElem, out normalizedArgs, out error))
        {
            return false;
        }

        normalizedArgsJson = normalizedArgs.GetRawText();
        return true;
    }

    /// <summary>
    /// 把模型传入的 arguments 统一成 JSON 对象元素：
    /// - Object → 原样克隆。
    /// - Null/Undefined → 空对象 {}。
    /// - 非空字符串 → 尝试按 JSON 解析为对象，否则报错引导模型修正（弱模型兼容）。
    /// </summary>
    public static bool TryNormalizeArguments(JsonElement arguments, out JsonElement normalized, out string? error)
    {
        error = null;
        switch (arguments.ValueKind)
        {
            case JsonValueKind.Object:
                normalized = arguments.Clone();
                return true;

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                normalized = EmptyObject();
                return true;

            case JsonValueKind.String:
                var s = arguments.GetString();
                if (string.IsNullOrWhiteSpace(s))
                {
                    normalized = default;
                    error = "参数 `arguments` 不能为空；无参工具请显式传入 {}。";
                    return false;
                }
                try
                {
                    using var doc = JsonDocument.Parse(s);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        normalized = default;
                        error = "参数 `arguments` 必须是一个 JSON 对象（如 {\"path\":\"a.xlsx\"}）。请勿传入数组或标量。";
                        return false;
                    }
                    normalized = doc.RootElement.Clone();
                    return true;
                }
                catch (JsonException)
                {
                    normalized = default;
                    error = "参数 `arguments` 是字符串但不是合法 JSON。请直接传对象，例如 {\"path\":\"a.xlsx\"}。";
                    return false;
                }

            default:
                normalized = default;
                error = "参数 `arguments` 必须是 JSON 对象（如 {\"path\":\"a.xlsx\"}）。";
                return false;
        }
    }

    public static string Summarize(string? description)
    {
        if (string.IsNullOrEmpty(description)) return string.Empty;
        var firstLine = description.Split('\n', 2)[0].Trim();
        return firstLine.Length <= SummaryCharLimit
            ? firstLine
            : firstLine[..(SummaryCharLimit - 1)] + "…";
    }

    private static bool MatchesToken(ToolCatalogEntry entry, string token)
    {
        if (entry.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
            || entry.Category.Contains(token, StringComparison.OrdinalIgnoreCase)
            || entry.Description.Contains(token, StringComparison.OrdinalIgnoreCase)
            || (entry.Server?.Contains(token, StringComparison.OrdinalIgnoreCase) == true))
        {
            return true;
        }
        if (entry.Tags != null)
        {
            foreach (var tag in entry.Tags)
            {
                if (tag.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    private static JsonElement EmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }
}
