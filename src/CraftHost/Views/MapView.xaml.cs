using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CraftHost.ViewModels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CraftHost.Views;

public partial class MapView : UserControl
{
    private MapViewModel? _viewModel;
    private WebView2? _webView;
    private Window? _window;
    private bool _creating;
    private int _navigationRetries;

    public MapView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _window = Window.GetWindow(this);
        if (_window != null)
        {
            _window.Activated += OnWindowActivated;
            _window.Deactivated += OnWindowDeactivated;
            _window.StateChanged += OnWindowStateChanged;
        }
        if (_viewModel?.IsMapOpen == true && IsWindowActive()) _ = EnsureWebViewAsync(CurrentNavigateUrl());
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachWindowEvents();
        _ = SuspendWebViewAsync();
    }

    private void DetachWindowEvents()
    {
        if (_window == null) return;
        _window.Activated -= OnWindowActivated;
        _window.Deactivated -= OnWindowDeactivated;
        _window.StateChanged -= OnWindowStateChanged;
        _window = null;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_viewModel?.IsMapOpen == true && _webView == null) _ = EnsureWebViewAsync(CurrentNavigateUrl());
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        // Окно приложения потеряло фокус — полностью останавливаем WebView2 (сеть, GPU, память).
        _ = SuspendWebViewAsync();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_window == null) return;
        if (_window.WindowState == WindowState.Minimized) _ = SuspendWebViewAsync();
        else if (_window.IsActive && _viewModel?.IsMapOpen == true && _webView == null) _ = EnsureWebViewAsync(CurrentNavigateUrl());
    }

    private bool IsWindowActive()
    {
        Window? window = _window ?? Window.GetWindow(this);
        if (window == null) return true;
        return window.IsActive && window.WindowState != WindowState.Minimized;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as MapViewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (_viewModel?.IsMapOpen == true && IsLoaded && IsWindowActive()) _ = EnsureWebViewAsync(CurrentNavigateUrl());
        else _ = SuspendWebViewAsync();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null) return;
        if (e.PropertyName == nameof(MapViewModel.IsMapOpen))
        {
            if (_viewModel.IsMapOpen)
            {
                if (IsWindowActive()) _ = EnsureWebViewAsync(CurrentNavigateUrl());
            }
            else
            {
                _ = SuspendWebViewAsync();
            }
        }
        else if (e.PropertyName == nameof(MapViewModel.MapUrl) && _viewModel.IsMapOpen && _webView?.CoreWebView2 != null)
        {
            try { _webView.CoreWebView2.Navigate(CurrentNavigateUrl()); } catch { }
        }
    }

    private string CurrentNavigateUrl()
    {
        if (_viewModel == null) return "";
        string baseUrl = _viewModel.LocalUrl;
        string url = _viewModel.MapUrl;
        string resume = _viewModel.ResumeUrl;
        if (!string.IsNullOrWhiteSpace(resume) && resume.StartsWith(baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) url = resume;
        return url;
    }

    private async Task EnsureWebViewAsync(string url)
    {
        if (_creating || string.IsNullOrWhiteSpace(url)) return;
        if (!IsWindowActive()) return;
        if (_webView != null)
        {
            try { if (_webView.CoreWebView2 != null) _webView.CoreWebView2.Navigate(url); } catch { }
            return;
        }
        _creating = true;
        try
        {
            EmbedErrorPanel.Visibility = Visibility.Collapsed;
            string userDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CraftHost", "WebView2");
            Directory.CreateDirectory(userDataFolder);
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            if (_viewModel?.IsMapOpen != true || !IsWindowActive()) return;

            var webView = new WebView2 { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            _webView = webView;
            MapHost.Children.Add(webView);
            await webView.EnsureCoreWebView2Async(environment);
            if (!ReferenceEquals(_webView, webView) || _viewModel?.IsMapOpen != true || !IsWindowActive())
            {
                if (ReferenceEquals(_webView, webView)) DisposeWebView();
                else { try { MapHost.Children.Remove(webView); webView.Dispose(); } catch { } }
                return;
            }
            CoreWebView2Settings settings = webView.CoreWebView2.Settings;
            settings.IsStatusBarEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsZoomControlEnabled = true;
            webView.CoreWebView2.NavigationCompleted += async (_, args) =>
            {
                if (args.IsSuccess)
                {
                    EmbedErrorPanel.Visibility = Visibility.Collapsed;
                    return;
                }
                if (!ReferenceEquals(_webView, webView)) return;
                if (args.HttpStatusCode is >= 200 and < 400) return;

                // Иногда WebView2 сообщает об ошибке при перенаправлении или обрыве фонового запроса,
                // хотя страница BlueMap уже загрузилась. Даём странице мгновение и проверяем содержимое документа.
                await Task.Delay(800);
                if (!ReferenceEquals(_webView, webView)) return;
                if (await HasDocumentContentAsync(webView))
                {
                    EmbedErrorPanel.Visibility = Visibility.Collapsed;
                    return;
                }

                // Пробуем перезагрузить страницу пару раз (сервер мог ещё поднимать веб-сервер BlueMap).
                if (_navigationRetries < 2 && _viewModel?.IsMapOpen == true && ReferenceEquals(_webView, webView))
                {
                    _navigationRetries++;
                    await Task.Delay(1500);
                    if (ReferenceEquals(_webView, webView) && _viewModel?.IsMapOpen == true && IsWindowActive())
                    {
                        try { webView.CoreWebView2.Navigate(url); return; } catch { }
                    }
                }

                if (!ReferenceEquals(_webView, webView)) return;
                EmbedErrorText.Text = "BlueMap не ответил по адресу " + url + " (" + args.WebErrorStatus + ", HTTP " + args.HttpStatusCode + "). Убедитесь, что сервер запущен и мод BlueMap загрузился (первый запуск может занять несколько минут).";
                DisposeWebView();
                EmbedErrorPanel.Visibility = Visibility.Visible;
            };
            _navigationRetries = 0;
            webView.CoreWebView2.Navigate(url);
            _viewModel?.NotifyViewerState(true);
        }
        catch (Exception ex)
        {
            DisposeWebView();
            EmbedErrorText.Text = "Не удалось запустить встроенный браузер WebView2: " + ex.Message + "\nМожно открыть карту в обычном браузере кнопкой ниже.";
            EmbedErrorPanel.Visibility = Visibility.Visible;
        }
        finally
        {
            _creating = false;
        }
    }

    private static async Task<bool> HasDocumentContentAsync(WebView2 webView)
    {
        try
        {
            if (webView.CoreWebView2 == null) return false;
            string result = await webView.CoreWebView2.ExecuteScriptAsync("document.body ? document.body.innerText.trim().length : 0");
            return int.TryParse(result, out int length) && length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Сохраняет позицию карты и полностью уничтожает WebView2 — никаких запросов и нагрузки, пока окно/вкладка неактивны.</summary>
    private async Task SuspendWebViewAsync()
    {
        WebView2? webView = _webView;
        if (webView == null) return;
        if (_viewModel?.IsMapOpen == true && webView.CoreWebView2 != null)
        {
            try
            {
                string raw = await webView.CoreWebView2.ExecuteScriptAsync("window.location.href");
                string? href = JsonSerializer.Deserialize<string>(raw);
                if (!string.IsNullOrWhiteSpace(href) && href.StartsWith(_viewModel.LocalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    _viewModel.ResumeUrl = href;
            }
            catch
            {
                // ignore
            }
        }
        if (ReferenceEquals(_webView, webView)) DisposeWebView();
    }

    private async void ZoomIn_Click(object sender, RoutedEventArgs e) => await DispatchWheelAsync(-240);

    private async void ZoomOut_Click(object sender, RoutedEventArgs e) => await DispatchWheelAsync(240);

    private async Task DispatchWheelAsync(int deltaY)
    {
        WebView2? webView = _webView;
        if (webView?.CoreWebView2 == null) return;
        try
        {
            string script =
                "(function(){const t=document.querySelector('canvas')||document.elementFromPoint(window.innerWidth/2,window.innerHeight/2)||document.body;" +
                "const r=t.getBoundingClientRect?t.getBoundingClientRect():{left:0,top:0,width:window.innerWidth,height:window.innerHeight};" +
                "const x=r.left+r.width/2, y=r.top+r.height/2;" +
                "const o={deltaY:" + deltaY + ",clientX:x,clientY:y,bubbles:true,cancelable:true,view:window};" +
                "t.dispatchEvent(new WheelEvent('wheel',o));})();";
            await webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch
        {
            // ignore
        }
    }

    private void ResetView_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        _viewModel.ResumeUrl = "";
        if (_webView?.CoreWebView2 != null)
        {
            try { _webView.CoreWebView2.Navigate(_viewModel.LocalUrl); } catch { }
        }
    }

    private void ReloadView_Click(object sender, RoutedEventArgs e)
    {
        try { _webView?.CoreWebView2?.Reload(); } catch { }
    }

    private void DisposeWebView()
    {
        WebView2? webView = _webView;
        _webView = null;
        if (webView == null) return;
        try { MapHost.Children.Remove(webView); } catch { }
        try { webView.Dispose(); } catch { }
        _viewModel?.NotifyViewerState(false);
    }
}
