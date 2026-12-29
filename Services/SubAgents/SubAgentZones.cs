using System;
using System.Collections.Generic;
using Athena.UI.Models;

namespace Athena.UI.Services.SubAgents;

/// <summary>
/// 工具名 → 猫头鹰村所在"场所"的单一真源映射表。
/// 覆盖 <c>FunctionRegistry</c> 注册的全部工具；Archive.Tests 逐个核对注册表，
/// 新工具忘了登记会被断言抓住。未知工具（如外部 MCP 工具）归入工坊。
/// </summary>
public static class SubAgentZones
{
    private static readonly Dictionary<string, SubAgentZone> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        // 文件读写与 Office 处理：Files
        ["read_system_file"] = SubAgentZone.Files,
        ["list_system_directory"] = SubAgentZone.Files,
        ["search_in_file"] = SubAgentZone.Files,
        ["search_in_directory"] = SubAgentZone.Files,
        ["get_file_info"] = SubAgentZone.Files,
        ["get_document_outline"] = SubAgentZone.Files,
        ["parse_office_document"] = SubAgentZone.Files,
        ["inspect_document"] = SubAgentZone.Files,
        ["inspect_spreadsheet"] = SubAgentZone.Files,
        ["inspect_presentation"] = SubAgentZone.Files,
        ["validate_document"] = SubAgentZone.Files,
        ["validate_spreadsheet"] = SubAgentZone.Files,
        ["validate_presentation"] = SubAgentZone.Files,
        ["write_system_file"] = SubAgentZone.Files,
        ["modify_system_file"] = SubAgentZone.Files,
        ["delete_system_file"] = SubAgentZone.Files,
        ["create_directory"] = SubAgentZone.Files,
        ["move_system_file"] = SubAgentZone.Files,
        ["copy_system_file"] = SubAgentZone.Files,
        ["create_document"] = SubAgentZone.Files,
        ["edit_document"] = SubAgentZone.Files,
        ["convert_document"] = SubAgentZone.Files,
        ["create_spreadsheet"] = SubAgentZone.Files,
        ["edit_spreadsheet"] = SubAgentZone.Files,
        ["modify_spreadsheet_structure"] = SubAgentZone.Files,
        ["convert_spreadsheet"] = SubAgentZone.Files,
        ["create_presentation"] = SubAgentZone.Files,
        ["edit_presentation"] = SubAgentZone.Files,

        // 网页检索与抓取：Web
        ["web_search"] = SubAgentZone.Web,
        ["fetch_url_to_file"] = SubAgentZone.Web,

        // 记忆与会话检索：Library
        ["recall_from_memory"] = SubAgentZone.Library,
        ["create_new_memory"] = SubAgentZone.Library,
        ["list_conversations"] = SubAgentZone.Library,
        ["search_conversations"] = SubAgentZone.Library,
        ["read_conversation"] = SubAgentZone.Library,
        ["glaux_recall_history"] = SubAgentZone.Library,
        ["glaux_read_history_slice"] = SubAgentZone.Library,
        ["glaux_save_note"] = SubAgentZone.Library,
        ["glaux_list_notes"] = SubAgentZone.Library,
        ["glaux_manage_note"] = SubAgentZone.Library,

        // 终端、派发子代理、电脑操作、配置、定时任务、图像、技能、MCP 管理与调用：Workshop
        ["execute_terminal_command"] = SubAgentZone.Workshop,
        ["glaux_resolve_workspace"] = SubAgentZone.Workshop,
        ["glaux_dispatch_sessions"] = SubAgentZone.Workshop,
        ["glaux_continue_session"] = SubAgentZone.Workshop,
        ["glaux_adopt_session"] = SubAgentZone.Workshop,
        ["glaux_delete_session"] = SubAgentZone.Workshop,
        ["glaux_create_workspace"] = SubAgentZone.Workshop,
        ["glaux_delete_workspace"] = SubAgentZone.Workshop,
        ["glaux_restore_recycled"] = SubAgentZone.Workshop,
        ["dispatch_subagents"] = SubAgentZone.Workshop,
        ["run_computer_task"] = SubAgentZone.Workshop,
        ["ask_user"] = SubAgentZone.Workshop,
        ["update_steps"] = SubAgentZone.Workshop,
        ["view_self_configuration"] = SubAgentZone.Workshop,
        ["execute_program"] = SubAgentZone.Workshop,
        ["modify_self_configuration"] = SubAgentZone.Workshop,
        ["create_task"] = SubAgentZone.Workshop,
        ["update_task"] = SubAgentZone.Workshop,
        ["cancel_task"] = SubAgentZone.Workshop,
        ["list_tasks"] = SubAgentZone.Workshop,
        ["run_task_now"] = SubAgentZone.Workshop,
        ["generate_image"] = SubAgentZone.Workshop,
        ["activate_skill"] = SubAgentZone.Workshop,
        ["read_skill_resource"] = SubAgentZone.Workshop,
        ["create_or_update_skill"] = SubAgentZone.Workshop,
        ["search_tools"] = SubAgentZone.Workshop,
        ["get_tool_schema"] = SubAgentZone.Workshop,
        ["invoke_tool"] = SubAgentZone.Workshop,
        ["manage_background_jobs"] = SubAgentZone.Workshop,
        ["mcp_add_server"] = SubAgentZone.Workshop,
        ["mcp_remove_server"] = SubAgentZone.Workshop,
        ["mcp_import_json"] = SubAgentZone.Workshop,
    };

    public static IReadOnlyCollection<string> RegisteredTools => Map.Keys;

    public static bool IsRegistered(string toolName) => toolName != null && Map.ContainsKey(toolName);

    public static SubAgentZone ForTool(string functionName)
        => functionName != null && Map.TryGetValue(functionName, out var zone) ? zone : SubAgentZone.Workshop;
}
