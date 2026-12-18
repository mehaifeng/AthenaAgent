using System.Diagnostics;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LiveMarkdown.Avalonia;
using Serilog;
using TKCode.Arc;

internal static class CodeEditorHeadlessTests
{
    public static void Run()
    {
        TestLanguageResolver();
        TestFontWeightsAndNoFauxBold();
        TestLargeCsFileClickEditAndExactScrollbar();
        TestPerTabScrollIsolationAndRestoration();
        TestDiffEditorInlineAndSideBySide();
        TestOtherLargeTextSurfacesUseCodeEditor();
        TestGlobalSelectionForegroundHardening();
        TestArcThemeFollowsRequestedThemeVariant();
        TestColdStartErgasterionWorkspaceAndFirstTwoFileTabs();
        Console.WriteLine("[PASS] code-editor: large .cs perf, exact scrollbar, syntax highlighting, DiffEditor, all large-text surfaces, font weights, cold-start workspace/tabs, and global hardening");
    }

    private static void TestLanguageResolver()
    {
        Check(EditorLanguageResolver.FromPath("/repo/Program.cs") == "csharp", ".cs must map to csharp");
        Check(EditorLanguageResolver.FromPath("/repo/Views/MainWindow.axaml") == "xml", ".axaml must map to xml");
        Check(EditorLanguageResolver.FromPath("/repo/Athena.UI.csproj") == "xml", ".csproj must map to xml");
        Check(EditorLanguageResolver.FromPath("/repo/config.json") == "json", ".json must map to json");
        Check(EditorLanguageResolver.FromPath("/repo/README.md") == "markdown", ".md must map to markdown");
        Check(EditorLanguageResolver.FromPath("/repo/Dockerfile") == "dockerfile", "Dockerfile must map to dockerfile");
        Check(EditorLanguageResolver.FromPath("/repo/notes.unknownext") == "plaintext", "unknown extension must map to plaintext");
    }

