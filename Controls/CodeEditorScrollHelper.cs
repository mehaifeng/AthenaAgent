using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.Editor;

namespace Athena.UI.Controls;

/// <summary>
/// 统一处理复用的 <see cref="CodeEditor"/> / <see cref="DiffEditor"/> 在切换标签页或文件时的滚动位置保存与恢复，
/// 避免不同文件共享同一个编辑器实例时把上一个文件的滚动进度带入新打开的文件。
/// </summary>
internal static class CodeEditorScrollHelper
{
    public static (double Top, double Left) ReadScroll(CodeEditor editor)
    {
        var vScroll = FindScrollBar(editor, Orientation.Vertical);
        var hScroll = FindScrollBar(editor, Orientation.Horizontal);
        return (vScroll?.Value ?? 0, hScroll?.Value ?? 0);
    }

    public static (double Top, double Left) ReadScroll(DiffEditor diffEditor)
    {
        var vScroll = diffEditor.GetVisualDescendants()
            .OfType<ScrollBar>()
            .LastOrDefault(sb => sb.Orientation == Orientation.Vertical);
        var hScroll = diffEditor.GetVisualDescendants()
            .OfType<ScrollBar>()
            .LastOrDefault(sb => sb.Orientation == Orientation.Horizontal);
        return (vScroll?.Value ?? 0, hScroll?.Value ?? 0);
    }

    public static void ApplyScroll(
        CodeEditor editor,
        double top,
        double left,
        bool resetCaretAndFind,
        Func<bool>? isStillCurrent = null)
    {
        if (resetCaretAndFind)
        {
            editor.CloseFind();
            editor.SetPosition(new TextPosition(1, 1));
        }

        ApplyScrollCore(editor, top, left);

        // CodeEditor 的水平/垂直滚动范围在文本切换后的下一次布局渲染中重新计算；
        // 同步先置位避免首帧闪烁，再于 Loaded 优先级补齐一次确保恢复准确。
        Dispatcher.UIThread.Post(() =>
        {
            if (isStillCurrent != null && !isStillCurrent()) return;
            if (resetCaretAndFind)
                editor.SetPosition(new TextPosition(1, 1));
            ApplyScrollCore(editor, top, left);
        }, DispatcherPriority.Loaded);
    }

    public static void ApplyScroll(
        DiffEditor diffEditor,
        double top,
        double left,
        Func<bool>? isStillCurrent = null)
    {
        ApplyDiffScrollCore(diffEditor, top, left);

        Dispatcher.UIThread.Post(() =>
        {
            if (isStillCurrent != null && !isStillCurrent()) return;
            ApplyDiffScrollCore(diffEditor, top, left);
        }, DispatcherPriority.Loaded);
    }

    public static void ApplyScroll(
        ScrollViewer scrollViewer,
        double top,
        Func<bool>? isStillCurrent = null)
    {
        scrollViewer.Offset = new Vector(0, Math.Max(0, top));
        Dispatcher.UIThread.Post(() =>
        {
            if (isStillCurrent != null && !isStillCurrent()) return;
            scrollViewer.Offset = new Vector(0, Math.Max(0, top));
        }, DispatcherPriority.Loaded);
    }

    private static void ApplyScrollCore(CodeEditor editor, double top, double left)
    {
        var vScroll = FindScrollBar(editor, Orientation.Vertical);
        if (vScroll != null)
            vScroll.Value = Math.Clamp(top, vScroll.Minimum, Math.Max(vScroll.Minimum, vScroll.Maximum));

        var hScroll = FindScrollBar(editor, Orientation.Horizontal);
        if (hScroll != null)
            hScroll.Value = Math.Clamp(left, hScroll.Minimum, Math.Max(hScroll.Minimum, hScroll.Maximum));
    }

    private static void ApplyDiffScrollCore(DiffEditor diffEditor, double top, double left)
    {
        foreach (var sb in diffEditor.GetVisualDescendants().OfType<ScrollBar>())
        {
            var target = sb.Orientation == Orientation.Vertical ? top : left;
            sb.Value = Math.Clamp(target, sb.Minimum, Math.Max(sb.Minimum, sb.Maximum));
        }
    }

    private static ScrollBar? FindScrollBar(Visual root, Orientation orientation)
        => root.GetVisualDescendants()
            .OfType<ScrollBar>()
            .FirstOrDefault(sb => sb.Orientation == orientation);
}
