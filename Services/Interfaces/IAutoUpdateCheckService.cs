using System;
using System.Threading;
using System.Threading.Tasks;
using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

/// <summary>
/// 后台自动检查更新服务：按配置在启动延迟后及周期性静默检测新版本，
/// 维护待展示的应用内更新状态与后台系统通知，供 UI 层投影与跳转更新弹窗。
/// </summary>
public interface IAutoUpdateCheckService : IDisposable
{
    /// <summary>最近一次检测到的可用更新；当前已是最新或自动检测被关闭清除时为 null。</summary>
    UpdateCheckResult? AvailableUpdate { get; }

    /// <summary>主窗口应用内浮层提示卡片是否应当显示（同一版本点击「稍后」后隐藏，新版本发布时恢复）。</summary>
    bool IsPromptVisible { get; }

    /// <summary>是否存在尚未安装的可用更新提醒（关闭提示卡片后仍保留在设置按钮徽点上）。</summary>
    bool HasUnreadUpdateBadge { get; }

    /// <summary>当前是否正在执行更新检测。</summary>
    bool IsChecking { get; }

    /// <summary>可用更新状态、提示可见性或检测状态变化时触发（可能在后台线程触发）。</summary>
    event EventHandler? StateChanged;

    /// <summary>启动后台自动检测计时器（幂等）。</summary>
    void Start();

    /// <summary>停止后台自动检测计时器并取消正在进行的自动检测。</summary>
    void Stop();

    /// <summary>立即执行一次更新检查；自动模式受 <see cref="AppConfig.AutoCheckUpdates"/> 开关控制。</summary>
    Task<UpdateCheckResult?> CheckNowAsync(bool isAutomatic = true, CancellationToken cancellationToken = default);

    /// <summary>将手动「检查更新」的结果同步到全局提醒状态，避免出现过期的徽点或重复提示。</summary>
    void ReportManualCheckResult(UpdateCheckResult result);

    /// <summary>收起当前版本的浮层提示卡片（保留设置按钮上的未读徽点，并撤回系统通知）。</summary>
    void DismissPromptForCurrentVersion();

    /// <summary>撤回已发出的系统更新通知（例如用户切回主窗口或已打开更新弹窗）。</summary>
    void WithdrawSystemNotification();
}
