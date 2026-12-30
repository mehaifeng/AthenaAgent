using System;
using System.ComponentModel;
using Athena.UI.Models;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Athena.UI.Controls;

/// <summary>
/// 单次工具调用的过程行：状态标识 + 摘要，点击展开参数与结果。
/// DataContext 为 <see cref="ToolCallEntry"/>。
/// 折叠态与正文同字号、无卡片外观，让工具调用穿插在正文里而不撑高气泡；
/// 实时耗时与右侧只读终端监视器按钮按需动态挂载，确保 95%+ 收起/历史工具行保持最小视觉树开销。
/// </summary>
public partial class ToolCallRowView : UserControl
{
    private ToolCallEntry? _subscribedEntry;
    private TextBlock? _elapsedTextBlock;
    private Button? _pinToMonitorButton;

    public ToolCallRowView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachEntry(DataContext as ToolCallEntry);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachEntry();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (VisualRoot != null)
        {
            AttachEntry(DataContext as ToolCallEntry);
        }
        else
        {
            DetachEntry();
        }
    }

    private void AttachEntry(ToolCallEntry? entry)
    {
        if (ReferenceEquals(_subscribedEntry, entry))
        {
            SyncLiveRowDecorations(entry);
            return;
        }

        DetachEntry();
        _subscribedEntry = entry;
        if (entry != null)
        {
            entry.PropertyChanged += OnEntryPropertyChanged;
        }

        SyncLiveRowDecorations(entry);
    }

    private void DetachEntry()
    {
        if (_subscribedEntry != null)
        {
            _subscribedEntry.PropertyChanged -= OnEntryPropertyChanged;
            _subscribedEntry = null;
        }
    }

    private void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ToolCallEntry entry) return;
        if (e.PropertyName is nameof(ToolCallEntry.ElapsedText)
            or nameof(ToolCallEntry.ShowElapsed)
            or nameof(ToolCallEntry.CanPinToMonitor)
            or nameof(ToolCallEntry.LiveRunId)
            or null
            or "")
        {
            SyncLiveRowDecorations(entry);
        }
    }

    private void SyncLiveRowDecorations(ToolCallEntry? entry)
    {
        SyncElapsedText(entry);
        SyncPinButton(entry);
    }

    private void SyncElapsedText(ToolCallEntry? entry)
    {
        if (ButtonContentGrid == null) return;

        if (entry is { ShowElapsed: true })
        {
            if (_elapsedTextBlock == null)
            {
                _elapsedTextBlock = new TextBlock
                {
                    Name = "ToolElapsedText",
                    Margin = new Thickness(8, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (Application.Current?.TryFindResource("MonospaceFontFamily", out var monoObj) == true
                    && monoObj is FontFamily mono)
                {
                    _elapsedTextBlock.FontFamily = mono;
                }
                _elapsedTextBlock[!TextBlock.FontSizeProperty] = new DynamicResourceExtension("App.FontSize.Caption");
                _elapsedTextBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("App.TextMuted");
                Grid.SetColumn(_elapsedTextBlock, 3);
                ButtonContentGrid.Children.Add(_elapsedTextBlock);
            }

            _elapsedTextBlock.Text = entry.ElapsedText;
        }
        else if (_elapsedTextBlock != null)
        {
            ButtonContentGrid.Children.Remove(_elapsedTextBlock);
            _elapsedTextBlock = null;
        }
    }

    private void SyncPinButton(ToolCallEntry? entry)
    {
        if (HeaderRowGrid == null) return;

        if (entry is { CanPinToMonitor: true })
        {
            if (_pinToMonitorButton == null)
            {
                var tip = TryLocalize("Tool.PinToMonitor", "在右侧查看实时输出");
                var icon = new PathIcon
                {
                    Width = 11,
                    Height = 11
                };
                if (Application.Current?.TryFindResource("AthenaIconDetails", out var geoObj) == true
                    && geoObj is Geometry geo)
                {
                    icon.Data = geo;
                }
                icon[!PathIcon.ForegroundProperty] = new DynamicResourceExtension("App.IconMutedForeground");

                var btn = new Button
                {
                    Name = "PinToMonitorButton",
                    Width = 22,
                    Height = 22,
                    MinWidth = 22,
                    MinHeight = 22,
                    Margin = new Thickness(4, 0, 0, 0),
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Content = icon
                };
                ToolTip.SetTip(btn, tip);
                AutomationProperties.SetName(btn, tip);
                Grid.SetColumn(btn, 1);

                _pinToMonitorButton = btn;
                HeaderRowGrid.Children.Add(btn);
            }

            _pinToMonitorButton.Command = entry.PinToMonitorCommand;
        }
        else if (_pinToMonitorButton != null)
        {
            HeaderRowGrid.Children.Remove(_pinToMonitorButton);
            _pinToMonitorButton = null;
        }
    }

    private static string TryLocalize(string key, string fallback)
    {
        if (Application.Current?.TryFindResource(key, out var val) == true && val is string s && !string.IsNullOrWhiteSpace(s))
            return s;
        return fallback;
    }
}
