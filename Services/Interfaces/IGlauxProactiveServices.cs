using System;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>Glaux 本机后台零 Token 观察器捕获的信号种类。</summary>
public enum GlauxSignalKind
{
    WorkspaceBurst = 0,
    SessionStalled = 1,
    SessionFailed = 2,
    CronCompleted = 3,
    CronFailed = 4,
    DiskSpaceLow = 5,
    WatchedDirectoryChanged = 6,
    ReminderDue = 7,
    PeriodicExploration = 10
}

/// <summary>一条去重后的本机观察信号。</summary>
public sealed record GlauxObservedSignal(
    string DedupKey,
    GlauxSignalKind Kind,
    string Summary,
    string? WorkspaceId,
    string? RelatedId,
    DateTimeOffset ObservedAtUtc,
    bool HighPriority);

/// <summary>Glaux 主动引擎对单条信号的处理裁决。</summary>
public sealed record GlauxProactiveDecision(
    bool Executed,
    bool NotifiedUser,
    string Reason,
    GlauxMessageRecord? PostedMessage = null);

/// <summary>Glaux 零 Token 本机系统与工作区变化观察器（服务层，零 UI 类型依赖）。</summary>
public interface IGlauxSystemObserver : IDisposable
{
    bool IsRunning { get; }
    event EventHandler<GlauxObservedSignal>? SignalObserved;

    void Start();
    void Stop();

    /// <summary>立即执行一次同步轮询（供测试与启动校验使用）。</summary>
    Task PollNowAsync(CancellationToken cancellationToken = default);

    /// <summary>记录最近一次用户活跃输入/点击时刻。</summary>
    void NotifyUserActivity();

    bool IsUserActivelyFocused(TimeSpan? activeWindow = null);
}

/// <summary>Glaux 后台自主探索、到点提醒与系统信号响应引擎（始终开启，无硬预算与外部勿扰配置拦截）。</summary>
public interface IGlauxProactiveEngine : IDisposable
{
    bool IsRunning { get; }

    void Start();
    void Stop();

    Task<GlauxProactiveDecision> HandleSignalAsync(
        GlauxObservedSignal signal,
        CancellationToken cancellationToken = default);
}
