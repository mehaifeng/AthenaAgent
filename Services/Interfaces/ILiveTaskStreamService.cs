using System;
using System.Collections.Generic;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 纯内存、有界容量的实时命令/终端任务流中枢：
/// - 统一承接前台 PTY、后台 PTY 与脱离式守护进程的实时输出（已剥离内部装帧哨兵与 ANSI 控制码）；
/// - 同一条命令从前台超时/异步转入后台时沿用同一 <c>RunId</c>，使右侧只读监视器不断流；
/// - 同时向主对话/Glaux 工具行推送节流尾行（1–2 行）以及向右侧只读终端监视器推送完整增量流。
/// </summary>
public interface ILiveTaskStreamService
{
    /// <summary>任意任务产生新的清洗后输出块时触发（供只读终端监视器实时追加）。</summary>
    event EventHandler<LiveTaskChunkEvent>? ChunkAppended;

    /// <summary>节流后的尾行更新或状态变迁事件（供对话内运行中工具行与后台栏更新）。</summary>
    event EventHandler<LiveTaskTailUpdate>? TailUpdated;

    /// <summary>开始追踪一次新的终端命令执行（支持外部预分配 <paramref name="preferredRunId"/>）。</summary>
    LiveTaskRunSnapshot StartRun(
        string conversationId,
        string command,
        string workingDirectory,
        string? toolCallId = null,
        string? preferredRunId = null,
        bool isDaemon = false);

    /// <summary>向指定运行实例追加输出分片（线程安全，自动去 ANSI 与归一化 <c>\r</c> 进度覆盖）。</summary>
    void AppendOutput(string runId, string rawChunk);

    /// <summary>将当前运行实例关联到后台作业 ID（前台转后台时不断流）。</summary>
    void AttachJob(string runId, string jobId, bool isDaemon = false);

    /// <summary>更新工作目录（例如命令结束后由哨兵回报真实 cwd）。</summary>
    void UpdateWorkingDirectory(string runId, string workingDirectory);

    /// <summary>标记运行实例进入终态（成功/失败/取消/超时）并保留只读缓冲供复盘。</summary>
    LiveTaskRunSnapshot? CompleteRun(string runId, LiveTaskRunState terminalState, int? exitCode, string? workingDirectory = null);

    /// <summary>按 RunId 获取当前快照。</summary>
    LiveTaskRunSnapshot? GetRun(string? runId);

    /// <summary>按后台 JobId 反查关联的运行实例快照。</summary>
    LiveTaskRunSnapshot? GetRunByJobId(string? jobId);

    /// <summary>按 ToolCallId 反查关联的运行实例快照。</summary>
    LiveTaskRunSnapshot? GetRunByToolCallId(string? toolCallId);

    /// <summary>读取指定 RunId 当前内存环形缓冲中的完整可读输出（供新挂载的监视器一次性补齐历史）。</summary>
    string GetBufferedOutput(string? runId);

    /// <summary>列举指定会话（或全部）当前仍在内存中的运行实例（按开始时间倒序）。</summary>
    IReadOnlyList<LiveTaskRunSnapshot> ListRuns(string? conversationId = null);

    /// <summary>标记某条运行实例正被右侧只读监视器订阅，避免被容量回收提前淘汰。</summary>
    IDisposable PinForMonitor(string runId);
}
