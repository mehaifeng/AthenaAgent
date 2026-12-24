using System;
using System.Linq;
using System.Threading.Tasks;
using Athena.UI.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LiveMarkdown.Avalonia;

namespace Athena.UI.Views;

public partial class MainConversationView
{
    private const string BubbleMenuCopyTag = "Copy";
    private const string BubbleMenuSelectAllTag = "SelectAll";

    private bool _bubbleContextMenuGesturesInitialized;
    private string? _pendingBubbleCopyText;
    private MarkdownRenderer? _pendingBubbleCopyRenderer;
    private SelectableTextBlock? _pendingBubbleCopySelectable;
    private MarkdownRenderer? _pendingBubbleSelectAllRenderer;
    private SelectableTextBlock? _pendingBubbleSelectAllSelectable;

    private void ClearPendingBubbleSelectionMenuState()
    {
        _pendingBubbleCopyText = null;
        _pendingBubbleCopyRenderer = null;
        _pendingBubbleCopySelectable = null;
        _pendingBubbleSelectAllRenderer = null;
        _pendingBubbleSelectAllSelectable = null;
        if (Resources.TryGetValue("ChatBubbleContextMenu", out var resource)
            && resource is Avalonia.Controls.ContextMenu { IsOpen: true } menu)
        {
            menu.Close();
        }
    }

