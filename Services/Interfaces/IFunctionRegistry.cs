using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>统一工具目录中的一条延迟工具描述（涵盖内置低频工具与外部 MCP 工具）。</summary>
public sealed record ToolCatalogEntry(
    string Name,
    string Source,
    string Category,
    string Summary,
    string Description,
    JsonElement InputSchema,
    JsonElement? OutputSchema,
    bool ReadOnly,
    string? Server = null,
    IReadOnlyList<string>? Tags = null);

/// <summary>供静态系统提示词展示的紧凑目录摘要（按字母序稳定排序，保护前缀缓存）。</summary>
public sealed record ToolCatalogSummary(
    IReadOnlyList<(string Category, int Count)> BuiltInCategories,
    IReadOnlyList<string> McpServers);

/// <summary>
/// Function 调用结果
/// </summary>
public class FunctionResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public object? Data { get; set; }
    public IReadOnlyList<ChatAttachment> GeneratedAttachments { get; set; } = [];

    /// <summary>
    /// 工具产出的纯内存视觉载荷（例如 <c>read_system_file</c> 读取本地图片）。
    /// 绝不序列化进工具 JSON 或持久化存档，仅由 <c>AgentLoopEngine</c> 消费并注入下一轮视觉请求。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ToolVisualOutput> VisualOutputs { get; set; } = [];

    /// <summary>Stable host diagnostic for adapters; the existing model JSON envelope is unchanged.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ErrorCode { get; set; }

    /// <summary>
    /// 由 <see cref="IFunctionRegistry.ExecuteAsync"/> 的体量闸门写入的、已压进预算的结果 JSON。
    /// 设值后 <see cref="ToJson"/> 直接返回它——所有调用方（主对话 / 子代理 / 知识库维护）
    /// 都经 ToJson 取上下文载荷，因此截断在单一 chokepoint 生效，无法被绕过。
    /// </summary>
    public string? BudgetedJson { get; set; }

    public static FunctionResult SuccessResult(
        string message = "",
        object? data = null,
        IReadOnlyList<ChatAttachment>? generatedAttachments = null,
        IReadOnlyList<ToolVisualOutput>? visualOutputs = null) =>
        new()
        {
            Success = true,
            Message = message,
            Data = data,
            GeneratedAttachments = generatedAttachments ?? [],
            VisualOutputs = visualOutputs ?? []
        };

    public static FunctionResult FailureResult(
        string message,
        object? data = null,
        IReadOnlyList<ChatAttachment>? generatedAttachments = null) =>
        new()
        {
            Success = false,
            Message = message,
            Data = data,
            GeneratedAttachments = generatedAttachments ?? []
        };

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public string ToJson() => BudgetedJson ?? SerializeRaw();

    /// <summary>未经体量闸门的原始序列化。闸门自身用它取待压缩的载荷。</summary>
    public string SerializeRaw() => JsonSerializer.Serialize(new
    {
        success = Success,
        message = Message,
        data = Data
    }, _jsonOptions);
}

/// <summary>
/// Function 注册接口：主对话获取稳定排序的核心直调工具集（含统一目录元工具 search_tools / get_tool_schema / invoke_tool），
/// 子代理与后台例程按显式白名单获取极窄直调集，所有执行统一经过审批与结果体量闸门。
/// </summary>
public interface IFunctionRegistry
{
    /// <summary>获取主对话核心直调工具定义（按名称稳定排序，零跨轮启发式抖动）。</summary>
    IEnumerable<object> GetToolDefinitions();

    /// <summary>
    /// 按交互可见性与只读回合约束获取核心直调工具定义：
    /// 定时任务等无人值守回合传 <paramref name="allowInteractiveTools"/>=false；
    /// `/plan`、`/ask`、`/review` 传 <paramref name="readOnlyTurnOnly"/>=true。
    /// </summary>
    IEnumerable<object> GetToolDefinitions(bool allowInteractiveTools, bool readOnlyTurnOnly = false)
        => readOnlyTurnOnly
            ? GetToolDefinitions()
                .Where(tool => tool is OpenAI.Chat.ChatTool chatTool
                    && (allowInteractiveTools || !ToolRiskClassifier.IsInteractiveUiOnlyTool(chatTool.FunctionName))
                    && ToolRiskClassifier.IsAllowedInReadOnlyTurn(chatTool.FunctionName))
            : allowInteractiveTools
                ? GetToolDefinitions()
                : GetToolDefinitions()
                    .Where(tool => tool is OpenAI.Chat.ChatTool chatTool
                        && !ToolRiskClassifier.IsInteractiveUiOnlyTool(chatTool.FunctionName));

    /// <summary>根据显式名称列表获取工具定义（子代理预设、知识库维护、PTC 授权交集）。</summary>
    IEnumerable<object> GetToolDefinitions(IEnumerable<string> toolNames);

    /// <summary>获取当前配置下全部可用内置工具（核心 + 延迟目录），供 PTC 只读白名单交集与诊断使用。</summary>
    IEnumerable<object> GetAllAvailableToolDefinitions(bool allowInteractiveTools = true, bool readOnlyTurnOnly = false)
        => GetToolDefinitions(allowInteractiveTools, readOnlyTurnOnly);

    /// <summary>获取统一目录中当前可见的延迟工具条目（内置低频 + 外部 MCP）。</summary>
    IReadOnlyList<ToolCatalogEntry> GetCatalogEntries(bool readOnlyOnly = false) => [];

    /// <summary>获取供静态系统提示词使用的稳定排序目录摘要。</summary>
    ToolCatalogSummary GetCatalogSummary(bool readOnlyOnly = false)
        => new([], []);

    /// <summary>执行指定的 Function（若为 invoke_tool，在审批闸门前透明解包目标工具）。</summary>
    Task<FunctionResult> ExecuteAsync(string functionName, string argumentsJson);

    /// <summary>是否有注册的 Function。</summary>
    bool HasFunctions { get; }
}
