using System.ComponentModel;
using System.IO;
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
    private bool _creating;

    public MapView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += (_, _) => DisposeWebView();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.IsMapOpen == true && _webView == null) _ = EnsureWebViewAsync(_viewModel.MapUrl);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as MapViewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (_viewModel?.IsMapOpen == true) _ = EnsureWebViewAsync(_viewModel.MapUrl);
        else DisposeWebView();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null) return;
        if (e.PropertyName == nameof(MapViewModel.IsMapOpen))
        {
            if (_viewModel.IsMapOpen) _ = EnsureWebViewAsync(_viewModel.MapUrl);
            else DisposeWebView();
        }
        else if (e.PropertyName == nameof(MapViewModel.MapUrl) && _viewModel.IsMapOpen && _webView?.CoreWebView2 != null)
        {
            try { _webView.CoreWebView2.Navigate(_viewModel.MapUrl); } catch { }
        }
    }

    private async Task EnsureWebViewAsync(string url)
    {
        if (_creating || string.IsNullOrWhiteSpace(url)) return;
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
            var webView = new WebView2 { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            _webView = webView;
            MapHost.Children.Add(webView);
            await webView.EnsureCoreWebView2Async(environment);
            if (!ReferenceEquals(_webView, webView) || _viewModel?.IsMapOpen != true)
            {
                DisposeWebView();
                return;
            }
            CoreWebView2Settings settings = webView.CoreWebView2.Settings;
            settings.IsStatusBarEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsZoomControlEnabled = true;
            webView.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess) return;
                // Страница карты могла ещё не подняться (сервер запускается) — покажем подсказку с кнопкой браузера.
                EmbedErrorText.Text = "BlueMap не ответил по адресу " + url + ". Убедитесь, что сервер запущен и мод BlueMap загрузился (первый запуск может занять несколько минут).";
                DisposeWebView();
                EmbedErrorPanel.Visibility = Visibility.Visible;
            };
            webView.CoreWebView2.Navigate(url);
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

    private void DisposeWebView()
    {
        WebView2? webView = _webView;
        _webView = null;
        if (webView == null) return;
        try { MapHost.Children.Remove(webView); } catch { }
        try { webView.Dispose(); } catch { }
    }
}
