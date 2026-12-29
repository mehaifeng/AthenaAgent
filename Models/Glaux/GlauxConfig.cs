using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Athena.UI.Models;

/// <summary>Glaux 后台自主巡检节奏档位。</summary>
public enum GlauxProactiveFrequency
{
    Low = 0,
    Balanced = 1,
    Active = 2
}

/// <summary>
/// Glaux 精简配置段（持久化在 config.json 的 <c>glaux</c> 节点下；
/// 后台主动观察、提醒、勿扰习惯、备份与删除策略均由 Glaux LLM 与 harness 自主决断，不设冗余 UI 开关）。
/// </summary>
public partial class GlauxConfig : ObservableObject
{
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

    /// <summary>周期性巡检节奏档位。</summary>
    [ObservableProperty]
    private GlauxProactiveFrequency _proactiveFrequency = GlauxProactiveFrequency.Balanced;

    /// <summary>超过该间隔（分钟）再次打开 Glaux 时先小憩再播放「醒来」动画。</summary>
    [ObservableProperty]
    private int _wakeUpGapMinutes = DefaultWakeUpGapMinutes;

    /// <summary>应用内/全局呼出快捷键表达式（Primary 在 macOS 为 Cmd，Win/Linux 为 Ctrl）。</summary>
    [ObservableProperty]
    private string _shortcutGesture = "Primary+Shift+G";

    /// <summary>尝试注册操作系统级全局快捷键（受限环境自动优雅降级为应用内快捷键）。</summary>
    [ObservableProperty]
    private bool _globalHotkeyEnabled = true;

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
