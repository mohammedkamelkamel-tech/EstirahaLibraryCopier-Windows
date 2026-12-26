using System.Windows;
using System.Windows.Controls;
using EstirahaLibraryCopier.App.ViewModels;
using EstirahaLibraryCopier.Core.Models;

namespace EstirahaLibraryCopier.App.Views;

public partial class ProfileSettingsWindow : Window
{
    private readonly MainViewModel _mainViewModel;
    private readonly EstirahaProfile _profile;

    private sealed record OptionItem<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    public ProfileSettingsWindow(MainViewModel mainViewModel, EstirahaProfile profile)
    {
        InitializeComponent();
        _mainViewModel = mainViewModel;
        _profile = profile;

        HeaderTitleText.Text = $"إعدادات: {profile.DisplayName}";
        DisplayNameBox.Text = profile.DisplayName;
        BaseUrlBox.Text = profile.BaseUrl;
        UsernameBox.Text = profile.Username;
        RememberCheckBox.IsChecked = profile.RememberCredentials;

        KindComboBox.ItemsSource = new List<OptionItem<EstirahaKind>>
        {
            new(EstirahaKind.EmbyServer, "خادم Emby (استراحة الهامور)"),
            new(EstirahaKind.WebPortal, "بوابة ويب / فهرس HTTP (الاستراحة الثانية)")
        };
        KindComboBox.SelectedItem = ((List<OptionItem<EstirahaKind>>)KindComboBox.ItemsSource)
            .First(x => x.Value == profile.Kind);

        AuthModeComboBox.ItemsSource = new List<OptionItem<AuthMode>>
        {
            new(AuthMode.UsernamePassword, "اسم مستخدم وكلمة مرور (Emby)"),
            new(AuthMode.ApiKeyOrToken, "مفتاح API أو رمز Token"),
            new(AuthMode.BrowserSessionCookies, "جلسة المتصفح المدمج (Cookies)"),
            new(AuthMode.HttpBasic, "مصادقة HTTP Basic"),
            new(AuthMode.None, "بدون مصادقة (مفتوح على الشبكة المحلية)")
        };
        AuthModeComboBox.SelectedItem = ((List<OptionItem<AuthMode>>)AuthModeComboBox.ItemsSource)
            .First(x => x.Value == profile.AuthMode);

        UpdateSecretLabel();
    }

    private void AuthModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateSecretLabel();

    private void UpdateSecretLabel()
    {
        var mode = GetSelectedAuthMode();
        SecretLabelText.Text = mode switch
        {
            AuthMode.UsernamePassword => "كلمة المرور (تُستخدم للحصول على رمز الجلسة المشفّر فقط):",
            AuthMode.ApiKeyOrToken => "رمز الوصول (Token / API Key):",
            AuthMode.BrowserSessionCookies => "ترويسة Cookie (أو استخدم المتصفح المدمج لاستيرادها تلقائياً):",
            AuthMode.HttpBasic => "كلمة مرور HTTP Basic:",
            _ => "لا يلزم إدخال كلمة مرور في هذا الوضع:"
        };
        SecretPasswordBox.IsEnabled = mode != AuthMode.None;
    }

    private EstirahaKind GetSelectedKind() =>
        KindComboBox.SelectedItem is OptionItem<EstirahaKind> opt ? opt.Value : _profile.Kind;

    private AuthMode GetSelectedAuthMode() =>
        AuthModeComboBox.SelectedItem is OptionItem<AuthMode> opt ? opt.Value : _profile.AuthMode;

    private EstirahaProfile BuildCandidateProfile() => new()
    {
        Id = _profile.Id,
        DisplayName = DisplayNameBox.Text.Trim(),
        BaseUrl = BaseUrlBox.Text.Trim(),
        Kind = GetSelectedKind(),
        AuthMode = GetSelectedAuthMode(),
        Username = UsernameBox.Text.Trim(),
        UserId = _profile.UserId,
        DeviceId = _profile.DeviceId,
        InitialPath = _profile.InitialPath,
        TimeoutSeconds = _profile.TimeoutSeconds,
        RememberCredentials = RememberCheckBox.IsChecked == true
    };

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        ShowMessage("جاري فحص الاتصال بالخادم...");
        try
        {
            var candidate = BuildCandidateProfile();
            var secret = string.IsNullOrWhiteSpace(SecretPasswordBox.Password)
                ? _mainViewModel.GetProfileSecret(_profile)
                : SecretPasswordBox.Password;

            var connector = _mainViewModel.GetConnector(candidate);
            var res = await connector.TestConnectionAsync(candidate, secret);
            ShowMessage(res.MessageArabic);
        }
        catch (Exception ex)
        {
            ShowMessage($"خطأ أثناء الفحص: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void SignInAndSave_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        ShowMessage("جاري التحقق من بيانات الحساب...");

        try
        {
            var candidate = BuildCandidateProfile();
            var enteredSecret = SecretPasswordBox.Password;
            var existingSecret = _mainViewModel.GetProfileSecret(_profile);
            var connector = _mainViewModel.GetConnector(candidate);

            string? secretToSave = null;

            if (candidate.AuthMode == AuthMode.None)
            {
                secretToSave = string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(enteredSecret))
            {
                var authRes = await connector.AuthenticateAsync(candidate, candidate.Username, enteredSecret);
                ShowMessage(authRes.MessageArabic);
                if (!authRes.Success)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(authRes.UserId))
                    _profile.UserId = authRes.UserId;
                if (!string.IsNullOrWhiteSpace(authRes.Username))
                    candidate.Username = authRes.Username;

                secretToSave = authRes.AccessTokenOrSecret;
            }
            else if (string.IsNullOrWhiteSpace(existingSecret) && candidate.Kind == EstirahaKind.EmbyServer)
            {
                ShowMessage("يرجى إدخال كلمة المرور أو رمز الوصول لتسجيل الدخول إلى خادم Emby.");
                return;
            }

            _profile.DisplayName = string.IsNullOrWhiteSpace(candidate.DisplayName) ? _profile.DisplayName : candidate.DisplayName;
            _profile.BaseUrl = candidate.BaseUrl;
            _profile.Kind = candidate.Kind;
            _profile.AuthMode = candidate.AuthMode;
            _profile.Username = candidate.Username;
            _profile.RememberCredentials = candidate.RememberCredentials;

            _mainViewModel.SaveProfileChanges(_profile, secretToSave);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowMessage($"تعذّر الحفظ أو تسجيل الدخول: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ClearCredentials_Click(object sender, RoutedEventArgs e)
    {
        _profile.UserId = string.Empty;
        _profile.ProtectedSecret = string.Empty;
        SecretPasswordBox.Clear();
        _mainViewModel.SaveProfileChanges(_profile, string.Empty);
        ShowMessage("تم مسح بيانات الجلسة المحفوظة لهذه الاستراحة.");
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowMessage(string message)
    {
        ResultBorder.Visibility = Visibility.Visible;
        ResultMessageText.Text = message;
    }

    private void SetBusy(bool busy)
    {
        TestButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
    }
}
