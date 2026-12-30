using Athena.UI;
using Athena.UI.Controls;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.Styles;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Documents;
using TextMateSharp.Grammars;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Runtime.InteropServices;

internal static class ThemeContrastTests
{
    public static void Run(string artifactDirectory)
    {
        Directory.CreateDirectory(artifactDirectory);
        var previous = Application.Current!.RequestedThemeVariant;
        var previousScheme = App.CurrentColorScheme;
        try
        {
            VerifyPalettes();
            VerifyLiveControls();
            VerifyEmptyConversationLogo(artifactDirectory);
            VerifyEmptyConversationLogoEntrance(artifactDirectory);
            VerifySettingsGallery(artifactDirectory);
            VerifyShellLayouts(artifactDirectory);
            CaptureGallery(artifactDirectory);
        }
        finally
        {
            App.SetColorScheme(previousScheme);
            Application.Current.RequestedThemeVariant = previous;
            Dispatcher.UIThread.RunJobs();
        }
        Console.WriteLine("[PASS] 9 palettes x light/dark: contrast, live controls, terminal, shell layouts and previews");
    }

    private static void VerifyPalettes()
    {
        var baseline = App.GetColorSchemeDictionaries("Default").Dark;
        var lowest = double.MaxValue;
        string lowestPair = "";
        foreach (var scheme in AppPalettes.Names)
        foreach (var dark in new[] { true, false })
        {
            var pair = App.GetColorSchemeDictionaries(scheme);
            var dict = dark ? pair.Dark : pair.Light;
            foreach (var key in baseline.Keys)
                Check(dict.ContainsKey(key) && dict[key]!.GetType() == baseline[key]!.GetType(), $"{scheme}: missing/type-mismatched {key}");
            void Contrast(string foreground, string background)
            {
                var ratio = Ratio(Colour(dict[foreground]), Colour(dict[background]));
                var label = $"{scheme}/{(dark ? "Dark" : "Light")}: {foreground} on {background}";
                Check(ratio >= 4.5, $"{label} contrast {ratio:F2}, expected >= 4.5");
                if (ratio < lowest) { lowest = ratio; lowestPair = label; }
            }
            foreach (var foreground in new[] { "App.TextPrimary", "App.TextSecondary", "App.TextMuted", "App.EmphasisForeground" })
            foreach (var background in new[] { "App.CanvasBackground", "App.SurfaceBackground", "App.RaisedBackground",
                         "App.SelectedBackground", "App.SelectedBackgroundPointerover", "App.SelectedBackgroundActive" })
                Contrast(foreground, background);
            foreach (var state in new[] { "", "Pointerover", "Active" })
                Contrast("App.InverseForeground", "SemiColorPrimary" + state);
            foreach (var status in new[] { "App.SuccessForeground", "App.WarningForeground", "App.DangerForeground" })
                Contrast(status, "App.RaisedBackground");
            Contrast("App.DangerForeground", "App.DangerBackground");
            foreach (var bg in new[] { "App.ButtonPrimaryBackground", "App.ButtonPrimaryPointeroverBackground", "App.ButtonPrimaryPressedBackground" })
                Contrast("App.ButtonPrimaryForeground", bg);
            foreach (var bg in new[] { "App.ButtonSecondaryBackground", "App.ButtonSecondaryPointeroverBackground", "App.ButtonSecondaryPressedBackground" })
                Contrast("App.ButtonSecondaryForeground", bg);
            foreach (var bg in new[] { "App.ButtonDangerBackground", "App.ButtonDangerPointeroverBackground", "App.ButtonDangerPressedBackground" })
                Contrast("App.ButtonDangerForeground", bg);
            foreach (var bg in new[] { "App.CardHoverBackground", "App.CardPressedBackground" })
            foreach (var fg in new[] { "App.TextPrimary", "App.TextMuted" })
                Contrast(fg, bg);
            Contrast("Chat.UserForeground", "Chat.UserBubbleBg");
            Contrast("Chat.AssistantForeground", "Chat.AssistantBubbleBg");
            Contrast("App.TextPrimary", "App.InputBackground");
            Contrast("App.TextPrimary", "App.InputPointeroverBackground");
            Contrast("ButtonSpinnerRepeatButtonForeground", "ButtonSpinnerRepeatButtonBackground");
            Contrast("App.TextPrimary", "App.TextSelectionBackground");
            if (dark)
            {
                var inputVsCanvas = Ratio(Colour(dict["App.InputBackground"]), Colour(dict["App.CanvasBackground"]));
                var inputVsSurface = Ratio(Colour(dict["App.InputBackground"]), Colour(dict["App.SurfaceBackground"]));
                var borderVsInput = Ratio(Colour(dict["App.InputBorderBrush"]), Colour(dict["App.InputBackground"]));
                Check(inputVsCanvas >= 1.35, $"{scheme}/Dark: App.InputBackground vs App.CanvasBackground separation {inputVsCanvas:F2}, expected >= 1.35");
                Check(inputVsSurface >= 1.25, $"{scheme}/Dark: App.InputBackground vs App.SurfaceBackground separation {inputVsSurface:F2}, expected >= 1.25");
                Check(Colour(dict["App.InputBorderBrush"]).A == 255 && borderVsInput >= 1.18,
                    $"{scheme}/Dark: App.InputBorderBrush must be opaque and distinct from App.InputBackground ({borderVsInput:F2})");
            }
            else
            {
                var borderVsCanvas = Ratio(Colour(dict["App.InputBorderBrush"]), Colour(dict["App.CanvasBackground"]));
                Check(Colour(dict["App.InputBorderBrush"]).A == 255 && borderVsCanvas >= 1.30,
                    $"{scheme}/Light: App.InputBorderBrush must be opaque and distinct from App.CanvasBackground ({borderVsCanvas:F2})");
            }
            var selColor = Colour(dict["App.TextSelectionBackground"]);
            var selVsCanvas = Ratio(selColor, Colour(dict["App.CanvasBackground"]));
            var selVsSurface = Ratio(selColor, Colour(dict["App.SurfaceBackground"]));
            var selVsUserBubble = Ratio(selColor, Colour(dict["Chat.UserBubbleBg"]));
            var minCanvasSep = scheme == "Default" ? 3.0 : 1.70;
            var minSurfaceSep = scheme == "Default" ? 3.0 : 1.60;
            var minUserSep = scheme == "Default" ? 2.8 : 1.50;
            Check(selVsCanvas >= minCanvasSep, $"{scheme}/{(dark ? "Dark" : "Light")}: App.TextSelectionBackground vs App.CanvasBackground {selVsCanvas:F2}, expected >= {minCanvasSep:F2}");
            Check(selVsSurface >= minSurfaceSep, $"{scheme}/{(dark ? "Dark" : "Light")}: App.TextSelectionBackground vs App.SurfaceBackground {selVsSurface:F2}, expected >= {minSurfaceSep:F2}");
            Check(selVsUserBubble >= minUserSep, $"{scheme}/{(dark ? "Dark" : "Light")}: App.TextSelectionBackground vs Chat.UserBubbleBg {selVsUserBubble:F2}, expected >= {minUserSep:F2}");
            Contrast("CodeBlock.ToolButtonForeground", "SecondaryCardBackgroundColor");
            Contrast("CodeInlineColor", "CardBackgroundColor");
            Contrast("Terminal.Foreground", "Terminal.Background");
            Contrast("Editor.Foreground", "Editor.AddedBackground");
            Contrast("Editor.Foreground", "Editor.RemovedBackground");
            foreach (var background in new[] { "History.PendingCardBackground", "History.PendingCardPointeroverBackground", "History.PendingCardSelectedBackground" })
            foreach (var foreground in new[] { "History.PendingTitleForeground", "History.PendingMetaForeground", "History.PendingStatusForeground" })
                Contrast(foreground, background);
        }
        Check(App.NormalizeColorScheme("nOrD") == "Nord" && App.NormalizeColorScheme("unknown") == "Default", "configuration normalization");
        Console.WriteLine($"[PASS] minimum tested text contrast {lowest:F2}:1 ({lowestPair})");
    }

