using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EstirahaLibraryCopier.App.ViewModels;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.WebView;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace EstirahaLibraryCopier.App.Views;

public partial class MainWindow : Window
{
    private static readonly TimeSpan WebViewInitTimeout = TimeSpan.FromSeconds(15);

    private readonly MainViewModel _viewModel;
    private readonly SemaphoreSlim _alHamoorInitLock = new(1, 1);
    private readonly SemaphoreSlim _secondPortalInitLock = new(1, 1);

    private WebView2? _alHamoorWebView;
    private WebView2? _secondPortalWebView;
    private bool _alHamoorReady;
    private bool _secondPortalReady;
    private bool _isClosing;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel(Dispatcher, App.HealthGuard);
        _viewModel.SyncItemSelectionToWebView += OnSyncItemSelectionToWebView;
        _viewModel.ActiveProfileChanged += OnActiveProfileChanged;
        DataContext = _viewModel;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // CRITICAL ANTI-FREEZE FIX:
            // Only initialize the ACTIVE, VISIBLE WebView2 tab on startup.
            // Never initialize a Visibility="Collapsed" WebView2 concurrently, which caused
            // Chromium GPU/compositor deadlocks and stale Lockfile hangs across restarts!
            await EnsureActiveWebViewInitializedAsync(forceFreshReset: false);
        }
        catch (Exception ex)
        {
            App.HealthGuard.Log("ERROR", "MainWindow", $"فشل تهيئة المتصفح عند التشغيل: {ex.Message}");
            _viewModel.StatusMessage = $"تعذّر تهيئة المتصفح المدمج: {ex.Message}";
        }
    }

    private async void OnActiveProfileChanged(EstirahaProfile profile)
    {
        if (_isClosing) return;
        try
        {
            // Lazily initialize the newly visible tab once it becomes active
            await EnsureActiveWebViewInitializedAsync(forceFreshReset: false);
        }
        catch (Exception ex)
        {
            App.HealthGuard.Log("ERROR", profile.DisplayName, $"فشل تهيئة تبويب المتصفح: {ex.Message}");
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosing = true;
        App.HealthGuard.Log("INFO", "App", "جاري إغلاق البرنامج وتنظيف جلسات WebView2 بأمان...");

        try
        {
            _viewModel.SyncItemSelectionToWebView -= OnSyncItemSelectionToWebView;
            _viewModel.ActiveProfileChanged -= OnActiveProfileChanged;
        }
        catch
        {
            // Ignore
        }

        // CRITICAL ANTI-FREEZE FIX:
        // Explicitly stop and dispose BOTH WebView2 controls before window close so Chromium
        // releases EBWebView\Lockfile cleanly and never leaves orphaned msedgewebview2.exe processes!
        DisposeWebViewInstance(ref _alHamoorWebView, AlHamoorWebViewHost, ref _alHamoorReady);
        DisposeWebViewInstance(ref _secondPortalWebView, SecondPortalWebViewHost, ref _secondPortalReady);

        try
        {
            _viewModel.Dispose();
        }
        catch (Exception ex)
        {
            App.HealthGuard.Log("WARN", "App", $"تنبيه أثناء تحرير الموارد: {ex.Message}");
        }

        App.HealthGuard.EndSessionCleanly();
    }

    private Task EnsureActiveWebViewInitializedAsync(bool forceFreshReset)
    {
        return _viewModel.IsAlHamoorTabActive
            ? InitializeBrowserTabAsync(isEmby: true, forceFreshReset)
            : InitializeBrowserTabAsync(isEmby: false, forceFreshReset);
    }

    private async Task InitializeBrowserTabAsync(bool isEmby, bool forceFreshReset)
    {
        if (_isClosing) return;

        var initLock = isEmby ? _alHamoorInitLock : _secondPortalInitLock;
        if (!await initLock.WaitAsync(0))
        {
            // Already initializing this tab
            return;
        }

        var profile = isEmby ? _viewModel.AlHamoorProfile : _viewModel.SecondPortalProfile;
        var host = isEmby ? AlHamoorWebViewHost : SecondPortalWebViewHost;
        var folderKey = isEmby ? "alhamoor" : "portal2";

        try
        {
            var existingReady = isEmby ? _alHamoorReady : _secondPortalReady;
            var existingControl = isEmby ? _alHamoorWebView : _secondPortalWebView;

            if (existingReady && existingControl?.CoreWebView2 is not null && !forceFreshReset)
            {
                return;
            }

            SetBrowserOverlay(visible: true, message: forceFreshReset
                ? $"جاري إعادة تشغيل المتصفح المدمج لـ {profile.DisplayName} بملف جلسة نظيف..."
                : $"جاري تشغيل المتصفح المدمج لـ {profile.DisplayName}...");

            if (isEmby)
                DisposeWebViewInstance(ref _alHamoorWebView, AlHamoorWebViewHost, ref _alHamoorReady);
            else
                DisposeWebViewInstance(ref _secondPortalWebView, SecondPortalWebViewHost, ref _secondPortalReady);

            if (_isClosing) return;

            // Prepare safe, lockfile-free WebView2 user data directory off the UI thread
            var userDataDir = await Task.Run(() =>
                App.HealthGuard.PrepareSafeWebViewDataFolder(folderKey, forceFreshReset));

            if (_isClosing) return;

            var webView = new WebView2
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            host.Children.Clear();
            host.Children.Add(webView);

            if (isEmby) _alHamoorWebView = webView;
            else _secondPortalWebView = webView;

            // Guard WebView2 environment creation & initialization with a strict timeout
            // so a broken/stuck Edge WebView2 runtime can NEVER freeze the app forever!
            var env = await CoreWebView2Environment
                .CreateAsync(userDataFolder: userDataDir)
                .WaitAsync(WebViewInitTimeout);

            if (_isClosing) return;

            await webView.EnsureCoreWebView2Async(env).WaitAsync(WebViewInitTimeout);

            if (_isClosing) return;

            var core = webView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;

            var bridgeScript = WebViewSelectionBridgeScript.Build(profile.Id, isEmby);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(bridgeScript).WaitAsync(TimeSpan.FromSeconds(10));

            core.WebMessageReceived += (_, args) =>
            {
                if (_isClosing) return;
                string? rawJson = null;
                try
                {
                    rawJson = args.TryGetWebMessageAsString();
                }
                catch
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(rawJson))
                {
                    _ = HandleWebMessageSafeAsync(profile, rawJson);
                }
            };

            core.SourceChanged += (_, _) =>
            {
                if (_isClosing) return;
                try
                {
                    var currentUrl = webView.Source?.ToString() ?? profile.BaseUrl;
                    _viewModel.UpdateCurrentBrowserLocation(profile, currentUrl, core.DocumentTitle ?? profile.DisplayName);
                }
                catch
                {
                    // Ignore transient source errors
                }
            };

            core.NavigationStarting += (_, args) =>
            {
                if (_isClosing) return;
                App.HealthGuard.Log("INFO", profile.DisplayName, $"التنقل إلى: {args.Uri}");
            };

            core.NavigationCompleted += (_, args) =>
            {
                if (_isClosing) return;
                if (!args.IsSuccess)
                {
                    App.HealthGuard.Log(
                        "WARN",
                        profile.DisplayName,
                        $"تعذّر إكمال تحميل الصفحة (WebErrorStatus={args.WebErrorStatus}). يمكنك استخدام «إعادة تشغيل المتصفح» أو فحص الشبكة.");
                }
                _ = HandleNavigationCompletedSafeAsync(webView, profile, isEmby);
            };

            core.DownloadStarting += (_, args) =>
            {
                if (_isClosing) return;
                _ = HandleWebViewDownloadStartingAsync(core, profile, args);
            };

            core.ProcessFailed += (_, args) =>
            {
                if (_isClosing) return;
                App.HealthGuard.Log(
                    "ERROR",
                    profile.DisplayName,
                    $"توقفت عملية المتصفح المدمج WebView2 (Kind={args.ProcessFailedKind}, Reason={args.Reason}). سيتم تجهيز إعادة التشغيل الآمنة.");

                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_isClosing) return;
                    _viewModel.StatusMessage =
                        $"توقف المتصفح المدمج مؤقتاً ({args.ProcessFailedKind}). اضغط «إعادة تشغيل المتصفح» أو انتظر الاستعادة التلقائية...";

                    if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                    {
                        _ = InitializeBrowserTabAsync(isEmby, forceFreshReset: true);
                    }
                    else
                    {
                        try { webView.Reload(); } catch { }
                    }
                });
            };

            if (isEmby) _alHamoorReady = true;
            else _secondPortalReady = true;

            if (Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var initialUri))
            {
                webView.Source = initialUri;
            }

            App.HealthGuard.Log("INFO", profile.DisplayName, $"تمت تهيئة WebView2 بنجاح (المجلد: {Path.GetFileName(userDataDir)}).");
        }
        catch (TimeoutException)
        {
            App.HealthGuard.Log(
                "ERROR",
                profile.DisplayName,
                "انتهت مهلة تهيئة WebView2 (15 ثانية). قد تكون هناك عملية قديمة معلقة أو Runtime تالف؛ اضغط «إعادة تشغيل المتصفح».");
            _viewModel.StatusMessage =
                $"انتهت مهلة تشغيل المتصفح المدمج لـ {profile.DisplayName} — يمكنك استخدام «مستعرض المكتبة المتدرج» أو الضغط على «إعادة تشغيل المتصفح».";
        }
        catch (Exception ex)
        {
            App.HealthGuard.Log("ERROR", profile.DisplayName, $"فشل تهيئة WebView2: {ex.Message}");
            _viewModel.StatusMessage =
                $"تعذّر تهيئة المتصفح المدمج لـ {profile.DisplayName} (تأكد من تثبيت WebView2 Runtime): {ex.Message}";
        }
        finally
        {
            SetBrowserOverlay(visible: false, message: string.Empty);
            initLock.Release();
        }
    }

    private void DisposeWebViewInstance(ref WebView2? webView, Panel host, ref bool readyFlag)
    {
        readyFlag = false;
        var current = webView;
        webView = null;

        try
        {
            host.Children.Clear();
        }
        catch
        {
            // Ignore visual tree detach errors during shutdown
        }

        if (current is null)
            return;

        try
        {
            current.CoreWebView2?.Stop();
        }
        catch
        {
            // Ignore
        }

        try
        {
            current.Dispose();
        }
        catch
        {
            // Ignore
        }
    }

    private void SetBrowserOverlay(bool visible, string message)
    {
        if (_isClosing) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (_isClosing) return;
            BrowserInitOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            BrowserInitStatusText.Text = message;
        });
    }

    private async Task HandleNavigationCompletedSafeAsync(WebView2 webView, EstirahaProfile profile, bool isEmby)
    {
        try
        {
            await SyncCookiesFromWebViewAsync(webView, profile);
            await InjectOrRescanBridgeAsync(webView, profile, isEmby);
        }
        catch (Exception ex)
        {
            App.HealthGuard.Log("WARN", profile.DisplayName, $"تعذّر تحديث جسر الصفحة بعد التحميل: {ex.Message}");
        }
    }

    private async Task InjectOrRescanBridgeAsync(WebView2 webView, EstirahaProfile profile, bool isEmby)
    {
        try
        {
            if (_isClosing || webView.CoreWebView2 is null) return;
            var script = WebViewSelectionBridgeScript.Build(profile.Id, isEmby);
            await webView.CoreWebView2.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5));
            var toggleVal = _viewModel.ShowInPageOverlay ? "true" : "false";
            await webView.CoreWebView2
                .ExecuteScriptAsync($"window.__elcBridge && window.__elcBridge.toggleOverlay({toggleVal});")
                .WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Ignore transient navigation races or script timeout
        }
    }

    private async Task SyncCookiesFromWebViewAsync(WebView2 webView, EstirahaProfile profile)
    {
        try
        {
            if (_isClosing || webView.CoreWebView2 is null) return;
            var url = webView.Source?.ToString() ?? profile.BaseUrl;
            var cookies = await webView.CoreWebView2.CookieManager
                .GetCookiesAsync(url)
                .WaitAsync(TimeSpan.FromSeconds(5));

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

    private async Task HandleWebMessageSafeAsync(EstirahaProfile profile, string rawJson)
    {
        try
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
        catch (Exception ex)
        {
            App.HealthGuard.Log("WARN", profile.DisplayName, $"خطأ أثناء معالجة رسالة المتصفح: {ex.Message}");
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

            var cookies = await core.CookieManager
                .GetCookiesAsync(url)
                .WaitAsync(TimeSpan.FromSeconds(5));
            var cookieHeader = cookies.Count > 0
                ? string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"))
                : null;

            // CRITICAL ANTI-FREEZE FIX:
            // Use asynchronous Dispatcher.BeginInvoke instead of blocking Dispatcher.Invoke
            // inside the WebView2 COM DownloadStarting callback!
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                if (!_isClosing)
                    _viewModel.QueueDirectAuthorizedUrl(profile, url, suggestedName, cookieHeader);
            });
        }
        catch (Exception ex)
        {
            App.HealthGuard.Log("WARN", profile.DisplayName, $"خطأ أثناء التقاط تنزيل المتصفح: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnSyncItemSelectionToWebView(string profileId, string itemId, bool isSelected)
    {
        if (_isClosing) return;
        var webView = profileId == _viewModel.AlHamoorProfile.Id ? _alHamoorWebView : _secondPortalWebView;
        if (webView?.CoreWebView2 is null) return;

        try
        {
            var idJson = JsonSerializer.Serialize(itemId);
            var selLiteral = isSelected ? "true" : "false";
            await webView.CoreWebView2
                .ExecuteScriptAsync($"window.__elcBridge && window.__elcBridge.setItemSelectedById({idJson}, {selLiteral});")
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore
        }
    }

    private WebView2? GetActiveWebView() =>
        _viewModel.IsAlHamoorTabActive ? _alHamoorWebView : _secondPortalWebView;

    private bool IsActiveWebViewReady() =>
        _viewModel.IsAlHamoorTabActive ? _alHamoorReady : _secondPortalReady;

    private void BrowserBack_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv is not null && wv.CanGoBack) wv.GoBack();
    }

    private void BrowserForward_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv is not null && wv.CanGoForward) wv.GoForward();
    }

    private void BrowserReload_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv is not null) wv.Reload();
    }

    private void BrowserHome_Click(object sender, RoutedEventArgs e)
    {
        NavigateActiveWebView(_viewModel.ActiveProfile.BaseUrl);
    }

    private async void ResetActiveBrowser_Click(object sender, RoutedEventArgs e)
    {
        App.HealthGuard.Log("INFO", _viewModel.ActiveProfile.DisplayName, "المستخدم طلب إعادة تشغيل المتصفح المدمج دون إغلاق البرنامج.");
        await EnsureActiveWebViewInitializedAsync(forceFreshReset: true);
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
        var wv = GetActiveWebView();
        if (!IsActiveWebViewReady() || wv is null || string.IsNullOrWhiteSpace(rawUrl))
            return;

        var trimmed = rawUrl.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            wv.Source = uri;
        }
    }

    private async void RescanPage_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetActiveWebView();
        if (!IsActiveWebViewReady() || wv?.CoreWebView2 is null) return;

        await SyncCookiesFromWebViewAsync(wv, _viewModel.ActiveProfile);
        await InjectOrRescanBridgeAsync(wv, _viewModel.ActiveProfile, _viewModel.IsAlHamoorTabActive);
    }

    private async void OverlayToggle_Changed(object sender, RoutedEventArgs e)
    {
        var flag = _viewModel.ShowInPageOverlay ? "true" : "false";
        foreach (var wv in new[] { _alHamoorWebView, _secondPortalWebView })
        {
            if (wv?.CoreWebView2 is not null)
            {
                try
                {
                    await wv.CoreWebView2
                        .ExecuteScriptAsync($"window.__elcBridge && window.__elcBridge.toggleOverlay({flag});")
                        .WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch { }
            }
        }
    }

    private async void SelectCurrentFolder_Click(object sender, RoutedEventArgs e)
    {
        // If user is currently using the Hierarchical Explorer (tab 0) and inside a folder,
        // select the currently open explorer folder; otherwise ask WebView2 bridge for current folder.
        if (_viewModel.SelectedRightPaneTabIndex == 0 && _viewModel.CanExplorerGoBack)
        {
            _viewModel.SelectCurrentOpenFolderForActiveProfile();
            return;
        }

        var wv = GetActiveWebView();
        if (IsActiveWebViewReady() && wv?.CoreWebView2 is not null)
        {
            await SyncCookiesFromWebViewAsync(wv, _viewModel.ActiveProfile);
            try
            {
                await wv.CoreWebView2
                    .ExecuteScriptAsync("window.__elcBridge && window.__elcBridge.selectCurrentFolder();")
                    .WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch
            {
                _viewModel.SelectCurrentOpenFolderForActiveProfile();
            }
        }
        else
        {
            _viewModel.SelectCurrentOpenFolderForActiveProfile();
        }
    }

    private async void SelectAllInPage_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedRightPaneTabIndex == 1)
        {
            var wv = GetActiveWebView();
            if (IsActiveWebViewReady() && wv?.CoreWebView2 is not null)
            {
                try
                {
                    await wv.CoreWebView2
                        .ExecuteScriptAsync("window.__elcBridge && window.__elcBridge.selectAll();")
                        .WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch { }
            }
        }
        _viewModel.SelectAllCommand.Execute(null);
    }

    private async void ClearSelectionInPage_Click(object sender, RoutedEventArgs e)
    {
        foreach (var wv in new[] { _alHamoorWebView, _secondPortalWebView })
        {
            if (wv?.CoreWebView2 is not null)
            {
                try
                {
                    await wv.CoreWebView2
                        .ExecuteScriptAsync("window.__elcBridge && window.__elcBridge.clearSelection();")
                        .WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch { }
            }
        }
        _viewModel.ClearSelectionCommand.Execute(null);
    }

    private void ExplorerGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Ignore double-clicks on CheckBox or Button inside the row so checking a box doesn't navigate!
        if (e.OriginalSource is DependencyObject source &&
            (FindVisualAncestor<CheckBox>(source) is not null || FindVisualAncestor<ButtonBase>(source) is not null))
        {
            return;
        }

        if (sender is DataGrid grid && grid.SelectedItem is MediaItemViewModel vm && vm.IsContainer)
        {
            _ = _viewModel.OpenExplorerFolderAsync(vm);
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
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
