using System.IO;
using System.Windows;
using EstirahaLibraryCopier.App.ViewModels;
using EstirahaLibraryCopier.Core.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace EstirahaLibraryCopier.App.Views;

public partial class PortalInspectorWindow : Window
{
    private readonly MainViewModel _mainViewModel;
    private readonly EstirahaProfile _profile;
    private bool _webViewInitialized;

    public PortalInspectorWindow(MainViewModel mainViewModel, EstirahaProfile profile)
    {
        InitializeComponent();
        _mainViewModel = mainViewModel;
        _profile = profile;

        InspectUrlBox.Text = profile.BaseUrl;
        WebUrlBox.Text = profile.BaseUrl;
        Loaded += PortalInspectorWindow_Loaded;
    }

    private async void PortalInspectorWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeWebViewSafeAsync();
    }

    private async Task InitializeWebViewSafeAsync()
    {
        if (_webViewInitialized)
            return;

        try
        {
            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EstirahaLibraryCopier",
                "WebView2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            await PortalWebView.EnsureCoreWebView2Async(env);

            PortalWebView.CoreWebView2.DownloadStarting += CoreWebView2_DownloadStarting;
            PortalWebView.CoreWebView2.SourceChanged += (_, _) =>
            {
                WebUrlBox.Text = PortalWebView.Source?.ToString() ?? WebUrlBox.Text;
            };

            if (Uri.TryCreate(_profile.BaseUrl, UriKind.Absolute, out var uri))
            {
                PortalWebView.Source = uri;
            }

            _webViewInitialized = true;
        }
        catch (Exception ex)
        {
            WebStatusText.Text = $"تعذّر تشغيل WebView2 (تأكد من تثبيت Microsoft Edge WebView2 Runtime): {ex.Message}";
        }
    }

    private async void CoreWebView2_DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var downloadUrl = e.DownloadOperation.Uri;
        if (string.IsNullOrWhiteSpace(downloadUrl))
            return;

        // Intercept authorized user-initiated downloads into our resumable batch download manager
        var deferral = e.GetDeferral();
        try
        {
            e.Cancel = true;
            var suggestedName = !string.IsNullOrWhiteSpace(e.ResultFilePath)
                ? Path.GetFileName(e.ResultFilePath)
                : Path.GetFileName(new Uri(downloadUrl).AbsolutePath);

            var cookies = await PortalWebView.CoreWebView2.CookieManager.GetCookiesAsync(downloadUrl);
            var cookieHeader = cookies.Count > 0
                ? string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"))
                : null;

            Dispatcher.Invoke(() =>
            {
                _mainViewModel.QueueDirectAuthorizedUrl(downloadUrl, suggestedName, cookieHeader);
                WebStatusText.Text = $"تمت إضافة التنزيل إلى مدير التنزيلات: {suggestedName}";
            });
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void RunInspect_Click(object sender, RoutedEventArgs e)
    {
        RunInspectButton.IsEnabled = false;
        ReportTextBox.Text = "جاري فحص البوابة...";

        try
        {
            var cookieHeader = _profile.AuthMode == AuthMode.BrowserSessionCookies
                ? _mainViewModel.GetProfileSecret(_profile)
                : null;

            var result = await _mainViewModel.PortalInspector.InspectAsync(InspectUrlBox.Text, cookieHeader);
            ReportTextBox.Text = result.ToSafeDiagnosticReport();
        }
        catch (Exception ex)
        {
            ReportTextBox.Text = $"تعذّر إكمال الفحص: {ex.Message}";
        }
        finally
        {
            RunInspectButton.IsEnabled = true;
        }
    }

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(ReportTextBox.Text))
        {
            Clipboard.SetText(ReportTextBox.Text);
        }
    }

    private void SaveReport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ReportTextBox.Text))
            return;

        var dlg = new SaveFileDialog
        {
            Title = "حفظ تقرير فحص البوابة",
            Filter = "ملف نصي (*.txt)|*.txt",
            FileName = "portal-inspection-report.txt"
        };

        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, ReportTextBox.Text);
        }
    }

    private void WebBack_Click(object sender, RoutedEventArgs e)
    {
        if (_webViewInitialized && PortalWebView.CanGoBack)
            PortalWebView.GoBack();
    }

    private void WebReload_Click(object sender, RoutedEventArgs e)
    {
        if (_webViewInitialized)
            PortalWebView.Reload();
    }

    private void WebNavigate_Click(object sender, RoutedEventArgs e)
    {
        if (!_webViewInitialized)
            return;

        var url = WebUrlBox.Text.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            PortalWebView.Source = uri;
        }
    }

    private async void ImportSessionCookies_Click(object sender, RoutedEventArgs e)
    {
        if (!_webViewInitialized || PortalWebView.CoreWebView2 is null)
            return;

        try
        {
            var currentUri = PortalWebView.Source?.ToString() ?? _profile.BaseUrl;
            var cookies = await PortalWebView.CoreWebView2.CookieManager.GetCookiesAsync(currentUri);
            if (cookies.Count == 0)
            {
                WebStatusText.Text = "لم يتم العثور على جلسة دخول (Cookies) لهذا العنوان بعد. تأكد من تسجيل الدخول أولاً.";
                return;
            }

            var cookieHeader = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
            _profile.AuthMode = AuthMode.BrowserSessionCookies;
            _profile.RememberCredentials = true;
            _mainViewModel.SaveProfileChanges(_profile, cookieHeader);

            WebStatusText.Text = "تم استيراد جلسة الدخول وتشفيرها محلياً عبر Windows DPAPI. يمكنك الآن تحديث مستكشف الملفات.";
            await _mainViewModel.LoadAllCatalogAsync();
        }
        catch (Exception ex)
        {
            WebStatusText.Text = $"تعذّر استيراد الجلسة: {ex.Message}";
        }
    }
}
