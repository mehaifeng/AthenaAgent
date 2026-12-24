using System.Net;
using System.Text;
using Athena.UI;
using Athena.UI.Markup;
using Athena.UI.Models;
using Athena.UI.Services.Preview;
using Athena.UI.ViewModels;
using Athena.UI.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LiveMarkdown.Avalonia;
using Markdig;
using RaTeX.Avalonia;

internal static partial class DesktopPerformanceTests
{
    internal static async Task RunMarkdownAsync()
    {
        var pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions();
        MarkdownConfiguration.ConfigurePipeline(pipeline, nativeMathAvailable: false);
        Check(Markdown.ToPlainText("公式 $x^2$ 与 **加粗**", pipeline.Build()).Contains("公式 $x^2$ 与 加粗"),
            "Hosts without the native math library must still display the formula and the surrounding reply");
        await ChatMarkdownAsync();
        await ChatBubbleSelectionAndContextMenuAsync();
        await WebPreviewAsync();
    }

    private static async Task ChatMarkdownAsync()
    {
        var history = new ChatMessage { Role = "user", Content = "历史公式 $x^2$、\\(y^2\\)\n\n\\[\nz^2\n\\]" };
        await Task.Run(() => ChatMarkdownDocuments.PrepareHistory(new ConversationHistoryItem { Messages = [history] }));
        var cached = ChatMarkdownDocuments.Find(history.Content);
        Check(cached != null, "History text was not pre-parsed");
        var first = new ChatMessageSegment { Kind = ChatMessageSegmentKind.Markdown, Text = "答复开头" };
        var last = new ChatMessageSegment { Kind = ChatMessageSegmentKind.Markdown, Text = "中文正文" };
        var reply = new ChatMessage { Role = "assistant", IsStreaming = true, Segments = [first, last] };
        using var chat = new MainConversationViewModel();
        chat.Messages.ReplaceAll([history, reply]);
        var view = new MainConversationView { DataContext = chat };
        var window = new Window { Width = 800, Height = 780, Content = view };
        window.Show();
        try
        {
            MarkdownRenderer? For(object data) => view.GetVisualDescendants().OfType<MarkdownRenderer>()
                .FirstOrDefault(r => ReferenceEquals(r.DataContext, data));
            await UntilAsync(() => For(last)?.DocumentUpdate != null && For(first)?.DocumentUpdate != null && For(history)?.DocumentUpdate != null);
            var stream = For(last)!;
            var settled = For(history)!;
            Check(ReferenceEquals(cached, settled.DocumentUpdate) && settled.StreamingRevealMode == MarkdownStreamingRevealMode.None,
                "Reopening history should apply the cached full document immediately");
            if (MarkdownConfiguration.SupportsNativeMath)
                await UntilAsync(() => settled.GetVisualDescendants().OfType<FormulaControl>().Count(f => f.IsVisible && f.DisplayList != null) == 3);
            else
                await UntilAsync(() => settled.GetVisualDescendants().OfType<MarkdownTextBlock>().Any(b => b.LayoutText.Contains("$x^2$")));
            Check(stream.StreamingRevealMode == MarkdownStreamingRevealMode.Character, "The assistant template did not enable reveal");
            MarkdownConfiguration.ApplyStreamingEffect(false);
            Check(stream.StreamingRevealMode == MarkdownStreamingRevealMode.None && settled.StreamingRevealMode == MarkdownStreamingRevealMode.None,
                "Disabling reply animation was ignored");
            MarkdownConfiguration.ApplyStreamingEffect(true);
            Check(stream.StreamingRevealMode == MarkdownStreamingRevealMode.Character && settled.StreamingRevealMode == MarkdownStreamingRevealMode.None,
                "Re-enabling reply animation must update only the live reply");
            bool HasReveal(MarkdownTextBlock? block) => block != null && ElementComposition.GetElementChildVisual(block) is CompositionCustomVisual;
            bool PaintAndCheck(Func<bool> condition)
            {
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                return condition();
            }

            last.Text += "继续";
            await UntilAsync(() => PaintAndCheck(() => stream.GetVisualDescendants().OfType<MarkdownTextBlock>()
                .Any(b => b.LayoutText == last.Text && HasReveal(b))), () => "Plain Chinese appends did not reach the compositor");
            last.Text += "\n\n```csharp\nint answer = 41";
            await UntilAsync(() => stream.GetVisualDescendants().OfType<CodeBlock>().Any(c => c.CodeTextBlock?.LayoutText.Contains("41") == true));
            var code = stream.GetVisualDescendants().OfType<CodeBlock>().Single();
            Check(code.CustomColorTheme?.StartsWith("Athena.", StringComparison.Ordinal) == true, "Code block did not inherit the app palette");
            last.Text += " + 1;";
            await UntilAsync(() => PaintAndCheck(() => code.CodeTextBlock!.LayoutText.Contains("+ 1;") && HasReveal(code.CodeTextBlock)),
                () => "Code appends did not reach the compositor");

            reply.IsStreaming = false;
            var label = string.Concat(Enumerable.Repeat("项目资料", 20));
            last.Text += $"\n```\n\n[{label}](file:///tmp/athena-preview.pdf \"资料卡\")";
            Link? link = null;
            MarkdownTextBlock? linkBlock = null;
            await UntilAsync(() =>
            {
                link = stream.GetLogicalDescendants().OfType<Link>().FirstOrDefault(l => l.HRef?.IsFile == true);
                linkBlock = link?.FindLogicalAncestorOfType<MarkdownTextBlock>();
                return linkBlock != null && linkBlock.GetInlineGeometry(link!)?.Rects.Count > 1;
            }, () => "The link did not acquire inline geometry");
            Check(stream.StreamingRevealMode == MarkdownStreamingRevealMode.None && !HasReveal(code.CodeTextBlock), "Completed reply retained its animation");
            stream.SelectAll();
            Check(stream.SelectedText?.Contains(first.Text) == true && stream.SelectedText.Contains("中文正文继续") &&
                !stream.SelectedText.Contains("历史公式") && For(first)!.CanCopy && !settled.CanCopy, "Selection must span one reply's Markdown segments");
            stream.ClearSelection();
            MarkdownHelper.SetSearchText(view, "中文正文");
            Check(stream.TextSearchMatches.Count == 1 && stream.TextSearchMatches[0].Block.HighlightStyles != null,
                "The sidebar query did not highlight visible Markdown");
            MarkdownHelper.SetSearchText(view, "");
            await UntilAsync(() => PaintAndCheck(() => linkBlock!.GetInlineGeometry(link!) is { Rects.Count: > 1 }));
            var rect = linkBlock!.GetInlineGeometry(link!)!.Rects.Last();
            var point = linkBlock.TranslatePoint(rect.Center, window)!.Value;
            window.MouseMove(point);
            var popup = view.FindControl<Popup>("MarkdownLinkPreviewPopup")!;
            await UntilAsync(() => popup.IsOpen, () => "Link hover did not open its preview");
            Check(view.FindControl<TextBlock>("LinkPreviewTitle")!.Text == "资料卡" && popup.PlacementRect == rect,
                "The link hook or the preview fragment anchor was lost");
            window.MouseMove(new Point(3, 3));
            await UntilAsync(() => !popup.IsOpen);
            Console.WriteLine("[PASS] cached history, RaTeX, compositor reveals for Chinese and code, reply selection, search and link previews");
        }
        finally { MarkdownConfiguration.ApplyStreamingEffect(true); window.Close(); }
    }

