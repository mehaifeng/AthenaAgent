using System;
using System.Collections.Generic;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 会话级纯内存多步任务步骤看板服务：
/// 严守 Rule 2（不写入会话归档与 ChatMessage 白名单）与 Rule 4（签名不含 ViewModel / Avalonia 类型）。
/// </summary>
public interface ITaskPlanService
{
    event EventHandler<TaskPlanChangedEventArgs>? PlanChanged;

    /// <summary>全量更新指定会话的步骤清单并返回最新不可变快照。</summary>
    TaskPlanSnapshot UpdatePlan(
        string conversationId,
        IReadOnlyList<TaskStepItem> steps,
        string? title = null);

    /// <summary>查询指定会话当前的步骤看板快照；无活动看板时返回 <c>null</c>。</summary>
    TaskPlanSnapshot? GetPlan(string? conversationId);

    /// <summary>
    /// 在回合结束/中断/失败时收敛未完成看板的状态：
    /// 若仍有未收尾步骤，将运行态翻为 <see cref="TaskPlanRunState.Paused"/> 以停止加载动画并提示用户可继续或关闭；
    /// 已全部完成的看板保持 <see cref="TaskPlanRunState.Completed"/>。
    /// </summary>
    TaskPlanSnapshot? MarkTurnEnded(string? conversationId);

    /// <summary>仅当指定会话当前看板已全部完成时清除它（供新一轮对话开启时自动收场）。</summary>
    bool ClearCompletedPlan(string? conversationId);

    /// <summary>显式清除指定会话的看板（手动关闭、回滚、清空或关闭会话时调用）。</summary>
    bool ClearPlan(string? conversationId);
}
