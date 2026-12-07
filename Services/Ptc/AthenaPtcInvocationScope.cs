using System;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;
using OpenAI.Chat;
using Ptc.Core;
using Athena.UI.Services.ExecutionTimeline;

namespace Athena.UI.Services.Ptc;

/// <summary>A host-only immutable grant captured immediately before the outer Registry call.</summary>
public sealed class AthenaPtcInvocation
{
    public AthenaPtcInvocation(string parentToolCallId, IReadOnlyList<PtcToolDefinition> tools,
        string? conversationId, string? workspaceId, string? delegatedTask,
        ToolApprovalContext.ExecutionMode mode, Action<PtcProgress>? progress)
    {
        ParentToolCallId = parentToolCallId;
        Tools = Array.AsReadOnly(tools.Select(tool => tool with { InputSchema = tool.InputSchema.Clone() }).ToArray());
        ConversationId = conversationId;
        WorkspaceId = workspaceId;
        DelegatedTask = delegatedTask;
        Mode = mode;
        Progress = progress;
    }
    public string ParentToolCallId { get; }
    public IReadOnlyList<PtcToolDefinition> Tools { get; }
    public string? ConversationId { get; }
    public string? WorkspaceId { get; }
    public string? DelegatedTask { get; }
    internal string? WorkspaceDirectory { get; init; }
    internal bool IsReadOnlyTurn { get; init; }
    public ToolApprovalContext.ExecutionMode Mode { get; }
    public Action<PtcProgress>? Progress { get; }
    internal ExecutionTimelineScope.Context? Timeline { get; init; }
    // 仅序列化人工审批弹窗（PromptAsync），不阻塞 Automatic 模式下的并发模型评审网络等待。
    internal SemaphoreSlim ApprovalGate { get; } = new(1, 1);
    internal SemaphoreSlim AdjudicationGate { get; } = new(4, 4);

    internal IApprovalPromptBarrier CreateChildBarrier() => new PtcChildPromptBarrier(ApprovalGate, AdjudicationGate);
}

internal sealed class PtcChildPromptBarrier(SemaphoreSlim promptGate, SemaphoreSlim adjudicationGate) : IApprovalPromptBarrier
{
    private static readonly IDisposable NoOp = new ReleaseScope(static () => { });

    public bool IsStreamAborted => false;

    public async ValueTask<IDisposable> AcquireAdjudicationSlotAsync(CancellationToken cancellationToken)
    {
        await adjudicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new ReleaseScope(() => adjudicationGate.Release());
    }

    public async ValueTask<IDisposable> AcquirePromptSlotAsync(CancellationToken cancellationToken)
    {
        await promptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new ReleaseScope(() => promptGate.Release());
    }

    public ValueTask<IDisposable> AcquireExecutionSlotAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(NoOp);

    public void MarkNoPromptNeeded() { }

    private sealed class ReleaseScope(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

public static class AthenaPtcInvocationScope
{
    public static readonly IReadOnlySet<string> ReadOnlyTools = new[]
    {
        // 核心只读文件系统 (5)
        "read_system_file", "get_file_info", "search_in_file", "search_in_directory", "list_system_directory",
        // 扩展本地只读分析与知识检索 (8；get_document_outline 在宿主侧硬拒远端上传参数)
        "get_document_outline", "recall_from_memory",
        "inspect_spreadsheet", "validate_spreadsheet",
        "inspect_document", "validate_document",
        "inspect_presentation", "validate_presentation"
    }.ToFrozenSet(StringComparer.Ordinal);
    private static readonly AsyncLocal<AthenaPtcInvocation?> Invocation = new();
    private static readonly AsyncLocal<SemaphoreSlim?> ChildApprovalGate = new();

    public static AthenaPtcInvocation? Current => Invocation.Value;
    public static bool IsChild => ChildApprovalGate.Value is not null;

    public static IDisposable Enter(string parentToolCallId, IReadOnlyList<ChatTool> tools,
        string? conversationId, string? workspaceId, string? delegatedTask, Action<PtcProgress>? progress)
    {
        var definitions = tools.Where(tool => ReadOnlyTools.Contains(tool.FunctionName))
            .Select(CreateToolDefinition).ToArray();
        return Enter(new AthenaPtcInvocation(parentToolCallId, definitions, conversationId, workspaceId,
            delegatedTask, ToolApprovalContext.CurrentMode, progress)
        {
            Timeline = ExecutionTimelineScope.Current,
            WorkspaceDirectory = ToolApprovalContext.CurrentWorkspaceDirectory,
            IsReadOnlyTurn = ToolApprovalContext.CurrentIsReadOnlyTurn
        });
    }

    /// <summary>
    /// 投影工具定义到 Ptc.Core 支持的 JSON Schema 子集（剥离 PtcSchema 0.1.0-preview.4 不支持的 <c>pattern</c> 约束词；
    /// 权威正则校验仍由生产 <c>FunctionRegistry.ExecuteAsync</c> 的 <c>ToolArgumentSchemaValidator</c> 在每次子调用入口强制执行）。
    /// </summary>
    public static PtcToolDefinition CreateToolDefinition(ChatTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var raw = tool.FunctionParameters.ToString();
        var node = JsonNode.Parse(raw);
        if (node is JsonObject obj)
            StripUnsupportedSchemaKeywords(obj);
        var projected = node?.ToJsonString() ?? "{}";
        return new PtcToolDefinition(tool.FunctionName, tool.FunctionDescription, PtcJson.Parse(projected));
    }

    private static void StripUnsupportedSchemaKeywords(JsonObject schema)
    {
        schema.Remove("pattern");
        if (schema["properties"] is JsonObject props)
        {
            foreach (var kv in props)
            {
                if (kv.Value is JsonObject propSchema)
                    StripUnsupportedSchemaKeywords(propSchema);
            }
        }
        if (schema["items"] is JsonObject itemSchema)
            StripUnsupportedSchemaKeywords(itemSchema);
        if (schema["additionalProperties"] is JsonObject addSchema)
            StripUnsupportedSchemaKeywords(addSchema);
        if (schema["not"] is JsonObject notSchema)
            StripUnsupportedSchemaKeywords(notSchema);
        foreach (var combinator in new[] { "allOf", "anyOf", "oneOf" })
        {
            if (schema[combinator] is JsonArray arr)
            {
                foreach (var entry in arr)
                {
                    if (entry is JsonObject sub)
                        StripUnsupportedSchemaKeywords(sub);
                }
            }
        }
    }

    public static IDisposable Enter(AthenaPtcInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var before = Invocation.Value;
        Invocation.Value = invocation;
        return new Scope(() => Invocation.Value = before);
    }

    internal static IDisposable EnterChild(AthenaPtcInvocation invocation)
    {
        var before = ChildApprovalGate.Value;
        ChildApprovalGate.Value = invocation.ApprovalGate;
        return new Scope(() => ChildApprovalGate.Value = before);
    }

    public static async ValueTask<IDisposable> AcquireChildApprovalAsync(CancellationToken cancellationToken)
    {
        var gate = ChildApprovalGate.Value;
        if (gate is null) return new Scope(() => { }); // Ordinary direct calls have no PTC child approval scope.
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Scope(() => gate.Release());
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        private Action? _restore = restore;
        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }
}
