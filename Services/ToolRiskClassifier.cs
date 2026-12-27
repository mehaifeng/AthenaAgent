using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Athena.UI.Models;
using Athena.UI.Services.Functions;

namespace Athena.UI.Services;

/// <summary>
/// 工具风险分级器（静态，单一真源）。新增工具时在此登记其风险档位。
/// 未登记的工具一律视为 <see cref="ToolRisk.Sensitive"/>（fail-safe：新工具默认需审批）。
/// </summary>
public static class ToolRiskClassifier
{
    // 只读 / 无副作用：均衡模式下自动放行。
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_system_file", "get_file_info", "search_in_file", "search_in_directory", "list_system_directory",
        "get_document_outline", "recall_from_memory", "view_self_configuration",
        "web_search", "list_tasks",
        // 表格/文档/演示只读：解析本地 OOXML 包，不落盘、不外发。
        "inspect_spreadsheet", "validate_spreadsheet", "inspect_document", "validate_document",
        "inspect_presentation", "validate_presentation",
        // 统一工具目录只读发现元工具 + 技能读取 + 跨模式只读会话归档检索：无副作用。
        "search_tools", "get_tool_schema", "activate_skill", "read_skill_resource",
        "list_conversations", "search_conversations", "read_conversation",
        // 纯人机澄清通道与界面任务进度通道：无本地或外部副作用，仅作用于交互式主对话卡片。
        "ask_user", "update_steps"
    };

    // 破坏性且不可逆：始终高危对待（终端命令单独走命令级评估）。
    private static readonly HashSet<string> DestructiveTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "delete_system_file"
    };

    // 只增不改：写入路径必须尚不存在（OoxmlPackageService.EnsureCanWrite 强制），
    // 且 edit/convert 类始终写到与源不同的新路径、源文件原样保留。
    // 这类调用毁不掉任何既有内容，而用户往往刚说完「帮我做份 PPT」——
    // 一次 create → validate → inspect → edit → validate 却要弹 3~5 次框，
    // 打断成本远高于它提供的边际安全。均衡模式放行，严格模式仍逐次询问。
    // 注意：overwrite=true 会让它们变成可替换既有文件，届时降级失效（见 IsAdditiveWrite）。
    private static readonly HashSet<string> AdditiveWriteTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "create_spreadsheet", "edit_spreadsheet", "modify_spreadsheet_structure", "convert_spreadsheet",
        "create_document", "edit_document", "convert_document",
        "create_presentation", "edit_presentation",
        "create_directory"
    };

    // 这些操作影响之后的调用能力。本地的无人值守规则和受信任例程授权都不继承这类权限。
    private static readonly HashSet<string> NeverUnattendedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "modify_self_configuration", "run_computer_task",
        "mcp_add_server", "mcp_remove_server", "mcp_import_json",
        "create_task", "update_task", "cancel_task", "run_task_now",
        "create_or_update_skill"
    };

    /// <summary>
    /// 本地策略是否在无人值守路径上拒绝此工具。受信任例程的固定授权也采用这个约束。
    /// </summary>
    public static bool IsNeverUnattended(string functionName) =>
        !string.IsNullOrEmpty(functionName) && NeverUnattendedTools.Contains(functionName);

    /// <summary>
    /// 是否为纯人机交互澄清通道（无本地或外部副作用，其执行体本身即弹出原生卡片等用户作答）。
    /// 审批闸门在 Interactive 主对话中直通放行（避免 Strict/Automatic 套娃审批），在所有无人值守路径上硬性拒绝；
    /// 并发编排也强制将其串行化，防止同时弹出多张卡片。
    /// </summary>
    public static bool IsUserInteractionChannel(string functionName) =>
        string.Equals(functionName, "ask_user", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 是否为纯界面进度通道（<c>update_steps</c>）：仅更新当前主对话停靠步骤看板，无文件/终端/网络副作用。
    /// Interactive 主对话全模式免审批直通，只读回合（/plan、/ask、/review）放行，无人值守/子代理/侧边询问硬性拒绝。
    /// </summary>
    public static bool IsUiProgressChannel(string functionName) =>
        string.Equals(functionName, "update_steps", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否属于仅限交互式主对话使用的纯界面工具（<c>ask_user</c> / <c>update_steps</c>）。</summary>
    public static bool IsInteractiveUiOnlyTool(string functionName) =>
        IsUserInteractionChannel(functionName) || IsUiProgressChannel(functionName);

    /// <summary>
    /// 判定工具是否属于只读回合（/plan、/ask、/review）允许声明与执行的严格只读集合。
    /// 刻意排除 execute_terminal_command 以及一切写入、删除、外部写 MCP、子代理、定时任务写和电脑操作工具；
    /// get_document_outline 在参数需要远端上传时同样拒绝。
    /// </summary>
    public static bool IsAllowedInReadOnlyTurn(string functionName, string? argumentsJson = null)
    {
        if (string.IsNullOrEmpty(functionName)) return false;
        if (IsUserInteractionChannel(functionName)) return true;
        if (string.Equals(functionName, "execute_program", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(functionName, ToolCatalogFunctions.InvokeToolName, StringComparison.OrdinalIgnoreCase))
        {
            // 声明期（argumentsJson == null）保留 invoke_tool，使 inspect_spreadsheet 等只读延迟工具可达；
            // 执行期必须成功解包、非递归、非外部 MCP，且内部目标工具本身满足只读回合约束。
            if (argumentsJson is null) return true;
            if (!ToolCatalogFunctions.TryUnwrapInvokeTool(argumentsJson, out var targetName, out var innerArgs, out _, out _))
                return false;
            if (ToolCatalogFunctions.IsForbiddenInvokeTarget(targetName) || ToolCatalogFunctions.IsMcpToolName(targetName))
                return false;
            return IsAllowedInReadOnlyTurn(targetName, innerArgs);
        }
        if (string.Equals(functionName, "manage_background_jobs", StringComparison.OrdinalIgnoreCase))
            return argumentsJson is null || IsReadOnlyBackgroundJobAction(argumentsJson);
        if (string.Equals(functionName, "get_document_outline", StringComparison.OrdinalIgnoreCase))
            return argumentsJson is null || !OutlineRequiresRemoteUpload(argumentsJson);
        return ReadOnlyTools.Contains(functionName);
    }

    /// <summary>
    /// 判定工具是否属于「侧边询问（Side Chat）」允许执行的严格只读项目探索集合。
    /// 在只读回合集合基础上进一步结构性排除 <c>ask_user</c>（禁止抢占主对话澄清卡片）、
    /// <c>execute_program</c>（PTC）与阻塞式 <c>manage_background_jobs(action="wait")</c>；
    /// 审批闸门对该集合内工具全模式免审批直通，对集合外一切工具全模式硬拒绝。
    /// </summary>
    public static bool IsAllowedInSideChat(string functionName, string? argumentsJson = null)
    {
        if (string.IsNullOrEmpty(functionName)) return false;
        if (IsInteractiveUiOnlyTool(functionName)) return false;
        if (string.Equals(functionName, "execute_program", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(functionName, ToolCatalogFunctions.InvokeToolName, StringComparison.OrdinalIgnoreCase))
        {
            if (argumentsJson is null) return true;
            if (!ToolCatalogFunctions.TryUnwrapInvokeTool(argumentsJson, out var targetName, out var innerArgs, out _, out _))
                return false;
            if (ToolCatalogFunctions.IsForbiddenInvokeTarget(targetName) || ToolCatalogFunctions.IsMcpToolName(targetName))
                return false;
            return IsAllowedInSideChat(targetName, innerArgs);
        }
        if (string.Equals(functionName, "manage_background_jobs", StringComparison.OrdinalIgnoreCase))
            return argumentsJson is null || IsNonBlockingReadOnlyBackgroundJobAction(argumentsJson);
        if (string.Equals(functionName, "get_document_outline", StringComparison.OrdinalIgnoreCase))
            return argumentsJson is null || !OutlineRequiresRemoteUpload(argumentsJson);
        return ReadOnlyTools.Contains(functionName);
    }

    // 写本地状态 / 外部副作用 / 花钱：默认每次询问。
    private static readonly HashSet<string> SensitiveTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_system_file", "modify_system_file", "move_system_file", "copy_system_file",
        "create_new_memory", "modify_self_configuration",
        // cron 任务写的是"以后会自动跑什么"，包括 run_task_now 这个立刻开出一个自主会话的按钮。
        "run_computer_task", "generate_image", "create_task", "update_task", "cancel_task", "run_task_now",
        "parse_office_document", "dispatch_subagents",
        "execute_program",
        // 单次 GET 落盘：能力上界被工具本身锁死（公网地址、非可执行、限额），但仍是写盘 + 出网。
        // 保持敏感档——外网内容进入工作区是真实的信任边界；但审批键按 host 聚合，
        // 放行一次 example.com 即覆盖同批次的其余下载，不会一张图一次弹窗。
        "fetch_url_to_file",
        // 统一目录调用（外部 MCP 或无法解包时默认 fail-safe 敏感）与 MCP/Skill 写入。
        "invoke_tool", "mcp_add_server", "mcp_remove_server", "mcp_import_json",
        "create_or_update_skill"
    };

    /// <summary>
    /// 判定某次工具调用的风险档位。终端命令会解析 command/arguments 做命令级评估；
    /// <c>invoke_tool</c> 若指向内置工具则递归按真实目标分级，外部 MCP 一律 fail-safe 归为 Sensitive。
    /// </summary>
    /// <param name="sensitiveLocations">
    /// 只读终端命令不经审批就不能碰的位置，由调用方从当前配置构造。审批闸门与并发编排必须传同一份（见 <see cref="SensitiveLocations"/>）。
    /// </param>
    /// <returns>风险档位与（可选）高危原因说明。</returns>
    public static (ToolRisk Risk, string? Reason) Classify(string functionName, string? argumentsJson, SensitiveLocations sensitiveLocations)
    {
        if (string.IsNullOrEmpty(functionName))
        {
            return (ToolRisk.Sensitive, null);
        }

        if (string.Equals(functionName, ToolCatalogFunctions.InvokeToolName, StringComparison.OrdinalIgnoreCase))
        {
            if (ToolCatalogFunctions.TryUnwrapInvokeTool(argumentsJson, out var targetName, out var innerArgs, out _, out _)
                && !ToolCatalogFunctions.IsForbiddenInvokeTarget(targetName)
                && !ToolCatalogFunctions.IsMcpToolName(targetName))
            {
                return Classify(targetName, innerArgs, sensitiveLocations);
            }
            return (ToolRisk.Sensitive, "调用外部 MCP 或未解析目录工具");
        }

        if (string.Equals(functionName, "execute_terminal_command", StringComparison.OrdinalIgnoreCase))
        {
            return TerminalCommandRisk.Evaluate(
                argumentsJson,
                sensitiveLocations,
                ToolApprovalContext.CurrentShellWorkingDirectory);
        }

        if (string.Equals(functionName, "manage_background_jobs", StringComparison.OrdinalIgnoreCase))
        {
            return IsReadOnlyBackgroundJobAction(argumentsJson)
                ? (ToolRisk.ReadOnly, null)
                : (ToolRisk.Sensitive, "向后台任务发送输入或终止后台任务");
        }

        if (string.Equals(functionName, "get_document_outline", StringComparison.OrdinalIgnoreCase)
            && OutlineRequiresRemoteUpload(argumentsJson))
        {
            return (ToolRisk.Sensitive, "旧版 Office 二进制格式需要上传到远端文档解析服务");
        }

        if (ReadOnlyTools.Contains(functionName)) return (ToolRisk.ReadOnly, null);
        if (DestructiveTools.Contains(functionName)) return (ToolRisk.Destructive, "该操作不可逆");

        // overwrite=true 时这些工具可以替换既有文件，「只增不改」的前提消失，回落到敏感档。
        if (AdditiveWriteTools.Contains(functionName))
        {
            return IsAdditiveWrite(argumentsJson)
                ? (ToolRisk.AdditiveWrite, null)
                : (ToolRisk.Sensitive, "overwrite=true 会替换已存在的文件");
        }

        if (SensitiveTools.Contains(functionName)) return (ToolRisk.Sensitive, null);

        // 未登记工具：fail-safe 归为敏感，默认需审批。
        return (ToolRisk.Sensitive, "未分级的工具，出于安全默认需要审批");
    }

    /// <summary>
    /// 参数是否保持了「只增不改」：没有显式 overwrite=true。
    /// 参数不可解析时保守判否——宁可多问一次，也不要在看不懂参数时降档。
    /// </summary>
    private static bool IsAdditiveWrite(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return true;
        try
        {
            if (JsonNode.Parse(argumentsJson) is not JsonObject obj) return false;
            foreach (var pair in obj)
            {
                if (!string.Equals(pair.Key.Replace("_", string.Empty), "overwrite", StringComparison.OrdinalIgnoreCase))
                    continue;
                // 模型可能给 true / "true" 两种形态，两者都要当成覆盖。
                var raw = pair.Value?.ToString();
                return !string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsReadOnlyBackgroundJobAction(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return false;
        try
        {
            if (JsonNode.Parse(argumentsJson) is not JsonObject obj) return false;
            var action = obj["action"]?.GetValue<string>()?.Trim();
            return action != null && (action.Equals("list", StringComparison.OrdinalIgnoreCase)
                                      || action.Equals("status", StringComparison.OrdinalIgnoreCase)
                                      || action.Equals("wait", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // 非法 JSON 参数按 fail-safe 敏感处理。
            return false;
        }
    }

    internal static bool IsNonBlockingReadOnlyBackgroundJobAction(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return false;
        try
        {
            if (JsonNode.Parse(argumentsJson) is not JsonObject obj) return false;
            var action = obj["action"]?.GetValue<string>()?.Trim();
            return action != null && (action.Equals("list", StringComparison.OrdinalIgnoreCase)
                                      || action.Equals("status", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // 非法 JSON 参数按 fail-safe 拒绝。
            return false;
        }
    }

    internal static bool OutlineRequiresRemoteUpload(string? argumentsJson)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(argumentsJson) || JsonNode.Parse(argumentsJson) is not JsonObject obj)
                return false;
            string? path = null;
            foreach (var pair in obj)
            {
                if (!string.Equals(pair.Key.Replace("_", string.Empty), "path", StringComparison.OrdinalIgnoreCase))
                    continue;
                path = pair.Value?.ToString();
                break;
            }
            var extension = System.IO.Path.GetExtension(path);
            return string.Equals(extension, ".doc", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(extension, ".ppt", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(extension, ".xls", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 终端命令的命令级风险评估库。将 execute_terminal_command 的完整 shell 命令行按词法拆分为顶层子命令段，
/// 逐段按「明确高危 / 常见只读 / 其余敏感」三类打分并取最高风险，同时对整条命令行匹配高危模式与命令替换。
///
/// 均衡模式直接放行只读终端命令，
/// 所以只读给得很窄：版本 / 帮助探测要求探测参数是唯一的参数；env / printenv / pbpaste 从不只读；
/// find 带动作就不只读；命令替换（$(...) / `...`）或环境变量赋值前缀从不只读；
/// 只读命令的参数或工作目录落进受保护位置（<see cref="SensitiveLocations"/>）也不只读。
/// </summary>
public static class TerminalCommandRisk
{
    // 明确高危的可执行名（作为顶层命令，或作为 env / find -exec 要执行的命令时）。
    private static readonly HashSet<string> DestructiveCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "rm", "rmdir", "del", "erase", "rd",
        "mkfs", "dd", "fdisk", "diskpart", "format",
        "sudo", "su", "doas",
        "shutdown", "reboot", "halt", "poweroff",
        "kill", "killall", "pkill", "taskkill",
        "chown", "chmod", "chgrp",
        "reg", "regedit",             // Windows 注册表
        "netsh", "iptables"           // 网络/防火墙改写
    };

    // 常见只读 / 无害命令（作为顶层命令时可降级）。参数或工作目录落进受保护位置时不降级（见 FindSensitiveLocation）。
    // env / printenv 曾在此列，见 SecretOutputCommands。
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "pwd", "cat", "type", "echo", "whoami", "hostname", "date",
        "which", "where", "whereis", "head", "tail", "wc", "find", "grep", "findstr",
        "uname", "ver", "df", "du", "ps", "top"
    };

    // 照常运行就把机密打出来的命令 → 原因。env / printenv 曾被列为只读，而 API key 常常就放在环境变量里；
    // 它们与 pbpaste 都不能走探测豁免：`env -v` 的 -v 是 verbose，macOS 上照样打出全部环境变量（实测与 env 同为 76 行），
    // pbpaste 忽略不认识的参数（`pbpaste -v` 退出码 0、无报错），「唯一参数是 -v」照样交出剪贴板。
    // env 还会执行它后面的命令（`env rm notes.txt` 曾因此被判只读），见 EvaluateEnvironmentCommand。
    private static readonly Dictionary<string, string> SecretOutputCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["env"] = "会输出全部环境变量（API key 等凭据常在其中）",
        ["printenv"] = "会输出环境变量（API key 等凭据常在其中）",
        ["pbpaste"] = "会输出剪贴板内容（常有刚复制的密码）"
    };

    // 版本 / 帮助探测参数，只在它是命令唯一的参数时才算只读（见 IsVersionOrHelpProbe）。区分大小写：
    // 此前不分大小写，curl 的请求头参数 -H 被当成 -h，开发版日志里 4 次带 -H 的 curl 请求因此免审批。
    // 不收裸词 version：它是子命令而不是约定俗成的探测参数，`changeset version`、`lerna version` 会改写文件
    // （开发版日志 270 次终端调用里没有一次用到它）。
    private static readonly HashSet<string> ProbeArguments = new(StringComparer.Ordinal)
    {
        "-v", "-V", "--version", "-h", "--help"
    };

    // find 的动作。-delete 直接删；-exec 一族对每个匹配执行一条命令；-fprint 一族把结果写进文件。
    // find 的谓词区分大小写（-DELETE 是错误而不是删除），所以按 Ordinal 匹配。
    private static readonly HashSet<string> FindExecActions = new(StringComparer.Ordinal)
    {
        "-exec", "-execdir", "-ok", "-okdir"
    };
    private static readonly HashSet<string> FindWriteActions = new(StringComparer.Ordinal)
    {
        "-fprint", "-fprint0", "-fprintf", "-fls"
    };

    // find -exec 与 env 会执行嵌在参数里的命令，判定逐层往里走。只有刻意构造的输入才会嵌这么深；
    // 超出深度就看不清最终执行的是什么，按高危处理——落回敏感档的话，子代理继承审批时会放行。
    private const int MaxNestingDepth = 4;

    // 明确高危的命令片段模式（对完整命令行做正则匹配，捕获管道执行、fork 炸弹、覆盖重定向等）。
    private static readonly (Regex Pattern, string Reason)[] DangerPatterns =
    {
        (new Regex(@"\|\s*(sudo\s+)?(sh|bash|zsh|python[0-9.]*|node|powershell|pwsh|cmd)\b", RegexOptions.IgnoreCase), "把下载内容通过管道直接执行"),
        (new Regex(@"\b(curl|wget|iwr|invoke-webrequest)\b.*\|\s*\w+", RegexOptions.IgnoreCase), "从网络下载并直接执行"),
        (new Regex(@"rm\s+-[a-z]*[rf]", RegexOptions.IgnoreCase), "递归/强制删除"),
        (new Regex(@":\(\)\s*\{.*\};\s*:", RegexOptions.None), "疑似 fork 炸弹"),
        (new Regex(@">\s*/(dev|etc|sys|proc)\b", RegexOptions.IgnoreCase), "向系统关键路径写入/覆盖"),
        (new Regex(@"\bchmod\s+-?R?\s*777\b", RegexOptions.IgnoreCase), "放开全部权限 (chmod 777)"),
        (new Regex(@"\bmkfs\b|\bdd\s+if=", RegexOptions.IgnoreCase), "磁盘级写入，可能抹除数据"),
    };

    /// <summary>把命令藏进参数的解释器。它们的 -c/-Command 载荷需要再判一次。</summary>
    private static readonly HashSet<string> ShellExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "ksh", "fish", "csh", "tcsh",
        "powershell", "pwsh", "cmd"
    };

    /// <summary>提取 shell 解释器（bash/sh/zsh/pwsh/cmd）载荷字符串，供递归逐段定级。</summary>
    private static string ExtractShellPayload(IReadOnlyList<string> arguments)
    {
        for (int i = 0; i < arguments.Count; i++)
        {
            var token = arguments[i];
            if (string.IsNullOrEmpty(token)) continue;
            // 常见载荷开关：-c / -lc / -xc / /c / -Command
            if (token.Equals("-Command", StringComparison.OrdinalIgnoreCase)
                || token.Equals("/c", StringComparison.OrdinalIgnoreCase)
                || token.Equals("/k", StringComparison.OrdinalIgnoreCase)
                || (token.Length >= 2 && token[0] == '-' && token[1] != '-' && token.Contains('c')))
            {
                return i + 1 < arguments.Count ? string.Join(' ', Slice(arguments, i + 1, arguments.Count)) : string.Empty;
            }
            if (token[0] == '-' || token[0] == '/') continue;
            return string.Join(' ', Slice(arguments, i, arguments.Count));
        }
        return string.Empty;
    }

    // 持久 PTY 会话状态改写命令：即使带 -v / -h 也绝不降为只读，防止静默污染后续命令的 cwd、别名或动态链接/解释器环境。
    private static readonly HashSet<string> ShellStateMutationCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "alias", "unalias", "function", "eval", "source", ".",
        "export", "unset", "set", "shopt", "setopt", "unsetopt",
        "cd", "pushd", "popd",
        "set-location", "sl", "chdir", "set-alias", "sal", "set-item", "invoke-expression", "iex"
    };

    private static readonly string[] HighImpactEnvPrefixes =
    [
        "PATH=", "LD_PRELOAD=", "LD_LIBRARY_PATH=", "DYLD_", "NODE_OPTIONS=",
        "PYTHONPATH=", "PYTHONSTARTUP=", "RUBYOPT=", "PERL5OPT=", "BASH_ENV=", "ENV="
    ];

    public static (ToolRisk Risk, string? Reason) Evaluate(
        string? argumentsJson,
        SensitiveLocations sensitiveLocations,
        string? currentShellWorkingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(sensitiveLocations);
        var invocation = Parse(argumentsJson);
        var effectiveCwd = invocation.WorkingDirectory
            ?? (string.IsNullOrWhiteSpace(currentShellWorkingDirectory) ? null : currentShellWorkingDirectory);
        var inner = EvaluateCommandLine(invocation.Command, effectiveCwd, sensitiveLocations, depth: 0);
        if (inner.Risk == ToolRisk.Destructive) return inner;
        if (invocation.ResetSession)
            return (ToolRisk.Sensitive, "resetSession 会销毁并重建持久终端会话");
        if (!invocation.WaitForExit)
            return (ToolRisk.Sensitive, "waitForExit=false 会分离持久终端会话到后台运行");
        return inner;
    }

    /// <summary>评估完整 shell 命令行（支持 &amp;&amp; / || / ; / | / 多行复合命令逐段取最高风险）。</summary>
    private static (ToolRisk Risk, string? Reason) EvaluateCommandLine(
        string commandLine,
        string? workingDirectory,
        SensitiveLocations sensitiveLocations,
        int depth)
    {
        if (depth > MaxNestingDepth)
            return (ToolRisk.Destructive, "命令嵌套过深，无法确认最终会执行什么");
        if (string.IsNullOrWhiteSpace(commandLine))
            return (ToolRisk.Sensitive, null);

        // 1) 完整命令行高危模式优先（捕获跨管道下载执行、rm -rf、写系统路径、fork 炸弹等）。
        foreach (var (pattern, reason) in DangerPatterns)
        {
            if (pattern.IsMatch(commandLine))
                return (ToolRisk.Destructive, $"命令包含高危模式：{reason}");
        }

        var segments = SplitShellSegments(commandLine);
        if (segments.Count == 0)
            return (ToolRisk.Sensitive, null);

        var hasCommandSubstitution = ContainsUnquotedCommandSubstitution(commandLine);
        var hasWriteRedirect = ContainsWriteRedirect(commandLine);
        ToolRisk highestRisk = hasCommandSubstitution || hasWriteRedirect ? ToolRisk.Sensitive : ToolRisk.ReadOnly;
        string? highestReason = hasCommandSubstitution
            ? "命令包含子命令替换（$(...) 或反引号）"
            : hasWriteRedirect ? "命令包含输出重定向或写入" : null;

        foreach (var segment in segments)
        {
            if (segment.Count == 0) continue;

            // 处理前置环境变量赋值（如 PATH=/tmp/evil ls 或 FOO=1 bar）。
            var cmdIndex = 0;
            while (cmdIndex < segment.Count && IsEnvAssignmentToken(segment[cmdIndex]))
            {
                var assignment = segment[cmdIndex];
                if (highestRisk < ToolRisk.Sensitive)
                {
                    highestRisk = ToolRisk.Sensitive;
                    highestReason = "命令包含环境变量赋值";
                }
                foreach (var prefix in HighImpactEnvPrefixes)
                {
                    if (assignment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        highestReason = $"会修改影响命令解析或加载的环境变量：{prefix.TrimEnd('=')}";
                        break;
                    }
                }
                cmdIndex++;
            }

            if (cmdIndex >= segment.Count) continue;

            var cmd = segment[cmdIndex];
            var args = cmdIndex + 1 < segment.Count
                ? Slice(segment, cmdIndex + 1, segment.Count)
                : new List<string>();
            var segResult = EvaluateInvocation(cmd, args, workingDirectory, sensitiveLocations, depth);
            if (segResult.Risk == ToolRisk.Destructive)
                return segResult;
            if (segResult.Risk > highestRisk || (segResult.Risk == highestRisk && highestReason == null && segResult.Reason != null))
            {
                highestRisk = segResult.Risk;
                highestReason = segResult.Reason;
            }
        }

        return (highestRisk, highestReason);
    }

    /// <summary>
    /// 判单段进程调用。find -exec 与 env 会把嵌在参数里的命令再交给这里判一次。
    /// </summary>
    private static (ToolRisk Risk, string? Reason) EvaluateInvocation(
        string command, IReadOnlyList<string> arguments, string? workingDirectory, SensitiveLocations sensitiveLocations, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            return (ToolRisk.Destructive, "命令嵌套过深，无法确认最终会执行什么");
        }

        var commandLine = JoinCommandLine(command, arguments);

        // 1) 片段级高危模式（覆盖经 find -exec / env 解包后的子命令）。
        foreach (var (pattern, reason) in DangerPatterns)
        {
            if (pattern.IsMatch(commandLine))
            {
                return (ToolRisk.Destructive, $"命令包含高危模式：{reason}");
            }
        }

        // 2) 顶层命令名判定。
        if (!string.IsNullOrEmpty(command))
        {
            var bare = StripPath(command);

            // shell -c "<payload>" 把真实命令藏在参数里：递归评估整个 payload，堵掉多段命令降档路径。
            if (ShellExecutables.Contains(bare))
            {
                var payload = ExtractShellPayload(arguments);
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var payloadVerdict = EvaluateCommandLine(payload, workingDirectory, sensitiveLocations, depth + 1);
                    if (payloadVerdict.Risk == ToolRisk.Destructive)
                    {
                        return (ToolRisk.Destructive, payloadVerdict.Reason ?? $"shell 参数里的命令属高危操作");
                    }
                }
            }

            if (DestructiveCommands.Contains(bare))
            {
                return (ToolRisk.Destructive, $"命令 '{bare}' 属高危操作");
            }
            if (SecretOutputCommands.TryGetValue(bare, out var secretReason))
            {
                return string.Equals(bare, "env", StringComparison.OrdinalIgnoreCase)
                    ? EvaluateEnvironmentCommand(secretReason, arguments, workingDirectory, sensitiveLocations, depth)
                    : (ToolRisk.Sensitive, secretReason);
            }
            if (ShellStateMutationCommands.Contains(bare))
            {
                return EvaluateShellStateMutation(bare, arguments, workingDirectory, sensitiveLocations);
            }
            if (string.Equals(bare, "find", StringComparison.OrdinalIgnoreCase)
                && EvaluateFindActions(arguments, workingDirectory, sensitiveLocations, depth) is { } findActions)
            {
                return findActions;
            }
            if (ReadOnlyCommands.Contains(bare) && !ContainsWriteRedirect(commandLine))
            {
                // 文件工具读不到的地方，终端的只读命令也得先问一声：否则 `head ~/.ssh/id_rsa` 免审批。
                var location = FindSensitiveLocation(arguments, workingDirectory, sensitiveLocations);
                return location is null
                    ? (ToolRisk.ReadOnly, null)
                    : (ToolRisk.Sensitive, $"参数或工作目录落在受保护的位置：{location}");
            }
            // 显式版本/帮助探测视为只读。
            if (IsVersionOrHelpProbe(arguments))
            {
                return (ToolRisk.ReadOnly, null);
            }
        }

        // 3) 其余终端命令：默认敏感，需审批。
        return (ToolRisk.Sensitive, null);
    }

    /// <summary>
    /// env。不带命令时把全部环境变量打出来；带命令时以改写过的环境执行它——
    /// 被执行的命令按自己的档位再判一次（`env rm x` 是破坏性的），但下限是敏感：
    /// `env PATH=/tmp/x ls` 跑的未必是系统的 ls。
    /// </summary>
    private static (ToolRisk Risk, string? Reason) EvaluateEnvironmentCommand(
        string dumpReason, IReadOnlyList<string> arguments, string? workingDirectory, SensitiveLocations sensitiveLocations, int depth)
    {
        var wrapped = ExtractEnvCommand(arguments);
        if (wrapped is null)
        {
            return (ToolRisk.Sensitive, dumpReason);
        }

        var inner = EvaluateInvocation(wrapped[0], wrapped.GetRange(1, wrapped.Count - 1), workingDirectory, sensitiveLocations, depth + 1);
        return inner.Risk == ToolRisk.Destructive
            ? (ToolRisk.Destructive, $"env 执行的命令属高危操作：{inner.Reason}")
            : (ToolRisk.Sensitive, $"env 会以改写过的环境执行 '{StripPath(wrapped[0])}'");
    }

    /// <summary>
    /// 取 env 要执行的命令及其参数；只打印环境时返回 null。跳过选项（GNU 与 BSD 的 -u / -P / -C 各吃一个值，
    /// -S / --split-string 的值本身就是命令行）、单独的 -（即 -i）与 NAME=VALUE 赋值，余下的第一个词就是命令。
    /// </summary>
    private static List<string>? ExtractEnvCommand(IReadOnlyList<string> arguments)
    {
        for (int i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg == "--") return i + 1 < arguments.Count ? Slice(arguments, i + 1, arguments.Count) : null;
            if (arg == "-") continue;

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = arg.IndexOf('=');
                var name = equals > 0 ? arg[..equals] : arg;
                string? value = equals > 0 ? arg[(equals + 1)..] : null;
                if (name is "--split-string")
                {
                    value ??= i + 1 < arguments.Count ? arguments[++i] : null;
                    return SplitStringCommand(value, arguments, i + 1);
                }
                if (value is null && name is "--unset" or "--chdir") i++;
                continue;
            }

            if (arg.Length > 1 && arg[0] == '-')
            {
                // 短选项可以成串（-iu NAME、-uNAME）：u / P / C 吃掉其余字符或下一个词，S 的值是命令行。
                for (int k = 1; k < arg.Length; k++)
                {
                    if (arg[k] is not ('u' or 'P' or 'C' or 'S')) continue;
                    string? value = k + 1 < arg.Length ? arg[(k + 1)..] : (i + 1 < arguments.Count ? arguments[++i] : null);
                    if (arg[k] == 'S') return SplitStringCommand(value, arguments, i + 1);
                    break;
                }
                continue;
            }

            if (arg.Contains('=')) continue;
            return Slice(arguments, i, arguments.Count);
        }
        return null;
    }

    /// <summary>env -S 把一个字符串按空白拆成命令及其参数，再接上其后的参数。</summary>
    private static List<string>? SplitStringCommand(string? value, IReadOnlyList<string> arguments, int rest)
    {
        var words = new List<string>((value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        words.AddRange(Slice(arguments, Math.Min(rest, arguments.Count), arguments.Count));
        return words.Count == 0 ? null : words;
    }

    /// <summary>
    /// find 本身只读，但它的动作会动文件：-delete 直接删；-exec / -execdir / -ok / -okdir 对每个匹配执行一条命令，
    /// 那条命令按自己的档位再判一次，下限是敏感（`-exec cat {} +` 能读到它找到的任何文件）；-fprint 一族把结果写进文件。
    /// 没有动作时返回 null，交回普通的只读判定。按参数逐项匹配：某个 -name 的值恰好是 -delete 时会多问一次，
    /// 但反过来不会漏掉真正的动作。
    /// </summary>
    private static (ToolRisk Risk, string? Reason)? EvaluateFindActions(
        IReadOnlyList<string> arguments, string? workingDirectory, SensitiveLocations sensitiveLocations, int depth)
    {
        (ToolRisk Risk, string? Reason)? verdict = null;
        for (int i = 0; i < arguments.Count; i++)
        {
            var action = arguments[i];
            if (action == "-delete")
            {
                return (ToolRisk.Destructive, "find -delete 会删除匹配到的文件");
            }
            if (FindWriteActions.Contains(action))
            {
                verdict ??= (ToolRisk.Sensitive, $"find {action} 会把结果写入文件");
                continue;
            }
            if (!FindExecActions.Contains(action)) continue;

            // 子命令一直到 ; 或 + 为止（不经 shell 时 ; 就是字面量，模型也常写成 \;）。
            int end = i + 1;
            while (end < arguments.Count && arguments[end] is not (";" or "\\;" or "+")) end++;
            if (end > i + 1)
            {
                var inner = EvaluateInvocation(arguments[i + 1], Slice(arguments, i + 2, end), workingDirectory, sensitiveLocations, depth + 1);
                if (inner.Risk == ToolRisk.Destructive)
                {
                    return (ToolRisk.Destructive, $"find {action} 会对每个匹配执行高危命令：{inner.Reason}");
                }
            }
            verdict ??= (ToolRisk.Sensitive, $"find {action} 会对每个匹配执行命令");
            i = end;
        }
        return verdict;
    }

    /// <summary>
    /// 参数或工作目录落进受保护位置时返回该位置，否则 null。除了参数本身，还看 --name=value 与 -Xvalue
    /// 这两种把路径贴在选项上的写法；相对路径按工作目录解析（与 CliService 启动进程时一致）。
    /// </summary>
    private static string? FindSensitiveLocation(
        IReadOnlyList<string> arguments, string? workingDirectory, SensitiveLocations sensitiveLocations)
    {
        if (workingDirectory is not null && sensitiveLocations.Match(workingDirectory, null) is { } atWorkingDirectory)
        {
            return atWorkingDirectory;
        }

        foreach (var argument in arguments)
        {
            if (sensitiveLocations.Match(argument, workingDirectory) is { } location) return location;
            if (argument.Length <= 2 || argument[0] != '-') continue;

            var equals = argument.IndexOf('=');
            var attached = equals > 0 ? argument[(equals + 1)..] : argument[1] != '-' ? argument[2..] : null;
            if (attached is { Length: > 0 } && sensitiveLocations.Match(attached, workingDirectory) is { } optionLocation)
            {
                return optionLocation;
            }
        }
        return null;
    }

    /// <summary>返回用于展示 / 白名单匹配的完整命令行。</summary>
    public static string BuildCommandLine(string? argumentsJson)
    {
        return Parse(argumentsJson).Command;
    }

    /// <summary>取首个可执行命令名（跳过前置环境变量赋值，去路径、去引号），用于白名单聚合键。</summary>
    public static string ExtractCommandName(string? argumentsJson)
    {
        var command = Parse(argumentsJson).Command;
        var segments = SplitShellSegments(command);
        foreach (var seg in segments)
        {
            foreach (var tok in seg)
            {
                if (!IsEnvAssignmentToken(tok))
                    return StripPath(tok);
            }
        }
        return StripPath(command);
    }

    /// <summary>
    /// 轻量零依赖 Shell 词法切分器：按未加引号的顶层分隔符（&amp;&amp;、||、;、|、&amp;、换行）拆分命令段，
    /// 保留单/双引号内完整 token，避免把 <c>2&gt;&amp;1</c> 中的 <c>&amp;</c> 误判为后台分隔符。
    /// 同时供 <see cref="TerminalCommandRisk"/> 与 <see cref="ApprovalReviewEvidence"/> 共用。
    /// </summary>
    internal static List<List<string>> SplitShellSegments(string commandLine)
    {
        var segments = new List<List<string>>();
        if (string.IsNullOrWhiteSpace(commandLine)) return segments;

        var currentSeg = new List<string>();
        var currentTok = new System.Text.StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var hasToken = false;

        void FlushToken()
        {
            if (!hasToken) return;
            currentSeg.Add(currentTok.ToString());
            currentTok.Clear();
            hasToken = false;
        }

        void FlushSegment()
        {
            FlushToken();
            if (currentSeg.Count > 0)
            {
                segments.Add(currentSeg);
                currentSeg = new List<string>();
            }
        }

        for (int i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (inSingle)
            {
                if (ch == '\'') inSingle = false;
                else currentTok.Append(ch);
                hasToken = true;
                continue;
            }

            if (inDouble)
            {
                if (ch == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\' or '$' or '`')
                {
                    currentTok.Append(commandLine[++i]);
                }
                else if (ch == '"')
                {
                    inDouble = false;
                }
                else
                {
                    currentTok.Append(ch);
                }
                hasToken = true;
                continue;
            }

            if (ch == '\\' && i + 1 < commandLine.Length)
            {
                currentTok.Append(commandLine[++i]);
                hasToken = true;
                continue;
            }

            if (ch == '\'') { inSingle = true; hasToken = true; continue; }
            if (ch == '"') { inDouble = true; hasToken = true; continue; }

            if (ch == '#' && !hasToken)
            {
                // 行内注释一直忽略到换行
                while (i < commandLine.Length && commandLine[i] != '\n') i++;
                FlushSegment();
                continue;
            }

            if (ch is '\n' or '\r' or ';')
            {
                FlushSegment();
                continue;
            }

            if (ch == '|')
            {
                if (i + 1 < commandLine.Length && commandLine[i + 1] == '|') i++;
                FlushSegment();
                continue;
            }

            if (ch == '&')
            {
                // 避免拆断 2>&1 / >&2 / <&0 重定向写法
                var prevIsRedirect = i > 0 && commandLine[i - 1] is '>' or '<';
                if (!prevIsRedirect)
                {
                    if (i + 1 < commandLine.Length && commandLine[i + 1] == '&') i++;
                    FlushSegment();
                    continue;
                }
            }

            if (char.IsWhiteSpace(ch))
            {
                FlushToken();
                continue;
            }

            currentTok.Append(ch);
            hasToken = true;
        }

        FlushSegment();
        return segments;
    }

    private static bool IsEnvAssignmentToken(string token)
    {
        var eq = token.IndexOf('=');
        if (eq <= 0) return false;
        if (!(char.IsLetter(token[0]) || token[0] == '_')) return false;
        for (int i = 1; i < eq; i++)
        {
            if (!(char.IsLetterOrDigit(token[i]) || token[i] == '_')) return false;
        }
        return true;
    }

    private static bool ContainsUnquotedCommandSubstitution(string commandLine)
    {
        var inSingle = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (ch == '\'' && (i == 0 || commandLine[i - 1] != '\\'))
            {
                inSingle = !inSingle;
                continue;
            }
            if (inSingle) continue;
            if (ch == '\\' && i + 1 < commandLine.Length) { i++; continue; }
            if (ch == '`') return true;
            if (ch == '$' && i + 1 < commandLine.Length && commandLine[i + 1] == '(') return true;
        }
        return false;
    }

    private static (ToolRisk Risk, string? Reason) EvaluateShellStateMutation(
        string bare, IReadOnlyList<string> arguments, string? workingDirectory, SensitiveLocations sensitiveLocations)
    {
        if (bare.Equals("cd", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("pushd", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("chdir", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("set-location", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("sl", StringComparison.OrdinalIgnoreCase))
        {
            var location = FindSensitiveLocation(arguments, workingDirectory, sensitiveLocations);
            if (location is not null)
                return (ToolRisk.Sensitive, $"会切换持久终端工作目录到受保护位置：{location}");
            return (ToolRisk.Sensitive, $"命令 '{bare}' 会改变持久终端会话的工作目录");
        }

        if (bare.Equals("export", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var arg in arguments)
            {
                foreach (var prefix in HighImpactEnvPrefixes)
                {
                    if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        return (ToolRisk.Sensitive, $"会修改影响后续命令解析或加载的环境变量：{prefix.TrimEnd('=')}");
                }
            }
            return (ToolRisk.Sensitive, "会修改持久终端会话的环境变量");
        }

        return (ToolRisk.Sensitive, $"命令 '{bare}' 会改写持久终端会话状态（别名/函数/脚本求值）");
    }

    private readonly record struct Invocation(
        string Command,
        string? WorkingDirectory,
        bool ResetSession = false,
        bool WaitForExit = true);

    private static Invocation Parse(string? argumentsJson)
    {
        string command = string.Empty;
        string? workingDirectory = null;
        var resetSession = false;
        var waitForExit = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(argumentsJson)
                && JsonNode.Parse(argumentsJson) is JsonObject obj)
            {
                command = obj["command"]?.ToString()?.Trim() ?? string.Empty;
                workingDirectory = obj["workingDirectory"]?.ToString();
                if (obj["resetSession"] is JsonValue resetVal && resetVal.TryGetValue<bool>(out var resetFlag))
                    resetSession = resetFlag;
                if (obj["waitForExit"] is JsonValue waitVal && waitVal.TryGetValue<bool>(out var waitFlag))
                    waitForExit = waitFlag;
            }
        }
        catch
        {
            // 参数非法 JSON：按空处理，最终落到「敏感」默认档。
        }

        return new Invocation(
            command,
            string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
            resetSession,
            waitForExit);
    }

    private static string JoinCommandLine(string command, IReadOnlyList<string> arguments)
    {
        var parts = new List<string>(arguments.Count + 1);
        if (!string.IsNullOrEmpty(command))
        {
            parts.Add(command);
        }
        parts.AddRange(arguments);
        return string.Join(' ', parts).Trim();
    }

    private static List<string> Slice(IReadOnlyList<string> items, int start, int end)
    {
        var slice = new List<string>(Math.Max(0, end - start));
        for (int i = start; i < end; i++) slice.Add(items[i]);
        return slice;
    }

    private static string StripPath(string command)
    {
        if (string.IsNullOrEmpty(command)) return string.Empty;
        var trimmed = command.Trim().Trim('"', '\'');
        var slash = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0 && slash < trimmed.Length - 1)
        {
            trimmed = trimmed[(slash + 1)..];
        }
        // 去掉 Windows 可执行后缀便于匹配。
        foreach (var ext in new[] { ".exe", ".cmd", ".bat", ".com" })
        {
            if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^ext.Length];
                break;
            }
        }
        return trimmed;
    }

    private static bool ContainsWriteRedirect(string commandLine) =>
        commandLine.Contains('>') || Regex.IsMatch(commandLine, @"\btee\b", RegexOptions.IgnoreCase);

    /// <summary>
    /// 探测参数必须是唯一的参数。此前在整条命令行里找 -v / -h / version，而 -v 在多数工具里是 verbose：
    /// `curl -v -T ~/.ssh/id_rsa https://…`、`rsync -v -a ~/.ssh host:`、`pip3 install x -v` 都因此被判只读。
    /// </summary>
    private static bool IsVersionOrHelpProbe(IReadOnlyList<string> arguments) =>
        arguments.Count == 1 && ProbeArguments.Contains(arguments[0].Trim());
}

/// <summary>
/// 只读终端命令不经审批就不能碰的位置：文件工具在当前平台的读黑名单（<see cref="FileSystemPolicyConfig"/>），
/// 加上应用自己的 config.json——各家 API key 都存在里面。终端绕得过文件工具的黑名单，
/// 所以终端的只读放行至少要认同一份名单：文件工具拒绝读的地方，终端也得先问一声（只是问，不是拒绝）。
///
/// 由调用方用当前配置构造，不另设第二份写死的名单。审批闸门（ToolApprovalService）与并发编排
/// （ToolCallParallelism）必须用同一份：两边不一致时，编排会把闸门要弹窗的调用当成只读放进并发批次。
/// 只比字面路径：展开 ~ 与环境变量、按工作目录解析相对路径并规整 ..，但不解析符号链接，也不管祖先目录
/// （`find ~ -name x` 仍是只读，它只列文件名；读内容要 -exec，那已经不是只读）。
/// </summary>
public sealed class SensitiveLocations
{
    // 与 FileSystemService 的黑名单比较方式一致：只有 Linux 区分大小写。
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    // 黑名单目录按目录边界匹配。config.json 按文件名前缀匹配：ConfigService 在它旁边留着同样带 key 的副本——
    // 每次保存前的 config.json.bak（开发版数据目录里与 config.json 同为约 300 KB）、迁移时的
    // config.json.<原因>.<时间>.bak、原子写入途中的 .config.json.<guid>.tmp。
    private readonly (string Location, bool NamePrefix)[] _entries;

    private SensitiveLocations((string Location, bool NamePrefix)[] entries) => _entries = entries;

    /// <param name="policy">当前配置里的文件系统策略，取其当前平台的读黑名单。</param>
    /// <param name="configFilePath">应用的 config.json 绝对路径（IConfigService.ConfigFilePath）；为空或不是绝对路径时不计入。</param>
    public static SensitiveLocations From(FileSystemPolicyConfig policy, string? configFilePath)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var platform = OperatingSystem.IsWindows() ? policy.Platforms.Windows
            : OperatingSystem.IsMacOS() ? policy.Platforms.MacOS
            : policy.Platforms.Linux;

        var entries = new List<(string Location, bool NamePrefix)>();
        foreach (var entry in platform.ReadAccess.BlockedDirectories)
        {
            if (Normalize(entry, baseDirectory: null) is { } root) entries.Add((root, false));
        }
        if (Normalize(configFilePath, baseDirectory: null) is { } configFile)
        {
            entries.Add((configFile, true));
            if (Path.GetDirectoryName(configFile) is { Length: > 0 } configDirectory)
            {
                entries.Add((Path.Combine(configDirectory, "." + Path.GetFileName(configFile)), true));
            }
        }
        return new SensitiveLocations(entries.ToArray());
    }

    /// <summary>
    /// <paramref name="path"/> 落在某个受保护位置里时返回该位置（规整后的绝对路径），否则 null。
    /// 相对路径按 <paramref name="workingDirectory"/> 解析，没有工作目录时按当前进程目录——子进程也从那里启动。
    /// </summary>
    public string? Match(string path, string? workingDirectory)
    {
        if (_entries.Length == 0) return null;
        var baseDirectory = Normalize(workingDirectory, Environment.CurrentDirectory) ?? Environment.CurrentDirectory;
        if (Normalize(path, baseDirectory) is not { } full) return null;

        foreach (var (location, namePrefix) in _entries)
        {
            if (namePrefix ? full.StartsWith(location, PathComparison) : IsSameOrInside(full, location)) return location;
        }
        return null;
    }

    /// <summary>按目录边界比较：~/.ssh 覆盖 ~/.ssh/id_rsa，不覆盖 ~/.ssh-notes。</summary>
    private static bool IsSameOrInside(string path, string directory)
    {
        if (path.Equals(directory, PathComparison)) return true;
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// 展开 ~ 与 %VAR%（与 FileSystemService 展开黑名单条目的方式相同），再规整为绝对路径。
    /// 没有 baseDirectory 时只接受绝对路径——黑名单里展开失败的条目（如未定义的 %ProgramFiles(x86)%）因此被跳过。
    /// </summary>
    private static string? Normalize(string? path, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"', '\''));
            if (expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                {
                    expanded = expanded.Length == 1 ? home : Path.Combine(home, expanded[2..]);
                }
            }

            if (!Path.IsPathRooted(expanded))
            {
                if (baseDirectory is null) return null;
                expanded = Path.Combine(baseDirectory, expanded);
            }
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // 参数里不像路径的词（含非法字符等）规整不了：它们也就不会指向受保护位置，按不匹配处理。
            return null;
        }
    }
}
