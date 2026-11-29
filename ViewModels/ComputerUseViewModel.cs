using Athena.UI.Services.ComputerUse;
using Athena.UI.Services.Interfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.ViewModels;

public sealed partial class ComputerUseViewModel : ViewModelBase
{
    private readonly ComputerUseService _service;
    private readonly ILocalizationService _localization;

    [ObservableProperty] private IReadOnlyList<ComputerUseTarget> _windows = [];
    [ObservableProperty] private ComputerUseTarget? _selectedWindow;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _hasFrame;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _pauseReason = "";
    [ObservableProperty] private bool _canTakeover;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _needsMacPermissions;
    [ObservableProperty] private bool _missingScreenRecording;
    [ObservableProperty] private bool _missingAccessibility;
    [ObservableProperty] private string _macPermissionSummary = "";

    public ComputerUseViewModel(ComputerUseService service, ILocalizationService localization)
    {
        _service = service;
        _localization = localization;
        Windows = [DesktopTarget];
        SelectedWindow = Windows[0];
    }

    private ComputerUseTarget DesktopTarget => ComputerUseTarget.Desktop with
    {
        Title = L("ComputerUse.CurrentDesktop", "Current desktop")
    };

    partial void OnBusyChanged(bool value) => SyncTaskControls();
    partial void OnIsPausedChanged(bool value) => SyncTaskControls();

    private void SyncTaskControls()
    {
        var hasManagedTask = _service.HasDesktopTask;
        CanTakeover = Busy && !IsPaused && hasManagedTask;
        CanResume = Busy && IsPaused && hasManagedTask;
    }

    public async Task RefreshPermissionsAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS() || !_service.HasWindowDriver)
        {
            ApplyPermissionStatus(new DesktopPermissionStatus(ScreenRecording: true, Accessibility: true));
            return;
        }
        var status = await _service.CheckMacPermissionsAsync(token);
        ApplyPermissionStatus(status);
    }

    internal void ApplyPermissionStatus(DesktopPermissionStatus status)
    {
        MissingScreenRecording = !status.ScreenRecording;
        MissingAccessibility = !status.Accessibility || !status.PostEvent;
        NeedsMacPermissions = !status.IsReady;
        if (status.IsReady)
        {
            MacPermissionSummary = "";
            return;
        }

        var host = string.IsNullOrWhiteSpace(status.ResponsibleBundleId) ? "Athena" : status.ResponsibleBundleId;
        if (status.NeedsRestartForPostEvent)
        {
            var restartTemplate = L("ComputerUse.MacPermissionRestartRequired",
                "Accessibility is enabled for {0}, but macOS input posting (PostEvent) is not active yet. Quit (Cmd+Q) and reopen {0} so mouse clicks and typing work.");
            MacPermissionSummary = string.Format(restartTemplate, host);
            return;
        }

        var parts = new List<string>(2);
        if (!status.ScreenRecording)
            parts.Add(L("ComputerUse.PermissionScreenRecording", "Screen Recording"));
        if (!status.Accessibility || !status.PostEvent)
            parts.Add(L("ComputerUse.PermissionAccessibility", "Accessibility"));
        var template = L("ComputerUse.MacPermissionMissing",
            "macOS requires {0} permission for {1}. Grant access in System Settings → Privacy & Security, then restart Athena.");
        MacPermissionSummary = string.Format(template, string.Join(" & ", parts), host);
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        var desktop = DesktopTarget;
        try
        {
            var previous = SelectedWindow;
            Windows = [desktop, ..await _service.ListWindowsAsync(token)];
            SelectedWindow = Windows.FirstOrDefault(candidate => candidate == previous) ?? desktop;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Windows = [desktop];
            SelectedWindow = desktop;
            Status = L("ComputerUse.DesktopReady", "Ask Athena in chat to operate the current desktop.");
            Detail = exception.Message;
        }
    }

    public void RequestTakeover() => _service.RequestDesktopTakeover();

    public Task ResumeAsync(CancellationToken token) => _service.ResumeDesktopAsync(token);

    partial void OnSelectedWindowChanged(ComputerUseTarget? value)
    {
        _service.SelectedTarget = value;
        if (value is not null && !Busy)
        {
            Status = value.IsDesktop
                ? L("ComputerUse.DesktopReady", "Ask Athena in chat to operate the current desktop.")
                : L("ComputerUse.TargetReady", "Window selected. Ask Athena to operate it in chat.");
            Detail = value.Title;
        }
    }

    public void Update(ComputerUseProgress progress)
    {
        HasFrame |= progress.Frame is not null;
        if (progress.Phase == ComputerUsePhase.Paused)
        {
            IsPaused = true;
            PauseReason = string.IsNullOrWhiteSpace(progress.Detail)
                ? L("ComputerUse.PauseDefaultReason", "Desktop automation is paused for your direct control. Click Resume when ready.")
                : progress.Detail;
        }
        else if (progress.Phase is ComputerUsePhase.Resumed or ComputerUsePhase.Completed or ComputerUsePhase.Stopped or ComputerUsePhase.Failed or ComputerUsePhase.TimedOut)
        {
            IsPaused = false;
            PauseReason = "";
        }

        Status = progress.Phase switch
        {
            ComputerUsePhase.Observing => L("ComputerUse.Observing", "Observing the screen"),
            ComputerUsePhase.Thinking => L("ComputerUse.Thinking", "Planning next steps"),
            ComputerUsePhase.Moving => L("ComputerUse.Moving", "Moving the AI cursor"),
            ComputerUsePhase.Clicking => L("ComputerUse.Clicking", "Clicked"),
            ComputerUsePhase.Typing => L("ComputerUse.Typing", "Entering text"),
            ComputerUsePhase.Scrolling => L("ComputerUse.Scrolling", "Scrolling"),
            ComputerUsePhase.Waiting => L("ComputerUse.Waiting", "Waiting for UI"),
            ComputerUsePhase.Extracting => L("ComputerUse.Extracting", "Reading clipboard"),
            ComputerUsePhase.Navigating => L("ComputerUse.Navigating", "Switching window or app"),
            ComputerUsePhase.OtherAction => L("ComputerUse.OtherAction", "Input sent"),
            ComputerUsePhase.Paused => L("ComputerUse.Paused", "Paused for your control"),
            ComputerUsePhase.Resumed => L("ComputerUse.Resumed", "Resumed"),
            ComputerUsePhase.Completed => L("ComputerUse.Completed", "Completed"),
            ComputerUsePhase.Stopped => L("ComputerUse.Stopped", "Stopped"),
            ComputerUsePhase.TimedOut => L("ComputerUse.TimedOut", "The desktop task reached its time limit."),
            _ => L("ComputerUse.Failed", "Computer Use could not finish")
        };
        if (progress.Detail is not null)
            Detail = progress.Detail;
        SyncTaskControls();
    }

    public string L(string key, string fallback) => _localization.GetString(key, fallback);
}