    private void OnBubbleContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled || e.Source is not Visual sourceVisual) return;

        var bubble = FindEnclosingMessageBubble(sourceVisual);
        if (bubble is null) return;

        // Avoid intercepting right-clicks on interactive buttons inside a bubble (e.g. code toolbar, audio playback).
        if (sourceVisual.FindAncestorOfType<Button>(includeSelf: true) is not null) return;

        if (!Resources.TryGetValue("ChatBubbleContextMenu", out var resource)
            || resource is not Avalonia.Controls.ContextMenu menu)
        {
            return;
        }

        EnsureBubbleContextMenuGestures(menu);

        var directSelectable = FindNonMarkdownSelectable(sourceVisual, bubble);
        MarkdownRenderer? selectedRenderer = null;
        MarkdownRenderer? firstNonEmptyRenderer = null;
        foreach (var renderer in bubble.GetVisualDescendants().OfType<MarkdownRenderer>())
        {
            if (selectedRenderer is null && renderer.CanCopy && !string.IsNullOrEmpty(renderer.SelectedText))
            {
                selectedRenderer = renderer;
            }
            if (firstNonEmptyRenderer is null && HasSelectableMarkdownText(renderer))
            {
                firstNonEmptyRenderer = renderer;
            }
        }

        SelectableTextBlock? fallbackSelectedBlock = null;
        SelectableTextBlock? fallbackNonEmptyBlock = null;
        if (directSelectable is null)
        {
            foreach (var block in bubble.GetVisualDescendants().OfType<SelectableTextBlock>())
            {
                if (block is MarkdownTextBlock) continue;
                if (fallbackSelectedBlock is null && !string.IsNullOrEmpty(block.SelectedText))
                {
                    fallbackSelectedBlock = block;
                }
                if (fallbackNonEmptyBlock is null && !string.IsNullOrEmpty(block.Text))
                {
                    fallbackNonEmptyBlock = block;
                }
            }
        }

        _pendingBubbleCopyText = null;
        _pendingBubbleCopyRenderer = null;
        _pendingBubbleCopySelectable = null;
        _pendingBubbleSelectAllRenderer = null;
        _pendingBubbleSelectAllSelectable = null;

        if (directSelectable is { SelectedText.Length: > 0 })
        {
            _pendingBubbleCopyText = directSelectable.SelectedText;
            _pendingBubbleCopySelectable = directSelectable;
        }
        else if (selectedRenderer is not null)
        {
            _pendingBubbleCopyText = selectedRenderer.SelectedText;
            _pendingBubbleCopyRenderer = selectedRenderer;
        }
        else if (fallbackSelectedBlock is not null)
        {
            _pendingBubbleCopyText = fallbackSelectedBlock.SelectedText;
            _pendingBubbleCopySelectable = fallbackSelectedBlock;
        }

        if (directSelectable is { Text.Length: > 0 })
        {
            _pendingBubbleSelectAllSelectable = directSelectable;
        }
        else if ((selectedRenderer ?? firstNonEmptyRenderer) is { } markdownTarget)
        {
            _pendingBubbleSelectAllRenderer = markdownTarget;
        }
        else if (fallbackNonEmptyBlock is not null)
        {
            _pendingBubbleSelectAllSelectable = fallbackNonEmptyBlock;
        }

        var canCopy = !string.IsNullOrEmpty(_pendingBubbleCopyText);
        var canSelectAll = _pendingBubbleSelectAllRenderer is not null
            || _pendingBubbleSelectAllSelectable is not null;
        if (!canCopy && !canSelectAll) return;

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (Equals(item.Tag, BubbleMenuCopyTag)) item.IsEnabled = canCopy;
            else if (Equals(item.Tag, BubbleMenuSelectAllTag)) item.IsEnabled = canSelectAll;
        }

        CloseLinkPreview();
        if (menu.IsOpen) menu.Close();
        menu.Open(sourceVisual as Control ?? bubble);
        e.Handled = true;
    }

    private void EnsureBubbleContextMenuGestures(Avalonia.Controls.ContextMenu menu)
    {
        if (_bubbleContextMenuGesturesInitialized) return;
        _bubbleContextMenuGesturesInitialized = true;
        var primaryModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (Equals(item.Tag, BubbleMenuCopyTag))
                item.InputGesture = new KeyGesture(Key.C, primaryModifier);
            else if (Equals(item.Tag, BubbleMenuSelectAllTag))
                item.InputGesture = new KeyGesture(Key.A, primaryModifier);
        }
    }

    private void OnBubbleCopyMenuItemClick(object? sender, RoutedEventArgs e)
        => AsyncEventGuard.Run(CopyPendingBubbleSelectionAsync, nameof(OnBubbleCopyMenuItemClick));

    private async Task CopyPendingBubbleSelectionAsync()
    {
        var liveText = _pendingBubbleCopySelectable is { SelectedText.Length: > 0 } selectable
            ? selectable.SelectedText
            : _pendingBubbleCopyRenderer is { CanCopy: true, SelectedText.Length: > 0 } renderer
                ? renderer.SelectedText
                : null;
        var textToCopy = !string.IsNullOrEmpty(liveText) ? liveText : _pendingBubbleCopyText;
        if (string.IsNullOrEmpty(textToCopy)) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(textToCopy);
    }

    private void OnBubbleSelectAllMenuItemClick(object? sender, RoutedEventArgs e)
    {
        if (_pendingBubbleSelectAllSelectable is { } selectable)
        {
            selectable.Focus();
            selectable.SelectAll();
            return;
        }

        if (_pendingBubbleSelectAllRenderer is { } renderer)
        {
            renderer.Focus();
            renderer.SelectAll();
        }
    }

    private static Border? FindEnclosingMessageBubble(Visual? visual)
    {
        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is Border border && border.Classes.Contains("message-bubble"))
                return border;
        }
        return null;
    }

    private static SelectableTextBlock? FindNonMarkdownSelectable(Visual? visual, Visual boundary)
    {
        for (var current = visual; current is not null && !ReferenceEquals(current, boundary); current = current.GetVisualParent())
        {
            if (current is MarkdownTextBlock) return null;
            if (current is SelectableTextBlock selectable) return selectable;
        }
        return null;
    }

    private static bool HasSelectableMarkdownText(MarkdownRenderer renderer)
        => renderer.GetVisualDescendants().OfType<MarkdownTextBlock>()
            .Any(block => !string.IsNullOrEmpty(block.ActualText));
}
