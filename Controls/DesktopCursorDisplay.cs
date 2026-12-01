using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Athena.UI.Services.ComputerUse;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Serilog;

namespace Athena.UI.Controls;

internal sealed class DesktopCursorDisplay : IDesktopCursorDisplay
{
    private CursorWindow? _window;
    private bool _unavailable;

    public async Task ShowAsync(ComputerUseFrame frame, ComputerUseCursor cursor)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_unavailable) return;
            try
            {
                _window ??= new CursorWindow();
                _window.Present(frame, cursor);
            }
            catch (Exception ex)
            {
                _unavailable = true;
                _window?.Close();
                _window = null;
                Log.Warning(ex, "Could not display the desktop Computer Use cursor");
            }
        });
    }

    public async Task<bool> HideForCaptureAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() => _window?.HideCursor() == true);

    public async Task CloseAsync() => await Dispatcher.UIThread.InvokeAsync(() =>
    {
        _window?.Close();
        _window = null;
        _unavailable = false;
    });

    internal static bool MatchesPortalMonitor(PixelRect logical, PixelRect pixels)
    {
        // Mutter gives the portal logical monitor coordinates. XWayland maps the whole
        // layout into root pixels with one scale, including on fractional-scale monitors.
        if (logical.Width <= 0 || logical.Height <= 0) return false;
        double factor = (double)pixels.Width / logical.Width;
        return Math.Abs(logical.X * factor - pixels.X) <= 2 && Math.Abs(logical.Y * factor - pixels.Y) <= 2
            && Math.Abs(logical.Height * factor - pixels.Height) <= 2;
    }

    internal sealed class CursorWindow : Window
    {
        private readonly CursorGlyph _glyph = new();
        private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        private readonly bool _desktopWide;
        private PixelRect? _targetRegion;
        private double _targetScale = 1;
        private bool _configured;

        internal CursorWindow(bool desktopWide = true)
        {
            _desktopWide = desktopWide;
            Title = "Athena Computer Use Cursor";
            Width = 228;
            Height = 96;
            CanResize = CanMinimize = CanMaximize = false;
            ShowActivated = Focusable = IsHitTestVisible = false;
            Topmost = desktopWide;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowDecorations = WindowDecorations.None;
            Background = TransparencyBackgroundFallback = Brushes.Transparent;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            Content = _glyph;
            _timer.Tick += (_, _) => DrawPosition();
            Closed += (_, _) => _timer.Stop();
        }

        internal void Present(ComputerUseFrame frame, ComputerUseCursor cursor)
        {
            var screens = Screens.All;
            var screen = screens.Count == 1 ? screens[0]
                : frame.FromPortal ? Match(screens, frame.PortalMonitor) : Screens.Primary;
            if (screen is null) { HideCursor(); return; }
            var scale = OperatingSystem.IsMacOS() ? 1d : screen.Scaling;
            PresentInRegion(screen.Bounds, scale, cursor, owner: null);
        }

        internal void PresentInRegion(PixelRect screenRegion, double coordinateScale, ComputerUseCursor cursor, Window? owner = null)
        {
            if (screenRegion.Width <= 0 || screenRegion.Height <= 0)
            {
                HideCursor();
                return;
            }
            _targetRegion = screenRegion;
            _targetScale = coordinateScale > 0 ? coordinateScale : 1d;
            if (!_configured)
            {
                // Configure native hit testing before the very first map, including on XWayland.
                DesktopCursorPlatform.MakeClickThrough(this, _desktopWide);
                ShowInTaskbar = false;
                _configured = true;
            }
            _glyph.CursorState = cursor;
            DrawPosition();
            if (!IsVisible)
            {
                if (!_desktopWide && owner is not null) Show(owner);
                else Show();
            }
            if (cursor.IsAnimating) _timer.Start();
        }

        private static Screen? Match(IReadOnlyList<Screen> screens, PixelRect? logical)
        {
            if (logical is not { } area) return null;
            Screen? match = null;
            foreach (var screen in screens)
            {
                if (!MatchesPortalMonitor(area, screen.Bounds)) continue;
                if (match != null) return null;
                match = screen;
            }
            return match;
        }

        internal bool HideCursor()
        {
            _timer.Stop();
            if (!IsVisible) return false;
            Hide();
            return true;
        }

        private void DrawPosition()
        {
            if (_targetRegion is not { } bounds || _glyph.CursorState is not { } cursor) return;
            var (nx, ny) = cursor.Position;
            var scale = _targetScale;
            var x = bounds.X + Math.Clamp((int)Math.Round(nx * bounds.Width), 0, Math.Max(0, bounds.Width - 1));
            var y = bounds.Y + Math.Clamp((int)Math.Round(ny * bounds.Height), 0, Math.Max(0, bounds.Height - 1));
            var left = Math.Clamp(x - (int)(28 * scale), bounds.X, Math.Max(bounds.X, bounds.Right - (int)Math.Ceiling(Width * scale)));
            var top = Math.Clamp(y - (int)(28 * scale), bounds.Y, Math.Max(bounds.Y, bounds.Bottom - (int)Math.Ceiling(Height * scale)));
            var origin = new PixelPoint(left, top);
            if (Position != origin) Position = origin;
            _glyph.Hotspot = new((x - left) / scale, (y - top) / scale);
            _glyph.InvalidateVisual();
            if (!cursor.IsAnimating) _timer.Stop();
        }
    }

    private sealed class CursorGlyph : Control
    {
        internal ComputerUseCursor? CursorState;
        internal Point Hotspot;
        public override void Render(DrawingContext context)
        {
            if (CursorState is { } cursor)
                ComputerUseCursorDrawing.Draw(context, Hotspot, new Rect(Bounds.Size), cursor);
        }
    }
}

