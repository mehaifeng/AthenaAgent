using Athena.UI.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Athena.UI.Controls;
using Athena.UI.Services.Interfaces;
using Athena.UI.ViewModels;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

namespace Athena.UI.Views;

public enum WorkspaceWorkbenchSection
{
    Auto,
    Files,
    Review,
    Editor
}

public partial class WorkspaceWorkbenchView : UserControl
{
    private const double ReviewPaneDefaultWidth = 280;
    private const double ReviewPaneMinWidth = 260;
    private const double EditorPaneDefaultWidth = 280;
    private const double EditorPaneMinWidth = 248;
    private const double FileTreePaneDefaultWidth = 180;
    private const double FileTreePaneMinWidth = 100;
    private const double SplitterWidth = 1;
    internal const double ReviewWideLayoutThreshold = 660;
    internal const double DiffSideBySideWidthThreshold = 780;

    private ColumnDefinition? _reviewColumn;
    private ColumnDefinition? _reviewSplitterColumn;
    private ColumnDefinition? _editorColumn;
    private ColumnDefinition? _editorSplitterColumn;
    private ColumnDefinition? _fileTreeColumn;
    private WorkspaceWorkbenchViewModel? _viewModel;
    private double _preferredReviewWidth = ReviewPaneDefaultWidth;
    private double _preferredEditorWidth = EditorPaneDefaultWidth;
    private double _preferredFileTreeWidth = FileTreePaneDefaultWidth;
    private double _actualReviewWidth;
    private double _actualEditorWidth;
    private double _actualFileTreeWidth;
    private double _lastWorkbenchWidth;
    private double _lastMinimumRequiredWidth;
    private double _internalDragFirstStartWidth;
    private double _internalDragSecondStartWidth;
    private double _internalDragCumulativeDelta;
    private bool _isApplyingLayout;
    private bool _isPaneLayoutQueued;

    public static readonly StyledProperty<bool> IsNativePreviewSuppressedProperty =
        AvaloniaProperty.Register<WorkspaceWorkbenchView, bool>(nameof(IsNativePreviewSuppressed));

