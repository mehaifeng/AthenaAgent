using Serilog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Athena.UI.Services.ComputerUse;

internal interface IDesktopBatchSession : IComputerUseSession
{
    Task<DesktopBatchExecutionResult> ExecuteBatchAsync(
        ComputerUseFrame frame,
        DesktopPlanDecision decision,
        Func<bool> isSuperseded,
        Func<ComputerUsePhase, string?, ComputerUseCursor?, Task> onPhase,
        Func<CancellationToken, Task<ComputerUseFrame>> observeFresh,
        CancellationToken token);
}

// The C ABI uses the same desktop action contract on Windows, macOS and X11.
internal sealed class NativeDesktopSession(
    string id,
    Func<string, object, CancellationToken, Task<JsonElement>> call,
    bool enableRichObservation = true) : IDesktopBatchSession
{
    private const int FrontmostAxTimeoutMs = 400;
    private const int MaxVisibleWindows = 16;

    private ComputerUseFrame? _latest;
    private int _screenWidth, _screenHeight;
    private int _captureWidth, _captureHeight;
    private ComputerUseCursor? _cursor;

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightPostEventAccess();

    internal static bool CheckMacPostEventAccess()
    {
        if (!OperatingSystem.IsMacOS()) return true;
        try { return CGPreflightPostEventAccess(); }
        catch { return true; }
    }

    internal static async Task<DesktopPermissionStatus> CheckPermissionsAsync(
        Func<string, object, CancellationToken, Task<JsonElement>> driverCall,
        CancellationToken token,
        bool probeLiveMacPostEvent = false)
    {
        var result = await driverCall("check_permissions", new { prompt = false }, token).ConfigureAwait(false);
        if (!result.TryGetProperty("structuredContent", out var sc) || sc.ValueKind != JsonValueKind.Object)
            return new(ScreenRecording: true, Accessibility: true, PostEvent: !probeLiveMacPostEvent || CheckMacPostEventAccess());

        var screen = ReadBool(sc, "screen_recording", defaultValue: true);
        var ax = ReadBool(sc, "accessibility", defaultValue: true);
        var postEvent = !probeLiveMacPostEvent || CheckMacPostEventAccess();
        string? bundleId = null;
        string? executable = null;
        string? note = null;
        if (sc.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object)
        {
            bundleId = ReadOptionalString(source, "responsible_bundle_id");
            executable = ReadOptionalString(source, "responsible_executable");
            note = ReadOptionalString(source, "note");
        }
        return new(screen, ax, bundleId, executable, note, postEvent);
    }

    internal static IReadOnlyList<DesktopWindowInfo> ParseWindows(JsonElement listWindowsResult)
    {
        if (!listWindowsResult.TryGetProperty("structuredContent", out var sc)
            || sc.ValueKind != JsonValueKind.Object
            || !sc.TryGetProperty("windows", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
            return [];

        var myPid = Environment.ProcessId;
        var parsed = new List<DesktopWindowInfo>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var pid = ReadInt(item, "pid");
            var windowId = ReadLong(item, "window_id");
            if (pid <= 0 || windowId <= 0) continue;
            var layer = ReadInt(item, "layer");
            if (layer != 0) continue;

            var appName = ReadString(item, "app_name");
            var title = ReadString(item, "title");
            int x = 0, y = 0, w = 0, h = 0;
            if (item.TryGetProperty("bounds", out var bounds) && bounds.ValueKind == JsonValueKind.Object)
            {
                x = (int)Math.Round(ReadDouble(bounds, "x"));
                y = (int)Math.Round(ReadDouble(bounds, "y"));
                w = (int)Math.Round(ReadDouble(bounds, "width"));
                h = (int)Math.Round(ReadDouble(bounds, "height"));
            }
            if (w <= 2 || h <= 2) continue;
            if (pid == myPid && (string.IsNullOrWhiteSpace(title)
                || title.Contains("Cursor", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Overlay", StringComparison.OrdinalIgnoreCase)
                || appName.Contains("Cursor", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (string.IsNullOrWhiteSpace(appName) && string.IsNullOrWhiteSpace(title))
                continue;

            var zIndex = ReadInt(item, "z_index", defaultValue: int.MaxValue);
            parsed.Add(new DesktopWindowInfo(pid, windowId, appName, title, x, y, w, h, zIndex, IsFrontmost: false));
        }

        // Preserve the driver's front-to-back window order (on macOS z_index is higher for frontmost windows;
        // sorting ascending would invert the stack and mark the bottommost window as [ACTIVE]).
        var result = new List<DesktopWindowInfo>(Math.Min(MaxVisibleWindows, parsed.Count));
        for (var i = 0; i < parsed.Count && result.Count < MaxVisibleWindows; i++)
            result.Add(parsed[i] with { IsFrontmost = i == 0 });
        return result;
    }

    public async Task<ComputerUseFrame> ObserveAsync(CancellationToken token)
    {
        IReadOnlyList<DesktopWindowInfo> rawWindows = [];
        DesktopWindowInfo? rawFrontmost = null;
        string? axMarkdown = null;
        IReadOnlyList<ComputerUseElement> axElements = [];

        // Query window roster and bounded frontmost AX BEFORE get_desktop_state so the final capture
        // call is always get_desktop_state (preserving contract expectations and minimizing capture drift).
        if (enableRichObservation)
        {
            rawWindows = await TryListWindowsAsync(token).ConfigureAwait(false);
            rawFrontmost = rawWindows.FirstOrDefault();
            if (rawFrontmost is not null && rawFrontmost.Pid != Environment.ProcessId)
                (axMarkdown, axElements) = await TryReadFrontmostAxAsync(rawFrontmost, token).ConfigureAwait(false);
        }

        var result = await call("get_desktop_state", new { session = id, max_image_dimension = DesktopFrameAnalyzer.DefaultMaxImageDimension }, token).ConfigureAwait(false);
        var state = result.GetProperty("structuredContent");
        var image = result.GetProperty("content").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("type").GetString() == "image");
        if (image.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Desktop capture failed. On macOS grant Athena Screen Recording and Accessibility access.");

        _screenWidth = state.GetProperty("screen_width").GetInt32();
        _screenHeight = state.GetProperty("screen_height").GetInt32();
        _captureWidth = state.GetProperty("screenshot_width").GetInt32();
        _captureHeight = state.GetProperty("screenshot_height").GetInt32();

        var rawBytes = image.GetProperty("data").GetBytesFromBase64();
        var rawMime = image.GetProperty("mimeType").GetString()!;
        var optimized = DesktopFrameAnalyzer.OptimizeScreenshot(rawBytes, rawMime, _captureWidth, _captureHeight);

        var windows = ScaleWindowsToScreenshot(rawWindows, _screenWidth, _screenHeight, optimized.Width, optimized.Height);
        var frontmost = windows.FirstOrDefault();
        var mappedElements = MapWindowElementsToScreenshot(axElements, rawFrontmost, _screenWidth, _screenHeight, optimized.Width, optimized.Height);
        var frontmostKey = frontmost?.WindowKey ?? "";
        var tree = BuildDesktopTree(windows, frontmost, axMarkdown, mappedElements);
        var fingerprint = DesktopFrameAnalyzer.ComputeFingerprint(optimized.Bytes, frontmostKey, optimized.Width, optimized.Height);

        _latest = new ComputerUseFrame(
            optimized.Bytes,
            optimized.MimeType,
            optimized.Width,
            optimized.Height,
            tree,
            state.GetProperty("capture_id").GetString(),
            mappedElements,
            IsDesktop: true)
        {
            FrontmostWindowKey = frontmostKey,
            VisibleWindows = windows,
            VisualFingerprint = fingerprint
        };
        return _latest;
    }

    private static IReadOnlyList<DesktopWindowInfo> ScaleWindowsToScreenshot(
        IReadOnlyList<DesktopWindowInfo> rawWindows,
        int screenWidth,
        int screenHeight,
        int screenshotWidth,
        int screenshotHeight)
    {
        if (rawWindows.Count == 0 || screenWidth <= 0 || screenHeight <= 0 || screenshotWidth <= 0 || screenshotHeight <= 0)
            return rawWindows;
        if (screenWidth == screenshotWidth && screenHeight == screenshotHeight)
            return rawWindows;

        var sx = screenshotWidth / (double)screenWidth;
        var sy = screenshotHeight / (double)screenHeight;
        var scaled = new List<DesktopWindowInfo>(rawWindows.Count);
        foreach (var w in rawWindows)
        {
            scaled.Add(w with
            {
                X = (int)Math.Round(w.X * sx),
                Y = (int)Math.Round(w.Y * sy),
                Width = Math.Max(1, (int)Math.Round(w.Width * sx)),
                Height = Math.Max(1, (int)Math.Round(w.Height * sy))
            });
        }
        return scaled;
    }

    public async Task<string> ActAsync(ComputerUseFrame frame, ComputerUseAction action, double x, double y, CancellationToken token)
    {
        if (!ReferenceEquals(frame, _latest)) throw new InvalidOperationException("Observe the desktop again before sending input.");
        _latest = null;
        var (dx, dy) = MapToCaptureCoords(frame, x, y);
        var arguments = new Dictionary<string, object> { ["session"] = id, ["scope"] = "desktop" };
        var tool = action.Action;
        switch (tool)
        {
            case "click" or "double_click" or "right_click":
                tool = "click";
                if (action.Action == "double_click") arguments["count"] = 2;
                if (action.Action == "right_click") arguments["button"] = "right";
                arguments["delivery_mode"] = "foreground";
                arguments["x"] = dx;
                arguments["y"] = dy;
                arguments["capture_id"] = frame.CaptureId!;
                break;
            case "scroll":
                arguments["x"] = OperatingSystem.IsMacOS() ? dx : Math.Floor(x * _screenWidth / frame.Width);
                arguments["y"] = OperatingSystem.IsMacOS() ? dy : Math.Floor(y * _screenHeight / frame.Height);
                arguments["direction"] = action.Direction!;
                break;
            case "type_text":
                if (action.X is not null && action.Y is not null)
                {
                    await call("click", new Dictionary<string, object>
                    {
                        ["session"] = id,
                        ["scope"] = "desktop",
                        ["delivery_mode"] = "foreground",
                        ["x"] = dx,
                        ["y"] = dy,
                        ["capture_id"] = frame.CaptureId!
                    }, token).ConfigureAwait(false);
                    await Task.Delay(140, token).ConfigureAwait(false);
                }
                arguments["text"] = action.Text!;
                break;
            case "press_key":
                if (!DesktopKeys.TryParse(action.Key, out var keys)) throw new InvalidOperationException("Unsupported desktop key.");
                if (keys.Length == 1) arguments["key"] = keys[0];
                else { tool = "hotkey"; arguments["keys"] = keys; }
                break;
            default: throw new InvalidOperationException("Unsupported desktop action.");
        }
        var result = await call(tool, arguments, token).ConfigureAwait(false);
        return ReadText(result);
    }

    public async Task<DesktopBatchExecutionResult> ExecuteBatchAsync(
        ComputerUseFrame frame,
        DesktopPlanDecision decision,
        Func<bool> isSuperseded,
        Func<ComputerUsePhase, string?, ComputerUseCursor?, Task> onPhase,
        Func<CancellationToken, Task<ComputerUseFrame>> observeFresh,
        CancellationToken token)
    {
        if (!ReferenceEquals(frame, _latest))
            throw new InvalidOperationException("Observe the desktop again before sending input.");
        _latest = null;

        var steps = decision.Steps;
        var logLines = new List<string>(steps.Count + 2);
        var executed = 0;
        var allSucceeded = true;
        var stoppedForWindowChange = false;
        var stoppedForHuman = false;
        var captureIdAvailable = !string.IsNullOrWhiteSpace(frame.CaptureId);
        string? clipboardData = null;
        string? lastClickTargetKey = null;
        var onlyPassiveActions = true;
        var intention = decision.Intention;
        List<ComputerUseRegionCrop>? inspectedRegions = null;

        try
        {
            for (var i = 0; i < steps.Count; i++)
        {
            if (isSuperseded())
            {
                stoppedForHuman = true;
                logLines.Add($"Step {i + 1}: paused for human takeover.");
                break;
            }
            token.ThrowIfCancellationRequested();

            var step = steps[i];
            try
            {
                switch (step.Action)
                {
                    case "click":
                    {
                        onlyPassiveActions = false;
                        var (x, y, elem, highlight) = ResolveDesktopPoint(frame, step);
                        lastClickTargetKey = BuildTargetBucketKey(elem, x, y);
                        var px = x / frame.Width;
                        var py = y / frame.Height;
                        _cursor = ComputerUseCursor.Move(_cursor, px, py) with
                        {
                            StatusText = intention ?? step.Describe(),
                            HighlightRect = highlight
                        };
                        await onPhase(ComputerUsePhase.Moving, intention ?? step.Describe(), _cursor).ConfigureAwait(false);
                        await Task.Delay(ComputerUseCursor.BrowserMoveMilliseconds, token).ConfigureAwait(false);

                        if (elem is not null && !string.IsNullOrWhiteSpace(elem.Token) && step.ClickCount == 1 && !string.Equals(step.Button, "right", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                var axArgs = new Dictionary<string, object>
                                {
                                    ["session"] = id,
                                    ["element_token"] = elem.Token,
                                    ["delivery_mode"] = "foreground"
                                };
                                await call("click", axArgs, token).ConfigureAwait(false);
                            }
                            catch
                            {
                                await ClickDesktopPixelsAsync(frame, x, y, step.Button, step.ClickCount, captureIdAvailable, token).ConfigureAwait(false);
                                captureIdAvailable = false;
                            }
                        }
                        else
                        {
                            await ClickDesktopPixelsAsync(frame, x, y, step.Button, step.ClickCount, captureIdAvailable, token).ConfigureAwait(false);
                            captureIdAvailable = false;
                        }

                        _cursor = ComputerUseCursor.ClickAt(_cursor, px, py, intention ?? step.Describe(), highlight);
                        await onPhase(ComputerUsePhase.Clicking, step.Describe(), _cursor).ConfigureAwait(false);
                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }

                    case "hover":
                    {
                        onlyPassiveActions = false;
                        var (x, y, _, highlight) = ResolveDesktopPoint(frame, step);
                        var (dx, dy) = MapToCaptureCoords(frame, x, y);
                        var px = x / frame.Width;
                        var py = y / frame.Height;
                        _cursor = ComputerUseCursor.Move(_cursor, px, py) with
                        {
                            StatusText = intention ?? step.Describe(),
                            HighlightRect = highlight
                        };
                        await onPhase(ComputerUsePhase.Moving, step.Describe(), _cursor).ConfigureAwait(false);
                        await call("move_cursor", new Dictionary<string, object>
                        {
                            ["session"] = id,
                            ["scope"] = "desktop",
                            ["delivery_mode"] = "foreground",
                            ["x"] = dx,
                            ["y"] = dy
                        }, token).ConfigureAwait(false);
                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }

                    case "drag":
                    {
                        onlyPassiveActions = false;
                        var (fx, fy) = ValidatePixelPoint(frame, step.X, step.Y);
                        var (tx, ty) = ValidatePixelPoint(frame, step.ToX, step.ToY);
                        var (dfx, dfy) = MapToCaptureCoords(frame, fx, fy);
                        var (dtx, dty) = MapToCaptureCoords(frame, tx, ty);
                        _cursor = ComputerUseCursor.Move(_cursor, fx / frame.Width, fy / frame.Height) with { StatusText = intention ?? step.Describe() };
                        await onPhase(ComputerUsePhase.Moving, step.Describe(), _cursor).ConfigureAwait(false);
                        await Task.Delay(steps.Count > 1 ? 30 : 120, token).ConfigureAwait(false);

                        var dragDurationMs = Math.Clamp(step.DurationMs ?? (steps.Count > 1 ? 180 : 420), 60, 2000);
                        var dragSteps = Math.Clamp(dragDurationMs / 20, 6, 40);
                        await call("drag", new Dictionary<string, object>
                        {
                            ["session"] = id,
                            ["scope"] = "desktop",
                            ["delivery_mode"] = "foreground",
                            ["from_x"] = dfx,
                            ["from_y"] = dfy,
                            ["to_x"] = dtx,
                            ["to_y"] = dty,
                            ["duration_ms"] = dragDurationMs,
                            ["steps"] = dragSteps
                        }, token).ConfigureAwait(false);

                        _cursor = ComputerUseCursor.Move(_cursor, tx / frame.Width, ty / frame.Height) with { StatusText = intention ?? step.Describe() };
                        await onPhase(ComputerUsePhase.OtherAction, step.Describe(), _cursor).ConfigureAwait(false);
                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }

                    case "drag_path":
                    {
                        onlyPassiveActions = false;
                        if (step.Points is not { Count: >= 2 } pts)
                            throw new InvalidOperationException("drag_path requires at least 2 points.");
                        var (startX, startY) = ValidatePixelPoint(frame, pts[0].X, pts[0].Y);
                        _cursor = ComputerUseCursor.Move(_cursor, startX / frame.Width, startY / frame.Height) with { StatusText = intention ?? step.Describe() };
                        await onPhase(ComputerUsePhase.Moving, step.Describe(), _cursor).ConfigureAwait(false);
                        var segCount = pts.Count - 1;
                        var segDurationMs = Math.Clamp((step.DurationMs ?? Math.Min(1000, segCount * 80)) / segCount, 40, 600);
                        var segSteps = Math.Clamp(segDurationMs / 20, 4, 20);
                        double endX = startX, endY = startY;
                        for (var k = 0; k < segCount; k++)
                        {
                            var (fx, fy) = ValidatePixelPoint(frame, pts[k].X, pts[k].Y);
                            var (tx, ty) = ValidatePixelPoint(frame, pts[k + 1].X, pts[k + 1].Y);
                            var (dfx, dfy) = MapToCaptureCoords(frame, fx, fy);
                            var (dtx, dty) = MapToCaptureCoords(frame, tx, ty);
                            await call("drag", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["scope"] = "desktop",
                                ["delivery_mode"] = "foreground",
                                ["from_x"] = dfx,
                                ["from_y"] = dfy,
                                ["to_x"] = dtx,
                                ["to_y"] = dty,
                                ["duration_ms"] = segDurationMs,
                                ["steps"] = segSteps
                            }, token).ConfigureAwait(false);
                            endX = tx;
                            endY = ty;
                        }
                        _cursor = ComputerUseCursor.Move(_cursor, endX / frame.Width, endY / frame.Height) with { StatusText = intention ?? step.Describe() };
                        await onPhase(ComputerUsePhase.OtherAction, step.Describe(), _cursor).ConfigureAwait(false);
                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }

                    case "type_text":
                    {
                        onlyPassiveActions = false;
                        double? focusX = null;
                        double? focusY = null;
                        NormalizedRect? highlight = null;
                        if (step.EffectiveElementIndex is not null || (step.X is not null && step.Y is not null))
                        {
                            var (tx, ty, _, rect) = ResolveDesktopPoint(frame, step);
                            focusX = tx;
                            focusY = ty;
                            highlight = rect;
                            var px = tx / frame.Width;
                            var py = ty / frame.Height;
                            _cursor = ComputerUseCursor.Move(_cursor, px, py) with { StatusText = intention ?? step.Describe(), HighlightRect = highlight };
                            await onPhase(ComputerUsePhase.Moving, step.Describe(), _cursor).ConfigureAwait(false);
                            await Task.Delay(100, token).ConfigureAwait(false);
                            await ClickDesktopPixelsAsync(frame, tx, ty, "left", 1, captureIdAvailable, token).ConfigureAwait(false);
                            captureIdAvailable = false;
                            await Task.Delay(120, token).ConfigureAwait(false);
                        }

                        var cursorX = focusX is { } cx ? cx / frame.Width : _cursor?.X ?? 0.5;
                        var cursorY = focusY is { } cy ? cy / frame.Height : _cursor?.Y ?? 0.5;
                        _cursor = ComputerUseCursor.TypeAt(_cursor, cursorX, cursorY, intention ?? step.Describe(), highlight);
                        await onPhase(ComputerUsePhase.Typing, step.Describe(), _cursor).ConfigureAwait(false);

                        if (step.Clear)
                        {
                            var selectAll = OperatingSystem.IsMacOS() ? new[] { "cmd", "a" } : new[] { "ctrl", "a" };
                            await call("hotkey", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["scope"] = "desktop",
                                ["delivery_mode"] = "foreground",
                                ["keys"] = selectAll
                            }, token).ConfigureAwait(false);
                            await Task.Delay(40, token).ConfigureAwait(false);
                            await call("press_key", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["scope"] = "desktop",
                                ["delivery_mode"] = "foreground",
                                ["key"] = "backspace"
                            }, token).ConfigureAwait(false);
                            await Task.Delay(40, token).ConfigureAwait(false);
                        }

                        var methodUsed = await TypeOrPasteTextAsync(step.Text!, token).ConfigureAwait(false);

                        if (step.PressEnter)
                        {
                            await Task.Delay(60, token).ConfigureAwait(false);
                            await call("press_key", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["scope"] = "desktop",
                                ["delivery_mode"] = "foreground",
                                ["key"] = "enter"
                            }, token).ConfigureAwait(false);
                        }

                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} ({methodUsed}) -> ok");
                        break;
                    }

                    case "press_key":
                    {
                        onlyPassiveActions = false;
                        if (!DesktopKeys.TryParse(step.Key, out var keys))
                            throw new InvalidOperationException($"Unsupported desktop key '{step.Key}'.");
                        _cursor = ComputerUseCursor.TypeAt(_cursor, _cursor?.X ?? 0.5, _cursor?.Y ?? 0.5, intention ?? step.Describe());
                        await onPhase(ComputerUsePhase.OtherAction, step.Describe(), _cursor).ConfigureAwait(false);
                        if (keys.Length == 1)
                        {
                            await call("press_key", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["scope"] = "desktop",
                                ["delivery_mode"] = "foreground",
                                ["key"] = keys[0]
                            }, token).ConfigureAwait(false);
                        }
                        else
                        {
                            await call("hotkey", new Dictionary<string, object>
                            {
                                ["session"] = id,
                                ["scope"] = "desktop",
                                ["delivery_mode"] = "foreground",
                                ["keys"] = keys
                            }, token).ConfigureAwait(false);
                        }
                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }

                    case "scroll":
                    {
                        onlyPassiveActions = false;
                        var (sx, sy, _, highlight) = step.EffectiveElementIndex is not null || (step.X is not null && step.Y is not null)
                            ? ResolveDesktopPoint(frame, step)
                            : (frame.Width / 2.0, frame.Height / 2.0, (ComputerUseElement?)null, (NormalizedRect?)null);
                        var (dx, dy) = MapToCaptureCoords(frame, sx, sy);
                        _cursor = ComputerUseCursor.ScrollAt(_cursor, sx / frame.Width, sy / frame.Height, step.Direction!, intention ?? step.Describe(), highlight);
                        await onPhase(ComputerUsePhase.Scrolling, step.Describe(), _cursor).ConfigureAwait(false);
                        var scrollArgs = new Dictionary<string, object>
                        {
                            ["session"] = id,
                            ["scope"] = "desktop",
                            ["delivery_mode"] = "foreground",
                            ["x"] = OperatingSystem.IsMacOS() ? dx : Math.Floor(sx * _screenWidth / frame.Width),
                            ["y"] = OperatingSystem.IsMacOS() ? dy : Math.Floor(sy * _screenHeight / frame.Height),
                            ["direction"] = step.Direction!,
                            ["amount"] = step.Amount ?? 3
                        };
                        await call("scroll", scrollArgs, token).ConfigureAwait(false);
                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> ok");
                        break;
                    }

                    case "focus_window":
                    {
                        onlyPassiveActions = false;
                        _cursor = ComputerUseCursor.Wait(_cursor, intention ?? step.Describe());
                        await onPhase(ComputerUsePhase.Navigating, step.Describe(), _cursor).ConfigureAwait(false);
                        var focusArgs = new Dictionary<string, object>
                        {
                            ["session"] = id,
                            ["pid"] = step.Pid!.Value
                        };
                        if (step.WindowId is > 0)
                            focusArgs["window_id"] = step.WindowId.Value;

                        var focusNote = "focused";
                        var needsTitleBarClick = false;
                        try
                        {
                            var res = await call("bring_to_front", focusArgs, token).ConfigureAwait(false);
                            focusNote = ClipOneLine(ReadText(res), 120);
                        }
                        catch (InvalidOperationException ex) when (
                            ex.Message.Contains("unverified", StringComparison.OrdinalIgnoreCase)
                            || ex.Message.Contains("not verified", StringComparison.OrdinalIgnoreCase)
                            || ex.Message.Contains("focused=false", StringComparison.OrdinalIgnoreCase))
                        {
                            // Cua Driver frequently activates the process and raises the window on macOS while still
                            // returning bring_to_front_exact_window_unverified for CLI/Avalonia/non-AX windows.
                            needsTitleBarClick = true;
                            focusNote = "activated (falling back to title-bar click)";
                        }

                        var matchedWin = frame.VisibleWindows?.FirstOrDefault(w =>
                            step.WindowId is > 0 ? w.WindowId == step.WindowId.Value : w.Pid == step.Pid.Value);
                        if (matchedWin is not null && (needsTitleBarClick || (step.WindowId is > 0 && !matchedWin.IsFrontmost)))
                        {
                            var clickX = Math.Clamp(matchedWin.X + Math.Min(matchedWin.Width * 0.5, 90), 2, frame.Width - 2);
                            var clickY = Math.Clamp(matchedWin.Y + Math.Min(12, Math.Max(4, matchedWin.Height * 0.15)), 2, frame.Height - 2);
                            try
                            {
                                await ClickDesktopPixelsAsync(frame, clickX, clickY, "left", 1, captureIdAvailable, token).ConfigureAwait(false);
                                captureIdAvailable = false;
                                focusNote = $"activated + clicked window title bar @({clickX:0},{clickY:0})";
                            }
                            catch (Exception clickEx) when (clickEx is not OperationCanceledException)
                            {
                                Log.Debug(clickEx, "Title-bar focus click fallback failed");
                            }
                        }

                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> {focusNote}");
                        await Task.Delay(260, token).ConfigureAwait(false);
                        stoppedForWindowChange = true;
                        break;
                    }

                    case "launch_app":
                    {
                        onlyPassiveActions = false;
                        _cursor = ComputerUseCursor.Wait(_cursor, intention ?? step.Describe());
                        await onPhase(ComputerUsePhase.Navigating, step.Describe(), _cursor).ConfigureAwait(false);
                        var launchArgs = new Dictionary<string, object> { ["session"] = id };
                        if (!string.IsNullOrWhiteSpace(step.BundleId))
                            launchArgs["bundle_id"] = step.BundleId;
                        else if (!string.IsNullOrWhiteSpace(step.AppName))
                            launchArgs["name"] = step.AppName;
                        var res = await call("launch_app", launchArgs, token).ConfigureAwait(false);
                        executed++;
                        logLines.Add($"Step {i + 1}: {step.Describe()} -> {ClipOneLine(ReadText(res), 120)}");
                        await Task.Delay(500, token).ConfigureAwait(false);
                        stoppedForWindowChange = true;
                        break;
                    }

                    case "wait":
                    {
                        var ms = Math.Clamp(step.WaitMs ?? 600, 100, 5000);
                        _cursor = ComputerUseCursor.Wait(_cursor, intention ?? step.Describe());
                        await onPhase(ComputerUsePhase.Waiting, step.Describe(), _cursor).ConfigureAwait(false);
                        await Task.Delay(ms, token).ConfigureAwait(false);
                        executed++;
                        logLines.Add($"Step {i + 1}: waited {ms}ms");
                        break;
                    }

                    case "clipboard_read":
                    {
                        _cursor = ComputerUseCursor.Extract(_cursor, intention ?? "Reading clipboard");
                        await onPhase(ComputerUsePhase.Extracting, step.Describe(), _cursor).ConfigureAwait(false);
                        var clipResult = await call("clipboard_read", new { session = id, include_text = true }, token).ConfigureAwait(false);
                        var (supported, privacySensitive, clipText) = ParseClipboardRead(clipResult);
                        if (!supported)
                            logLines.Add($"Step {i + 1}: clipboard_read -> clipboard not supported.");
                        else if (privacySensitive)
                            logLines.Add($"Step {i + 1}: clipboard_read -> skipped (privacy-sensitive clipboard content).");
                        else
                        {
                            clipboardData = clipText ?? "";
                            logLines.Add($"Step {i + 1}: clipboard_read -> read {clipboardData.Length} chars.");
                        }
                        executed++;
                        break;
                    }

                    case "inspect_region":
                    {
                        if (!TryCreateRegionCrop(frame, step, out var crop, out var cropMsg))
                            throw new InvalidOperationException(cropMsg);
                        await onPhase(ComputerUsePhase.Extracting, step.Describe(), _cursor).ConfigureAwait(false);
                        inspectedRegions ??= [];
                        if (inspectedRegions.Count < 2)
                            inspectedRegions.Add(crop!);
                        executed++;
                        logLines.Add($"Step {i + 1}: {cropMsg}");
                        break;
                    }

                    default:
                        throw new InvalidOperationException($"Unsupported desktop action '{step.Action}'.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                allSucceeded = false;
                logLines.Add($"Step {i + 1} ({step.Describe()}) FAILED: {ex.Message}");
                break;
            }

            if (stoppedForWindowChange)
            {
                if (i + 1 < steps.Count)
                    logLines.Add($"Stopped remaining {steps.Count - i - 1} step(s) so you can observe the newly focused window first.");
                break;
            }

                if (i + 1 < steps.Count)
                    await Task.Delay(90, token).ConfigureAwait(false);
            }

            // Brief settle delay before post-batch verification screenshot (animations / IME commit).
            if (!stoppedForHuman && executed > 0)
                await Task.Delay(stoppedForWindowChange ? 180 : 220, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (executed == 0 && logLines.Count == 0 && string.IsNullOrEmpty(clipboardData))
                throw;
            logLines.Add($"Interrupted by user after executing {executed}/{steps.Count} step(s).");
            return new DesktopBatchExecutionResult(
                AllSucceeded: false,
                ExecutedCount: executed,
                TotalCount: steps.Count,
                StoppedForWindowChange: stoppedForWindowChange,
                StoppedForHuman: stoppedForHuman,
                Report: string.Join('\n', logLines),
                ClipboardData: clipboardData,
                HadAnyEffect: executed > 0 || stoppedForWindowChange || !string.IsNullOrEmpty(clipboardData),
                NoOpTargetKey: null,
                FinalFingerprint: null,
                FrontmostWindowKey: frame.FrontmostWindowKey,
                NextFrame: null);
        }

        DesktopFrameFingerprint? finalFingerprint = null;
        string? finalWindowKey = frame.FrontmostWindowKey;
        ComputerUseFrame? nextFrame = null;
        var hadVisualEffect = stoppedForWindowChange || !string.IsNullOrEmpty(clipboardData) || inspectedRegions is { Count: > 0 };
        string? noOpTargetKey = null;

        if (!stoppedForHuman && executed > 0)
        {
            if (onlyPassiveActions && inspectedRegions is { Count: > 0 } && !stoppedForWindowChange)
            {
                finalFingerprint = frame.VisualFingerprint;
            }
            else
            {
                try
                {
                    var afterFrame = await observeFresh(token).ConfigureAwait(false);
                    nextFrame = afterFrame;
                    finalFingerprint = afterFrame.VisualFingerprint;
                    finalWindowKey = afterFrame.FrontmostWindowKey;
                    var diff = DesktopFrameAnalyzer.Compare(frame.VisualFingerprint, finalFingerprint);
                    if (diff.VisuallyChanged)
                    {
                        hadVisualEffect = true;
                        if (diff.WindowChanged)
                            logLines.Add($"Foreground window changed to: {finalWindowKey}");
                    }
                    else if (!onlyPassiveActions && !stoppedForWindowChange && string.IsNullOrEmpty(clipboardData))
                    {
                        hadVisualEffect = false;
                        noOpTargetKey = lastClickTargetKey;
                        logLines.Add("NO VISUAL CHANGE detected after executing this batch.");
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    logLines.Add($"Interrupted by user after executing {executed}/{steps.Count} step(s).");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Debug(ex, "Post-batch desktop verification frame skipped");
                }
            }
        }

        return new DesktopBatchExecutionResult(
            AllSucceeded: allSucceeded,
            ExecutedCount: executed,
            TotalCount: steps.Count,
            StoppedForWindowChange: stoppedForWindowChange,
            StoppedForHuman: stoppedForHuman,
            Report: string.Join('\n', logLines),
            ClipboardData: clipboardData,
            HadAnyEffect: hadVisualEffect,
            NoOpTargetKey: noOpTargetKey,
            FinalFingerprint: finalFingerprint,
            FrontmostWindowKey: finalWindowKey,
            NextFrame: nextFrame,
            InspectedRegions: inspectedRegions);
    }

    internal static bool TryCreateRegionCrop(
        ComputerUseFrame frame,
        DesktopStepAction step,
        out ComputerUseRegionCrop? crop,
        out string message)
    {
        crop = null;
        if (step.X is not { } rx0 || step.Y is not { } ry0 || step.ToX is not { } rx1 || step.ToY is not { } ry1)
        {
            message = "inspect_region requires finite x, y, to_x, to_y screenshot coordinates.";
            return false;
        }
        var minX = Math.Min(rx0, rx1);
        var maxX = Math.Max(rx0, rx1);
        var minY = Math.Min(ry0, ry1);
        var maxY = Math.Max(ry0, ry1);
        var rendered = ComputerUseMediaLoader.RenderMagnifiedRegion(
            frame.Image, minX, minY, maxX, maxY, isPercentageBox: false, "desktop region");
        if (rendered is null)
        {
            message = "inspect_region box was too small or outside screenshot bounds.";
            return false;
        }
        crop = new ComputerUseRegionCrop(
            rendered.Value.Description,
            rendered.Value.Bytes,
            rendered.Value.MimeType,
            X0: minX,
            Y0: minY,
            X1: maxX,
            Y1: maxY,
            SourceFrameBytes: frame.Image,
            RefBox: step.RefBox,
            SamplePoints: step.SamplePoints);
        message = $"Prepared magnified inspection: {rendered.Value.Description}.";
        return true;
    }

    public Task EndAsync(CancellationToken token) => call("end_session", new { session = id }, token);

    private async Task ClickDesktopPixelsAsync(
        ComputerUseFrame frame,
        double x,
        double y,
        string? button,
        int clickCount,
        bool useCaptureId,
        CancellationToken token)
    {
        var (dx, dy) = MapToCaptureCoords(frame, x, y);
        var args = new Dictionary<string, object>
        {
            ["session"] = id,
            ["scope"] = "desktop",
            ["delivery_mode"] = "foreground",
            ["x"] = dx,
            ["y"] = dy
        };
        if (clickCount >= 2) args["count"] = 2;
        if (string.Equals(button, "right", StringComparison.OrdinalIgnoreCase)) args["button"] = "right";
        if (useCaptureId && !string.IsNullOrWhiteSpace(frame.CaptureId))
            args["capture_id"] = frame.CaptureId!;
        await call("click", args, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Enters text into the focused control. For non-ASCII/Unicode text or multiline text, uses
    /// Cua Driver's clipboard_write + Cmd+V/Ctrl+V paste with pre-read &amp; post-restore, while
    /// strictly skipping clipboard overwrite if the current clipboard is marked privacy_sensitive
    /// (e.g. a password manager).
    /// </summary>
    internal async Task<string> TypeOrPasteTextAsync(string text, CancellationToken token)
    {
        var needsClipboard = ContainsNonAsciiOrNewline(text);
        if (!needsClipboard)
        {
            await call("type_text", new Dictionary<string, object>
            {
                ["session"] = id,
                ["scope"] = "desktop",
                ["delivery_mode"] = "foreground",
                ["text"] = text
            }, token).ConfigureAwait(false);
            return "direct";
        }

        string? savedClipboard = null;
        var canRestoreClipboard = false;
        try
        {
            var preRead = await call("clipboard_read", new { session = id, include_text = true }, token).ConfigureAwait(false);
            var (supported, privacySensitive, existingText) = ParseClipboardRead(preRead);
            if (!supported || privacySensitive)
            {
                await call("type_text", new Dictionary<string, object>
                {
                    ["session"] = id,
                    ["scope"] = "desktop",
                    ["delivery_mode"] = "foreground",
                    ["text"] = text
                }, token).ConfigureAwait(false);
                return privacySensitive ? "direct (privacy clipboard preserved)" : "direct";
            }

            savedClipboard = existingText;
            canRestoreClipboard = existingText is not null;

            await call("clipboard_write", new { session = id, text }, token).ConfigureAwait(false);
            var pasteKeys = OperatingSystem.IsMacOS() ? new[] { "cmd", "v" } : new[] { "ctrl", "v" };
            await call("hotkey", new Dictionary<string, object>
            {
                ["session"] = id,
                ["scope"] = "desktop",
                ["delivery_mode"] = "foreground",
                ["keys"] = pasteKeys
            }, token).ConfigureAwait(false);
            await Task.Delay(120, token).ConfigureAwait(false);
            return "clipboard-paste";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Clipboard paste fallback to direct type_text");
            await call("type_text", new Dictionary<string, object>
            {
                ["session"] = id,
                ["scope"] = "desktop",
                ["delivery_mode"] = "foreground",
                ["text"] = text
            }, token).ConfigureAwait(false);
            return "direct-fallback";
        }
        finally
        {
            if (canRestoreClipboard && savedClipboard is not null)
            {
                try
                {
                    using var restoreCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await call("clipboard_write", new { session = id, text = savedClipboard }, restoreCts.Token).ConfigureAwait(false);
                }
                catch { /* Best-effort clipboard restore */ }
            }
        }
    }

    private async Task<IReadOnlyList<DesktopWindowInfo>> TryListWindowsAsync(CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(800);
            var result = await call("list_windows", new { on_screen_only = true, session = id }, cts.Token).ConfigureAwait(false);
            return ParseWindows(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return [];
        }
    }

    private async Task<(string? Markdown, IReadOnlyList<ComputerUseElement> Elements)> TryReadFrontmostAxAsync(
        DesktopWindowInfo frontmost,
        CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(FrontmostAxTimeoutMs + 250);
            var result = await call("get_window_state", new
            {
                pid = frontmost.Pid,
                window_id = frontmost.WindowId,
                session = id,
                include_screenshot = false,
                include_accessibility_tree = true,
                tree_format = "both",
                max_elements = 60,
                max_depth = 8,
                timeout_ms = FrontmostAxTimeoutMs
            }, cts.Token).ConfigureAwait(false);

            if (!result.TryGetProperty("structuredContent", out var sc) || sc.ValueKind != JsonValueKind.Object)
                return (null, []);

            var md = ReadOptionalString(sc, "tree_markdown");
            var elements = ReadAxElements(sc);
            return (md, elements);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return (null, []);
        }
    }

    internal static ComputerUseElement[] ReadAxElements(JsonElement state)
    {
        if (!state.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ComputerUseElement>();
        foreach (var el in elements.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var index = ReadInt(el, "element_index");
            var token = ReadString(el, "element_token");
            if (index <= 0 || token.Length == 0) continue;
            var role = ReadString(el, "role");
            var label = ReadString(el, "label");

            double? cx = null, cy = null, w = null, h = null;
            if (el.TryGetProperty("frame", out var frame) && frame.ValueKind == JsonValueKind.Object)
            {
                var fx = ReadDouble(frame, "x", double.NaN);
                var fy = ReadDouble(frame, "y", double.NaN);
                var fw = ReadDouble(frame, "width", double.NaN);
                var fh = ReadDouble(frame, "height", double.NaN);
                if (double.IsFinite(fx) && double.IsFinite(fy) && double.IsFinite(fw) && double.IsFinite(fh) && fw > 0 && fh > 0)
                {
                    cx = fx + fw / 2.0;
                    cy = fy + fh / 2.0;
                    w = fw;
                    h = fh;
                }
            }
            list.Add(new ComputerUseElement(index, token, role, label, cx, cy, w, h));
        }
        return list.ToArray();
    }

    private static IReadOnlyList<ComputerUseElement> MapWindowElementsToScreenshot(
        IReadOnlyList<ComputerUseElement> rawElements,
        DesktopWindowInfo? frontmost,
        int screenWidth,
        int screenHeight,
        int screenshotWidth,
        int screenshotHeight)
    {
        if (rawElements.Count == 0 || screenWidth <= 0 || screenHeight <= 0 || screenshotWidth <= 0 || screenshotHeight <= 0)
            return rawElements;

        var scaleX = screenshotWidth / (double)screenWidth;
        var scaleY = screenshotHeight / (double)screenHeight;
        var mapped = new List<ComputerUseElement>(rawElements.Count);

        foreach (var el in rawElements)
        {
            if (el.X is { } sx && el.Y is { } sy)
            {
                // Cua Driver AX frames are already in global screen points on macOS/Windows; if coordinates
                // appear window-local (outside window bounds), shift by frontmost window origin.
                var globalX = sx;
                var globalY = sy;
                if (frontmost is not null
                    && (sx < frontmost.X - 4 || sy < frontmost.Y - 4)
                    && sx >= 0 && sx <= frontmost.Width + 4
                    && sy >= 0 && sy <= frontmost.Height + 4)
                {
                    globalX = frontmost.X + sx;
                    globalY = frontmost.Y + sy;
                }

                var px = Math.Clamp(globalX * scaleX, 0, screenshotWidth - 1);
                var py = Math.Clamp(globalY * scaleY, 0, screenshotHeight - 1);
                var pw = el.Width is { } rw ? rw * scaleX : (double?)null;
                var ph = el.Height is { } rh ? rh * scaleY : (double?)null;
                mapped.Add(el with { X = px, Y = py, Width = pw, Height = ph });
            }
            else
            {
                mapped.Add(el);
            }
        }
        return mapped;
    }

    private static string BuildDesktopTree(
        IReadOnlyList<DesktopWindowInfo> windows,
        DesktopWindowInfo? frontmost,
        string? axMarkdown,
        IReadOnlyList<ComputerUseElement> elements)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Current desktop ({Environment.OSVersion.Platform}). Keyboard input goes to the foreground app.");
        if (windows.Count > 0)
        {
            sb.AppendLine("Visible windows (frontmost first; bounds are in screenshot pixels matching this image):");
            foreach (var w in windows)
            {
                var tag = w.IsFrontmost ? " [ACTIVE]" : "";
                var title = string.IsNullOrWhiteSpace(w.Title) ? "(untitled)" : w.Title;
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"- {w.AppName} | \"{title}\" | pid={w.Pid} window_id={w.WindowId} bounds=({w.X},{w.Y},{w.Width}x{w.Height}){tag}");
            }
        }
        if (frontmost is not null && (!string.IsNullOrWhiteSpace(axMarkdown) || elements.Count > 0))
        {
            sb.AppendLine($"Foreground window controls ({frontmost.AppName} — {frontmost.Title}):");
            if (elements.Count > 0)
            {
                foreach (var el in elements.Take(45))
                {
                    var pos = el.X is { } ex && el.Y is { } ey
                        ? string.Create(CultureInfo.InvariantCulture, $" @({ex:0},{ey:0})")
                        : "";
                    sb.AppendLine($"[e{el.Index}] {el.Role} \"{ClipOneLine(el.Label, 80)}\"{pos}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(axMarkdown))
            {
                sb.AppendLine(axMarkdown.Length <= 4000 ? axMarkdown : axMarkdown[..4000]);
            }
        }
        return sb.ToString().TrimEnd();
    }

    private (double X, double Y, ComputerUseElement? Element, NormalizedRect? Highlight) ResolveDesktopPoint(
        ComputerUseFrame frame, DesktopStepAction step)
    {
        if (step.EffectiveElementIndex is { } idx)
        {
            var el = frame.Elements.FirstOrDefault(e => e.Index == idx)
                ?? throw new InvalidOperationException($"Control [e{idx}] is not in the current observation.");
            if (el.X is { } ex && el.Y is { } ey && double.IsFinite(ex) && double.IsFinite(ey))
            {
                var highlight = el.Width is { } ew && el.Height is { } eh
                    ? NormalizedRect.FromViewportRect(ex - ew / 2.0, ey - eh / 2.0, ew, eh, frame.Width, frame.Height)
                    : null;
                return (Math.Clamp(ex, 0, frame.Width - 1), Math.Clamp(ey, 0, frame.Height - 1), el, highlight);
            }
            return (frame.Width / 2.0, frame.Height / 2.0, el, null);
        }

        var (x, y) = ValidatePixelPoint(frame, step.X, step.Y);
        return (x, y, null, null);
    }

    private static (double X, double Y) ValidatePixelPoint(ComputerUseFrame frame, double? x, double? y)
    {
        if (x is not double vx || y is not double vy
            || !double.IsFinite(vx) || !double.IsFinite(vy)
            || vx < 0 || vy < 0 || vx >= frame.Width || vy >= frame.Height)
            throw new InvalidOperationException("Action coordinates must lie inside the latest screenshot.");
        return (vx, vy);
    }

    private (double X, double Y) MapToCaptureCoords(ComputerUseFrame frame, double x, double y)
    {
        if (_captureWidth <= 0 || _captureHeight <= 0 || (_captureWidth == frame.Width && _captureHeight == frame.Height))
            return (x, y);
        return (x * _captureWidth / frame.Width, y * _captureHeight / frame.Height);
    }

    internal static (bool Supported, bool PrivacySensitive, string? Text) ParseClipboardRead(JsonElement result)
    {
        if (result.TryGetProperty("structuredContent", out var sc) && sc.ValueKind == JsonValueKind.Object)
        {
            var supported = ReadBool(sc, "supported", defaultValue: true);
            var privacy = ReadBool(sc, "privacy_sensitive", defaultValue: false);
            var text = sc.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            return (supported, privacy, text);
        }
        return (false, false, null);
    }

    internal static bool ContainsNonAsciiOrNewline(string text)
    {
        foreach (var ch in text)
        {
            if (ch > 127 || ch == '\n' || ch == '\r')
                return true;
        }
        return false;
    }

    internal static string BuildTargetBucketKey(ComputerUseElement? elem, double x, double y) =>
        elem is not null
            ? $"ax:e{elem.Index}:{elem.Role}:{ClipOneLine(elem.Label, 32)}"
            : $"px:{(int)(x / 28)}:{(int)(y / 28)}";

    private static string ReadText(JsonElement result) => result.TryGetProperty("content", out var content)
        ? string.Join("\n", content.EnumerateArray()
            .Where(item => ReadString(item, "type") == "text")
            .Select(item => ReadString(item, "text")))
        : "OK";

    private static string ReadString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string? ReadOptionalString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static bool ReadBool(JsonElement el, string prop, bool defaultValue = false) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : defaultValue;

    private static int ReadInt(JsonElement el, string prop, int defaultValue = 0) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : defaultValue;

    private static long ReadLong(JsonElement el, string prop, long defaultValue = 0) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : defaultValue;

    private static double ReadDouble(JsonElement el, string prop, double defaultValue = 0) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : defaultValue;

    private static string ClipOneLine(string text, int max)
    {
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }
}

internal static class DesktopKeys
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = "ctrl", ["Control"] = "ctrl", ["Shift"] = "shift", ["Alt"] = "alt", ["Option"] = "alt",
        ["Super_L"] = "super", ["Meta"] = "super", ["Control_L"] = "ctrl", ["Alt_L"] = "alt",
        ["Cmd"] = "cmd", ["Command"] = "cmd", ["Super"] = "super", ["Win"] = "super",
        ["Esc"] = "escape", ["Return"] = "enter", ["Enter"] = "enter", ["Escape"] = "escape", ["Tab"] = "tab", ["space"] = "space",
        ["Left"] = "left", ["Right"] = "right", ["Up"] = "up", ["Down"] = "down", ["Home"] = "home", ["End"] = "end",
        ["Page_Up"] = "pageup", ["PageUp"] = "pageup", ["Page_Down"] = "pagedown", ["PageDown"] = "pagedown", ["BackSpace"] = "backspace", ["Delete"] = "delete"
    };

    internal static bool TryParse(string? key, out string[] keys)
    {
        keys = [];
        if (string.IsNullOrWhiteSpace(key)) return false;
        var parts = key.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length > 4) return false;
        var normalized = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (!Names.TryGetValue(part, out var value))
            {
                bool functionKey = part.Length is 2 or 3 && (part[0] == 'F' || part[0] == 'f')
                    && int.TryParse(part.AsSpan(1), out var number) && number is >= 1 and <= 24;
                if (!functionKey && (part.Length != 1 || !char.IsAsciiLetterOrDigit(part[0]))) return false;
                value = part.ToLowerInvariant();
            }
            if (normalized.Contains(value)) return false;
            normalized.Add(value);
        }
        if (normalized.SkipLast(1).Any(k => k is not ("ctrl" or "alt" or "shift" or "cmd" or "super"))) return false;
        keys = normalized.ToArray();
        return true;
    }
}
