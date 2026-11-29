using System;
using System.Diagnostics;

namespace Athena.UI.Services.ComputerUse;

public enum ComputerUseCursorState
{
    Observing,
    Thinking,
    Moving,
    Clicking,
    Typing,
    Scrolling,
    Waiting,
    Extracting,
    Paused
}

public readonly record struct NormalizedRect(double Left, double Top, double Width, double Height)
{
    public static NormalizedRect? FromViewportRect(double left, double top, double width, double height, double viewportWidth, double viewportHeight)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top) || !double.IsFinite(width) || !double.IsFinite(height)
            || viewportWidth <= 0 || viewportHeight <= 0 || width <= 0 || height <= 0)
            return null;
        var l = Math.Clamp(left / viewportWidth, 0d, 1d);
        var t = Math.Clamp(top / viewportHeight, 0d, 1d);
        var r = Math.Clamp((left + width) / viewportWidth, 0d, 1d);
        var b = Math.Clamp((top + height) / viewportHeight, 0d, 1d);
        var w = r - l;
        var h = b - t;
        return w > 0.001 && h > 0.001 ? new NormalizedRect(l, t, w, h) : null;
    }
}

internal sealed record ComputerUseCursor(
    double FromX,
    double FromY,
    double X,
    double Y,
    long MoveStarted,
    long ClickStarted = 0,
    bool IsTyping = false,
    ComputerUseCursorState State = ComputerUseCursorState.Moving,
    string? StatusText = null,
    string? ScrollDirection = null,
    NormalizedRect? HighlightRect = null,
    long StateStarted = 0,
    int MoveDurationMs = ComputerUseCursor.MoveMilliseconds)
{
    public const int MoveMilliseconds = 265;
    public const int BrowserMoveMilliseconds = 140;

    public static ComputerUseCursor Resting { get; } = new(
        .14, .16, .14, .16, 0,
        State: ComputerUseCursorState.Observing,
        StateStarted: Stopwatch.GetTimestamp());

    public double Pulse => Elapsed(ClickStarted, 390);
    public double ClickPress => Elapsed(ClickStarted, 140);
    public double StateSeconds => StateStarted == 0 ? 0 : Stopwatch.GetElapsedTime(StateStarted).TotalSeconds;
    public bool IsContinuousState => State is ComputerUseCursorState.Observing
        or ComputerUseCursorState.Thinking
        or ComputerUseCursorState.Typing
        or ComputerUseCursorState.Scrolling
        or ComputerUseCursorState.Waiting
        or ComputerUseCursorState.Extracting;

    public bool IsAnimating => Elapsed(MoveStarted, Math.Max(1, MoveDurationMs)) < 1 || Pulse < 1 || IsContinuousState;

    public (double X, double Y) Position
    {
        get
        {
            var t = Elapsed(MoveStarted, Math.Max(1, MoveDurationMs));
            var motion = t * t * (3 - 2 * t);
            return (FromX + (X - FromX) * motion, FromY + (Y - FromY) * motion);
        }
    }

    public static ComputerUseCursor Move(ComputerUseCursor? previous, double x, double y)
    {
        var (fromX, fromY) = (previous ?? Resting).Position;
        var now = Stopwatch.GetTimestamp();
        return new(fromX, fromY, ClampUnit(x), ClampUnit(y), now, previous?.ClickStarted ?? 0,
            IsTyping: false, State: ComputerUseCursorState.Moving, StatusText: null,
            ScrollDirection: null, HighlightRect: null, StateStarted: now, MoveDurationMs: MoveMilliseconds);
    }

    public static ComputerUseCursor MoveBrowser(ComputerUseCursor? previous, double x, double y,
        string? statusText = null, NormalizedRect? highlight = null)
    {
        var (fromX, fromY) = (previous ?? Resting).Position;
        var tx = ClampUnit(x);
        var ty = ClampUnit(y);
        var dx = tx - fromX;
        var dy = ty - fromY;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var duration = distance < 0.015 ? 1 : BrowserMoveMilliseconds;
        var now = Stopwatch.GetTimestamp();
        return new(fromX, fromY, tx, ty, now, previous?.ClickStarted ?? 0,
            IsTyping: false, State: ComputerUseCursorState.Moving, StatusText: TrimStatus(statusText),
            ScrollDirection: null, HighlightRect: highlight, StateStarted: now, MoveDurationMs: duration);
    }

    public ComputerUseCursor Click()
    {
        var now = Stopwatch.GetTimestamp();
        return this with
        {
            ClickStarted = now,
            IsTyping = false,
            State = ComputerUseCursorState.Clicking,
            StateStarted = now
        };
    }

    public static ComputerUseCursor ClickAt(ComputerUseCursor? previous, double x, double y,
        string? statusText = null, NormalizedRect? highlight = null)
    {
        var tx = ClampUnit(x);
        var ty = ClampUnit(y);
        var now = Stopwatch.GetTimestamp();
        return new(tx, ty, tx, ty, 0, ClickStarted: now, IsTyping: false,
            State: ComputerUseCursorState.Clicking, StatusText: TrimStatus(statusText ?? previous?.StatusText),
            ScrollDirection: null, HighlightRect: highlight ?? previous?.HighlightRect, StateStarted: now, MoveDurationMs: 1);
    }

    public static ComputerUseCursor Observe(ComputerUseCursor? previous, string? statusText = null)
    {
        var (x, y) = (previous ?? Resting).Position;
        var now = Stopwatch.GetTimestamp();
        return new(x, y, x, y, 0, ClickStarted: previous?.ClickStarted ?? 0, IsTyping: false,
            State: ComputerUseCursorState.Observing, StatusText: TrimStatus(statusText),
            ScrollDirection: null, HighlightRect: null, StateStarted: now, MoveDurationMs: 1);
    }

    public static ComputerUseCursor Think(ComputerUseCursor? previous, string? statusText = null)
    {
        var (x, y) = (previous ?? Resting).Position;
        var now = Stopwatch.GetTimestamp();
        return new(x, y, x, y, 0, ClickStarted: previous?.ClickStarted ?? 0, IsTyping: false,
            State: ComputerUseCursorState.Thinking, StatusText: TrimStatus(statusText),
            ScrollDirection: null, HighlightRect: null, StateStarted: now, MoveDurationMs: 1);
    }

    public static ComputerUseCursor TypeAt(ComputerUseCursor? previous, double x, double y,
        string? statusText = null, NormalizedRect? highlight = null)
    {
        var tx = ClampUnit(x);
        var ty = ClampUnit(y);
        var now = Stopwatch.GetTimestamp();
        return new(tx, ty, tx, ty, 0, ClickStarted: previous?.ClickStarted ?? 0, IsTyping: true,
            State: ComputerUseCursorState.Typing, StatusText: TrimStatus(statusText),
            ScrollDirection: null, HighlightRect: highlight ?? previous?.HighlightRect, StateStarted: now, MoveDurationMs: 1);
    }

    public static ComputerUseCursor ScrollAt(ComputerUseCursor? previous, double x, double y, string direction,
        string? statusText = null, NormalizedRect? highlight = null)
    {
        var (fromX, fromY) = (previous ?? Resting).Position;
        var tx = ClampUnit(x);
        var ty = ClampUnit(y);
        var now = Stopwatch.GetTimestamp();
        return new(fromX, fromY, tx, ty, now, ClickStarted: previous?.ClickStarted ?? 0, IsTyping: false,
            State: ComputerUseCursorState.Scrolling, StatusText: TrimStatus(statusText),
            ScrollDirection: direction, HighlightRect: highlight, StateStarted: now, MoveDurationMs: BrowserMoveMilliseconds);
    }

    public static ComputerUseCursor Wait(ComputerUseCursor? previous, string? statusText = null)
    {
        var (x, y) = (previous ?? Resting).Position;
        var now = Stopwatch.GetTimestamp();
        return new(x, y, x, y, 0, ClickStarted: previous?.ClickStarted ?? 0, IsTyping: false,
            State: ComputerUseCursorState.Waiting, StatusText: TrimStatus(statusText),
            ScrollDirection: null, HighlightRect: null, StateStarted: now, MoveDurationMs: 1);
    }

    public static ComputerUseCursor Extract(ComputerUseCursor? previous, string? statusText = null, NormalizedRect? highlight = null)
    {
        var (x, y) = (previous ?? Resting).Position;
        var now = Stopwatch.GetTimestamp();
        return new(x, y, x, y, 0, ClickStarted: previous?.ClickStarted ?? 0, IsTyping: false,
            State: ComputerUseCursorState.Extracting, StatusText: TrimStatus(statusText),
            ScrollDirection: null, HighlightRect: highlight, StateStarted: now, MoveDurationMs: 1);
    }

    public static ComputerUseCursor Pause(ComputerUseCursor? previous, string? statusText = null)
    {
        var (x, y) = (previous ?? Resting).Position;
        var now = Stopwatch.GetTimestamp();
        return new(x, y, x, y, 0, ClickStarted: 0, IsTyping: false,
            State: ComputerUseCursorState.Paused, StatusText: TrimStatus(statusText),
            ScrollDirection: null, HighlightRect: null, StateStarted: now, MoveDurationMs: 1);
    }

    private static double ClampUnit(double value) => double.IsFinite(value) ? Math.Clamp(value, 0.005, 0.995) : 0.5;

    private static string? TrimStatus(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var cleaned = text.Trim().Replace('\n', ' ').Replace('\r', ' ');
        return cleaned.Length <= 28 ? cleaned : cleaned[..27] + "…";
    }

    private static double Elapsed(long timestamp, int milliseconds) => timestamp == 0
        ? 1 : Math.Clamp(Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds / milliseconds, 0, 1);
}