    public static readonly StyledProperty<WorkspaceWorkbenchSection> ActiveSectionProperty =
        AvaloniaProperty.Register<WorkspaceWorkbenchView, WorkspaceWorkbenchSection>(
            nameof(ActiveSection),
            WorkspaceWorkbenchSection.Auto);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> ShowReviewSectionProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(ShowReviewSection), o => o.ShowReviewSection);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> ShowEditorSectionProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(ShowEditorSection), o => o.ShowEditorSection);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> ShowFilesSectionProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(ShowFilesSection), o => o.ShowFilesSection);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> ShowReviewSplitterProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(ShowReviewSplitter), o => o.ShowReviewSplitter);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> ShowEditorSplitterProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(ShowEditorSplitter), o => o.ShowEditorSplitter);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> ShowStandaloneEditorChromeProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(ShowStandaloneEditorChrome), o => o.ShowStandaloneEditorChrome);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> IsReviewWideLayoutProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(IsReviewWideLayout), o => o.IsReviewWideLayout);

    public static readonly DirectProperty<WorkspaceWorkbenchView, bool> IsDiffSideBySideProperty =
        AvaloniaProperty.RegisterDirect<WorkspaceWorkbenchView, bool>(nameof(IsDiffSideBySide), o => o.IsDiffSideBySide);

    private bool _showReviewSection;
    private bool _showEditorSection;
    private bool _showFilesSection = true;
    private bool _showReviewSplitter;
    private bool _showEditorSplitter;
    private bool _showStandaloneEditorChrome = true;
    private bool _isReviewWideLayout;
    private bool _isDiffSideBySide;

    public WorkspaceWorkbenchView()
    {
        InitializeComponent();
        OfficePreviewBridge.Failed += OnOfficePreviewFailed;
        var grid = this.FindControl<Grid>("WorkbenchGrid");
        _reviewColumn = grid?.ColumnDefinitions[0];
        _reviewSplitterColumn = grid?.ColumnDefinitions[1];
        _editorColumn = grid?.ColumnDefinitions[2];
        _editorSplitterColumn = grid?.ColumnDefinitions[3];
        _fileTreeColumn = grid?.ColumnDefinitions[4];

        var config = GetConfigService()?.Load();
        if (config != null)
        {
            _preferredReviewWidth = Math.Max(ReviewPaneMinWidth, config.MainLayout.ReviewWidth);
            _preferredEditorWidth = Math.Max(EditorPaneMinWidth, config.MainLayout.EditorWidth);
            _preferredFileTreeWidth = Math.Max(FileTreePaneMinWidth, config.MainLayout.FileTreeWidth);
        }

        DataContextChanged += OnWorkbenchDataContextChanged;
        SizeChanged += OnWorkbenchSizeChanged;
        AttachedToVisualTree += (_, _) =>
        {
            AttachViewModel(DataContext as WorkspaceWorkbenchViewModel);
            UpdateSectionVisibility();
            ApplyPaneLayoutFromPreferences();
            ApplyReviewSubLayout();
        };
        DetachedFromVisualTree += (_, _) => AttachViewModel(null);
        AttachViewModel(DataContext as WorkspaceWorkbenchViewModel);
        UpdateSectionVisibility();
    }

    /// <summary>主窗口打开模态弹窗或切离 Office 标签时抑制 Office NativeWebView，防止原生子窗口穿透。</summary>
    public bool IsNativePreviewSuppressed
    {
        get => GetValue(IsNativePreviewSuppressedProperty);
        set => SetValue(IsNativePreviewSuppressedProperty, value);
    }

    /// <summary>
    /// 当前呈现的单标签分区：主窗体统一标签栏传入 Files / Review / Editor，独立测试默认 Auto。
    /// </summary>
    public WorkspaceWorkbenchSection ActiveSection
    {
        get => GetValue(ActiveSectionProperty);
        set => SetValue(ActiveSectionProperty, value);
    }

    public bool ShowReviewSection
    {
        get => _showReviewSection;
        private set => SetAndRaise(ShowReviewSectionProperty, ref _showReviewSection, value);
    }

    public bool ShowEditorSection
    {
        get => _showEditorSection;
        private set => SetAndRaise(ShowEditorSectionProperty, ref _showEditorSection, value);
    }

    public bool ShowFilesSection
    {
        get => _showFilesSection;
        private set => SetAndRaise(ShowFilesSectionProperty, ref _showFilesSection, value);
    }

    public bool ShowReviewSplitter
    {
        get => _showReviewSplitter;
        private set => SetAndRaise(ShowReviewSplitterProperty, ref _showReviewSplitter, value);
    }

    public bool ShowEditorSplitter
    {
        get => _showEditorSplitter;
        private set => SetAndRaise(ShowEditorSplitterProperty, ref _showEditorSplitter, value);
    }

    public bool ShowStandaloneEditorChrome
    {
        get => _showStandaloneEditorChrome;
        private set => SetAndRaise(ShowStandaloneEditorChromeProperty, ref _showStandaloneEditorChrome, value);
    }

    public bool IsReviewWideLayout
    {
        get => _isReviewWideLayout;
        private set => SetAndRaise(IsReviewWideLayoutProperty, ref _isReviewWideLayout, value);
    }

    public bool IsDiffSideBySide
    {
        get => _isDiffSideBySide;
        private set => SetAndRaise(IsDiffSideBySideProperty, ref _isDiffSideBySide, value);
    }

    public event EventHandler? MinimumRequiredWidthChanged;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActiveSectionProperty)
        {
            UpdateSectionVisibility();
            NotifyMinimumRequiredWidthChanged();
            ApplyPaneLayoutFromPreferences();
            ApplyReviewSubLayout();
        }
    }

    private void OnOfficePreviewFailed(Border border, Exception? error)
    {
        if (border.DataContext is not WorkspaceEditorTabViewModel tab) return;
        if (DataContext is WorkspaceWorkbenchViewModel workbench)
            workbench.MarkOfficePreviewFailed(tab);
    }

    public double MinimumRequiredWidth
    {
        get
        {
            if (ActiveSection != WorkspaceWorkbenchSection.Auto)
                return ReviewPaneMinWidth;

            var width = FileTreePaneMinWidth;
            if (IsEditorVisible) width += SplitterWidth + EditorPaneMinWidth;
            if (IsReviewVisible) width += SplitterWidth + ReviewPaneMinWidth;
            return width;
        }
    }

    private bool IsReviewVisible => _viewModel?.IsReviewVisible == true;
    private bool IsEditorVisible => _viewModel?.IsEditorVisible == true;

    private static IConfigService? GetConfigService() =>
        App.Services?.GetService(typeof(IConfigService)) as IConfigService;

    private void OnWorkbenchDataContextChanged(object? sender, EventArgs e) =>
        AttachViewModel(DataContext as WorkspaceWorkbenchViewModel);

    private void AttachViewModel(WorkspaceWorkbenchViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel)) return;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnWorkbenchPropertyChanged;
            _viewModel.EditorTabSwitching -= OnEditorTabSwitching;
            _viewModel.ReviewDiffTabSwitching -= OnReviewDiffTabSwitching;
        }
        _viewModel = viewModel;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnWorkbenchPropertyChanged;
            _viewModel.EditorTabSwitching += OnEditorTabSwitching;
            _viewModel.ReviewDiffTabSwitching += OnReviewDiffTabSwitching;
        }
        UpdateSectionVisibility();
        NotifyMinimumRequiredWidthChanged();
        ApplyPaneLayoutFromPreferences();
        ApplyReviewSubLayout();
    }

    private void OnEditorTabSwitching(object? sender, WorkspaceEditorTabViewModel? oldTab)
    {
        if (oldTab == null || EditorPaneBorder == null) return;

        var codeEditor = EditorPaneBorder.GetVisualDescendants()
            .OfType<TKCode.Arc.CodeEditor>()
            .FirstOrDefault(e => e.Name == "WorkspaceCodeEditor");
        if (codeEditor != null && ReferenceEquals(codeEditor.DataContext, oldTab))
        {
            // 切走标签前强制刷新大文件（> 16 KB）防抖文本同步，防止非聚焦标签栏点击丢弃最后 200ms 击键。
            _ = codeEditor.Text;
            var (top, left) = CodeEditorScrollHelper.ReadScroll(codeEditor);
            oldTab.EditScrollTop = top;
            oldTab.EditScrollLeft = left;
            oldTab.HasSavedEditScroll = true;
        }

        var diffEditor = EditorPaneBorder.GetVisualDescendants()
            .OfType<TKCode.Arc.DiffEditor>()
            .FirstOrDefault(e => e.Name == "WorkspaceDiffEditor");
        if (diffEditor != null && ReferenceEquals(diffEditor.DataContext, oldTab))
        {
            var (top, left) = CodeEditorScrollHelper.ReadScroll(diffEditor);
            oldTab.DiffScrollTop = top;
            oldTab.DiffScrollLeft = left;
        }

        var previewScroll = EditorPaneBorder.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault(s => s.Name == "WorkspacePreviewScrollViewer");
        if (previewScroll != null && ReferenceEquals(previewScroll.DataContext, oldTab))
            oldTab.PreviewScrollTop = previewScroll.Offset.Y;
    }

    private void OnReviewDiffTabSwitching(object? sender, WorkspaceEditorTabViewModel? oldTab)
    {
        if (oldTab == null || ReviewInlineDiffHost == null) return;
        var reviewDiff = ReviewInlineDiffHost.GetVisualDescendants()
            .OfType<TKCode.Arc.DiffEditor>()
            .FirstOrDefault(e => e.Name == "ReviewInlineDiffEditor");
        if (reviewDiff != null && ReferenceEquals(reviewDiff.DataContext, oldTab))
        {
            var (top, left) = CodeEditorScrollHelper.ReadScroll(reviewDiff);
            oldTab.DiffScrollTop = top;
            oldTab.DiffScrollLeft = left;
        }
    }

    private void RestoreEditorTabScroll(WorkspaceEditorTabViewModel? tab)
    {
        if (tab == null || EditorPaneBorder == null) return;
        bool IsCurrent() => ReferenceEquals(_viewModel?.SelectedEditorTab, tab);

        var codeEditor = EditorPaneBorder.GetVisualDescendants()
            .OfType<TKCode.Arc.CodeEditor>()
            .FirstOrDefault(e => e.Name == "WorkspaceCodeEditor");
        if (codeEditor != null)
        {
            CodeEditorScrollHelper.ApplyScroll(
                codeEditor,
                tab.EditScrollTop,
                tab.EditScrollLeft,
                resetCaretAndFind: !tab.HasSavedEditScroll,
                isStillCurrent: IsCurrent);
        }

        var diffEditor = EditorPaneBorder.GetVisualDescendants()
            .OfType<TKCode.Arc.DiffEditor>()
            .FirstOrDefault(e => e.Name == "WorkspaceDiffEditor");
        if (diffEditor != null)
        {
            CodeEditorScrollHelper.ApplyScroll(
                diffEditor,
                tab.DiffScrollTop,
                tab.DiffScrollLeft,
                isStillCurrent: IsCurrent);
        }

        var previewScroll = EditorPaneBorder.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault(s => s.Name == "WorkspacePreviewScrollViewer");
        if (previewScroll != null)
            CodeEditorScrollHelper.ApplyScroll(previewScroll, tab.PreviewScrollTop, isStillCurrent: IsCurrent);
    }

    private void RestoreReviewDiffScroll(WorkspaceEditorTabViewModel? tab)
    {
        if (tab == null || ReviewInlineDiffHost == null) return;
        var reviewDiff = ReviewInlineDiffHost.GetVisualDescendants()
            .OfType<TKCode.Arc.DiffEditor>()
            .FirstOrDefault(e => e.Name == "ReviewInlineDiffEditor");
        if (reviewDiff != null)
        {
            CodeEditorScrollHelper.ApplyScroll(
                reviewDiff,
                tab.DiffScrollTop,
                tab.DiffScrollLeft,
                isStillCurrent: () => ReferenceEquals(_viewModel?.ReviewDiffTab, tab));
        }
    }

    private void OnWorkbenchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceWorkbenchViewModel.SelectedEditorTab))
        {
            RestoreEditorTabScroll(_viewModel?.SelectedEditorTab);
            return;
        }

        if (e.PropertyName is nameof(WorkspaceWorkbenchViewModel.ReviewDiffTab)
            or nameof(WorkspaceWorkbenchViewModel.HasReviewDiffTab))
        {
            ApplyReviewSubLayout();
            if (e.PropertyName == nameof(WorkspaceWorkbenchViewModel.ReviewDiffTab))
                RestoreReviewDiffScroll(_viewModel?.ReviewDiffTab);
            return;
        }

        if (e.PropertyName is not (
            nameof(WorkspaceWorkbenchViewModel.IsReviewVisible)
            or nameof(WorkspaceWorkbenchViewModel.IsEditorVisible)
            or nameof(WorkspaceWorkbenchViewModel.HasWorkspace)))
        {
            return;
        }

        UpdateSectionVisibility();
        NotifyMinimumRequiredWidthChanged();
        QueuePaneLayoutFromPreferences();
        ApplyReviewSubLayout();
    }

    private void UpdateSectionVisibility()
    {
        var isSingleSection = ActiveSection != WorkspaceWorkbenchSection.Auto;
        ShowStandaloneEditorChrome = !isSingleSection;

        if (isSingleSection)
        {
            ShowReviewSection = ActiveSection == WorkspaceWorkbenchSection.Review;
            ShowEditorSection = ActiveSection == WorkspaceWorkbenchSection.Editor;
            ShowFilesSection = ActiveSection == WorkspaceWorkbenchSection.Files;
            ShowReviewSplitter = false;
            ShowEditorSplitter = false;
        }
        else
        {
            ShowReviewSection = IsReviewVisible;
            ShowEditorSection = IsEditorVisible;
            ShowFilesSection = true;
            ShowReviewSplitter = ShowReviewSection && (ShowEditorSection || ShowFilesSection);
            ShowEditorSplitter = ShowEditorSection && ShowFilesSection;
        }
    }

    private void ApplyReviewSubLayout()
    {
        if (ReviewRootGrid == null || ReviewListColumn == null || ReviewWideDivider == null || ReviewInlineDiffHost == null)
            return;

        var isUnifiedReview = ActiveSection == WorkspaceWorkbenchSection.Review;
        if (!isUnifiedReview)
        {
            IsReviewWideLayout = false;
            ReviewRootGrid.ColumnDefinitions[0].Width = GridLength.Star;
            ReviewRootGrid.ColumnDefinitions[1].Width = new GridLength(0);
            ReviewRootGrid.ColumnDefinitions[2].Width = new GridLength(0);
            ReviewListColumn.IsVisible = true;
            ReviewWideDivider.IsVisible = false;
            ReviewInlineDiffHost.IsVisible = false;
            return;
        }

        var wide = Bounds.Width >= ReviewWideLayoutThreshold;
        IsReviewWideLayout = wide;
        UpdateDiffLayoutMode();
        var hasInlineDiff = _viewModel?.HasReviewDiffTab == true;

        if (wide)
        {
            // 宽栏/放大态：左侧 268px 变更列表+提交框，右侧实时 Diff 对比
            ReviewRootGrid.ColumnDefinitions[0].Width = new GridLength(268);
            ReviewRootGrid.ColumnDefinitions[1].Width = new GridLength(1);
            ReviewRootGrid.ColumnDefinitions[2].Width = GridLength.Star;
            ReviewListColumn.IsVisible = true;
            ReviewWideDivider.IsVisible = true;
            ReviewInlineDiffHost.IsVisible = true;
        }
        else if (hasInlineDiff)
        {
            // 窄栏选中变更文件：切入全宽内嵌 Diff 查看（头部提供「← 返回变更列表」与「新标签打开」）
            ReviewRootGrid.ColumnDefinitions[0].Width = new GridLength(0);
            ReviewRootGrid.ColumnDefinitions[1].Width = new GridLength(0);
            ReviewRootGrid.ColumnDefinitions[2].Width = GridLength.Star;
            ReviewListColumn.IsVisible = false;
            ReviewWideDivider.IsVisible = false;
            ReviewInlineDiffHost.IsVisible = true;
        }
        else
        {
            // 窄栏默认：全宽变更列表 + 提交框
            ReviewRootGrid.ColumnDefinitions[0].Width = GridLength.Star;
            ReviewRootGrid.ColumnDefinitions[1].Width = new GridLength(0);
            ReviewRootGrid.ColumnDefinitions[2].Width = new GridLength(0);
            ReviewListColumn.IsVisible = true;
            ReviewWideDivider.IsVisible = false;
            ReviewInlineDiffHost.IsVisible = false;
        }
    }

    private void UpdateDiffLayoutMode()
    {
        var editorWidth = ActiveSection == WorkspaceWorkbenchSection.Editor
            ? Bounds.Width
            : (_editorColumn?.ActualWidth > 0 ? _editorColumn.ActualWidth : Bounds.Width);
        IsDiffSideBySide = editorWidth >= DiffSideBySideWidthThreshold;
    }

    private void QueuePaneLayoutFromPreferences()
    {
        if (_isPaneLayoutQueued) return;
        _isPaneLayoutQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _isPaneLayoutQueued = false;
                ApplyPaneLayoutFromPreferences();
            },
            DispatcherPriority.Loaded);
    }

    private void OnWorkbenchSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyReviewSubLayout();
        UpdateDiffLayoutMode();
        if (ActiveSection != WorkspaceWorkbenchSection.Auto)
            return;
        if (_isApplyingLayout || e.NewSize.Width <= 0) return;
        if (_lastWorkbenchWidth <= 0)
        {
            ApplyPaneLayoutFromPreferences();
            return;
        }

        var delta = e.NewSize.Width - _lastWorkbenchWidth;
        if (Math.Abs(delta) < 0.01) return;
        ResizeForOuterDelta(delta);
        ApplyColumns();
        _lastWorkbenchWidth = e.NewSize.Width;
    }

    private void ApplyPaneLayoutFromPreferences()
    {
        if (_reviewColumn == null
            || _reviewSplitterColumn == null
            || _editorColumn == null
            || _editorSplitterColumn == null
            || _fileTreeColumn == null)
        {
            return;
        }

        if (ActiveSection != WorkspaceWorkbenchSection.Auto)
        {
            _isApplyingLayout = true;
            try
            {
                SetSingleActiveColumn(ActiveSection);
            }
            finally
            {
                _isApplyingLayout = false;
            }
            return;
        }

        if (_viewModel?.HasWorkspace == false)
        {
            ApplyColumns();
            _lastWorkbenchWidth = Bounds.Width;
            return;
        }

        var paneSpace = Math.Max(
            GetMinimumPaneSpace(),
            Math.Max(0, Bounds.Width - GetVisibleSplitterWidth()));

        _actualReviewWidth = IsReviewVisible ? _preferredReviewWidth : 0;
        _actualEditorWidth = IsEditorVisible ? _preferredEditorWidth : 0;
        _actualFileTreeWidth = _preferredFileTreeWidth;

        var requested = GetActualPaneWidth();
        if (requested > paneSpace)
            ShrinkOuterToInner(requested - paneSpace);
        else if (requested < paneSpace)
            GrowInnerToOuter(paneSpace - requested);

        ApplyColumns();
        _lastWorkbenchWidth = GetActualPaneWidth() + GetVisibleSplitterWidth();
    }

    private void SetSingleActiveColumn(WorkspaceWorkbenchSection section)
    {
        SetColumn(_reviewColumn!, 0, 0);
        SetColumn(_reviewSplitterColumn!, 0, 0);
        SetColumn(_editorColumn!, 0, 0);
        SetColumn(_editorSplitterColumn!, 0, 0);
        SetColumn(_fileTreeColumn!, 0, 0);

        switch (section)
        {
            case WorkspaceWorkbenchSection.Review:
                _reviewColumn!.MinWidth = 0;
                _reviewColumn.Width = GridLength.Star;
                break;
            case WorkspaceWorkbenchSection.Editor:
                _editorColumn!.MinWidth = 0;
                _editorColumn.Width = GridLength.Star;
                break;
            case WorkspaceWorkbenchSection.Files:
                _fileTreeColumn!.MinWidth = 0;
                _fileTreeColumn.Width = GridLength.Star;
                break;
        }
    }

    private void ResizeForOuterDelta(double delta)
    {
        if (delta < 0)
            ShrinkOuterToInner(-delta);
        else
            GrowInnerToOuter(delta);
    }

    private void ShrinkOuterToInner(double amount)
    {
        if (IsReviewVisible)
            amount = Reduce(ref _actualReviewWidth, ReviewPaneMinWidth, amount);
        if (amount > 0 && IsEditorVisible)
            amount = Reduce(ref _actualEditorWidth, EditorPaneMinWidth, amount);
        if (amount > 0)
            Reduce(ref _actualFileTreeWidth, FileTreePaneMinWidth, amount);
    }

    private void GrowInnerToOuter(double amount)
    {
        amount = Restore(ref _actualFileTreeWidth, _preferredFileTreeWidth, amount);
        if (amount > 0 && IsEditorVisible)
            amount = Restore(ref _actualEditorWidth, _preferredEditorWidth, amount);
        if (amount > 0 && IsReviewVisible)
            amount = Restore(ref _actualReviewWidth, _preferredReviewWidth, amount);

        if (amount <= 0) return;
        if (IsReviewVisible)
            _actualReviewWidth += amount;
        else if (IsEditorVisible)
            _actualEditorWidth += amount;
        else
            _actualFileTreeWidth += amount;
    }

    private void ApplyColumns()
    {
        if (_reviewColumn == null
            || _reviewSplitterColumn == null
            || _editorColumn == null
            || _editorSplitterColumn == null
            || _fileTreeColumn == null)
        {
            return;
        }

        _isApplyingLayout = true;
        try
        {
            if (_viewModel?.HasWorkspace == false)
            {
                SetColumn(_reviewColumn, IsReviewVisible ? _actualReviewWidth : 0, IsReviewVisible ? ReviewPaneMinWidth : 0);
                SetColumn(_reviewSplitterColumn, IsReviewVisible ? SplitterWidth : 0, IsReviewVisible ? SplitterWidth : 0);
                SetColumn(_fileTreeColumn, 0, 0);
                SetColumn(_editorSplitterColumn, 0, 0);
                if (IsEditorVisible)
                {
                    _editorColumn.MinWidth = EditorPaneMinWidth;
                    _editorColumn.Width = GridLength.Star;
                }
                else
                {
                    SetColumn(_editorColumn, 0, 0);
                }
                return;
            }

            SetColumn(_reviewColumn, IsReviewVisible ? _actualReviewWidth : 0, IsReviewVisible ? ReviewPaneMinWidth : 0);
            SetColumn(_reviewSplitterColumn, IsReviewVisible ? SplitterWidth : 0, IsReviewVisible ? SplitterWidth : 0);

            if (IsEditorVisible)
            {
                SetColumn(_editorColumn, _actualEditorWidth, EditorPaneMinWidth);
                SetColumn(_editorSplitterColumn, SplitterWidth, SplitterWidth);
                SetColumn(_fileTreeColumn, _actualFileTreeWidth, FileTreePaneMinWidth);
            }
            else
            {
                SetColumn(_editorColumn, 0, 0);
                SetColumn(_editorSplitterColumn, 0, 0);
                SetColumn(_fileTreeColumn, _actualFileTreeWidth, FileTreePaneMinWidth);
            }
        }
        finally
        {
            _isApplyingLayout = false;
        }
    }

    private static void SetColumn(ColumnDefinition column, double width, double minWidth)
    {
        column.MinWidth = minWidth;
        column.Width = new GridLength(Math.Max(minWidth, width));
    }

    private static double Reduce(ref double width, double minWidth, double amount)
    {
        var reduction = Math.Min(Math.Max(0, width - minWidth), amount);
        width -= reduction;
        return amount - reduction;
    }

    private static double Restore(ref double width, double preferredWidth, double amount)
    {
        var increase = Math.Min(Math.Max(0, preferredWidth - width), amount);
        width += increase;
        return amount - increase;
    }

    private double GetActualPaneWidth() =>
        _actualFileTreeWidth
        + (IsEditorVisible ? _actualEditorWidth : 0)
        + (IsReviewVisible ? _actualReviewWidth : 0);

    private double GetMinimumPaneSpace() =>
        FileTreePaneMinWidth
        + (IsEditorVisible ? EditorPaneMinWidth : 0)
        + (IsReviewVisible ? ReviewPaneMinWidth : 0);

    private double GetVisibleSplitterWidth() =>
        (IsEditorVisible ? SplitterWidth : 0)
        + (IsReviewVisible ? SplitterWidth : 0);

    private void SyncActualWidthsFromColumns()
    {
        if (_reviewColumn == null || _editorColumn == null || _fileTreeColumn == null) return;
        _actualReviewWidth = IsReviewVisible ? _reviewColumn.ActualWidth : 0;
        if (IsEditorVisible)
        {
            _actualEditorWidth = _editorColumn.ActualWidth;
            _actualFileTreeWidth = _fileTreeColumn.ActualWidth;
        }
        else
        {
            _actualEditorWidth = 0;
            _actualFileTreeWidth = _fileTreeColumn.ActualWidth;
        }
    }

    private void NotifyMinimumRequiredWidthChanged()
    {
        var minimum = MinimumRequiredWidth;
        if (Math.Abs(minimum - _lastMinimumRequiredWidth) < 0.01) return;
        _lastMinimumRequiredWidth = minimum;
        MinimumRequiredWidthChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is WorkspaceWorkbenchViewModel viewModel
            && viewModel.SelectedFile is { IsDirectory: false, IsRenaming: false } file)
        {
            viewModel.OpenFileCommand.Execute(file);
        }
    }

    private void OnGitChangeTapped(object? sender, TappedEventArgs e)
    {
        if (ActiveSection != WorkspaceWorkbenchSection.Review
            || DataContext is not WorkspaceWorkbenchViewModel viewModel
            || e.Source is not StyledElement source)
        {
            return;
        }

        // 单击变更文件行在差异审查标签页内直接呈现 Diff（忽略行内 Stage/Unstage/Restore 按钮）。
        for (var element = source; element != null; element = element.Parent as StyledElement)
        {
            if (element is Button) return;
            if (element is ListBoxItem { DataContext: GitChangeFileViewModel change })
            {
                viewModel.SelectReviewGitChangeCommand.Execute(change);
                return;
            }
        }
    }

    private void OnGitChangeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not WorkspaceWorkbenchViewModel viewModel
            || e.Source is not StyledElement source)
        {
            return;
        }

        // 双击变更文件行：弹出为顶部统一标签栏中的独立文件 Diff 标签页。
        for (var element = source; element != null; element = element.Parent as StyledElement)
        {
            if (element is Button) return;
            if (element is ListBoxItem { DataContext: GitChangeFileViewModel change })
            {
                viewModel.OpenGitChangeCommand.Execute(change);
                return;
            }
        }
    }

    private void OnCodeEditorTextChanged(object? sender, EventArgs e)
    {
        // 大文件（> 16 KB）下 CodeEditor 会对 TextProperty 同步做 200ms 防抖以保障输入帧率；
        // 借助 CanUndo 区分真实用户输入与外部加载，第一时间亮起未保存标记与保存/取消按钮。
        if (sender is TKCode.Arc.CodeEditor { CanUndo: true, DataContext: WorkspaceEditorTabViewModel tab })
            tab.MarkEdited();
    }

    private void OnCodeEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        // 失焦（如点击保存或切换标签）时立即刷新大文件防抖缓冲，避免丢弃最后 200ms 内的击键。
        if (sender is TKCode.Arc.CodeEditor editor)
            _ = editor.Text;
    }

    private void OnCommitMessageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter
            || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0)
        {
            return;
        }

        if (DataContext is not WorkspaceWorkbenchViewModel viewModel) return;
        e.Handled = true;
        if (viewModel.CommitCommand.CanExecute(null))
            viewModel.CommitCommand.Execute(null);
    }

    private void OnRenameTextBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty && sender is TextBox { IsVisible: true } textBox)
            QueueRenameTextBoxFocus(textBox, selectAll: true);
    }

    private void OnRenameTextBoxKeyDown(object? sender, KeyEventArgs e)
        => AsyncEventGuard.Run(() => OnRenameTextBoxKeyDownAsync(sender, e), nameof(OnRenameTextBoxKeyDown));

    private async Task OnRenameTextBoxKeyDownAsync(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox
            || textBox.DataContext is not WorkspaceFileNodeViewModel node
            || DataContext is not WorkspaceWorkbenchViewModel viewModel)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            viewModel.CancelRenameFileCommand.Execute(node);
            return;
        }

        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await viewModel.CommitRenameFileCommand.ExecuteAsync(node);
        if (node.IsRenaming) QueueRenameTextBoxFocus(textBox, selectAll: false);
    }

    private void OnRenameTextBoxLostFocus(object? sender, RoutedEventArgs e)
        => AsyncEventGuard.Run(() => OnRenameTextBoxLostFocusAsync(sender, e), nameof(OnRenameTextBoxLostFocus));

    private async Task OnRenameTextBoxLostFocusAsync(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox textBox
            || textBox.DataContext is not WorkspaceFileNodeViewModel { IsRenaming: true } node
            || DataContext is not WorkspaceWorkbenchViewModel viewModel)
        {
            return;
        }

        await viewModel.CommitRenameFileCommand.ExecuteAsync(node);
        if (node.IsRenaming) QueueRenameTextBoxFocus(textBox, selectAll: false);
    }

    private static void QueueRenameTextBoxFocus(TextBox textBox, bool selectAll)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!textBox.IsVisible
                    || textBox.DataContext is not WorkspaceFileNodeViewModel { IsRenaming: true })
                {
                    return;
                }

                textBox.Focus();
                if (selectAll) textBox.SelectAll();
            },
            DispatcherPriority.Background);
    }

    private void OnReviewSplitterDragStarted(object? sender, VectorEventArgs e)
    {
        SyncActualWidthsFromColumns();
        _internalDragFirstStartWidth = _actualReviewWidth;
        _internalDragSecondStartWidth = IsEditorVisible
            ? _actualEditorWidth
            : _actualFileTreeWidth;
        _internalDragCumulativeDelta = 0;
    }

    private void OnReviewSplitterDragDelta(object? sender, VectorEventArgs e)
    {
        _internalDragCumulativeDelta += e.Vector.X;
        var pairWidth = _internalDragFirstStartWidth + _internalDragSecondStartWidth;
        var secondMinWidth = IsEditorVisible ? EditorPaneMinWidth : FileTreePaneMinWidth;
        var (reviewWidth, secondWidth) = ClampAdjacentPaneWidths(
            _internalDragFirstStartWidth + _internalDragCumulativeDelta,
            pairWidth,
            ReviewPaneMinWidth,
            secondMinWidth);

        _actualReviewWidth = reviewWidth;
        if (IsEditorVisible)
            _actualEditorWidth = secondWidth;
        else
            _actualFileTreeWidth = secondWidth;
        ApplyColumns();
        e.Handled = true;
    }

    private void OnReviewSplitterDragCompleted(object? sender, VectorEventArgs e)
        => AsyncEventGuard.Run(() => OnReviewSplitterDragCompletedAsync(sender, e), nameof(OnReviewSplitterDragCompleted));

    private async Task OnReviewSplitterDragCompletedAsync(object? sender, VectorEventArgs e)
    {
        SyncActualWidthsFromColumns();
        _preferredReviewWidth = Math.Max(ReviewPaneMinWidth, _actualReviewWidth);
        if (IsEditorVisible)
            _preferredEditorWidth = Math.Max(EditorPaneMinWidth, _actualEditorWidth);
        else
            _preferredFileTreeWidth = Math.Max(FileTreePaneMinWidth, _actualFileTreeWidth);
        await SavePreferredWidthsAsync();
    }

    private void OnEditorSplitterDragStarted(object? sender, VectorEventArgs e)
    {
        SyncActualWidthsFromColumns();
        _internalDragFirstStartWidth = _actualEditorWidth;
        _internalDragSecondStartWidth = _actualFileTreeWidth;
        _internalDragCumulativeDelta = 0;
    }

    private void OnEditorSplitterDragDelta(object? sender, VectorEventArgs e)
    {
        _internalDragCumulativeDelta += e.Vector.X;
        var pairWidth = _internalDragFirstStartWidth + _internalDragSecondStartWidth;
        var (editorWidth, fileTreeWidth) = ClampAdjacentPaneWidths(
            _internalDragFirstStartWidth + _internalDragCumulativeDelta,
            pairWidth,
            EditorPaneMinWidth,
            FileTreePaneMinWidth);

        _actualEditorWidth = editorWidth;
        _actualFileTreeWidth = fileTreeWidth;
        ApplyColumns();
        e.Handled = true;
    }

    internal static (double FirstWidth, double SecondWidth) ClampAdjacentPaneWidths(
        double desiredFirstWidth,
        double pairWidth,
        double firstMinWidth,
        double secondMinWidth)
    {
        var constrainedPairWidth = Math.Max(pairWidth, firstMinWidth + secondMinWidth);
        var firstWidth = Math.Clamp(
            desiredFirstWidth,
            firstMinWidth,
            constrainedPairWidth - secondMinWidth);
        return (firstWidth, constrainedPairWidth - firstWidth);
    }

    private void OnEditorSplitterDragCompleted(object? sender, VectorEventArgs e)
        => AsyncEventGuard.Run(() => OnEditorSplitterDragCompletedAsync(sender, e), nameof(OnEditorSplitterDragCompleted));

    private async Task OnEditorSplitterDragCompletedAsync(object? sender, VectorEventArgs e)
    {
        SyncActualWidthsFromColumns();
        _preferredEditorWidth = Math.Max(EditorPaneMinWidth, _actualEditorWidth);
        _preferredFileTreeWidth = Math.Max(FileTreePaneMinWidth, _actualFileTreeWidth);
        await SavePreferredWidthsAsync();
    }

    private async Task SavePreferredWidthsAsync()
    {
        var configService = GetConfigService();
        if (configService == null) return;
        var config = configService.Load();
        config.MainLayout.ReviewWidth = _preferredReviewWidth;
        config.MainLayout.EditorWidth = _preferredEditorWidth;
        config.MainLayout.FileTreeWidth = _preferredFileTreeWidth;
        await configService.SaveAsync(config);
    }
}
