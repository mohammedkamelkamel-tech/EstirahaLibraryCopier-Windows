using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using EstirahaLibraryCopier.App.ViewModels;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.WebView;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace EstirahaLibraryCopier.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _alHamoorReady;
    private bool _secondPortalReady;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel(Dispatcher);
        _viewModel.SyncItemSelectionToWebView += OnSyncItemSelectionToWebView;
        DataContext = _viewModel;

        Loaded += MainWindow_Loaded;
        Closed += (_, _) => _viewModel.Dispose();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Initialize BOTH isolated WebView2 browser sessions in parallel (just like Chrome profiles)
        await Task.WhenAll(
            InitializeBrowserTabAsync(AlHamoorWebView, _viewModel.AlHamoorProfile, "alhamoor", isEmby: true),
            InitializeBrowserTabAsync(SecondPortalWebView, _viewModel.SecondPortalProfile, "portal2", isEmby: false));
    }

    private async Task InitializeBrowserTabAsync(
        WebView2 webView,
        EstirahaProfile profile,
        string folderKey,
        bool isEmby)
    {
        try
        {
            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EstirahaLibraryCopier",
                "WebView2",
                folderKey);
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            await webView.EnsureCoreWebView2Async(env);

            var core = webView.CoreWebView2;

            // Inject our selection overlay bridge automatically on every new document!
            var bridgeScript = WebViewSelectionBridgeScript.Build(profile.Id, isEmby);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(bridgeScript);

            core.WebMessageReceived += async (_, args) =>
            {
                await HandleWebMessageAsync(profile, args.TryGetWebMessageAsString());
            };

            core.SourceChanged += (_, _) =>
            {
                var currentUrl = webView.Source?.ToString() ?? profile.BaseUrl;
                _viewModel.UpdateCurrentBrowserLocation(profile, currentUrl, core.DocumentTitle ?? profile.DisplayName);
            };

            core.NavigationCompleted += async (_, _) =>
            {
                await SyncCookiesFromWebViewAsync(webView, profile);
                await InjectOrRescanBridgeAsync(webView, profile, isEmby);
            };

            core.DownloadStarting += async (_, args) =>
            {
                await HandleWebViewDownloadStartingAsync(core, profile, args);
            };

            if (Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var initialUri))
            {
                webView.Source = initialUri;
            }

            if (isEmby) _alHamoorReady = true;
            else _secondPortalReady = true;
        }
        catch (Exception ex)
        {
            _viewModel.StatusMessage = $"تعذّر تهيئة المتصفح المدمج لـ {profile.DisplayName} (تأكد من تثبيت WebView2 Runtime): {ex.Message}";
        }
    }

    private async Task InjectOrRescanBridgeAsync(WebView2 webView, EstirahaProfile profile, bool isEmby)
    {
        try
        {
            if (webView.CoreWebView2 is null) return;
            var script = WebViewSelectionBridgeScript.Build(profile.Id, isEmby);
            await webView.CoreWebView2.ExecuteScriptAsync(script);
            var toggleVal = _viewModel.ShowInPageOverlay ? "true" : "false";
            await webView.CoreWebView2.ExecuteScriptAsync($"window.__elcBridge && window.__elcBridge.toggleOverlay({toggleVal});");
        }
        catch
        {
            // Ignore transient navigation races
        }
    }

    private async Task SyncCookiesFromWebViewAsync(WebView2 webView, EstirahaProfile profile)
    {
        try
        {
            if (webView.CoreWebView2 is null) return;
            var url = webView.Source?.ToString() ?? profile.BaseUrl;
            var cookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(url);
            if (cookies.Count > 0)
            {
                var header = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                _viewModel.UpdateLivePortalCookies(profile, header);
            }
        }
        catch
        {
            // Ignore cookie read errors on blank/error pages
        }
    }

    private async Task HandleWebMessageAsync(EstirahaProfile profile, string rawJson)
    {
        var msg = WebViewSessionParser.ParseBridgeMessage(rawJson);
        if (msg is null) return;

        switch (msg.Action)
        {
            case "embySession":
                if (msg.EmbySession is not null)
                {
                    _viewModel.UpdateLiveEmbySession(
                        profile,
                        msg.EmbySession.UserId,
                        msg.EmbySession.AccessToken,
                        msg.EmbySession.DeviceId);
                }
                break;

            case "pageItems":
                _viewModel.SyncDetectedPageItemsFromWebView(
                    profile,
                    msg.PageUrl,
                    msg.PageTitle,
                    msg.EmbyParentId,
                    msg.Items);
                break;

            case "selectionChanged":
                _viewModel.ApplySelectionFromWebView(profile, msg.Item, msg.Selected);
                break;

            case "contextAction":
                if (msg.ContextCommand == "downloadSeriesNow" && msg.Item is not null)
                {
                    await _viewModel.CopySingleItemFromWebViewAsync(
                        profile,
                        msg.Item,
                        CopyOperationMode.SeriesAndEpisodes);
                }
                else if (msg.ContextCommand == "downloadFolderNow" && msg.Item is not null)
                {
                    await _viewModel.CopySingleItemFromWebViewAsync(
                        profile,
                        msg.Item,
                        CopyOperationMode.FullFolderMirror);
                }
                else if (msg.ContextCommand == "selectCurrentFolder")
                {
                    _viewModel.SelectCurrentOpenFolder(
                        profile,
                        msg.PageUrl,
                        msg.PageTitle,
                        msg.EmbyParentId);
                }
                else if (msg.ContextCommand == "clearedAllInPage")
                {
                    _viewModel.ClearSelectionsForProfile(profile);
                }
                break;
        }
    }

    private async Task HandleWebViewDownloadStartingAsync(
        CoreWebView2 core,
        EstirahaProfile profile,
        CoreWebView2DownloadStartingEventArgs e)
    {
        var url = e.DownloadOperation.Uri;
        if (string.IsNullOrWhiteSpace(url))
            return;

        var deferral = e.GetDeferral();
        try
        {
            e.Cancel = true;
            var suggestedName = !string.IsNullOrWhiteSpace(e.ResultFilePath)
                ? Path.GetFileName(e.ResultFilePath)
                : Path.GetFileName(new Uri(url).AbsolutePath);

            var cookies = await core.CookieManager.GetCookiesAsync(url);
            var cookieHeader = cookies.Count > 0
                ? string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"))
                : null;

            Dispatcher.Invoke(() =>
            {
                _viewModel.QueueDirectAuthorizedUrl(profile, url, suggestedName, cookieHeader);
            });
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnSyncItemSelectionToWebView(string profileId, string itemId, bool isSelected)
    {
        var webView = profileId == _viewModel.AlHamoorProfile.Id ? AlHamoorWebView : SecondPortalWebView;
        if (webView.CoreWebView2 is null) return;

        try
        {
            var idJson = JsonSerializer.Serialize(itemId);
            var selLiteral = isSelected ? "true" : "false";
            await webView.CoreWebView2.ExecuteScriptAsync(
                $"window.__elcBridge && window.__elcBridge.setItemSelectedById({idJson}, {selLiteral});");
        }
        catch
        {
            // Ignore
        }
    }

    private WebView2 GetActiveWebView() =>
        _viewModel.IsAlHamoorTabActive ? AlHamoorWebView : SecondPortalWebView;

    private bool IsActiveWebViewReady() =>
        _viewModel.IsAlHamoorTabActive ? _alHamoorReady : _secondPortalReady;

    private void BrowserBack_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv.CanGoBack) wv.GoBack();
    }

    private void BrowserForward_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv.CanGoForward) wv.GoForward();
    }

    private void BrowserReload_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady()) wv.Reload();
    }

    private void BrowserHome_Click(object sender, RoutedEventArgs e)
    {
        NavigateActiveWebView(_viewModel.ActiveProfile.BaseUrl);
    }

    private void BrowserGo_Click(object sender, RoutedEventArgs e)
    {
        NavigateActiveWebView(_viewModel.CurrentAddressBarUrl);
    }

    private void AddressBar_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            NavigateActiveWebView(_viewModel.CurrentAddressBarUrl);
    }

    private void NavigateActiveWebView(string rawUrl)
    {
        if (!IsActiveWebViewReady() || string.IsNullOrWhiteSpace(rawUrl))
            return;

        var trimmed = rawUrl.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            GetActiveWebView().Source = uri;
        }
    }

    private async void RescanPage_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (!IsActiveWebViewReady() || wv.CoreWebView2 is null) return;

        await SyncCookiesFromWebViewAsync(wv, _viewModel.ActiveProfile);
        await InjectOrRescanBridgeAsync(wv, _viewModel.ActiveProfile, _viewModel.IsAlHamoorTabActive);
    }

    private async void OverlayToggle_Changed(object sender, RoutedEventArgs e)
    {
        var flag = _viewModel.ShowInPageOverlay ? "true" : "false";
        foreach (var wv in new[] { AlHamoorWebView, SecondPortalWebView })
        {
            if (wv.CoreWebView2 is not null)
            {
                try
                {
                    await wv.CoreWebView2.ExecuteScriptAsync($"window.__elcBridge && window.__elcBridge.toggleOverlay({flag});");
                }
                catch { }
            }
        }
    }

    private async void SelectCurrentFolder_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv.CoreWebView2 is not null)
        {
            await SyncCookiesFromWebViewAsync(wv, _viewModel.ActiveProfile);
            await wv.CoreWebView2.ExecuteScriptAsync("window.__elcBridge && window.__elcBridge.selectCurrentFolder();");
        }
        else
        {
            _viewModel.SelectCurrentOpenFolderForActiveProfile();
        }
    }

    private async void SelectAllInPage_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv.CoreWebView2 is not null)
        {
            await wv.CoreWebView2.ExecuteScriptAsync("window.__elcBridge && window.__elcBridge.selectAll();");
        }
        _viewModel.SelectAllCommand.Execute(null);
    }

    private async void ClearSelectionInPage_Click(object sender, RoutedEventArgs e)
    {
        foreach (var wv in new[] { AlHamoorWebView, SecondPortalWebView })
        {
            if (wv.CoreWebView2 is not null)
            {
                try
                {
                    await wv.CoreWebView2.ExecuteScriptAsync("window.__elcBridge && window.__elcBridge.clearSelection();");
                }
                catch { }
            }
        }
        _viewModel.ClearSelectionCommand.Execute(null);
    }

    private void OpenProfileSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ProfileSettingsWindow(_viewModel, _viewModel.ActiveProfile)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            NavigateActiveWebView(_viewModel.ActiveProfile.BaseUrl);
        }
    }

    private void OpenPortalInspector_Click(object sender, RoutedEventArgs e)
    {
        var inspectorWindow = new PortalInspectorWindow(_viewModel, _viewModel.ActiveProfile)
        {
            Owner = this
        };
        inspectorWindow.Show();
    }
}
