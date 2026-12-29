using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Athena.UI.Models;

/// <summary>Glaux 主动互动频率档位。</summary>
public enum GlauxProactiveFrequency
{
    Low = 0,
    Balanced = 1,
    Active = 2
}

/// <summary>
/// Glaux 独立配置段（持久化在 config.json 的 <c>glaux</c> 节点下；缺省即默认值，老配置无需迁移）。
/// </summary>
public partial class GlauxConfig : ObservableObject
{
    public const int DefaultRecycleBinRetentionDays = 30;
    public const int MinRecycleBinRetentionDays = 1;
    public const int MaxRecycleBinRetentionDays = 365;

    public const int DefaultMaxDailyAutonomousRuns = 12;
    public const int MaxAllowedDailyAutonomousRuns = 1000;

    public const long DefaultMaxDailyAutonomousTokens = 1_000_000;
    public const long MaxAllowedDailyAutonomousTokens = 100_000_000;

    public const int DefaultWakeUpGapMinutes = 90;
    public const int DefaultDiskLowWarningGb = 10;

    /// <summary>是否启用 Glaux 左下角入口与服务。</summary>
    [ObservableProperty]
    private bool _enabled = true;

    /// <summary>用户是否已完成初次进入的「完全运行模式」确认。</summary>
    [ObservableProperty]
    private bool _fullAutonomyConfirmed;

    /// <summary>完成「完全运行模式」确认的 UTC 时间。</summary>
    [ObservableProperty]
    private DateTimeOffset? _fullAutonomyConfirmedAtUtc;

    /// <summary>可逆回收站保留天数（默认 30 天，可配置 1–365 天）。</summary>
    [ObservableProperty]
    private int _recycleBinRetentionDays = DefaultRecycleBinRetentionDays;

    /// <summary>一键暂停所有后台自主探索与主动行为（不影响用户主动对话与显式触发）。</summary>
    [ObservableProperty]
    private bool _autonomousPaused;

    /// <summary>是否启用自发主动性与后台静默探索。</summary>
    [ObservableProperty]
    private bool _proactiveEnabled = true;

    /// <summary>主动性频率档位。</summary>
    [ObservableProperty]
    private GlauxProactiveFrequency _proactiveFrequency = GlauxProactiveFrequency.Balanced;

    /// <summary>后台自主静默探索每日最大次数（0 表示不限次，默认 12 次/天）。</summary>
    [ObservableProperty]
    private int _maxDailyAutonomousRuns = DefaultMaxDailyAutonomousRuns;

    /// <summary>后台自主静默探索每日最大 Token 预算（0 表示不限额，默认 1,000,000 tokens/天）。</summary>
    [ObservableProperty]
    private long _maxDailyAutonomousTokens = DefaultMaxDailyAutonomousTokens;

    /// <summary>安静勿扰时段开关（期间后台探索仍可静默执行，但不探头、不弹系统通知）。</summary>
    [ObservableProperty]
    private bool _quietHoursEnabled = true;

    /// <summary>勿扰开始时间（本地 HH:mm）。</summary>
    [ObservableProperty]
    private string _quietHoursStart = "23:30";

    /// <summary>勿扰结束时间（本地 HH:mm）。</summary>
    [ObservableProperty]
    private string _quietHoursEnd = "07:30";

    /// <summary>用户连续打字或专注操作时暂缓主动探头打扰。</summary>
    [ObservableProperty]
    private bool _respectFocusMode = true;

    /// <summary>晨间简报开关与触发时间（本地 HH:mm）。</summary>
    [ObservableProperty]
    private bool _morningBriefingEnabled = true;

    [ObservableProperty]
    private string _morningBriefingTime = "08:30";

    /// <summary>收工小结开关与触发时间（本地 HH:mm）。</summary>
    [ObservableProperty]
    private bool _eveningBriefingEnabled = true;

    [ObservableProperty]
    private string _eveningBriefingTime = "18:00";

    /// <summary>超过该间隔（分钟）再次打开 Glaux 时先小憩再播放「醒来」动画。</summary>
    [ObservableProperty]
    private int _wakeUpGapMinutes = DefaultWakeUpGapMinutes;

    /// <summary>应用内/全局呼出快捷键表达式（Primary 在 macOS 为 Cmd，Win/Linux 为 Ctrl）。</summary>
    [ObservableProperty]
    private string _shortcutGesture = "Primary+Shift+G";

    /// <summary>尝试注册操作系统级全局快捷键（受限环境自动优雅降级为应用内快捷键）。</summary>
    [ObservableProperty]
    private bool _globalHotkeyEnabled = true;

    /// <summary>Glaux 回复轻声语音播报开关（复用系统音频输出配置）。</summary>
    [ObservableProperty]
    private bool _voiceOutputEnabled;

    /// <summary>本机磁盘剩余空间低阈值监测。</summary>
    [ObservableProperty]
    private bool _observeDiskSpace = true;

    [ObservableProperty]
    private int _diskLowWarningGb = DefaultDiskLowWarningGb;

    /// <summary>用户额外指定给 Glaux 静默观察的本机目录（如 Downloads 或业务资料目录）。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _watchedDirectories = new();

    /// <summary>上一次关闭/离开 Glaux 界面的 UTC 时间，用于计算久别「醒来」动画。</summary>
    [ObservableProperty]
    private DateTimeOffset? _lastClosedAtUtc;

    /// <summary>永续对话压缩时保留在热尾不被压掉的最近可见轮数。</summary>
    [ObservableProperty]
    private int _slidingTailRounds = 8;
}