/// <summary>
/// Owned floating cursor and protective interaction-shield overlay bound directly to the Athena host
/// window's browser surface region (never globally topmost). While AI is actively operating a task tab,
/// the overlay disables OS click-through and paints a subtle low-contrast glass shield so accidental
/// human clicks/scrolls cannot disturb the webpage; when paused for takeover/handoff, click-through
/// is restored immediately so the user can interact directly with the real CEF page.
/// </summary>
internal sealed class BrowserCursorOverlay : IDisposable
{
    private BrowserSurfaceCursorWindow? _window;
    private bool _unavailable;

    public void Show(
        Window owner,
        PixelRect screenRegion,
        double coordinateScale,
        ComputerUseCursor cursor,
        bool blockUserInput = false,
        string? shieldBadgeText = null,
        string? shieldBlockedHintText = null)
    {
        if (_unavailable || CefNativeBridge.IsHeadlessRuntime) return;
        try
        {
            _window ??= new BrowserSurfaceCursorWindow();
            _window.PresentInRegion(screenRegion, coordinateScale, cursor, owner, blockUserInput, shieldBadgeText, shieldBlockedHintText);
        }
        catch (Exception ex)
        {
            _unavailable = true;
            _window?.Close();
            _window = null;
            Log.Warning(ex, "Could not display the embedded browser Computer Use cursor overlay");
        }
    }

    public void Hide() => _window?.HideCursor();

    public void Dispose()
    {
        _window?.Close();
        _window = null;
    }

    private sealed class BrowserSurfaceCursorWindow : Window
    {
        private readonly SurfaceGlyph _glyph = new();
        private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        private PixelRect? _lastRegion;
        private double _lastScale;
        private bool _configured;
        private bool? _lastClickThrough;

        internal BrowserSurfaceCursorWindow()
        {
            Title = "Athena Browser Computer Use Overlay";
            Width = 1;
            Height = 1;
            CanResize = CanMinimize = CanMaximize = false;
            ShowActivated = Focusable = false;
            IsHitTestVisible = false;
            Topmost = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowDecorations = WindowDecorations.None;
            Background = TransparencyBackgroundFallback = Brushes.Transparent;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            Content = _glyph;
            _glyph.BlockedInteractionPulseRequested += () =>
            {
                if (!_timer.IsEnabled) _timer.Start();
            };
            _timer.Tick += (_, _) => Tick();
            Closed += (_, _) => _timer.Stop();
        }