    private static void TestLargeCsFileClickEditAndExactScrollbar()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var largeCsPath = Path.Combine(repoRoot, "Athena.Archive.Tests", "Program.cs");
        var largeText = File.Exists(largeCsPath)
            ? File.ReadAllText(largeCsPath)
            : string.Join('\n', Enumerable.Range(1, 15_000).Select(i => $"    public static int Line_{i:D5}() => {i}; // 中文注释 {i}"));
        var lineCount = largeText.Count(c => c == '\n') + 1;

        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            new HeadlessPathService(),
            new HeadlessInteractionService(),
            watcher,
            new GitBranchService(new RepositoryActivityGate()));

        using var tab = new WorkspaceEditorTabViewModel
        {
            FullPath = largeCsPath,
            RelativePath = "Athena.Archive.Tests/Program.cs",
            Mode = WorkspaceEditorMode.Edit
        };
        tab.ReplaceFromDisk(largeText, DateTime.UtcNow);
        workbench.EditorTabs.Add(tab);
        workbench.SelectedEditorTab = tab;
        workbench.IsEditorVisible = true;

        var view = new WorkspaceWorkbenchView
        {
            DataContext = workbench,
            ActiveSection = WorkspaceWorkbenchSection.Editor
        };
        var window = new Window { Width = 960, Height = 680, Content = view };
        try
        {
            var swOpen = Stopwatch.StartNew();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            swOpen.Stop();

            var editor = view.GetVisualDescendants().OfType<CodeEditor>().Single(e => e.Name == "WorkspaceCodeEditor");
            Check(editor.IsEffectivelyVisible, "WorkspaceCodeEditor must be visible in Edit mode");
            Check(editor.LanguageId == "csharp", $"Expected csharp LanguageId, got '{editor.LanguageId}'");
            Check(editor.ShowLineNumbers && !editor.ShowMinimap && !editor.WordWrap, "WorkspaceCodeEditor must keep performance-first code editor settings");
            Check(!tab.IsDirty, "Opening a file must not mark tab dirty");
            Check(swOpen.ElapsedMilliseconds < 4000, $"Opening {lineCount}-line .cs file took too long: {swOpen.ElapsedMilliseconds} ms");

            // Left-click + drag select (this exact action hung Avalonia TextBox for minutes!)
            var swClick = Stopwatch.StartNew();
            var clickPoint = editor.TranslatePoint(new Point(140, 100), window)!.Value;
            var dragPoint = editor.TranslatePoint(new Point(220, 130), window)!.Value;
            window.MouseDown(clickPoint, MouseButton.Left);
            window.MouseMove(dragPoint, RawInputModifiers.LeftMouseButton);
            window.MouseUp(dragPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            swClick.Stop();
            Check(swClick.ElapsedMilliseconds < 1500, $"Click + drag selection on {lineCount}-line .cs file took too long: {swClick.ElapsedMilliseconds} ms");
            Check(editor.GetPosition() != null, "Click must position caret inside CodeEditor");

            // Exact scrollbar accuracy: Vertical ScrollBar Maximum must not drift between top, middle, and bottom.
            var vScroll = editor.GetVisualDescendants()
                              .OfType<ScrollBar>()
                              .FirstOrDefault(sb => sb.Orientation == Orientation.Vertical)
                          ?? throw new InvalidOperationException("CodeEditor did not expose a vertical ScrollBar.");
            var topMax = vScroll.Maximum;
            var topViewport = vScroll.ViewportSize;
            Check(topMax > topViewport * 5, $"Expected tall vertical scroll extent for {lineCount} lines, got Max={topMax}, Viewport={topViewport}");

            editor.RevealLine(lineCount / 2);
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            var midMax = vScroll.Maximum;
            var midRatio = vScroll.Value / Math.Max(1.0, midMax);
            Check(Math.Abs(midMax - topMax) < 1.0, $"Scrollbar extent drifted at middle: top={topMax}, mid={midMax}");
            Check(midRatio is > 0.45 and < 0.55, $"Mid-file scrollbar ratio out of range: {midRatio:F4}");

            editor.RevealLine(lineCount);
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            var botMax = vScroll.Maximum;
            var botRatio = vScroll.Value / Math.Max(1.0, botMax);
            Check(Math.Abs(botMax - topMax) < 1.0, $"Scrollbar extent drifted at bottom: top={topMax}, bot={botMax}");
            Check(botRatio > 0.95, $"Bottom scrollbar ratio out of range: {botRatio:F4}");

            // Editing immediately marks dirty (even > 16 KB debounced sync); losing focus flushes text cleanly; CancelEdits restores.
            editor.Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyTextInput("Z");
            Dispatcher.UIThread.RunJobs();
            Check(tab.IsDirty, "Typing in a large (> 16 KB) CodeEditor must mark tab dirty immediately");
            view.FindControl<Avalonia.Controls.Button>("SaveEditorButton")!.Focus();
            Dispatcher.UIThread.RunJobs();
            Check(tab.Text != largeText && tab.Text == editor.Text,
                $"Losing focus to Save button must flush pending large-file edits to tab.Text (tabLen={tab.Text.Length}, origLen={largeText.Length})");
            tab.CancelEdits();
            Dispatcher.UIThread.RunJobs();
            Check(!tab.IsDirty && tab.Text == largeText && editor.Text == largeText, "CancelEdits must restore original text in CodeEditor");

            Console.WriteLine($"[PASS] WorkspaceCodeEditor {lineCount} lines: open={swOpen.ElapsedMilliseconds}ms click+drag={swClick.ElapsedMilliseconds}ms max={topMax:F0} (0 drift)");
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestPerTabScrollIsolationAndRestoration()
    {
        var text1 = string.Join('\n', Enumerable.Range(1, 500).Select(i => $"    // File1 line {i:D4} " + new string('a', 90)));
        var text2 = string.Join('\n', Enumerable.Range(1, 200).Select(i => $"    // File2 line {i:D4} " + new string('b', 90)));
        var text3 = string.Join('\n', Enumerable.Range(1, 800).Select(i => $"    // File3 line {i:D4} " + new string('c', 90)));

        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            new HeadlessPathService(),
            new HeadlessInteractionService(),
            watcher,
            new GitBranchService(new RepositoryActivityGate()));

        using var tab1 = new WorkspaceEditorTabViewModel { FullPath = "/tmp/File1.cs", RelativePath = "File1.cs", Mode = WorkspaceEditorMode.Edit };
        using var tab2 = new WorkspaceEditorTabViewModel { FullPath = "/tmp/File2.cs", RelativePath = "File2.cs", Mode = WorkspaceEditorMode.Edit };
        using var tab3 = new WorkspaceEditorTabViewModel { FullPath = "/tmp/File3.cs", RelativePath = "File3.cs", Mode = WorkspaceEditorMode.Edit };
        tab1.ReplaceFromDisk(text1, DateTime.UtcNow);
        tab2.ReplaceFromDisk(text2, DateTime.UtcNow);
        tab3.ReplaceFromDisk(text3, DateTime.UtcNow);
        tab1.SetDiff(text1, text1 + "\n// changed1", WorkspaceDiffBuilder.Build(text1, text1 + "\n// changed1"));
        tab2.SetDiff(text2, text2 + "\n// changed2", WorkspaceDiffBuilder.Build(text2, text2 + "\n// changed2"));
        tab1.CanDiff = true;
        tab2.CanDiff = true;

        workbench.EditorTabs.Add(tab1);
        workbench.EditorTabs.Add(tab2);
        workbench.EditorTabs.Add(tab3);
        workbench.SelectedEditorTab = tab1;
        workbench.IsEditorVisible = true;

        var view = new WorkspaceWorkbenchView
        {
            DataContext = workbench,
            ActiveSection = WorkspaceWorkbenchSection.Editor
        };
        var window = new Window { Width = 720, Height = 420, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }

            var editor = view.GetVisualDescendants().OfType<CodeEditor>().Single(e => e.Name == "WorkspaceCodeEditor");
            var vScroll = editor.GetVisualDescendants().OfType<ScrollBar>().First(sb => sb.Orientation == Orientation.Vertical);
            var hScroll = editor.GetVisualDescendants().OfType<ScrollBar>().First(sb => sb.Orientation == Orientation.Horizontal);

            // Scroll Tab1 down to line 300 and horizontally right.
            editor.RevealLine(300);
            hScroll.Value = 120;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            var tab1SavedV = vScroll.Value;
            Check(tab1SavedV > 2000, $"Expected Tab1 to be scrolled far down, got {tab1SavedV}");

            // Switch to brand-new shorter Tab2: must start cleanly at top (0, 0), NOT bottom/middle!
            workbench.SelectedEditorTab = tab2;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            Check(vScroll.Value < 1.0 && hScroll.Value < 1.0,
                $"New Tab2 must open at scroll top (0,0), got v={vScroll.Value:F1}, h={hScroll.Value:F1}");

            // Switch to brand-new longer Tab3: must ALSO start cleanly at (0, 0)!
            workbench.SelectedEditorTab = tab3;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            Check(vScroll.Value < 1.0 && hScroll.Value < 1.0,
                $"New Tab3 must open at scroll top (0,0), got v={vScroll.Value:F1}, h={hScroll.Value:F1}");

            // Switch back to Tab1: must restore Tab1's previous scroll position!
            workbench.SelectedEditorTab = tab1;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            Check(Math.Abs(vScroll.Value - tab1SavedV) < 5.0,
                $"Returning to Tab1 must restore saved scroll top {tab1SavedV:F1}, got {vScroll.Value:F1}");

            // Also verify DiffEditor per-tab scroll isolation!
            tab1.Mode = WorkspaceEditorMode.Diff;
            tab2.Mode = WorkspaceEditorMode.Diff;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            var diffEditor = view.GetVisualDescendants().OfType<DiffEditor>().Single(e => e.Name == "WorkspaceDiffEditor");
            var diffVScroll = diffEditor.GetVisualDescendants().OfType<ScrollBar>().Last(sb => sb.Orientation == Orientation.Vertical);
            diffVScroll.Value = 3000;
            Dispatcher.UIThread.RunJobs();
            Check(diffVScroll.Value > 2000, $"Expected Diff Tab1 scrolled down, got {diffVScroll.Value}");

            workbench.SelectedEditorTab = tab2;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            Check(diffVScroll.Value < 1.0, $"New Diff Tab2 must open at scroll top 0, got {diffVScroll.Value:F1}");

            workbench.SelectedEditorTab = tab1;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            Check(Math.Abs(diffVScroll.Value - 3000) < 5.0, $"Returning to Diff Tab1 must restore scroll 3000, got {diffVScroll.Value:F1}");

            Console.WriteLine($"[PASS] Per-tab scroll isolation: new CodeEditor/DiffEditor tabs open at (0,0), returning to Tab1 restores v={tab1SavedV:F0}");
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestDiffEditorInlineAndSideBySide()
    {
        var original = "namespace Demo;\npublic class Sample\n{\n    public int Value => 1;\n}\n";
        var modified = "namespace Demo;\npublic class Sample\n{\n    public int Value => 2;\n    public string Name => \"Athena\";\n}\n";

        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            new HeadlessPathService(),
            new HeadlessInteractionService(),
            watcher,
            new GitBranchService(new RepositoryActivityGate()));

        using var diffTab = new WorkspaceEditorTabViewModel
        {
            FullPath = "/tmp/Sample.cs",
            RelativePath = "Sample.cs",
            CanDiff = true,
            Mode = WorkspaceEditorMode.Diff
        };
        diffTab.ReplaceFromDisk(modified, DateTime.UtcNow);
        diffTab.SetDiff(original, modified, WorkspaceDiffBuilder.Build(original, modified));
        workbench.EditorTabs.Add(diffTab);
        workbench.SelectedEditorTab = diffTab;
        workbench.IsEditorVisible = true;

        var view = new WorkspaceWorkbenchView
        {
            DataContext = workbench,
            ActiveSection = WorkspaceWorkbenchSection.Editor
        };
        var window = new Window { Width = 520, Height = 500, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }

            var diffEditor = view.GetVisualDescendants().OfType<DiffEditor>().Single(e => e.Name == "WorkspaceDiffEditor");
            Check(diffEditor.IsEffectivelyVisible, "WorkspaceDiffEditor must be visible in Diff mode");
            Check(diffEditor.LanguageId == "csharp" && diffEditor.IsReadOnly, "WorkspaceDiffEditor must use read-only C# highlighting");
            Check(!diffEditor.RenderSideBySide, "Narrow diff pane (< 780px) must render unified inline diff");

            window.Width = 920;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            Check(diffEditor.RenderSideBySide, "Wide diff pane (>= 780px) must switch to side-by-side DiffEditor");

            // Also verify Review inline DiffEditor
            workbench.ReviewDiffTab = diffTab;
            view.ActiveSection = WorkspaceWorkbenchSection.Review;
            Dispatcher.UIThread.RunJobs();
            using (window.CaptureRenderedFrame()) { }
            var reviewDiff = view.GetVisualDescendants().OfType<DiffEditor>().Single(e => e.Name == "ReviewInlineDiffEditor");
            Check(reviewDiff.IsEffectivelyVisible && reviewDiff.LanguageId == "csharp", "ReviewInlineDiffEditor must be visible with C# highlighting");
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestOtherLargeTextSurfacesUseCodeEditor()
    {
        // 1. KnowledgeBaseView uses CodeEditor with markdown LanguageId
        var kbVm = new KnowledgeBaseViewModel
        {
            SelectedFile = new KnowledgeFileNode { Name = "guide.md", FullPath = "/tmp/guide.md" },
            EditingFileContent = "# Title\n\nParagraph content.",
            IsEditingFile = true
        };
        var kbWin = new Window { Width = 900, Height = 640, Content = new KnowledgeBaseView { DataContext = kbVm } };
        try
        {
            kbWin.Show();
            Dispatcher.UIThread.RunJobs();
            var kbEditor = kbWin.GetVisualDescendants().OfType<CodeEditor>().Single(e => e.Name == "KnowledgeBaseCodeEditor");
            Check(kbEditor.IsEffectivelyVisible && kbEditor.LanguageId == "markdown" && kbEditor.WordWrap,
                $"KnowledgeBaseCodeEditor mismatch: visible={kbEditor.IsEffectivelyVisible}, lang={kbEditor.LanguageId}, wrap={kbEditor.WordWrap}");
        }
        finally { kbWin.Close(); }

        // 2. GitBranchesWindow uses CodeEditor for branch comparison output
        using var gitVm = new GitBranchManagerViewModel(
            new GitBranchService(new RepositoryActivityGate()),
            "/tmp",
            new LocalizationService(),
            () => null,
            _ => Task.CompletedTask,
            GitBranchDialogMode.Manage);
        gitVm.ComparisonText = "HEAD -> feature\n+added line\n-removed line";
        var gitWin = new GitBranchesWindow(gitVm) { Width = 720, Height = 670 };
        try
        {
            gitWin.Show();
            Dispatcher.UIThread.RunJobs();
            var cmpEditor = gitWin.GetVisualDescendants().OfType<CodeEditor>().Single(e => e.Name == "BranchComparisonEditor");
            Check(cmpEditor.IsEffectivelyVisible && cmpEditor.IsReadOnly && cmpEditor.Bounds.Height >= 140,
                $"BranchComparisonEditor mismatch: visible={cmpEditor.IsEffectivelyVisible}, ro={cmpEditor.IsReadOnly}, h={cmpEditor.Bounds.Height}");
        }
        finally { gitWin.Close(); }
    }

    private static void TestGlobalSelectionForegroundHardening()
    {
        var tb = new TextBox { Text = string.Join('\n', Enumerable.Range(1, 4000).Select(i => $"public void Method_{i}() {{ var s = \"hello {i}\"; }}")), AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.NoWrap };
        var stb = new SelectableTextBlock { Text = "Selectable sample line 1\nSelectable sample line 2" };
        var mtb = new MarkdownTextBlock { Text = "Markdown sample" };
        var panel = new StackPanel { Spacing = 6, Children = { tb, stb, mtb } };
        var window = new Window { Width = 700, Height = 500, Content = panel };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Check(tb.SelectionForegroundBrush is null, $"Global TextBox.SelectionForegroundBrush must be null to avoid Avalonia CoerceLength O(L*N) hang, got {tb.SelectionForegroundBrush}");
            Check(stb.SelectionForegroundBrush is null, $"Global SelectableTextBlock.SelectionForegroundBrush must be null, got {stb.SelectionForegroundBrush}");
            Check(mtb.SelectionForegroundBrush is null, $"Global MarkdownTextBlock.SelectionForegroundBrush must be null, got {mtb.SelectionForegroundBrush}");

            var sw = Stopwatch.StartNew();
            var pt = tb.TranslatePoint(new Point(80, 12), window)!.Value;
            window.MouseDown(pt, MouseButton.Left);
            window.MouseMove(new Point(pt.X + 40, pt.Y), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(pt.X + 40, pt.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            sw.Stop();
            Check(sw.ElapsedMilliseconds < 1000, $"Hardened 4000-line TextBox click+drag took too long: {sw.ElapsedMilliseconds} ms");
            Console.WriteLine($"[PASS] Global TextBox/SelectableTextBlock/MarkdownTextBlock SelectionForegroundBrush=null (4000-line click+drag={sw.ElapsedMilliseconds}ms)");
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestArcThemeFollowsRequestedThemeVariant()
    {
        var previous = Application.Current!.RequestedThemeVariant;
        try
        {
            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Check(!ArcTheme.Manager.IsDark, "ArcTheme must switch to Light when RequestedThemeVariant becomes Light");

            Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Check(ArcTheme.Manager.IsDark, "ArcTheme must switch to Dark when RequestedThemeVariant becomes Dark");
        }
        finally
        {
            Application.Current.RequestedThemeVariant = previous;
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void TestFontWeightsAndNoFauxBold()
    {
        var mainFont = (FontFamily)Application.Current!.FindResource("MainFontFamily")!;
        if (OperatingSystem.IsLinux())
        {
            using var semiBoldLayout = new TextLayout("模型供应商 AthenaAgent 123", new Typeface(mainFont, FontStyle.Normal, FontWeight.SemiBold), 11, Brushes.Black);
            var runs = semiBoldLayout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>().ToArray();
            Check(runs.Length > 0, "SemiBold text layout must produce shaped runs");
            Check(runs.All(r => (r.ShapedBuffer.GlyphTypeface.FontSimulations & FontSimulations.Bold) == 0),
                "SemiBold on Linux must not trigger synthetic FontSimulations.Bold double-bolding: "
                + string.Join(", ", runs.Select(r => $"{r.ShapedBuffer.GlyphTypeface.FamilyName}(W={r.ShapedBuffer.GlyphTypeface.Weight},Sim={r.ShapedBuffer.GlyphTypeface.FontSimulations})")));

            using var normalLayout = new TextLayout("模型供应商 AthenaAgent", new Typeface(mainFont, FontStyle.Normal, FontWeight.Normal), 11, Brushes.Black);
            var normalRuns = normalLayout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>().ToArray();
            Check(normalRuns.All(r => r.ShapedBuffer.GlyphTypeface.Weight == FontWeight.Normal),
                "Normal weight on Linux must resolve to Normal (400), not Thin: "
                + string.Join(", ", normalRuns.Select(r => $"{r.ShapedBuffer.GlyphTypeface.FamilyName}(W={r.ShapedBuffer.GlyphTypeface.Weight})")));
        }

        var btn = new Avalonia.Controls.Button { Content = new TextBlock { Text = "模型供应商" } };
        var window = new Window { Width = 300, Height = 120, Content = btn };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Check(btn.FontWeight == FontWeight.Normal, $"Default Button.FontWeight must be Normal (not SemiBold), got {btn.FontWeight}");
            Check(((TextBlock)btn.Content!).FontWeight == FontWeight.Normal,
                $"TextBlock inside default Button must inherit Normal FontWeight, got {((TextBlock)btn.Content!).FontWeight}");
            Console.WriteLine("[PASS] Font weights: zero faux-bold simulation on SemiBold, accurate Normal weight, and default Button uses Normal weight");
        }
        finally
        {
            window.Close();
        }
    }

    private static void TestColdStartErgasterionWorkspaceAndFirstTwoFileTabs()
    {
        var root = Path.Combine(Path.GetTempPath(), $"athena-coldstart-editor-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(root, "AlphaRepo");
        Directory.CreateDirectory(wsDir);
        var firstPath = Path.Combine(wsDir, "First.cs");
        var secondPath = Path.Combine(wsDir, "Second.cs");
        const string firstContent = "namespace AlphaRepo;\n\npublic sealed class First\n{\n    public static string Greeting() => \"Hello Athena First File\";\n}\n";
        const string secondContent = "namespace AlphaRepo;\n\npublic sealed class Second\n{\n    public static int Answer() => 42;\n}\n";
        File.WriteAllText(firstPath, firstContent);
        File.WriteAllText(secondPath, secondContent);

        RunGit(wsDir, "init -b main");
        RunGit(wsDir, "config user.name TestUser");
        RunGit(wsDir, "config user.email test@example.com");
        RunGit(wsDir, "add .");
        RunGit(wsDir, "commit -m init");

        var config = new AppConfig
        {
            OnboardingCompleted = true,
            ModePortalCompleted = true,
            ActiveAppMode = AppMode.Ergasterion,
            Theme = "Dark"
        };
        config.MainLayout.RightPanelCollapsed = false;
        var configService = new ColdStartTestConfigService(config, Path.Combine(root, "config.json"));
        File.WriteAllText(configService.ConfigFilePath, "{}");
        var pathService = new TemporaryPathService(root);
        var localization = new LocalizationService();
        localization.SwitchLanguage("zh-CN");
        using var store = new ConversationArchiveStore(pathService, Log.Logger);
        var workspaceService = new WorkspaceService(pathService, Log.Logger, configService);
        var ws = new WorkspaceProfile { Id = Guid.NewGuid().ToString(), Name = "AlphaRepo", DirectoryPath = wsDir };
        PumpTask(workspaceService.SaveAsync(ws));
        PumpTask(store.SaveAsync(new ConversationHistoryItem
        {
            Id = Guid.NewGuid().ToString(),
            ConversationId = "conv-coldstart-1",
            WorkspaceId = ws.Id,
            Summary = "冷启动代码查看",
            SessionMode = AppMode.Ergasterion,
            UpdatedAt = DateTime.Now,
            Messages = [new ChatMessage { Role = "user", Content = "查看 First.cs" }]
        }));

        using var configSession = new AppConfigurationSession(configService);
        using var watcher = new WorkspaceWatcherService();
        using var workbench = new WorkspaceWorkbenchViewModel(
            new WorkspaceOperationCoordinator(),
            pathService,
            new HeadlessInteractionService(confirmResult: true),
            watcher,
            new GitBranchService(new RepositoryActivityGate()),
            localizationService: localization);

        using var vm = new MainWindowViewModel(
            chatService: null,
            configService: configService,
            promptService: null,
            logService: null,
            knowledgeBaseService: null,
            localizationService: localization,
            fileSystemService: null,
            platformPathService: pathService,
            functionRegistry: null,
            tokenService: new TokenService(),
            attachmentStoreService: null,
            systemAudioService: null,
            archiveService: null,
            imageGenerationSessionService: null,
            workspaceService: workspaceService,
            conversationStore: store,
            workbench: workbench,
            configurationSession: configSession);

        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 820 };
        try
        {
            window.Show();
            // 1. Issue #4: Even on cold start without manually opening Files, workspace & Git branch must bind immediately.
            PumpUntil(() => !vm.IsConversationTreeLoading && workbench.HasWorkspace && workbench.HasGitRepository && !string.IsNullOrWhiteSpace(workbench.CurrentBranchName),
                6000,
                $"Cold-start Ergasterion session must bind workspace and Git branch immediately (hasWs={workbench.HasWorkspace}, hasGit={workbench.HasGitRepository}, branch='{workbench.CurrentBranchName}')");

            vm.RightPane.OpenLauncher();
            Dispatcher.UIThread.RunJobs();
            Check(vm.RightPane.WorkspaceSubtitle == "AlphaRepo",
                $"Launcher workspace card must show bound workspace name instead of unbound placeholder, got '{vm.RightPane.WorkspaceSubtitle}'");
            Check(vm.RightPane.HasGitRepository, "Launcher review card must see the bound Git repository");
            var branchBadgeVisible = window.GetVisualDescendants()
                .OfType<TextBlock>()
                .Any(tb => tb.IsEffectivelyVisible && tb.Text == workbench.CurrentBranchName);
            Check(branchBadgeVisible, $"Center chat composer must display Git branch badge '{workbench.CurrentBranchName}' on cold start");

            // 2. Issue #2: First file opened from Launcher must load immediately into CodeEditor (never blank!).
            PumpTask(workbench.OpenFileByPathAsync(firstPath));
            Dispatcher.UIThread.RunJobs();
            using (var frame = window.CaptureRenderedFrame())
            {
                Check(frame != null, "Cold-start first file open must render a frame");
                var shotPath = Path.Combine(AppContext.BaseDirectory, "athena-coldstart-first-file.png");
                using var fs = File.Create(shotPath);
                frame!.Save(fs, PngBitmapEncoderOptions.Default);
            }

            Check(workbench.EditorTabs.Count == 1 && workbench.SelectedEditorTab?.FullPath == firstPath,
                $"First opened file must remain in EditorTabs and selected (count={workbench.EditorTabs.Count}, selected={workbench.SelectedEditorTab?.FullPath})");
            Check(workbench.SelectedEditorTab!.Text == firstContent, "First opened file tab must contain loaded text");
            var firstEditor = window.GetVisualDescendants()
                .OfType<CodeEditor>()
                .FirstOrDefault(e => e.Name == "WorkspaceCodeEditor" && e.IsEffectivelyVisible)
                ?? throw new InvalidOperationException("Cold-start first file did not materialize a visible WorkspaceCodeEditor");
            Check(firstEditor.Text == firstContent && firstEditor.LanguageId == "csharp",
                $"First cold-start CodeEditor must display First.cs content and csharp language (len={firstEditor.Text.Length}, lang={firstEditor.LanguageId})");

            // 3. Issue #3: Second file opened must stack alongside First.cs (never replace it!).
            PumpTask(workbench.OpenFileByPathAsync(secondPath));
            Dispatcher.UIThread.RunJobs();
            Check(workbench.EditorTabs.Count == 2,
                $"Opening second file must keep first file tab stacked (EditorTabs.Count={workbench.EditorTabs.Count})");
            var fileTabs = vm.RightPane.Tabs.Where(t => t.Kind == RightPaneTabKind.FileEditor).ToList();
            Check(fileTabs.Count == 2
                  && fileTabs.Any(t => t.EditorTab?.FullPath == firstPath)
                  && fileTabs.Any(t => t.EditorTab?.FullPath == secondPath),
                $"RightPane.Tabs must keep both First.cs and Second.cs stacked, got [{string.Join(", ", fileTabs.Select(t => t.Title))}]");
            Check(workbench.SelectedEditorTab?.FullPath == secondPath && workbench.SelectedEditorTab.Text == secondContent,
                "Second opened file must become the active editor tab with its content loaded");

            Console.WriteLine($"[PASS] Cold-start Ergasterion: workspace='{vm.RightPane.WorkspaceSubtitle}', branch='{workbench.CurrentBranchName}', first file rendered non-empty, second file stacked (2 file tabs)");
        }
        finally
        {
            window.DataContext = null;
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void RunGit(string workingDir, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {arguments} failed: {proc.StandardError.ReadToEnd()}");
    }

    private static void PumpTask(Task task, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Timed out waiting for async task in CodeEditorHeadlessTests");
            Thread.Sleep(10);
        }
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> predicate, int timeoutMs, string message)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException(message);
            Thread.Sleep(15);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ColdStartTestConfigService(AppConfig config, string path) : IConfigService
    {
        public string ConfigFilePath => path;
        public event EventHandler<AppConfig>? ConfigChanged;
        public AppConfig Load() => config;
        public Task<AppConfig> LoadAsync() => Task.FromResult(config);
        public void Save(AppConfig updated) { config = updated; ConfigChanged?.Invoke(this, updated); }
        public Task SaveAsync(AppConfig updated) { Save(updated); return Task.CompletedTask; }
    }
}
