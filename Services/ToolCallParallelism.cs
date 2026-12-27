using System;
using System.Collections.Generic;
using Athena.UI.Models;

namespace Athena.UI.Services;

/// <summary>
/// 同一轮多个工具调用的并发与流式抢跑编排。
///
/// 两条不可让步的约束：
/// 1. 不重排。只合并「连续」的一段无写副作用只读调用，绝不把后面的读提到前面的写之前——
///    模型完全可能发出 [写 A, 读 A]，重排会直接改变语义。
/// 2. 不并发乱序弹窗。Off / Balanced 下只读调用自动放行；Automatic 模式下仍严格将每条
///    调用交给审批模型裁决（绝不用本地只读分类覆盖模型裁决），但允许连续只读调用并发执行
///    模型评审与放行后的读取，仅当裁决需要人工确认时由 <see cref="OrderedApprovalPromptGate"/>
///    按原始提交序串行入队弹窗。
/// </summary>
public static class ToolCallParallelism
{
    /// <summary>
    /// 仅判断调用在调度层面是否「无本地写副作用、非人机交互通道、且不触及受保护敏感路径」。
    /// 注意：在 Automatic 审批模式下，此判据**绝不**用于豁免或覆盖审批模型裁决，仅表示相邻调用之间无写顺序冲突。
    /// </summary>
    public static bool IsReadOnlySchedulable(string functionName, string? argumentsJson, SensitiveLocations sensitiveLocations)
    {
        // 纯界面交互/进度工具必须串行执行且禁用流式抢跑，防止并发竞态或流截断时看板闪现假进度。
        if (ToolRiskClassifier.IsInteractiveUiOnlyTool(functionName)) return false;
        return ToolRiskClassifier.Classify(functionName, argumentsJson, sensitiveLocations).Risk == ToolRisk.ReadOnly;
    }

    /// <summary>
    /// 该调用能否与相邻调用并发调度：
    /// - Off / Balanced：只读调用直接并发执行；
    /// - Automatic：只读调用可并发发起审批模型裁决与已放行读取，人工弹窗经 <see cref="OrderedApprovalPromptGate"/> 保序串行；
    /// - Strict：每条只读调用也需人工确认，保持逐条串行。
    /// </summary>
    public static bool IsParallelSafe(string functionName, string? argumentsJson, ToolApprovalMode mode, SensitiveLocations sensitiveLocations)
    {
        if (mode is not (ToolApprovalMode.Off or ToolApprovalMode.Balanced or ToolApprovalMode.Automatic))
            return false;
        return IsReadOnlySchedulable(functionName, argumentsJson, sensitiveLocations);
    }

    /// <summary>
    /// 该调用是否允许在 SSE 响应流尚未全部结束时提前派发（流式抢跑）。
    /// 仅当 <paramref name="maxParallel"/> &gt; 1 且 <see cref="IsParallelSafe"/> 为 true 时启用；
    /// MaxParallelToolCalls == 1 显式表示用户要求完全关闭并发，恢复流后逐条执行。
    /// </summary>
    public static bool IsEarlyStreamDispatchSafe(
        string functionName,
        string? argumentsJson,
        ToolApprovalMode mode,
        SensitiveLocations sensitiveLocations,
        int maxParallel)
        => maxParallel > 1 && IsParallelSafe(functionName, argumentsJson, mode, sensitiveLocations);

    /// <summary>
    /// 把 <paramref name="total"/> 个调用切成按原序执行的批次。安全调用成批（每批至多
    /// <paramref name="maxParallel"/> 个），其余各自成批（Count = 1），因此调用方可以
    /// 统一地「执行一批 → 按序回填结果」，不必分两条代码路径。
    /// </summary>
    public static List<(int Start, int Count)> PlanBatches(int total, int maxParallel, Func<int, bool> isSafe)
    {
        ArgumentNullException.ThrowIfNull(isSafe);
        var batches = new List<(int Start, int Count)>();
        var limit = Math.Max(1, maxParallel);

        for (int index = 0; index < total;)
        {
            int end = index;
            while (end < total && end - index < limit && isSafe(end)) end++;

            // 当前位置不安全（或并发上限为 1）时退化为单个调用，保持串行语义。
            if (end == index) end = index + 1;

            batches.Add((index, end - index));
            index = end;
        }

        return batches;
    }
}