    private static void VerifyLiveControls()
    {
        var body = new TextBlock { Text = "正文 Body" };
        var secondary = new TextBlock { Text = "辅助文字 Metadata" };
        secondary.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("App.TextMuted"));
        var input = new TextBox { Text = "输入 Input", PlaceholderText = "Placeholder" };
        var numeric = new NumericUpDown { Value = 42, Width = 180 };
        var selectable = new SelectableTextBlock { Text = "Selectable" };
        var markdown = new LiveMarkdown.Avalonia.MarkdownTextBlock { Text = "Markdown" };
        var select = new ListBox { ItemsSource = new[] { "Selected item", "Other item" }, SelectedIndex = 0 };
        var button = new Button { Content = "Action" };
        var primaryBtn = new Button { Content = "Primary", Classes = { "btn-primary" } };
        var secondaryBtn = new Button { Content = "Secondary", Classes = { "btn-secondary" } };
        var dangerBtn = new Button { Content = "Danger", Classes = { "btn-danger" } };
        var tabs = new TabControl { Height = 60, Items = { new TabItem { Header = "Live tab", Content = "Tab content" } }, SelectedIndex = 0 };
        var terminal = new TerminalPanelView { Height = 100 };
        var panel = new StackPanel { Spacing = 8, Children = { body, secondary, input, numeric, selectable, markdown, select, button, primaryBtn, secondaryBtn, dangerBtn, tabs, terminal } };
        var window = new Window { Content = panel, Width = 500, Height = 520 };
        window.Show();
        try
        {
            foreach (var scheme in AppPalettes.Names)
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                App.SetColorScheme(scheme);
                Application.Current!.RequestedThemeVariant = variant;
                Check(TKCode.Arc.ArcTheme.Manager.IsDark == (variant == ThemeVariant.Dark),
                    $"{scheme}/{variant.Key}: ArcTheme dark/light state must follow RequestedThemeVariant");
                Dispatcher.UIThread.RunJobs();
                var pair = App.GetColorSchemeDictionaries(scheme);
                var dict = variant == ThemeVariant.Dark ? pair.Dark : pair.Light;
                Check(Colour(window.Background) == Colour(dict["App.CanvasBackground"]), $"{scheme}: window background stale");
                Check(Colour(body.Foreground) == Colour(dict["App.TextPrimary"]), $"{scheme}: inherited body text stale");
                Check(Colour(secondary.Foreground) == Colour(dict["App.TextMuted"]), $"{scheme}: muted text stale");
                static IBrush? BaseBrush(TemplatedControl c, StyledProperty<IBrush?> prop)
                {
                    var raw = c.GetBaseValue(prop);
                    return raw.HasValue ? raw.Value : c.GetValue(prop);
                }
                Check(Colour(BaseBrush(primaryBtn, TemplatedControl.BackgroundProperty)) == Colour(dict["App.ButtonPrimaryBackground"])
                    && Colour(BaseBrush(primaryBtn, TemplatedControl.ForegroundProperty)) == Colour(dict["App.ButtonPrimaryForeground"]), $"{scheme}: btn-primary palette stale");
                Check(Colour(BaseBrush(secondaryBtn, TemplatedControl.BackgroundProperty)) == Colour(dict["App.ButtonSecondaryBackground"])
                    && Colour(BaseBrush(secondaryBtn, TemplatedControl.BorderBrushProperty)) == Colour(dict["App.ButtonSecondaryBorderBrush"]), $"{scheme}: btn-secondary palette stale");
                Check(Colour(BaseBrush(dangerBtn, TemplatedControl.BackgroundProperty)) == Colour(dict["App.ButtonDangerBackground"])
                    && Colour(BaseBrush(dangerBtn, TemplatedControl.ForegroundProperty)) == Colour(dict["App.ButtonDangerForeground"]), $"{scheme}: btn-danger palette stale");
                Check(Ratio(Colour(input.Foreground), Colour(input.Background)) >= 4.5, $"{scheme}: input text contrast");
                Check(Colour(input.Background) == Colour(dict["App.InputBackground"]), $"{scheme}/{variant.Key}: TextBox background stale");
                Check(Colour(input.BorderBrush) == Colour(dict["App.InputBorderBrush"]), $"{scheme}/{variant.Key}: TextBox border stale");
                Check(Colour(input.SelectionBrush) == Colour(dict["App.TextSelectionBackground"]), $"{scheme}/{variant.Key}: TextBox selection brush stale");
                Check(Colour(selectable.SelectionBrush) == Colour(dict["App.TextSelectionBackground"]) && selectable.SelectionForegroundBrush is null,
                    $"{scheme}/{variant.Key}: SelectableTextBlock selection brush stale");
                Check(Colour(markdown.SelectionBrush) == Colour(dict["App.TextSelectionBackground"]) && markdown.SelectionForegroundBrush is null,
                    $"{scheme}/{variant.Key}: MarkdownTextBlock selection brush stale");
                var nudInput = numeric.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "PART_TextBox");
                Check(Colour(nudInput.Background) == Colour(dict["App.InputBackground"]), $"{scheme}/{variant.Key}: NumericUpDown inner TextBox background stale");
                Check(Colour(nudInput.BorderBrush) == Colour(dict["App.InputBorderBrush"]), $"{scheme}/{variant.Key}: NumericUpDown inner TextBox border stale");
                Check(Ratio(Colour(nudInput.Foreground), Colour(nudInput.Background)) >= 4.5, $"{scheme}/{variant.Key}: NumericUpDown text contrast");
                var nudSpinnerBtn = numeric.GetVisualDescendants().OfType<RepeatButton>().First(b => b.Name == "PART_IncreaseButton");
                Check(Colour(nudSpinnerBtn.Background) == Colour(dict["ButtonSpinnerRepeatButtonBackground"]),
                    $"{scheme}/{variant.Key}: NumericUpDown spinner button background stale");
                var selected = select.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Selected item");
                Check(Ratio(Colour(selected.Foreground), Colour(dict["App.SelectedBackground"])) >= 4.5, $"{scheme}: selected item contrast");
                var tabHeader = tabs.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Live tab");
                Check(Colour(tabHeader.Foreground) == Colour(dict["App.EmphasisForeground"]), $"{scheme}: selected tab accent stale");
                var terminalControl = terminal.FindControl<Border>("TerminalHost")!.Child!;
                Check(Colour(terminalControl.Resources["AvaloniaTerminalColor0"]) == Colour(dict["Terminal.Background"]), $"{scheme}: terminal background stale");
                Check(Colour(terminalControl.Resources["AvaloniaTerminalColor7"]) == Colour(dict["Terminal.Foreground"]), $"{scheme}: terminal foreground stale");
            }
        }
        finally { window.Close(); }
    }

    private static void VerifyEmptyConversationLogo(string directory)
    {
        using var chat = new MainConversationViewModel();
        var view = new MainConversationView { DataContext = chat };
        var window = new Window { Content = view, Width = 450, Height = 380 };
        window.Show();
        try
        {
            var logo = view.FindControl<Image>("EmptyConversationLogo")
                ?? throw new InvalidOperationException("The empty conversation logo was not created.");
            var veilLogo = view.FindControl<Image>("ConversationSwitchVeilLogo")
                ?? throw new InvalidOperationException("The switch veil logo was not created.");
            var original = (Bitmap)App.GetColorSchemeDictionaries("Default").Dark[EmptyConversationLogo.ResourceKey]!;
            var originalPixels = ReadLogoPixels(original);
            using var stream = AssetLoader.Open(new Uri("avares://Athena.Assets/Assets/EmptyConversationLogo.png"));
            using var decoded = WriteableBitmap.DecodeToWidth(stream, original.PixelSize.Width, BitmapInterpolationMode.HighQuality);
            Check(originalPixels.AsSpan().SequenceEqual(ReadLogoPixels(decoded)), "Default must render the approved logo");

            foreach (var scheme in AppPalettes.Names)
            {
                App.SetColorScheme(scheme);
                foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                {
                    Application.Current!.RequestedThemeVariant = variant;
                    Dispatcher.UIThread.RunJobs();
                    var pair = App.GetColorSchemeDictionaries(scheme);
                    var palette = variant == ThemeVariant.Dark ? pair.Dark : pair.Light;
                    var current = logo.Source as Bitmap;
                    var label = $"{scheme}/{variant.Key}";
                    Check(logo.IsEffectivelyVisible && current != null
                        && ReferenceEquals(current, palette[EmptyConversationLogo.ResourceKey]),
                        $"{label}: the open conversation must follow the active logo resource");
                    Check(ReferenceEquals(veilLogo.Source, current),
                        $"{label}: the switch veil must share the current conversation logo");

                    if (scheme is "Default" or "Forest" or "Rose" or "Solarized")
                    {
                        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing logo capture");
                        using var output = File.Create(Path.Combine(directory, $"empty-conversation-logo-{scheme}-{variant.Key}.png"));
                        frame.Save(output, PngBitmapEncoderOptions.Default);
                    }

                    if (scheme == "Default")
                        Check(ReferenceEquals(current, original), $"{label}: Default must share the original logo");
                    else
                        CheckLogoTint(originalPixels, ReadLogoPixels(current!), Colour(palette["App.EmphasisForeground"]), label);
                }
            }

            chat.Messages.Add(new ChatMessage { Role = "user", Content = "开始对话" });
            Dispatcher.UIThread.RunJobs();
            Check(!logo.IsEffectivelyVisible, "the logo must hide once the conversation has messages");
        }
        finally { window.Close(); }
        Console.WriteLine("[PASS] the shared conversation logo follows all 18 palette variants, keeps alpha, and preserves brightness");
    }

    private static void VerifyEmptyConversationLogoEntrance(string directory)
    {
        // 1. Validate the preprocessed 5s transparent WebP asset via SKCodec & midtone tint across palettes.
        var (w, h, frameCount, totalMs, neutralMid) =
            EmptyConversationLogoEntranceControl.DecodeAndTintFrameForTesting(40, null);
        Check(w == 416 && h == 416, $"entrance WebP must be 416x416, got {w}x{h}");
        Check(frameCount == 100, $"entrance WebP must have 100 frames (5s @ 20fps), got {frameCount}");
        Check(Math.Abs(totalMs - 5000.0) <= 50.0, $"entrance WebP duration must be ~5000ms, got {totalMs}ms");
        // Corners and bottom feathered edge of mid-turn frame must be cleanly transparent; owl interior must be opaque.
        Check(neutralMid[3] == 0, "entrance WebP top-left corner must be transparent");
        var bottomRowCenterAlpha = neutralMid[((h - 2) * w + w / 2) * 4 + 3];
        var centerOwlAlpha = neutralMid[((h / 2) * w + w / 2) * 4 + 3];
        Check(bottomRowCenterAlpha == 0, $"mid-turn frame must have soft bottom feather reaching alpha 0 at bottom edge (got {bottomRowCenterAlpha})");
        Check(centerOwlAlpha >= 245, $"mid-turn frame owl interior must be solid opaque (got {centerOwlAlpha})");

        foreach (var scheme in new[] { "Solarized", "Cyberpunk", "Forest", "Rose", "Sandstone" })
        foreach (var dark in new[] { true, false })
        {
            var pair = App.GetColorSchemeDictionaries(scheme);
            var dict = dark ? pair.Dark : pair.Light;
            var accent = (Color)dict[EmptyConversationLogo.TintAccentResourceKey]!;
            Check(accent.A == 255 && accent == Colour(dict["App.EmphasisForeground"]),
                $"{scheme}/{(dark ? "Dark" : "Light")}: tint accent resource must match App.EmphasisForeground");
            var (_, _, _, _, tinted) = EmptyConversationLogoEntranceControl.DecodeAndTintFrameForTesting(40, accent);
            CheckLogoTint(neutralMid, tinted, accent, $"entrance-{scheme}-{(dark ? "Dark" : "Light")}");
        }
        Check(((Color)App.GetColorSchemeDictionaries("Default").Dark[EmptyConversationLogo.TintAccentResourceKey]!).A == 0,
            "Default dark tint accent must be transparent (no tint)");
        Check(((Color)App.GetColorSchemeDictionaries("Default").Light[EmptyConversationLogo.TintAccentResourceKey]!).A == 0,
            "Default light tint accent must be transparent (no tint)");

        // Verify final frame (99) is pixel-locked to the resting static EmptyConversationLogo.png at 176pt vs 208pt (352px inside 416px).
        var (_, _, _, _, endFrameRgba) = EmptyConversationLogoEntranceControl.DecodeAndTintFrameForTesting(frameCount - 1, null);
        using (var pngStream = AssetLoader.Open(new Uri("avares://Athena.Assets/Assets/EmptyConversationLogo.png")))
        using (var staticScaled = WriteableBitmap.DecodeToWidth(pngStream, 352, BitmapInterpolationMode.HighQuality))
        {
            var staticPixels = ReadLogoPixels(staticScaled);
            var pad = (w - 352) / 2; // 32
            double premulDiffSum = 0, alphaDiffSum = 0;
            for (var y = 0; y < 352; y++)
            for (var x = 0; x < 352; x++)
            {
                var si = (y * 352 + x) * 4;
                var ei = ((y + pad) * w + (x + pad)) * 4;
                var sa = staticPixels[si + 3];
                var ea = endFrameRgba[ei + 3];
                alphaDiffSum += Math.Abs(ea - sa);
                premulDiffSum += Math.Abs(endFrameRgba[ei] * ea - staticPixels[si] * sa) / 255.0;
            }
            var avgPremulDiff = premulDiffSum / (352 * 352);
            var avgAlphaDiff = alphaDiffSum / (352 * 352);
            Check(avgPremulDiff < 2.5 && avgAlphaDiff < 1.5,
                $"WebP final frame must be pixel-locked to resting EmptyConversationLogo.png (premulDiff={avgPremulDiff:F2}, alphaDiff={avgAlphaDiff:F2})");
        }

        // 2. Validate live playback, veil gating, live theme switching, zero-dip atomic handoff, decoder release,
        //    no replay on revisit, and instant abort when a message is added.
        using var launchChat = new MainConversationViewModel();
        launchChat.RequestEmptyLogoEntrance();
        var view = new MainConversationView { DataContext = launchChat, IsSwitching = true };
        var window = new Window { Content = view, Width = 480, Height = 420 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var staticLogo = view.FindControl<Image>("EmptyConversationLogo")
                ?? throw new InvalidOperationException("Missing EmptyConversationLogo.");
            var entrance = view.FindControl<EmptyConversationLogoEntranceControl>("EmptyConversationLogoEntrance")
                ?? throw new InvalidOperationException("Missing EmptyConversationLogoEntrance.");

            // While switch veil is up, entrance stays queued without prematurely consuming its one-shot trigger.
            Check(!entrance.IsPlaying && !entrance.HasActiveDecoder && launchChat.HasPendingEmptyLogoEntrance,
                "entrance must wait until the switch veil lowers before consuming its one-shot trigger");

            // Veil lowers -> entrance starts playing once.
            App.SetColorScheme("Cyberpunk");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            view.IsSwitching = false;
            Dispatcher.UIThread.RunJobs();

            Check(entrance.IsPlaying && entrance.IsVisible && entrance.HasActiveDecoder && entrance.IsTimerRunning,
                "lowering the veil on a newly requested empty conversation must start the 5s logo entrance");
            Check(staticLogo.IsEffectivelyVisible && Math.Abs(staticLogo.Opacity) < 0.01,
                "static logo stays in the layout while hidden at opacity 0 during entrance playback");
            Check(entrance.TintAccent == Colour(App.GetColorSchemeDictionaries("Cyberpunk").Dark["App.EmphasisForeground"]),
                "entrance control must pick up the active theme accent immediately");

            // Advance mid-playback and switch theme live -> TintAccent updates live without interrupting playback.
            entrance.AdvanceForElapsedMs(2000.0);
            App.SetColorScheme("Forest");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Check(entrance.IsPlaying && entrance.CurrentFrameIndex == 40,
                $"expected frame 40 at 2000ms, got {entrance.CurrentFrameIndex}");
            Check(entrance.TintAccent == Colour(App.GetColorSchemeDictionaries("Forest").Light["App.EmphasisForeground"]),
                "switching themes mid-playback must update the entrance control accent live");
            using (var midFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing entrance mid capture"))
            using (var midOut = File.Create(Path.Combine(directory, "empty-conversation-logo-entrance-Forest-Light.png")))
                midFrame.Save(midOut, PngBitmapEncoderOptions.Default);

            // Right before completion (4960ms -> final frame 99), no dual-layer opacity dip occurs.
            entrance.AdvanceForElapsedMs(4960.0);
            Dispatcher.UIThread.RunJobs();
            Check(entrance.IsPlaying && entrance.CurrentFrameIndex == 99
                && Math.Abs(staticLogo.Opacity) < 0.001 && Math.Abs(entrance.AnimationOpacity - 1.0) < 0.001,
                $"expected locked final frame without opacity dip at 4960ms, got frame={entrance.CurrentFrameIndex}, static={staticLogo.Opacity:F2}, anim={entrance.AnimationOpacity:F2}");
            using var beforeHandoff = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing before-handoff capture");
            using (var outBefore = File.Create(Path.Combine(directory, "empty-logo-handoff-before-Forest-Light.png")))
                beforeHandoff.Save(outBefore, PngBitmapEncoderOptions.Default);

            // Completion at >= 5000ms atomically hands off to the identical static logo and releases all decoder resources.
            entrance.AdvanceForElapsedMs(5020.0);
            Dispatcher.UIThread.RunJobs();
            Check(!entrance.IsPlaying && !entrance.IsVisible && !entrance.IsTimerRunning && !entrance.HasActiveDecoder,
                "finished entrance must stop timer, hide, and release all SKCodec/bitmap resources");
            Check(Math.Abs(staticLogo.Opacity - 1.0) < 0.001,
                "finished entrance must restore static logo opacity to 1");
            using var afterHandoff = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing after-handoff capture");
            using (var outAfter = File.Create(Path.Combine(directory, "empty-logo-handoff-after-Forest-Light.png")))
                afterHandoff.Save(outAfter, PngBitmapEncoderOptions.Default);
            var beforePx = ReadLogoPixels(beforeHandoff);
            var afterPx = ReadLogoPixels(afterHandoff);
            Check(beforePx.Length == afterPx.Length, "handoff captures must have equal dimensions");
            double handoffDiffSum = 0;
            for (var i = 0; i < beforePx.Length; i += 4)
            {
                handoffDiffSum += (Math.Abs(beforePx[i] - afterPx[i])
                    + Math.Abs(beforePx[i + 1] - afterPx[i + 1])
                    + Math.Abs(beforePx[i + 2] - afterPx[i + 2])) / 3.0;
            }
            var avgHandoffDiff = handoffDiffSum / (beforePx.Length / 4);
            Check(avgHandoffDiff < 1.5,
                $"atomic handoff on Forest/Light must be seamless (rendered frame mean RGB diff={avgHandoffDiff:F3}/255, expected < 1.5)");

            // Switching away and back to the same empty conversation must NOT replay the entrance.
            using var otherEmpty = new MainConversationViewModel();
            view.DataContext = otherEmpty;
            Dispatcher.UIThread.RunJobs();
            Check(!entrance.IsPlaying && !entrance.HasActiveDecoder,
                "an existing empty conversation without a launch/new request must show static logo immediately");
            view.DataContext = launchChat;
            Dispatcher.UIThread.RunJobs();
            Check(!entrance.IsPlaying && !entrance.HasActiveDecoder && Math.Abs(staticLogo.Opacity - 1.0) < 0.001,
                "revisiting an already-played empty conversation must not replay the entrance");

            // Creating another new conversation plays once, and sending a message immediately aborts & releases.
            using var newChat = new MainConversationViewModel();
            newChat.RequestEmptyLogoEntrance();
            view.DataContext = newChat;
            Dispatcher.UIThread.RunJobs();
            Check(entrance.IsPlaying && entrance.HasActiveDecoder,
                "a freshly created empty conversation must play the entrance once");
            newChat.Messages.Add(new ChatMessage { Role = "user", Content = "打断入场动效" });
            Dispatcher.UIThread.RunJobs();
            Check(!entrance.IsPlaying && !entrance.IsVisible && !entrance.HasActiveDecoder && !staticLogo.IsEffectivelyVisible,
                "adding a message mid-entrance must stop playback, release decoder, and hide the empty-state logo");
            // 3. Validate app-session once-per-launch gating on MainWindowViewModel:
            //    after restarting with an existing non-empty chat, the FIRST new conversation plays the 5s entrance
            //    once (with no loading veil), and any subsequent new conversation in the same app session uses the static logo.
            var seededHistory = new ConversationHistoryItem
            {
                Id = "history-existing-chat",
                Summary = "已有历史会话",
                SessionMode = AppMode.Ergasterion,
                UpdatedAt = DateTime.UtcNow,
                Messages = [new ChatMessage { Role = "user", Content = "历史消息" }]
            };
            using var restartSession = new AppConfigurationSession(new HeadlessConfigService(new AppConfig()));
            using var restartVm = new MainWindowViewModel(
                null, null, null, null, null, null, null, null, null, null, null, null,
                archiveService: new SingleHistoryArchiveService(seededHistory),
                imageGenerationSessionService: null,
                configurationSession: restartSession);
            var restartWindow = new MainWindow { DataContext = restartVm, Width = 960, Height = 640 };
            restartWindow.Show();
            try
            {
                Settle();
                var restartChatView = restartWindow.FindControl<MainConversationView>("MainConversationView")!;
                var restartEntrance = restartChatView.FindControl<EmptyConversationLogoEntranceControl>("EmptyConversationLogoEntrance")!;
                var restartStatic = restartChatView.FindControl<Image>("EmptyConversationLogo")!;
                var restartVeilLogo = restartChatView.FindControl<Image>("ConversationSwitchVeilLogo")!;
                Check(restartVm.DisplayedConversation.Messages.Count == 1 && !restartEntrance.IsPlaying,
                    "restarting into an existing non-empty chat must not trigger the empty logo entrance");

                // First new conversation after app restart -> plays once with NO loading veil.
                restartVm.CreateConversationCommand.Execute(restartVm.GlobalConversationGroup);
                Dispatcher.UIThread.RunJobs();
                Check(!restartVm.IsConversationSwitching && !restartVeilLogo.IsEffectivelyVisible,
                    "first new conversation after restart must skip the loading veil");
                Check(restartEntrance.IsPlaying && restartEntrance.HasActiveDecoder && Math.Abs(restartStatic.Opacity) < 0.01,
                    "first new conversation after app restart must trigger the 5s logo entrance");

                // Finish / leave and create a SECOND new conversation in the same app run -> static logo immediately, no replay.
                restartEntrance.AdvanceForElapsedMs(5020.0);
                Dispatcher.UIThread.RunJobs();
                restartVm.CreateConversationCommand.Execute(restartVm.GlobalConversationGroup);
                Dispatcher.UIThread.RunJobs();
                Check(!restartVm.IsConversationSwitching && !restartVeilLogo.IsEffectivelyVisible,
                    "subsequent new conversations must also skip the loading veil");
                Check(!restartEntrance.IsPlaying && !restartEntrance.HasActiveDecoder
                    && restartStatic.IsEffectivelyVisible && Math.Abs(restartStatic.Opacity - 1.0) < 0.001,
                    "second and later new conversations in the same app launch must show the static logo directly without replaying");
            }
            finally { restartWindow.Close(); }
        }
        finally { window.Close(); }
        Console.WriteLine("[PASS] empty conversation logo 5s transparent entrance decodes, tints live across palettes, hands off seamlessly, and triggers only on the first new chat per app launch");
    }

    private sealed class SingleHistoryArchiveService(ConversationHistoryItem item) : IConversationArchiveService
    {
        public event EventHandler<ConversationArchiveResultEventArgs>? ArchiveStaged { add { } remove { } }
        public event EventHandler<ConversationArchiveResultEventArgs>? ArchiveCompleted { add { } remove { } }
        public event EventHandler<ConversationArchiveResultEventArgs>? ArchiveFailed { add { } remove { } }
        public Task<List<ConversationHistoryItem>> LoadAllAsync() => Task.FromResult(new List<ConversationHistoryItem> { item });
        public Task<ConversationHistoryItem?> LoadByIdAsync(string id) => Task.FromResult<ConversationHistoryItem?>(id == item.Id ? item : null);
        public Task DeleteAsync(string id) => Task.CompletedTask;
        public void SaveDraft(ConversationDraftSnapshot snapshot) { }
        public ConversationDraftSnapshot? LoadDraft() => null;
        public void DeleteDraft() { }
        public Task StageArchiveAsync(ConversationArchiveSnapshot snapshot, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static byte[] ReadLogoPixels(Bitmap bitmap)
    {
        using var copy = new WriteableBitmap(bitmap.PixelSize, bitmap.Dpi, PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var frame = copy.Lock();
        bitmap.CopyPixels(frame);
        var width = frame.Size.Width * 4;
        var pixels = new byte[width * frame.Size.Height];
        for (var y = 0; y < frame.Size.Height; y++)
            Marshal.Copy(IntPtr.Add(frame.Address, y * frame.RowBytes), pixels, y * width, width);
        return pixels;
    }

    private static void CheckLogoTint(byte[] original, byte[] tinted, Color accent, string label)
    {
        Check(original.Length == tinted.Length, $"{label}: logo bounds changed");
        var accentBrightness = 0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B;
        var hueAlignment = 0d;
        for (var i = 0; i < original.Length; i += 4)
        {
            if (original[i + 3] != tinted[i + 3])
                throw new InvalidOperationException($"{label}: tint altered the transparency gradient");
            // The resized art is slightly translucent even in its most solid areas.
            if (original[i + 3] < 240) continue;
            var red = tinted[i] - original[i];
            var green = tinted[i + 1] - original[i + 1];
            var blue = tinted[i + 2] - original[i + 2];
            if (Math.Abs(0.2126 * red + 0.7152 * green + 0.0722 * blue) > 2)
                throw new InvalidOperationException($"{label}: tint altered the engraving brightness");
            hueAlignment += red * (accent.R - accentBrightness)
                + green * (accent.G - accentBrightness) + blue * (accent.B - accentBrightness);
        }
        Check(hueAlignment > 0, $"{label}: the logo must shift toward the palette's accent hue");
    }

    private static void VerifyShellLayouts(string directory)
    {
        var config = new AppConfig();
        using var session = new AppConfigurationSession(new HeadlessConfigService(config));
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(new WorkspaceOperationCoordinator(),
            new HeadlessPathService(), new HeadlessInteractionService(), watcher,
            new GitBranchService(new RepositoryActivityGate()));
        using var vm = new MainWindowViewModel(null, null, null, null, null, null, null, null,
            null, null, null, null, null, null, configurationSession: session, workbench: workbench);
        var group = new WorkspaceConversationGroupViewModel(new WorkspaceProfile { Name = "AthenaAgent", DirectoryPath = "/example/AthenaAgent" });
        using var normalChat = new MainConversationViewModel();
        using var pendingChat = new MainConversationViewModel();
        group.Conversations.Add(new ConversationSessionItemViewModel(normalChat, null, null) { Title = "主题与布局检查" });
        group.Conversations.Add(new ConversationSessionItemViewModel(pendingChat, null, null) { Title = "等待确认的工具操作", HasUnreadCompletion = true });
        vm.ConversationGroups.Add(group);
        var window = new MainWindow { DataContext = vm, Width = 1440, Height = 900 };
        window.Show();
        Settle();
        var chatView = window.FindControl<MainConversationView>("MainConversationView")!;
        var composer = chatView.FindControl<Border>("ComposerHost")?.Child as Border
            ?? throw new InvalidOperationException("The chat composer surface was not created.");
        Check(composer.CornerRadius == new CornerRadius(5), "composer has four equal rounded corners");
        vm.DisplayedConversation.Messages.Add(new ChatMessage { Role = "user", Content = "请检查主题的文字与容器配色。" });
        vm.DisplayedConversation.Messages.Add(new ChatMessage { Role = "assistant", Content = "## 清晰的工作空间\n\n正文、**强调内容**与辅助信息使用同一套语义配色。\n\n> 浅色与深色模式均保持可读性。\n\n`theme.Apply()` · [查看文档](https://example.com)\n\n```csharp\nvar theme = \"Forest\";\nConsole.WriteLine(theme);\n```" });
        using var tab = new WorkspaceEditorTabViewModel { FullPath = "/example/theme.cs", RelativePath = "theme.cs", Mode = WorkspaceEditorMode.Edit };
        tab.ReplaceFromDisk("// 主题资源 / Theme resources\nvar palette = \"Forest\";\nvar contrast = 4.5;\n", DateTime.UtcNow);
        workbench.EditorTabs.Add(tab);
        workbench.SelectedEditorTab = tab;
        workbench.IsEditorVisible = true;
        workbench.Files.Add(new WorkspaceFileNodeViewModel { Name = "theme.cs", RelativePath = "theme.cs", FullPath = "/example/theme.cs" });
        var unifiedEditorTab = vm.RightPane.Tabs.First(t => ReferenceEquals(t.EditorTab, tab));
        vm.RightPane.SelectTab(unifiedEditorTab);
        Settle();
        var editor = window.GetVisualDescendants().OfType<TKCode.Arc.CodeEditor>().Single(x => x.Text?.Contains("Theme resources", StringComparison.Ordinal) == true);
        Check(editor.Bounds.Height > 200 && editor.LanguageId == "csharp" && editor.ShowLineNumbers,
            "code editor must fill its pane with C# syntax highlighting and line numbers");
        var bubbles = chatView.FindControl<ItemsControl>("MessagesItemsControl")!;
        Check(window.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("message-bubble")) >= 2,
            $"Shell preview must show both messages. History {vm.DisplayedConversation.Messages.Count}, projected {bubbles.ItemCount}, realized {bubbles.GetRealizedContainers().Count()}, list bounds {bubbles.Bounds}.");

        try
        {
            foreach (var scheme in AppPalettes.Names)
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                App.SetColorScheme(scheme);
                Application.Current!.RequestedThemeVariant = variant;
                Check(TKCode.Arc.ArcTheme.Manager.IsDark == (variant == ThemeVariant.Dark),
                    $"{scheme}/{variant.Key}: ArcTheme dark/light state must follow RequestedThemeVariant");
                foreach (var layout in new[] { 0, 1, 2 })
                {
                    if (vm.IsLeftPanelCollapsed != (layout == 1)) vm.ToggleLeftPanelCommand.Execute(null);
                    if (vm.IsRightPanelCollapsed != (layout == 2)) vm.ToggleRightPanelCommand.Execute(null);
                    config.MainLayout.PanelGlassEnabled = layout == 1;
                    config.MainLayout.PanelTransparency = layout == 2 ? 0.8 : 0;
                    Settle();
                    var composerBottom = composer.TranslatePoint(new Point(0, composer.Bounds.Height), chatView);
                    Check(composerBottom is { } bottom && Math.Abs(chatView.Bounds.Height - bottom.Y - 10) < 1,
                        $"{scheme}/{variant.Key}/{layout}: composer must keep a 10 DIP bottom gap inside the chat");
                    var dict = variant == ThemeVariant.Dark ? App.GetColorSchemeDictionaries(scheme).Dark : App.GetColorSchemeDictionaries(scheme).Light;
                    var blocks = window.GetVisualDescendants().OfType<LiveMarkdown.Avalonia.CodeBlock>().ToList();
                    Check(blocks.Count > 0, "shell preview must include a real syntax-highlighted code block");
                    foreach (var block in blocks)
                    {
                        Check(block.ColorTheme == (variant == ThemeVariant.Dark ? ThemeName.DarkPlus : ThemeName.LightPlus),
                            $"{scheme}: code syntax theme must follow the mode");
                        var runs = Runs(block.CodeTextBlock!.Inlines!).Where(r => !string.IsNullOrWhiteSpace(r.Text)).ToList();
                        Check(runs.Count > 0, "syntax highlighting must render text");
                        foreach (var run in runs)
                            Check(Ratio(Colour(run.Foreground), Colour(dict["Editor.Background"])) >= 4.5,
                                $"{scheme}/{variant.Key}: code token '{run.Text}' has insufficient contrast ({Colour(run.Foreground)})");
                    }
                    foreach (var border in window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("shell-panel")))
                    {
                        var expectedKey = border.Classes.Contains("sidebar-panel") ? "App.SurfaceBackground" : "SemiColorBackground0";
                        Check(Colour(border.Background) == Colour(dict[expectedKey]), $"{scheme}/{layout}: shell colour stale");
                    }
                    // Capture actual controls at full width, swapped with glass and collapsed at minimum width.
                    if (scheme is "Nord" or "Forest" or "Rose" or "Sandstone")
                    {
                        window.Width = layout == 2 ? 1180 : 1440;
                        Settle();
                        using var frame = window.CaptureRenderedFrame();
                        Check(frame is not null, "shell capture");
                        using var output = File.Create(Path.Combine(directory, $"theme-{scheme}-{variant.Key}-{layout}.png"));
                        frame!.Save(output, PngBitmapEncoderOptions.Default);
                    }
                }
            }

            App.SetColorScheme("Forest");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            var veilLogo = chatView.FindControl<Image>("ConversationSwitchVeilLogo")!;
            var emptyLogo = chatView.FindControl<Image>("EmptyConversationLogo")!;
            var existing = group.Conversations.First(item => !ReferenceEquals(item, vm.SelectedConversation));
            vm.SelectConversationCommand.Execute(existing);
            Check(veilLogo.IsEffectivelyVisible && ReferenceEquals(veilLogo.Source, emptyLogo.Source),
                "selecting an existing conversation must show the shared theme logo while loading");
            using var veilFrame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing switch veil capture");
            Check(chatView.TryStartVeilAnimations(), "the logo must support the compositor loading animation while switching existing chats");
            using var veilOutput = File.Create(Path.Combine(directory, "conversation-loading-Forest-Dark.png"));
            veilFrame.Save(veilOutput, PngBitmapEncoderOptions.Default);
            Settle();
            Check(!veilLogo.IsEffectivelyVisible && ReferenceEquals(vm.DisplayedConversation, existing.Chat),
                "the existing conversation must finish switching before creating a new one");

            vm.CreateConversationCommand.Execute(group);
            Dispatcher.UIThread.RunJobs();
            var emptyEntrance = chatView.FindControl<EmptyConversationLogoEntranceControl>("EmptyConversationLogoEntrance")!;
            Check(!vm.IsConversationSwitching && !veilLogo.IsEffectivelyVisible,
                "creating a new empty conversation must NOT display the loading veil or logo spinner");
            Check(ReferenceEquals(vm.DisplayedConversation, vm.SelectedConversation?.Chat) && emptyLogo.IsEffectivelyVisible,
                "the new conversation must land on the surface immediately");
            Check(!emptyEntrance.IsPlaying && !emptyEntrance.HasActiveDecoder && Math.Abs(emptyLogo.Opacity - 1.0) < 0.001,
                "a subsequent new conversation after startup's initial new chat must show the static logo directly");
            Console.WriteLine("[PASS] switching existing chats shows the veil; subsequent new chats skip the veil and render the static logo directly");
        }
        finally { window.Close(); }
    }

    private static void CaptureGallery(string directory)
    {
        foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            Application.Current!.RequestedThemeVariant = variant;
            App.SetColorScheme("Default");
            var grid = new UniformGrid { Columns = 3, Margin = new Thickness(20) };
            foreach (var scheme in AppPalettes.Names)
                grid.Children.Add(new ColorSchemeThumbnailView { SchemeName = scheme, DataContext = scheme, Margin = new Thickness(10) });
            var window = new Window { Width = 990, Height = 440, Content = grid };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            using var output = File.Create(Path.Combine(directory, $"theme-gallery-{variant.Key}.png"));
            frame!.Save(output, PngBitmapEncoderOptions.Default);
            window.Close();
        }
    }

    private static void VerifySettingsGallery(string directory)
    {
        using var session = new AppConfigurationSession(new HeadlessConfigService(new AppConfig()));
        using var state = new AppSettingsState(session);
        using var vm = new GeneralSettingsViewModel(state);
        var view = new GeneralSettingsView { DataContext = vm };
        var window = new Window { Content = view, Width = 950, Height = 920 };
        window.Show();
        try
        {
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                Application.Current!.RequestedThemeVariant = variant;
                App.SetColorScheme("Nord");
                state.Config.Theme = variant == ThemeVariant.Dark ? "Dark" : "Light";
                state.Config.ColorScheme = "Forest";
                Dispatcher.UIThread.RunJobs();
                var list = view.GetVisualDescendants().OfType<ListBox>().Single(x => x.Classes.Contains("color-schemes"));
                Check(list.Items.Count == 9 && (string?)list.SelectedItem == "Forest", "settings includes and selects all nine schemes");
                var selected = list.GetVisualDescendants().OfType<ListBoxItem>().Single(x => x.IsSelected);
                Check(selected.BorderThickness == new Thickness(2)
                    && selected.BorderBrush is ISolidColorBrush rim && rim.Color.A == 255,
                    "selected palette must have a visible selection rim");
                using var frame = window.CaptureRenderedFrame();
                using var output = File.Create(Path.Combine(directory, $"theme-settings-{variant.Key}.png"));
                frame!.Save(output, PngBitmapEncoderOptions.Default);
            }
        }
        finally { window.Close(); }
    }

    private static void Settle()
    {
        var until = Environment.TickCount64 + 450;
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(10);
        } while (Environment.TickCount64 < until);
        Dispatcher.UIThread.RunJobs();
    }

    private static IEnumerable<Run> Runs(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run) yield return run;
            if (inline is Span span)
                foreach (var child in Runs(span.Inlines)) yield return child;
        }
    }

    private static Color Colour(object? value) => value switch
    {
        ISolidColorBrush brush when brush.Opacity == 1 => brush.Color,
        ISolidColorBrush brush => brush.Color, // Shell assertions compare the tint, independently of its material opacity.
        Color colour => colour,
        _ => throw new InvalidOperationException($"Expected a theme colour, got {value ?? "null"}")
    };

    private static double Ratio(Color a, Color b)
    {
        static double Channel(byte x) { var s = x / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var x = Luminance(a); var y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