    private static async Task ChatBubbleSelectionAndContextMenuAsync()
    {
        var previousScheme = App.CurrentColorScheme;
        var previousTheme = Application.Current!.RequestedThemeVariant;
        App.SetColorScheme("Default");
        Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
        Dispatcher.UIThread.RunJobs();

        var userMessage = new ChatMessage
        {
            Role = "user",
            Content = "用户第一段消息文本。\n\n用户第二段消息文本。"
        };
        var reasoningSegment = new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Reasoning,
            Text = "思考过程：核对参数与边界条件。",
            IsExpanded = true
        };
        var toolEntry = new ToolCallEntry
        {
            Name = "read_system_file",
            Arguments = "{\"path\":\"Styles/ThemeResources.cs\"}",
            Result = "ok",
            IsExpanded = true
        };
        var toolSegment = new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.ToolCallGroup,
            ToolCalls = [toolEntry]
        };
        var seg1 = new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Markdown,
            Text = "助手第一段，含 **加粗**、`行内代码` 与 [示例链接](https://example.com)。"
        };
        var seg2 = new ChatMessageSegment
        {
            Kind = ChatMessageSegmentKind.Markdown,
            Text = "助手第二段与代码：\n\n```csharp\nint sum = 1 + 2;\nConsole.WriteLine(sum);\n```"
        };
        var assistantMessage = new ChatMessage
        {
            Role = "assistant",
            Segments = [seg1, reasoningSegment, toolSegment, seg2]
        };
        var processRun = assistantMessage.SegmentContent!.OfType<ProcessRun>().Single();
        processRun.IsExpanded = true;

        using var chat = new MainConversationViewModel();
        chat.Messages.ReplaceAll([userMessage, assistantMessage]);
        var view = new MainConversationView { DataContext = chat };
        var window = new Window { Width = 900, Height = 820, Content = view };
        window.Show();
        try
        {
            var bubbles = new List<Border>();
            await UntilAsync(() =>
            {
                window.UpdateLayout();
                bubbles = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("message-bubble")).ToList();
                return bubbles.Count == 2
                    && bubbles[0].GetVisualDescendants().OfType<MarkdownTextBlock>().Count() >= 2
                    && bubbles[1].GetVisualDescendants().OfType<MarkdownTextBlock>().Count() >= 3
                    && bubbles[1].GetVisualDescendants().OfType<SelectableTextBlock>().Any(s => s.Name == "ReasoningTextBlock")
                    && bubbles[1].GetVisualDescendants().OfType<SelectableTextBlock>().Any(s => s.Name == "ToolDetailArguments");
            }, () => "Main conversation bubbles did not finish realizing selectable text controls");

            var userBubble = bubbles[0];
            var assistantBubble = bubbles[1];
            var bubbleMenu = (Avalonia.Controls.ContextMenu)view.Resources["ChatBubbleContextMenu"]!;
            var linkMenu = (Avalonia.Controls.ContextMenu)view.Resources["MarkdownLinkContextMenu"]!;
            var expectedSelColor = ((ISolidColorBrush)App.GetColorSchemeDictionaries("Default").Dark["App.TextSelectionBackground"]!).Color;

            MenuItem MenuItemByTag(string tag) => bubbleMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, tag));

            async Task<string?> ReadClipboardAsync()
            {
                for (var i = 0; i < 10; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    var value = await TopLevel.GetTopLevel(window)!.Clipboard!.TryGetTextAsync();
                    if (!string.IsNullOrEmpty(value)) return value;
                    await Task.Delay(15);
                }
                return await TopLevel.GetTopLevel(window)!.Clipboard!.TryGetTextAsync();
            }

            void ClickMenuItem(MenuItem item)
            {
                var pt = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window);
                if (pt is { } pos)
                {
                    window.MouseDown(pos, MouseButton.Left);
                    window.MouseUp(pos, MouseButton.Left);
                }
                else
                {
                    item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                }
                Dispatcher.UIThread.RunJobs();
            }

            // 1. User bubble: drag-select across two paragraphs, right-click opens Athena's ContextMenu (not TKCode.Arc), Copy copies full selection.
            var userRenderer = userBubble.GetVisualDescendants().OfType<MarkdownRenderer>().Single();
            var userBlocks = userBubble.GetVisualDescendants().OfType<MarkdownTextBlock>().ToList();
            Check(userBlocks.All(b => b.SelectionBrush is ISolidColorBrush sb && sb.Color == expectedSelColor && b.SelectionForegroundBrush is null),
                "User bubble MarkdownTextBlock must bind SelectionBrush to App.TextSelectionBackground with null SelectionForegroundBrush");

            var uStart = userBlocks[0].TranslatePoint(new Point(8, 8), window)!.Value;
            var uEnd = userBlocks[1].TranslatePoint(new Point(80, 8), window)!.Value;
            window.MouseDown(uStart, MouseButton.Left);
            window.MouseMove(uEnd, RawInputModifiers.LeftMouseButton);
            window.MouseUp(uEnd, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var expectedUserSelection = userRenderer.SelectedText;
            Check(userRenderer.CanCopy && !string.IsNullOrEmpty(expectedUserSelection) && expectedUserSelection.Contains('\n'),
                $"Expected multi-paragraph user bubble selection, got '{expectedUserSelection}'");

            var uRight = userBlocks[0].TranslatePoint(new Point(40, 8), window)!.Value;
            window.MouseDown(uRight, MouseButton.Right);
            window.MouseUp(uRight, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Check(!window.GetVisualDescendants().Any(v => v.GetType().Name == "MenuEntry"),
                "TKCode.Arc text context menu must be disabled inside main conversation bubbles");
            Check(bubbleMenu.IsOpen, "Right-clicking selected user bubble text must open ChatBubbleContextMenu");
            var copyItem = MenuItemByTag("Copy");
            var selectAllItem = MenuItemByTag("SelectAll");
            Check(copyItem.IsEnabled && selectAllItem.IsEnabled, "Copy and Select All must be enabled when text is selected");
            await TopLevel.GetTopLevel(window)!.Clipboard!.ClearAsync();
            ClickMenuItem(copyItem);
            var copiedUser = await ReadClipboardAsync();
            Check(copiedUser == expectedUserSelection,
                $"Right-click Copy in user bubble copied '{copiedUser}', expected '{expectedUserSelection}'");

            // 2. Assistant bubble: cross-segment + code block drag selection, right-click on bubble padding preserves selection and copies all.
            var assistantRenderers = assistantBubble.GetVisualDescendants().OfType<MarkdownRenderer>().ToList();
            var assistantSeg1Block = assistantRenderers[0].GetVisualDescendants().OfType<MarkdownTextBlock>().First();
            var codeTextBlock = assistantBubble.GetVisualDescendants().OfType<CodeBlock>().Single().CodeTextBlock!;
            var aStart = assistantSeg1Block.TranslatePoint(new Point(8, 8), window)!.Value;
            var aEnd = codeTextBlock.TranslatePoint(new Point(90, 20), window)!.Value;
            window.MouseDown(aStart, MouseButton.Left);
            window.MouseMove(aEnd, RawInputModifiers.LeftMouseButton);
            window.MouseUp(aEnd, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var expectedAssistantSelection = assistantRenderers[0].SelectedText;
            Check(assistantRenderers[0].CanCopy
                && expectedAssistantSelection is not null
                && expectedAssistantSelection.Contains("加粗")
                && expectedAssistantSelection.Contains("助手第二段")
                && expectedAssistantSelection.Contains("int sum"),
                $"Expected cross-segment + code selection, got '{expectedAssistantSelection}'");

            var padRight = assistantBubble.TranslatePoint(new Point(4, 4), window)!.Value;
            window.MouseDown(padRight, MouseButton.Right);
            window.MouseUp(padRight, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Check(bubbleMenu.IsOpen && assistantRenderers[0].SelectedText == expectedAssistantSelection,
                "Right-clicking assistant bubble padding must preserve selection and open ChatBubbleContextMenu");
            await TopLevel.GetTopLevel(window)!.Clipboard!.ClearAsync();
            ClickMenuItem(copyItem);
            var copiedAssistant = await ReadClipboardAsync();
            Check(copiedAssistant == expectedAssistantSelection,
                $"Right-click Copy in assistant bubble copied '{copiedAssistant}', expected '{expectedAssistantSelection}'");

            // 3. No selection: Copy disabled, Select All selects entire bubble (and does not leak into user bubble).
            assistantRenderers[0].ClearSelection();
            Dispatcher.UIThread.RunJobs();
            window.MouseDown(padRight, MouseButton.Right);
            window.MouseUp(padRight, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Check(bubbleMenu.IsOpen && !copyItem.IsEnabled && selectAllItem.IsEnabled,
                "Without selection, Copy must be disabled while Select All stays enabled");
            ClickMenuItem(selectAllItem);
            Dispatcher.UIThread.RunJobs();
            Check(assistantRenderers[0].CanCopy
                && assistantRenderers[0].SelectedText!.Contains("助手第一段")
                && assistantRenderers[0].SelectedText.Contains("Console.WriteLine")
                && !assistantRenderers[0].SelectedText.Contains("用户第一段"),
                $"Select All must cover the entire assistant bubble only, got '{assistantRenderers[0].SelectedText}'");

            // 4. Right-clicking a Link opens MarkdownLinkContextMenu without colliding with ChatBubbleContextMenu.
            var link = assistantRenderers[0].GetLogicalDescendants().OfType<Link>().Single();
            var linkBlock = link.FindLogicalAncestorOfType<MarkdownTextBlock>()!;
            await UntilAsync(() => linkBlock.GetInlineGeometry(link)?.Rects.Count > 0);
            var linkPoint = linkBlock.TranslatePoint(linkBlock.GetInlineGeometry(link)!.Rects[0].Center, window)!.Value;
            window.MouseMove(linkPoint);
            window.MouseDown(linkPoint, MouseButton.Right);
            window.MouseUp(linkPoint, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Check(linkMenu.IsOpen && !bubbleMenu.IsOpen,
                "Right-clicking a Markdown link must open MarkdownLinkContextMenu without opening ChatBubbleContextMenu");
            linkMenu.Close();
            Dispatcher.UIThread.RunJobs();

            // 5. Expanded ReasoningTextBlock & ToolDetailArguments inside assistant bubble are selectable and right-click copyable.
            var reasoningBlock = assistantBubble.GetVisualDescendants().OfType<SelectableTextBlock>().Single(s => s.Name == "ReasoningTextBlock");
            Check(reasoningBlock.SelectionBrush is ISolidColorBrush rsb && rsb.Color == expectedSelColor && reasoningBlock.SelectionForegroundBrush is null,
                "ReasoningTextBlock must inherit App.TextSelectionBackground with null SelectionForegroundBrush");
            var rStart = reasoningBlock.TranslatePoint(new Point(4, 6), window)!.Value;
            var rEnd = reasoningBlock.TranslatePoint(new Point(90, 6), window)!.Value;
            window.MouseDown(rStart, MouseButton.Left);
            window.MouseMove(rEnd, RawInputModifiers.LeftMouseButton);
            window.MouseUp(rEnd, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var expectedReasoning = reasoningBlock.SelectedText;
            Check(!string.IsNullOrEmpty(expectedReasoning), "ReasoningTextBlock must support cursor drag selection");
            var rRight = reasoningBlock.TranslatePoint(new Point(30, 6), window)!.Value;
            window.MouseDown(rRight, MouseButton.Right);
            window.MouseUp(rRight, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Check(bubbleMenu.IsOpen && copyItem.IsEnabled, "Right-clicking selected reasoning text must open ChatBubbleContextMenu with Copy enabled");
            await TopLevel.GetTopLevel(window)!.Clipboard!.ClearAsync();
            ClickMenuItem(copyItem);
            var copiedReasoning = await ReadClipboardAsync();
            Check(copiedReasoning == expectedReasoning,
                $"Right-click Copy in ReasoningTextBlock copied '{copiedReasoning}', expected '{expectedReasoning}'");

            var toolArgsBlock = assistantBubble.GetVisualDescendants().OfType<SelectableTextBlock>().Single(s => s.Name == "ToolDetailArguments");
            var tStart = toolArgsBlock.TranslatePoint(new Point(4, 6), window)!.Value;
            var tEnd = toolArgsBlock.TranslatePoint(new Point(110, 6), window)!.Value;
            window.MouseDown(tStart, MouseButton.Left);
            window.MouseMove(tEnd, RawInputModifiers.LeftMouseButton);
            window.MouseUp(tEnd, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var expectedToolArgs = toolArgsBlock.SelectedText;
            Check(!string.IsNullOrEmpty(expectedToolArgs), "ToolDetailArguments must support cursor drag selection");
            var tRight = toolArgsBlock.TranslatePoint(new Point(30, 6), window)!.Value;
            window.MouseDown(tRight, MouseButton.Right);
            window.MouseUp(tRight, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Check(bubbleMenu.IsOpen && copyItem.IsEnabled, "Right-clicking selected tool arguments must open ChatBubbleContextMenu with Copy enabled");
            await TopLevel.GetTopLevel(window)!.Clipboard!.ClearAsync();
            ClickMenuItem(copyItem);
            var copiedToolArgs = await ReadClipboardAsync();
            Check(copiedToolArgs == expectedToolArgs,
                $"Right-click Copy in ToolDetailArguments copied '{copiedToolArgs}', expected '{expectedToolArgs}'");

            Console.WriteLine("[PASS] main conversation bubble free text selection, cross-segment/code/reasoning/tool right-click copy, Select All, and link menu coexistence");
        }
        finally
        {
            window.Close();
            App.SetColorScheme(previousScheme);
            Application.Current.RequestedThemeVariant = previousTheme;
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class PreviewEndpoint : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (request.RequestUri!.AbsolutePath == "/moved")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://127.0.0.1/") } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                "<html><head><title>Other</title><meta property='og:title' content='官方 &amp; 文档'><meta name='description' content='说明'></head></html>",
                Encoding.UTF8, "text/html") });
        }
    }

    private static async Task WebPreviewAsync()
    {
        using var endpoint = new PreviewEndpoint();
        using var client = new HttpClient(endpoint, disposeHandler: false);
        using var previews = new MarkdownWebPreview(client);
        var uri = new Uri("https://docs.example.org/article");
        var page = await previews.ReadAsync(uri, default);
        Check(page is { Title: "官方 & 文档", Description: "说明" } && ReferenceEquals(page, await previews.ReadAsync(uri, default)) &&
            endpoint.Requests == 1, "Web preview did not read and reuse page metadata");
        Check(await previews.ReadAsync(new Uri(uri, "/moved"), default) == null && endpoint.Requests == 2,
            "Link preview followed a redirect to a local address");
    }
}
