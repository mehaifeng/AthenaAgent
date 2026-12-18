using System;
using System.Collections.Generic;
using System.Globalization;

namespace Athena.UI.Services.ComputerUse;

internal enum DesktopDecisionKind
{
    Act,
    Handoff,
    Finish
}

internal sealed record DesktopPermissionStatus(
    bool ScreenRecording,
    bool Accessibility,
    string? ResponsibleBundleId = null,
    string? ResponsibleExecutable = null,
    string? Note = null,
    bool PostEvent = true)
{
    public bool IsReady => ScreenRecording && Accessibility && PostEvent;
    public bool NeedsRestartForPostEvent => ScreenRecording && Accessibility && !PostEvent;
}

internal sealed record DesktopWindowInfo(
    int Pid,
    long WindowId,
    string AppName,
    string Title,
    int X,
    int Y,
    int Width,
    int Height,
    int ZIndex,
    bool IsFrontmost)
{
    public string WindowKey => string.IsNullOrWhiteSpace(Title)
        ? $"{AppName}#{Pid}:{WindowId}"
        : $"{AppName} — {Title} (#{Pid}:{WindowId})";
}

internal sealed record DesktopFrameFingerprint(
    byte[] Grid16x16,
    byte[] Sha256,
    string FrontmostWindowKey,
    int Width,
    int Height,
    byte[]? RgbGrid32x32 = null);

internal sealed record DesktopVisualDiff(
    bool VisuallyChanged,
    bool ExactSameBytes,
    bool WindowChanged,
    double MeanAbsDiff,
    double ChangedBlockFraction);

internal sealed record DesktopStepAction(
    string Action,
    string? Ref = null,
    int? Element = null,
    double? X = null,
    double? Y = null,
    double? ToX = null,
    double? ToY = null,
    IReadOnlyList<ComputerUsePoint>? Points = null,
    string? Button = null,
    int ClickCount = 1,
    string? Text = null,
    bool Clear = false,
    bool PressEnter = false,
    string? Key = null,
    string? Direction = null,
    int? Amount = null,
    int? Pid = null,
    long? WindowId = null,
    string? AppName = null,
    string? BundleId = null,
    int? WaitMs = null,
    int? DurationMs = null,
    IReadOnlyList<double>? RefBox = null,
    IReadOnlyList<ComputerUsePoint>? SamplePoints = null)
{
    public int? EffectiveElementIndex =>
        Element is { } idx and >= 1 ? idx
        : TryParseRefIndex(Ref, out var parsed) ? parsed
        : null;

    public static bool TryParseRefIndex(string? raw, out int index)
    {
        index = 0;
        var normalized = BrowserStepAction.NormalizeRef(raw);
        return normalized is not null
            && normalized.StartsWith('e')
            && int.TryParse(normalized[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out index)
            && index >= 1;
    }

    public string Describe() => Action switch
    {
        "click" => ClickCount >= 2
            ? $"double-click {DescribeTarget()}"
            : string.Equals(Button, "right", StringComparison.OrdinalIgnoreCase)
                ? $"right-click {DescribeTarget()}"
                : $"click {DescribeTarget()}",
        "hover" => $"hover {DescribeTarget()}",
        "drag" => DurationMs is { } d
            ? $"drag ({X:0},{Y:0}) → ({ToX:0},{ToY:0}) ({d}ms)"
            : $"drag ({X:0},{Y:0}) → ({ToX:0},{ToY:0})",
        "drag_path" => Points is { Count: >= 2 }
            ? $"drag_path ({Points.Count} pts: ({Points[0].X:0},{Points[0].Y:0})→({Points[^1].X:0},{Points[^1].Y:0}))"
            : "drag_path",
        "type_text" => EffectiveElementIndex is { } e
            ? $"type into [e{e}]"
            : X is { } tx && Y is { } ty
                ? $"type at ({tx:0},{ty:0})"
                : "type text",
        "press_key" => $"press {Key}",
        "scroll" => $"scroll {Direction}" + (X is { } sx && Y is { } sy ? $" at ({sx:0},{sy:0})" : ""),
        "focus_window" => WindowId is > 0 ? $"focus window pid={Pid} id={WindowId}" : $"focus app pid={Pid}",
        "launch_app" => $"launch {AppName ?? BundleId}",
        "wait" => $"wait {WaitMs ?? 500}ms",
        "clipboard_read" => "read clipboard",
        "inspect_region" => X is { } rx0 && Y is { } ry0 && ToX is { } rx1 && ToY is { } ry1
            ? $"inspect ({rx0:0},{ry0:0})..({rx1:0},{ry1:0})"
            : "inspect region",
        _ => Action
    };

    private string DescribeTarget() =>
        EffectiveElementIndex is { } e ? $"[e{e}]"
        : X is { } x && Y is { } y ? $"({x:0},{y:0})"
        : "(current)";
}

internal sealed record DesktopPlanDecision(
    DesktopDecisionKind Kind,
    IReadOnlyList<DesktopStepAction> Steps,
    string? Intention = null,
    string? Notes = null,
    bool Success = false,
    string? Summary = null);

internal sealed record DesktopBatchExecutionResult(
    bool AllSucceeded,
    int ExecutedCount,
    int TotalCount,
    bool StoppedForWindowChange,
    bool StoppedForHuman,
    string Report,
    string? ClipboardData = null,
    bool HadAnyEffect = true,
    string? NoOpTargetKey = null,
    DesktopFrameFingerprint? FinalFingerprint = null,
    string? FrontmostWindowKey = null,
    ComputerUseFrame? NextFrame = null,
    IReadOnlyList<ComputerUseRegionCrop>? InspectedRegions = null);
