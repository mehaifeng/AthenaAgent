using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Shell;

namespace Athena.UI.Services.Glaux;

/// <summary>
/// Glaux 极简状态文本格式化器（纯 C#、零 UI 依赖）：
/// 将底层工具函数名与参数转化为自然克制的「人话动作 + 目标 + 实时计时」，
/// 彻底避免在个人助理对话流中裸露英文 snake_case 工具名或冗长路径。
/// </summary>
public static class GlauxActivityFormatter
{
    private const int MaxTargetChars = 24;

    public static bool IsEnglishLocale(ILocalizationService? localization)
    {
        if (localization != null)
            return localization.CurrentLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase);

        return false;
    }

    /// <summary>将当前正在执行的工具调用格式化为「人话动作 + 目标」（不含计时后缀）。</summary>
    public static string FormatRunningAction(
        string? toolName,
        string? argumentsJson,
        ILocalizationService? localization = null)
        => FormatRunningAction(toolName, argumentsJson, IsEnglishLocale(localization));

    /// <summary>将当前正在执行的工具调用格式化为「人话动作 + 目标」（不含计时后缀）。</summary>
    public static string FormatRunningAction(string? toolName, string? argumentsJson, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return isEnglish ? "Working" : "正在处理中";

        var (effectiveName, args) = UnwrapInvokeTool(toolName.Trim(), ParseObject(argumentsJson));

        if (TryExtractMcpServer(effectiveName, out var serverName))
        {
            return isEnglish
                ? $"Using {serverName} extension"
                : $"正在调用 {serverName} 扩展";
        }

        var lower = effectiveName.ToLowerInvariant();
        return isEnglish
            ? FormatRunningEnglish(lower, args)
            : FormatRunningChinese(lower, args);
    }

    /// <summary>为单个已完成步骤生成简短人话描述（用于仅执行 1 步时的浅灰摘要行）。</summary>
    public static string FormatSingleStepSummary(
        string? toolName,
        string? argumentsJson,
        ILocalizationService? localization = null)
        => FormatSingleStepSummary(toolName, argumentsJson, IsEnglishLocale(localization));

    public static string FormatSingleStepSummary(string? toolName, string? argumentsJson, bool isEnglish)
    {
        var running = FormatRunningAction(toolName, argumentsJson, isEnglish);
        if (!isEnglish && running.StartsWith("正在", StringComparison.Ordinal))
            return running[2..];

        return FormatActionCategoryName(toolName, argumentsJson, isEnglish);
    }

    /// <summary>将工具名映射为紧凑人话动作短名（用于多步汇总与历史记录展示）。</summary>
    public static string FormatActionCategoryName(
        string? toolName,
        string? argumentsJson = null,
        bool isEnglish = false)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return isEnglish ? "task" : "相关操作";

        var (effectiveName, _) = UnwrapInvokeTool(toolName.Trim(), ParseObject(argumentsJson));

        if (TryExtractMcpServer(effectiveName, out var serverName))
            return isEnglish ? $"{serverName} extension" : $"调用 {serverName} 扩展";

        var lower = effectiveName.ToLowerInvariant();
        return isEnglish ? CategoryNameEnglish(lower) : CategoryNameChinese(lower);
    }

    /// <summary>拼装多步已完成摘要行（按实际总步数计数，绝不因同名去重丢步数）。</summary>
    public static string FormatCompletedSummary(
        IReadOnlyList<string> distinctCategoryNames,
        int totalSteps,
        string? singleStepDetail = null,
        bool isEnglish = false)
    {
        if (totalSteps <= 0) return string.Empty;

        if (totalSteps == 1)
        {
            var detail = !string.IsNullOrWhiteSpace(singleStepDetail)
                ? singleStepDetail
                : distinctCategoryNames.FirstOrDefault() ?? (isEnglish ? "1 step" : "1 步操作");
            return isEnglish ? $"Done: {detail}" : $"已完成：{detail}";
        }

        if (distinctCategoryNames.Count == 0)
            return isEnglish ? $"Done ({totalSteps} steps)" : $"已完成 {totalSteps} 步操作";

        if (distinctCategoryNames.Count == 1)
        {
            return isEnglish
                ? $"Done: {distinctCategoryNames[0]} ({totalSteps} steps)"
                : $"已完成：{distinctCategoryNames[0]}（共 {totalSteps} 步）";
        }

        var preview = string.Join(isEnglish ? ", " : "、", distinctCategoryNames.Take(3));
        if (totalSteps > distinctCategoryNames.Count || distinctCategoryNames.Count > 3)
        {
            return isEnglish
                ? $"Done: {preview} ({totalSteps} steps total)"
                : $"已完成：{preview} 等 {totalSteps} 步";
        }

        return isEnglish
            ? $"Done: {preview} ({totalSteps} steps)"
            : $"已完成：{preview}（共 {totalSteps} 步）";
    }

    /// <summary>将 glaux.db 历史消息里的 ToolCallsJson 解析为人话汇总行。</summary>
    public static string FormatPersistedToolSummary(string? toolCallsJson, ILocalizationService? localization = null)
        => FormatPersistedToolSummary(toolCallsJson, IsEnglishLocale(localization));

    public static string FormatPersistedToolSummary(string? toolCallsJson, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(toolCallsJson)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(toolCallsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return string.Empty;
            var total = doc.RootElement.GetArrayLength();
            if (total == 0) return string.Empty;

            var categories = new List<string>(Math.Min(total, 4));
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("ToolName", out var prop) && prop.GetString() is { Length: > 0 } rawName)
                {
                    var label = FormatActionCategoryName(rawName, null, isEnglish);
                    if (!categories.Contains(label, StringComparer.Ordinal))
                        categories.Add(label);
                }
                if (categories.Count >= 4) break;
            }

            return FormatCompletedSummary(categories, total, singleStepDetail: categories.FirstOrDefault(), isEnglish: isEnglish);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>格式化跨模式会话派发的原位状态文案。</summary>
    public static string FormatDispatchStatus(
        string? title,
        AppMode targetMode,
        bool isCompleted,
        bool succeeded,
        bool isEnglish = false)
    {
        var cleanTitle = TruncateTarget(title);
        if (isCompleted)
        {
            if (isEnglish)
            {
                return succeeded
                    ? (string.IsNullOrEmpty(cleanTitle) ? "Delegated task finished, summarizing" : $"Finished \"{cleanTitle}\", summarizing")
                    : (string.IsNullOrEmpty(cleanTitle) ? "Delegated task stopped, summarizing" : $"\"{cleanTitle}\" did not complete, summarizing");
            }

            return succeeded
                ? (string.IsNullOrEmpty(cleanTitle) ? "委派任务已完成，正在整理结果" : $"「{cleanTitle}」已完成，正在整理结果")
                : (string.IsNullOrEmpty(cleanTitle) ? "委派任务未完成，正在整理结果" : $"「{cleanTitle}」未完成，正在整理结果");
        }

        var scopeLabel = targetMode == AppMode.Peripatos
            ? (isEnglish ? "Peripatos session" : "漫游会话")
            : (isEnglish ? "workspace" : "工作区");

        if (isEnglish)
        {
            return string.IsNullOrEmpty(cleanTitle)
                ? $"Handing off to {scopeLabel}"
                : $"Working in {scopeLabel}: \"{cleanTitle}\"";
        }

        return string.IsNullOrEmpty(cleanTitle)
            ? $"正在交给{scopeLabel}处理"
            : $"正在交给{scopeLabel}处理「{cleanTitle}」";
    }

    /// <summary>为动作文本附加紧凑实时计时（满 1 秒后开始显示，避免瞬时调用闪烁 0s）。</summary>
    public static string FormatWithElapsed(string? baseLabel, TimeSpan elapsed, int parallelCount = 1, bool isEnglish = false)
    {
        if (string.IsNullOrWhiteSpace(baseLabel)) return string.Empty;

        var raw = baseLabel.Trim();
        var showClock = elapsed.TotalSeconds >= 1.0;
        var label = showClock ? raw.TrimEnd('…', '.') : raw;
        if (parallelCount > 1)
        {
            var trimmed = raw.TrimEnd('…', '.');
            label = isEnglish
                ? $"{trimmed} (+{parallelCount - 1} more)"
                : $"{trimmed} 等 {parallelCount} 项";
        }

        if (!showClock)
            return label;

        return $"{label} · {FormatElapsed(elapsed)}";
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        if (elapsed.TotalSeconds < 60)
            return $"{(int)elapsed.TotalSeconds}s";
        if (elapsed.TotalHours < 1)
            return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s";
        return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m";
    }

    private static string FormatRunningChinese(string lower, JsonObject? args)
    {
        return lower switch
        {
            "execute_terminal_command" => FormatWithOptionalTarget("正在运行", ExtractCommandTarget(args)),
            "read_system_file" => FormatWithOptionalTarget("正在查看", ExtractPathName(args, "path"), fallback: "正在查看文件"),
            "get_file_info" => FormatWithOptionalTarget("正在检查文件", ExtractPathName(args, "path"), fallback: "正在检查文件信息"),
            "write_system_file" => FormatWithOptionalTarget("正在写入", ExtractPathName(args, "path"), fallback: "正在写入文件"),
            "modify_system_file" => FormatWithOptionalTarget("正在修改", ExtractPathName(args, "path"), fallback: "正在修改文件"),
            "delete_system_file" => FormatWithOptionalTarget("正在删除", ExtractPathName(args, "path"), fallback: "正在删除文件"),
            "move_system_file" => FormatWithOptionalTarget("正在移动", ExtractPathName(args, "path") ?? ExtractPathName(args, "sourcePath"), fallback: "正在移动文件"),
            "copy_system_file" => FormatWithOptionalTarget("正在复制", ExtractPathName(args, "path") ?? ExtractPathName(args, "sourcePath"), fallback: "正在复制文件"),
            "create_directory" => FormatWithOptionalTarget("正在新建文件夹", ExtractPathName(args, "path"), fallback: "正在新建文件夹"),
            "list_system_directory" => FormatWithOptionalTarget("正在浏览目录", ExtractPathName(args, "path"), fallback: "正在浏览目录"),
            "search_in_file" => FormatQuoted("正在文件中搜索", Str(args, "pattern") ?? Str(args, "query") ?? ExtractPathName(args, "path"), "正在搜索文件内容"),
            "search_in_directory" => FormatQuoted("正在搜索", Str(args, "pattern") ?? Str(args, "query") ?? ExtractPathName(args, "path"), "正在搜索目录"),
            "get_document_outline" or "parse_office_document" => FormatWithOptionalTarget("正在解析", ExtractPathName(args, "path"), fallback: "正在解析文档"),
            "inspect_document" or "create_document" or "edit_document" or "convert_document" or "validate_document"
                => FormatWithOptionalTarget("正在处理文档", ExtractPathName(args, "path"), fallback: "正在处理文档"),
            "inspect_spreadsheet" or "create_spreadsheet" or "edit_spreadsheet" or "modify_spreadsheet_structure" or "convert_spreadsheet" or "validate_spreadsheet"
                => FormatWithOptionalTarget("正在处理表格", ExtractPathName(args, "path"), fallback: "正在处理表格"),
            "inspect_presentation" or "create_presentation" or "edit_presentation" or "validate_presentation"
                => FormatWithOptionalTarget("正在处理演示文稿", ExtractPathName(args, "path"), fallback: "正在处理演示文稿"),
            "web_search" => FormatQuoted("正在联网搜索", Str(args, "query"), "正在联网搜索"),
            "web_fetch" => FormatWithOptionalTarget("正在读取网页", ExtractHostOrTarget(Str(args, "url")), fallback: "正在读取网页"),
            "run_computer_task" => FormatComputerUseChinese(args),
            "generate_image" => "正在生成图片",
            "dispatch_subagents" => FormatSubAgentsChinese(args),
            "manage_background_jobs" => FormatBackgroundJobChinese(args),
            "recall_from_memory" => FormatQuoted("正在检索知识库", Str(args, "query"), "正在检索知识库"),
            "create_new_memory" => "正在记录新记忆",
            "list_conversations" => "正在查看历史会话",
            "search_conversations" => FormatQuoted("正在搜索历史会话", Str(args, "query"), "正在搜索历史会话"),
            "read_conversation" => "正在阅读历史会话",
            "glaux_recall_history" => FormatQuoted("正在回忆往事", Str(args, "query"), "正在回忆往事"),
            "glaux_read_history_slice" => "正在翻看历史对话",
            "glaux_save_note" => "正在记录备忘",
            "glaux_list_notes" => "正在查看备忘清单",
            "glaux_manage_note" => "正在更新备忘",
            "glaux_resolve_workspace" => "正在匹配所属工作区",
            "glaux_dispatch_sessions" => FormatGlauxDispatchChinese(args),
            "glaux_continue_session" => "正在继续跟进会话",
            "glaux_adopt_session" => "正在接管会话",
            "glaux_delete_session" => "正在清理会话",
            "glaux_create_workspace" => FormatQuoted("正在登记项目", Str(args, "name"), "正在登记项目"),
            "glaux_delete_workspace" => "正在移除项目登记",
            "create_task" or "update_task" => FormatQuoted("正在设置定时任务", Str(args, "name"), "正在设置定时任务"),
            "list_tasks" => "正在查看定时任务",
            "cancel_task" => "正在取消定时任务",
            "run_task_now" => "正在运行定时任务",
            "activate_skill" or "read_skill_resource" => FormatQuoted("正在加载技能", Str(args, "name") ?? Str(args, "skillName"), "正在加载技能"),
            "create_or_update_skill" => FormatQuoted("正在更新技能", Str(args, "name"), "正在更新技能"),
            "search_tools" or "get_tool_schema" => "正在查找可用工具",
            "view_self_configuration" => "正在查看应用配置",
            "modify_self_configuration" => "正在调整应用配置",
            "mcp_add_server" or "mcp_remove_server" or "mcp_import_json" => "正在配置扩展服务",
            "execute_program" => "正在批量分析资料",
            _ => "正在处理相关操作"
        };
    }

    private static string FormatRunningEnglish(string lower, JsonObject? args)
    {
        return lower switch
        {
            "execute_terminal_command" => FormatWithOptionalTarget("Running", ExtractCommandTarget(args), fallback: "Running command"),
            "read_system_file" => FormatWithOptionalTarget("Reading", ExtractPathName(args, "path"), fallback: "Reading file"),
            "get_file_info" => FormatWithOptionalTarget("Inspecting", ExtractPathName(args, "path"), fallback: "Checking file info"),
            "write_system_file" => FormatWithOptionalTarget("Writing", ExtractPathName(args, "path"), fallback: "Writing file"),
            "modify_system_file" => FormatWithOptionalTarget("Editing", ExtractPathName(args, "path"), fallback: "Editing file"),
            "delete_system_file" => FormatWithOptionalTarget("Removing", ExtractPathName(args, "path"), fallback: "Removing file"),
            "move_system_file" => FormatWithOptionalTarget("Moving", ExtractPathName(args, "path") ?? ExtractPathName(args, "sourcePath"), fallback: "Moving file"),
            "copy_system_file" => FormatWithOptionalTarget("Copying", ExtractPathName(args, "path") ?? ExtractPathName(args, "sourcePath"), fallback: "Copying file"),
            "create_directory" => FormatWithOptionalTarget("Creating folder", ExtractPathName(args, "path"), fallback: "Creating folder"),
            "list_system_directory" => FormatWithOptionalTarget("Browsing", ExtractPathName(args, "path"), fallback: "Browsing folder"),
            "search_in_file" => FormatQuotedEnglish("Searching in file for", Str(args, "pattern") ?? Str(args, "query"), "Searching file"),
            "search_in_directory" => FormatQuotedEnglish("Searching for", Str(args, "pattern") ?? Str(args, "query"), "Searching folder"),
            "get_document_outline" or "parse_office_document" => FormatWithOptionalTarget("Parsing", ExtractPathName(args, "path"), fallback: "Parsing document"),
            "inspect_document" or "create_document" or "edit_document" or "convert_document" or "validate_document"
                => FormatWithOptionalTarget("Working on document", ExtractPathName(args, "path"), fallback: "Working on document"),
            "inspect_spreadsheet" or "create_spreadsheet" or "edit_spreadsheet" or "modify_spreadsheet_structure" or "convert_spreadsheet" or "validate_spreadsheet"
                => FormatWithOptionalTarget("Working on spreadsheet", ExtractPathName(args, "path"), fallback: "Working on spreadsheet"),
            "inspect_presentation" or "create_presentation" or "edit_presentation" or "validate_presentation"
                => FormatWithOptionalTarget("Working on slides", ExtractPathName(args, "path"), fallback: "Working on slides"),
            "web_search" => FormatQuotedEnglish("Searching the web for", Str(args, "query"), "Searching the web"),
            "web_fetch" => FormatWithOptionalTarget("Reading", ExtractHostOrTarget(Str(args, "url")), fallback: "Reading web page"),
            "run_computer_task" => "Controlling screen",
            "generate_image" => "Generating image",
            "dispatch_subagents" => "Running parallel research",
            "manage_background_jobs" => "Checking background tasks",
            "recall_from_memory" => FormatQuotedEnglish("Checking memory for", Str(args, "query"), "Checking memory"),
            "create_new_memory" => "Saving to memory",
            "list_conversations" => "Checking past chats",
            "search_conversations" => FormatQuotedEnglish("Searching past chats for", Str(args, "query"), "Searching past chats"),
            "read_conversation" => "Reading past chat",
            "glaux_recall_history" => FormatQuotedEnglish("Recalling", Str(args, "query"), "Recalling past chats"),
            "glaux_read_history_slice" => "Reading past conversation",
            "glaux_save_note" => "Saving note",
            "glaux_list_notes" => "Checking notes",
            "glaux_manage_note" => "Updating note",
            "glaux_resolve_workspace" => "Matching workspace",
            "glaux_dispatch_sessions" => "Handing off to session",
            "glaux_continue_session" => "Following up on session",
            "glaux_adopt_session" => "Adopting session",
            "glaux_delete_session" => "Cleaning up session",
            "glaux_create_workspace" => FormatQuotedEnglish("Registering project", Str(args, "name"), "Registering project"),
            "glaux_delete_workspace" => "Removing project entry",
            "create_task" or "update_task" => "Updating scheduled task",
            "list_tasks" => "Checking scheduled tasks",
            "cancel_task" => "Cancelling scheduled task",
            "run_task_now" => "Running scheduled task",
            "activate_skill" or "read_skill_resource" => FormatQuotedEnglish("Loading skill", Str(args, "name") ?? Str(args, "skillName"), "Loading skill"),
            "create_or_update_skill" => "Updating skill",
            "search_tools" or "get_tool_schema" => "Finding available tools",
            "view_self_configuration" => "Checking app settings",
            "modify_self_configuration" => "Updating app settings",
            "mcp_add_server" or "mcp_remove_server" or "mcp_import_json" => "Configuring extensions",
            "execute_program" => "Analyzing files",
            _ => "Working on task"
        };
    }

    private static string CategoryNameChinese(string lower) => lower switch
    {
        "execute_terminal_command" => "运行命令",
        "read_system_file" or "get_file_info" => "查看文件",
        "write_system_file" or "modify_system_file" => "修改文件",
        "delete_system_file" or "move_system_file" or "copy_system_file" or "create_directory" => "整理文件",
        "list_system_directory" => "浏览目录",
        "search_in_file" or "search_in_directory" => "搜索内容",
        "get_document_outline" or "parse_office_document" => "解析文档",
        "inspect_document" or "create_document" or "edit_document" or "convert_document" or "validate_document" => "处理文档",
        "inspect_spreadsheet" or "create_spreadsheet" or "edit_spreadsheet" or "modify_spreadsheet_structure" or "convert_spreadsheet" or "validate_spreadsheet" => "处理表格",
        "inspect_presentation" or "create_presentation" or "edit_presentation" or "validate_presentation" => "处理演示文稿",
        "web_search" => "联网搜索",
        "web_fetch" => "读取网页",
        "run_computer_task" => "界面操作",
        "generate_image" => "生成图片",
        "dispatch_subagents" => "并行调研",
        "manage_background_jobs" => "管理后台任务",
        "recall_from_memory" or "create_new_memory" => "检索记忆",
        "list_conversations" or "search_conversations" or "read_conversation" => "查阅历史会话",
        "glaux_recall_history" or "glaux_read_history_slice" => "回忆往事",
        "glaux_save_note" or "glaux_list_notes" or "glaux_manage_note" => "管理备忘",
        "glaux_resolve_workspace" or "glaux_dispatch_sessions" or "glaux_continue_session" or "glaux_adopt_session" => "委派会话处理",
        "glaux_delete_session" or "glaux_create_workspace" or "glaux_delete_workspace" => "整理项目与会话",
        "create_task" or "update_task" or "list_tasks" or "cancel_task" or "run_task_now" => "管理定时任务",
        "activate_skill" or "read_skill_resource" or "create_or_update_skill" => "调用技能",
        "search_tools" or "get_tool_schema" => "查找工具",
        "view_self_configuration" or "modify_self_configuration" => "查看或调整配置",
        "mcp_add_server" or "mcp_remove_server" or "mcp_import_json" => "配置扩展服务",
        "execute_program" => "批量分析",
        _ => "相关操作"
    };

    private static string CategoryNameEnglish(string lower) => lower switch
    {
        "execute_terminal_command" => "run command",
        "read_system_file" or "get_file_info" => "read file",
        "write_system_file" or "modify_system_file" => "edit file",
        "delete_system_file" or "move_system_file" or "copy_system_file" or "create_directory" => "manage files",
        "list_system_directory" => "browse folder",
        "search_in_file" or "search_in_directory" => "search files",
        "get_document_outline" or "parse_office_document" => "parse document",
        "inspect_document" or "create_document" or "edit_document" or "convert_document" or "validate_document" => "edit document",
        "inspect_spreadsheet" or "create_spreadsheet" or "edit_spreadsheet" or "modify_spreadsheet_structure" or "convert_spreadsheet" or "validate_spreadsheet" => "edit spreadsheet",
        "inspect_presentation" or "create_presentation" or "edit_presentation" or "validate_presentation" => "edit slides",
        "web_search" => "web search",
        "web_fetch" => "read web page",
        "run_computer_task" => "screen action",
        "generate_image" => "generate image",
        "dispatch_subagents" => "parallel research",
        "manage_background_jobs" => "background task",
        "recall_from_memory" or "create_new_memory" => "memory lookup",
        "list_conversations" or "search_conversations" or "read_conversation" => "check past chats",
        "glaux_recall_history" or "glaux_read_history_slice" => "recall history",
        "glaux_save_note" or "glaux_list_notes" or "glaux_manage_note" => "manage notes",
        "glaux_resolve_workspace" or "glaux_dispatch_sessions" or "glaux_continue_session" or "glaux_adopt_session" => "delegate session",
        "glaux_delete_session" or "glaux_create_workspace" or "glaux_delete_workspace" => "manage projects",
        "create_task" or "update_task" or "list_tasks" or "cancel_task" or "run_task_now" => "scheduled tasks",
        "activate_skill" or "read_skill_resource" or "create_or_update_skill" => "use skill",
        "search_tools" or "get_tool_schema" => "find tools",
        "view_self_configuration" or "modify_self_configuration" => "app settings",
        "mcp_add_server" or "mcp_remove_server" or "mcp_import_json" => "extensions",
        "execute_program" => "analyze files",
        _ => "task"
    };

    private static string FormatComputerUseChinese(JsonObject? args)
    {
        var target = Str(args, "target");
        var verb = string.Equals(target, "browser", StringComparison.OrdinalIgnoreCase)
            ? "正在操作浏览器"
            : "正在操作电脑";
        var instruction = TruncateTarget(Str(args, "instruction"));
        return string.IsNullOrEmpty(instruction) ? verb : $"{verb} · {instruction}";
    }

    private static string FormatSubAgentsChinese(JsonObject? args)
    {
        if (args?["tasks"] is JsonArray arr && arr.Count > 0)
        {
            return arr.Count == 1
                ? "正在派发调研任务"
                : $"正在并行调研 {arr.Count} 项任务";
        }
        return "正在并行调研";
    }

    private static string FormatBackgroundJobChinese(JsonObject? args)
    {
        var action = Str(args, "action")?.ToLowerInvariant();
        return action switch
        {
            "wait" => "正在等待后台任务完成",
            "stop" => "正在停止后台任务",
            "send_input" => "正在向后台任务发送输入",
            _ => "正在查看后台任务状态"
        };
    }

    private static string FormatGlauxDispatchChinese(JsonObject? args)
    {
        var tasksRaw = Str(args, "tasksJson");
        if (!string.IsNullOrWhiteSpace(tasksRaw))
        {
            try
            {
                using var doc = JsonDocument.Parse(tasksRaw);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var count = doc.RootElement.GetArrayLength();
                    if (count == 1)
                    {
                        var first = doc.RootElement[0];
                        var title = first.TryGetProperty("title", out var t) ? t.GetString() : null;
                        var cleanTitle = TruncateTarget(title);
                        if (!string.IsNullOrEmpty(cleanTitle))
                            return $"正在交给会话处理「{cleanTitle}」";
                    }
                    else if (count > 1)
                    {
                        return $"正在委派 {count} 个会话处理任务";
                    }
                }
            }
            catch
            {
                // 参数不完整时走通用文案
            }
        }
        return "正在交给会话处理任务";
    }

    private static (string Name, JsonObject? Args) UnwrapInvokeTool(string toolName, JsonObject? args)
    {
        if (!string.Equals(toolName, "invoke_tool", StringComparison.OrdinalIgnoreCase) || args == null)
            return (toolName, args);

        var innerName = Str(args, "name");
        if (string.IsNullOrWhiteSpace(innerName)
            || string.Equals(innerName, "invoke_tool", StringComparison.OrdinalIgnoreCase))
            return (toolName, args);

        var innerNode = args["arguments"];
        JsonObject? innerArgs = innerNode switch
        {
            JsonObject obj => obj,
            JsonValue jv when jv.TryGetValue<string>(out var rawStr) => ParseObject(rawStr),
            _ => null
        };
        return (innerName.Trim(), innerArgs);
    }

    private static bool TryExtractMcpServer(string toolName, out string serverName)
    {
        serverName = string.Empty;
        if (!toolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = toolName[5..];
        var sep = rest.IndexOf("__", StringComparison.Ordinal);
        var rawServer = sep > 0 ? rest[..sep] : rest;
        if (string.IsNullOrWhiteSpace(rawServer))
            return false;

        serverName = TruncateTarget(rawServer.Replace('_', ' '));
        return !string.IsNullOrWhiteSpace(serverName);
    }

    private static string? ExtractCommandTarget(JsonObject? args)
    {
        var cmd = Str(args, "command");
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var title = TerminalCommandTitleParser.ExtractTitle(cmd);
        return string.IsNullOrWhiteSpace(title) ? null : TruncateTarget(title);
    }

    private static string? ExtractPathName(JsonObject? args, string key)
    {
        var path = Str(args, key);
        if (string.IsNullOrWhiteSpace(path)) return null;

        var trimmed = path.Trim().TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(trimmed)) return null;

        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? TruncateTarget(trimmed) : TruncateTarget(name);
    }

    private static string? ExtractHostOrTarget(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            return TruncateTarget(uri.Host);
        return TruncateTarget(rawUrl);
    }

    private static string FormatWithOptionalTarget(string verb, string? target, string? fallback = null)
    {
        var clean = TruncateTarget(target);
        if (string.IsNullOrEmpty(clean))
            return fallback ?? verb;
        return $"{verb} {clean}";
    }

    private static string FormatQuoted(string verb, string? target, string fallback)
    {
        var clean = TruncateTarget(target);
        return string.IsNullOrEmpty(clean) ? fallback : $"{verb}「{clean}」";
    }

    private static string FormatQuotedEnglish(string verb, string? target, string fallback)
    {
        var clean = TruncateTarget(target);
        return string.IsNullOrEmpty(clean) ? fallback : $"{verb} \"{clean}\"";
    }

    private static JsonObject? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static string? Str(JsonObject? obj, string key)
    {
        if (obj == null) return null;
        return obj[key]?.ToString();
    }

    private static string TruncateTarget(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var flat = Regex.Replace(raw.Trim(), @"\s+", " ");
        if (flat.Length <= MaxTargetChars) return flat;
        return flat[..MaxTargetChars].TrimEnd() + "…";
    }
}
