using System;
using System.ComponentModel;
using Athena.UI.Controls;
using Athena.UI.ViewModels.GameMode;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Athena.UI.Views.GameMode;

/// <summary>
/// 独立城邦游戏顶层视图：按 <see cref="GameModeViewModel.PageUrl"/> 惰性创建与释放 3D WebView，
/// 彻底解绑应用深浅主题（游戏昼夜由城邦独立时钟控制），并在大厅/设置/门廊打开时隐藏 WebView 避免空域遮挡。
/// </summary>
public partial class PolisView : UserControl
{
    private GameModeViewModel? _viewModel;
    private IPolisPage? _page;
    private string? _pageUrl;
    private WindowTitleBarDragHelper? _titleBarDragHelper;

    public PolisView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind(DataContext as GameModeViewModel);
        AttachedToVisualTree += (_, _) =>
        {
            AttachTitleBarDrag();
            UpdatePage();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            DetachTitleBarDrag();
            DisposePage();
        };
    }

    internal void RefreshTitleBarNativeDragSurface() => _titleBarDragHelper?.RefreshNativeDragSurface();

    private void AttachTitleBarDrag()
    {
        if (_titleBarDragHelper != null) return;
        var titleBar = this.FindControl<Border>("PolisTitleBar");
        var dragArea = this.FindControl<Border>("PolisTitleBarDragArea");
        if (titleBar != null)
            _titleBarDragHelper = WindowTitleBarDragHelper.Attach(titleBar, dragArea);
    }

    private void DetachTitleBarDrag()
    {
        _titleBarDragHelper?.Dispose();
        _titleBarDragHelper = null;
    }

    private void Bind(GameModeViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel)) return;
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        DisposePage();
        _viewModel = viewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdatePage();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameModeViewModel.PageUrl)) UpdatePage();
    }

    private void UpdatePage()
    {
        if (_viewModel == null || VisualRoot == null) return;
        var url = _viewModel.PageUrl;
        if (url == _pageUrl && (_page != null || url == null)) return;
        DisposePage();
        if (url == null) return;

        var host = this.FindControl<Border>("PolisPageHost");
        if (host == null) return;
        IPolisPage page;
        try
        {
            page = PolisPageFactory.Create(new Uri(url));
        }
        catch (Exception ex)
        {
            _viewModel.OnPageCreateFailed(ex);
            return;
        }

        _page = page;
        _pageUrl = url;
        page.NavigationCompleted += OnNavigationCompleted;
        page.MessageReceived += OnMessageReceived;
        page.ProcessTerminated += OnProcessTerminated;
        if (page is NativeWebViewPolisPage native) native.AttachFailed += OnAttachFailed;
        host.Child = page.Control;
        _viewModel.AttachPage(page);
    }

    private void DisposePage()
    {
        var page = _page;
        if (page == null) return;
        _page = null;
        _pageUrl = null;
        page.NavigationCompleted -= OnNavigationCompleted;
        page.MessageReceived -= OnMessageReceived;
        page.ProcessTerminated -= OnProcessTerminated;
        if (page is NativeWebViewPolisPage native) native.AttachFailed -= OnAttachFailed;
        var host = this.FindControl<Border>("PolisPageHost");
        if (host != null) host.Child = null;
        _viewModel?.DetachPage(page);
        page.Dispose();
    }

    private void OnNavigationCompleted(object? sender, bool success)
        => OnUiThread(() => { if (ReferenceEquals(sender, _page)) _viewModel?.OnNavigationCompleted(success); });

    private void OnMessageReceived(object? sender, string? body)
        => OnUiThread(() => { if (ReferenceEquals(sender, _page)) _viewModel?.OnPageMessage(body); });

    private void OnProcessTerminated(object? sender, string reason)
        => OnUiThread(() => { if (ReferenceEquals(sender, _page)) _viewModel?.OnPageProcessGone(reason); });

    private void OnAttachFailed(object? sender, Exception error)
        => OnUiThread(() => { if (ReferenceEquals(sender, _page)) _viewModel?.OnPageCreateFailed(error); });

    private static void OnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