        internal void PresentInRegion(
            PixelRect screenRegion,
            double coordinateScale,
            ComputerUseCursor cursor,
            Window owner,
            bool blockUserInput,
            string? shieldBadgeText,
            string? shieldBlockedHintText)
        {
            if (screenRegion.Width <= 0 || screenRegion.Height <= 0)
            {
                HideCursor();
                return;
            }

            var scale = coordinateScale > 0 ? coordinateScale : 1d;
            if (!_configured)
            {
                DesktopCursorPlatform.MakeClickThrough(this, desktopWide: false);
                ShowInTaskbar = false;
                _configured = true;
                _lastClickThrough = true;
            }

            var wantClickThrough = !blockUserInput;
            if (_lastClickThrough != wantClickThrough)
            {
                _lastClickThrough = wantClickThrough;
                IsHitTestVisible = blockUserInput;
                _glyph.IsHitTestVisible = blockUserInput;
                DesktopCursorPlatform.SetClickThrough(this, wantClickThrough);
            }

            if (_lastRegion != screenRegion || Math.Abs(_lastScale - scale) > 0.0001)
            {
                _lastRegion = screenRegion;
                _lastScale = scale;
                var origin = new PixelPoint(screenRegion.X, screenRegion.Y);
                if (Position != origin) Position = origin;
                var dipWidth = Math.Max(1d, screenRegion.Width / scale);
                var dipHeight = Math.Max(1d, screenRegion.Height / scale);
                if (Math.Abs(Width - dipWidth) > 0.5) Width = dipWidth;
                if (Math.Abs(Height - dipHeight) > 0.5) Height = dipHeight;
            }

            _glyph.CursorState = cursor;
            _glyph.BlockUserInput = blockUserInput;
            _glyph.ShieldBadgeText = shieldBadgeText;
            _glyph.ShieldBlockedHintText = shieldBlockedHintText;
            _glyph.InvalidateVisual();

            if (!IsVisible)
            {
                Show(owner);
                // Re-apply click-through mode right after first Show() so macOS/Win32/X11 honor it on the mapped window.
                DesktopCursorPlatform.SetClickThrough(this, wantClickThrough);
            }

            if (cursor.IsAnimating || _glyph.HasActiveBlockedPulse)
            {
                if (!_timer.IsEnabled) _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
        }

        internal void HideCursor()
        {
            _timer.Stop();
            if (IsVisible) Hide();
        }

        private void Tick()
        {
            _glyph.InvalidateVisual();
            if (_glyph.CursorState?.IsAnimating != true && !_glyph.HasActiveBlockedPulse)
                _timer.Stop();
        }
    }

    private sealed class SurfaceGlyph : Control
    {
        private const double BlockedPulseDurationSeconds = 1.1;
        private long _blockedPulseTimestamp;

        internal ComputerUseCursor? CursorState;
        internal bool BlockUserInput;
        internal string? ShieldBadgeText;
        internal string? ShieldBlockedHintText;
        internal event Action? BlockedInteractionPulseRequested;

        internal bool HasActiveBlockedPulse => GetBlockedPulse() > 0.001;

        public SurfaceGlyph()
        {
            PointerPressed += OnBlockedPointerEvent;
            PointerMoved += OnAbsorbPointerMove;
            PointerReleased += OnAbsorbPointerEvent;
            PointerWheelChanged += OnBlockedPointerEvent;
        }

        private void OnBlockedPointerEvent(object? sender, RoutedEventArgs e)
        {
            if (!BlockUserInput) return;
            e.Handled = true;
            _blockedPulseTimestamp = Stopwatch.GetTimestamp();
            InvalidateVisual();
            BlockedInteractionPulseRequested?.Invoke();
        }

        private void OnAbsorbPointerMove(object? sender, PointerEventArgs e)
        {
            if (BlockUserInput) e.Handled = true;
        }

        private void OnAbsorbPointerEvent(object? sender, RoutedEventArgs e)
        {
            if (BlockUserInput) e.Handled = true;
        }

        private double GetBlockedPulse()
        {
            if (_blockedPulseTimestamp == 0) return 0;
            var elapsed = Stopwatch.GetElapsedTime(_blockedPulseTimestamp).TotalSeconds;
            if (elapsed >= BlockedPulseDurationSeconds)
            {
                _blockedPulseTimestamp = 0;
                return 0;
            }
            // Hold briefly at peak then ease out smoothly so the user can read the locked hint clearly.
            if (elapsed < 0.35) return 1.0;
            var t = (elapsed - 0.35) / (BlockedPulseDurationSeconds - 0.35);
            return Math.Clamp(1.0 - t * t, 0, 1);
        }

        public override void Render(DrawingContext context)
        {
            if (Bounds.Width <= 0 || Bounds.Height <= 0)
                return;
            var viewport = new Rect(Bounds.Size);
            if (BlockUserInput)
            {
                var pulse = GetBlockedPulse();
                var label = pulse > 0.05 && !string.IsNullOrWhiteSpace(ShieldBlockedHintText)
                    ? ShieldBlockedHintText
                    : ShieldBadgeText;
                ComputerUseCursorDrawing.DrawInteractionShield(context, viewport, label, pulse);
            }
            if (CursorState is not { } cursor)
                return;
            var (nx, ny) = cursor.Position;
            var hotspot = new Point(
                Math.Clamp(nx * viewport.Width, 0, Math.Max(0, viewport.Width - 1)),
                Math.Clamp(ny * viewport.Height, 0, Math.Max(0, viewport.Height - 1)));
            Rect? highlight = cursor.HighlightRect is { } hr
                ? new Rect(hr.Left * viewport.Width, hr.Top * viewport.Height,
                    hr.Width * viewport.Width, hr.Height * viewport.Height)
                : null;
            ComputerUseCursorDrawing.Draw(context, hotspot, viewport, cursor, highlight);
        }
    }
}
