using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using EstirahaLibraryCopier.App.Security;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Storage;
using EstirahaLibraryCopier.Core.Utilities;
using EstirahaLibraryCopier.Core.WebView;
using Microsoft.Win32;

namespace EstirahaLibraryCopier.App.ViewModels;

public sealed record ConcurrencyOption(int Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly HttpClient _apiHttpClient;
    private readonly HttpClient _downloadHttpClient;
    private readonly EmbyConnector _embyConnector;
    private readonly HttpPortalConnector _portalConnector;
    private readonly PortalInspectorService _portalInspector;
    private readonly LibraryBatchExpansionService _expansionService;
    private readonly ResumableDownloadManager _downloadManager;
    private readonly Dispatcher _dispatcher;

    private readonly Dictionary<string, string> _liveSecretsByProfile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _currentPageUrlByProfile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _currentPageTitleByProfile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _currentEmbyParentIdByProfile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<MediaItemViewModel>> _detectedItemsByProfile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (EstirahaProfile Profile, MediaItem Item)> _crossProfileSelections = new(StringComparer.OrdinalIgnoreCase);

    private AppSettings _settings;
    private EstirahaProfile _activeProfile;
    private bool _isBusy;
    private string _busyMessage = "جاري تجهيز ملفات التنزيل...";
    private string _statusMessage = "تصفّح الاستراحة بحرية داخل المتصفح المدمج، وحدّد أي مسلسل أو مجلد بمربعات التحديد ثم اضغط تنزيل.";
    private string _currentAddressBarUrl = string.Empty;
    private string _activeSessionStatusText = "في انتظار تسجيل الدخول داخل المتصفح المدمج";
    private bool _showInPageOverlay = true;
    private string _destinationDirectory = string.Empty;
    private string _freeSpaceText = string.Empty;
    private bool _createSubfoldersBySeries = true;
    private bool _skipExistingCompletedFiles = true;
    private ConcurrencyOption _selectedConcurrency;

    private double _overallProgressPercentage;
    private string _overallProgressText = "0.0%";
    private string _overallFilesSummaryText = "قائمة الانتظار فارغة";
    private string _overallBytesAndSpeedText = "—";
    private bool _hasDownloadTasks;
    private string _downloadLogText = string.Empty;
    private int _errorLogCount;

    private CancellationTokenSource? _expansionCts;
    private bool _suppressSelectionNotification;

    public event Action<string, string, bool>? SyncItemSelectionToWebView;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settingsStore = new SettingsStore(
            SettingsStore.GetDefaultSettingsPath(),
            new WindowsDpapiSecretProtector());

        var apiHandler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseCookies = false
        };
        _apiHttpClient = new HttpClient(apiHandler)
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        var inspectorHandler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        var inspectorClient = new HttpClient(inspectorHandler)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };

        var downloadHandler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseCookies = false
        };
        _downloadHttpClient = new HttpClient(downloadHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        _embyConnector = new EmbyConnector(_apiHttpClient);
        _portalConnector = new HttpPortalConnector(_apiHttpClient);
        _portalInspector = new PortalInspectorService(inspectorClient);
        _expansionService = new LibraryBatchExpansionService();

        _settings = _settingsStore.Load();
        _downloadManager = new ResumableDownloadManager(_downloadHttpClient, _settings.MaxConcurrentDownloads);
        _downloadManager.TaskUpdated += OnDownloadTaskUpdated;
        _downloadManager.BatchProgressUpdated += OnBatchProgressUpdated;
        _downloadManager.LogAdded += OnDownloadLogAdded;

        ConcurrencyOptions =
        [
            new(1, "1 (تتابعي)"),
            new(2, "2 متزامن"),
            new(3, "3 متزامن"),
            new(4, "4 متزامن"),
            new(5, "5 متزامن"),
            new(6, "6 متزامن")
        ];
        _selectedConcurrency = ConcurrencyOptions.FirstOrDefault(o => o.Value == _settings.MaxConcurrentDownloads)
                               ?? ConcurrencyOptions[1];

        Profiles = new ObservableCollection<EstirahaProfile>(_settings.Profiles);
        AlHamoorProfile = Profiles.FirstOrDefault(p => p.Id == "alhamoor-emby") ?? Profiles[0];
        SecondPortalProfile = Profiles.FirstOrDefault(p => p.Id == "estiraha-portal-2") ?? Profiles.Last();

        _activeProfile = Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId) ?? AlHamoorProfile;
        _currentAddressBarUrl = _activeProfile.BaseUrl;

        _destinationDirectory = _settings.DefaultDownloadDirectory;
        _createSubfoldersBySeries = _settings.CreateSubfoldersBySeries;
        _skipExistingCompletedFiles = _settings.SkipExistingCompletedFiles;
        UpdateFreeSpaceText();

        DetectedPageItems = new ObservableCollection<MediaItemViewModel>();
        Downloads = new ObservableCollection<DownloadTaskViewModel>();

        SwitchToAlHamoorCommand = new RelayCommand(() => ActiveProfile = AlHamoorProfile);
        SwitchToSecondPortalCommand = new RelayCommand(() => ActiveProfile = SecondPortalProfile);

        SelectCurrentFolderCommand = new RelayCommand(SelectCurrentOpenFolderForActiveProfile);
        SelectAllCommand = new RelayCommand(SelectAllDetectedInActivePage);
        ClearSelectionCommand = new RelayCommand(ClearAllSelections);

        CopySeriesAndEpisodesCommand = new AsyncRelayCommand(CopySeriesAndEpisodesAsync, () => SelectedCount > 0);
        CopyFolderCompleteCommand = new AsyncRelayCommand(CopyFolderCompleteAsync, () => SelectedCount > 0);
        DownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAutoAsync, () => SelectedCount > 0);

        CancelExpansionCommand = new RelayCommand(() => _expansionCts?.Cancel());
        BrowseDestinationCommand = new RelayCommand(BrowseDestinationFolder);
        OpenDestinationFolderCommand = new RelayCommand(OpenDestinationFolder);
        PauseDownloadCommand = new RelayCommand(p => { if (p is DownloadTaskViewModel vm) _downloadManager.Pause(vm.Id); });
        ResumeDownloadCommand = new RelayCommand(p => { if (p is DownloadTaskViewModel vm) _downloadManager.Resume(vm.Id); });
        CancelDownloadCommand = new RelayCommand(p => { if (p is DownloadTaskViewModel vm) _downloadManager.Cancel(vm.Id, deletePartialFile: true); });
        OpenTaskFolderCommand = new RelayCommand(OpenTaskFolder);
        PauseAllDownloadsCommand = new RelayCommand(PauseAllDownloads);
        ResumeAllDownloadsCommand = new RelayCommand(ResumeAllDownloads);
        CancelAllDownloadsCommand = new RelayCommand(CancelAllDownloads);
        ClearCompletedDownloadsCommand = new RelayCommand(ClearCompletedDownloads);
        CopyDownloadLogCommand = new RelayCommand(CopyDownloadLog);
        ClearDownloadLogCommand = new RelayCommand(ClearDownloadLog);

        RefreshActiveSessionStatus();
    }

    public EstirahaProfile AlHamoorProfile { get; }
    public EstirahaProfile SecondPortalProfile { get; }
    public ObservableCollection<EstirahaProfile> Profiles { get; }
    public ObservableCollection<MediaItemViewModel> DetectedPageItems { get; }
    public ObservableCollection<DownloadTaskViewModel> Downloads { get; }
    public IReadOnlyList<ConcurrencyOption> ConcurrencyOptions { get; }

    public SettingsStore SettingsStore => _settingsStore;
    public PortalInspectorService PortalInspector => _portalInspector;
    public EmbyConnector EmbyConnector => _embyConnector;
    public HttpPortalConnector PortalConnector => _portalConnector;

    public EstirahaProfile ActiveProfile
    {
        get => _activeProfile;
        set
        {
            if (value is null || ReferenceEquals(_activeProfile, value))
                return;

            SetProperty(ref _activeProfile, value);
            _settings.ActiveProfileId = value.Id;
            _settingsStore.Save(_settings);

            OnPropertyChanged(nameof(IsAlHamoorTabActive));
            OnPropertyChanged(nameof(IsSecondPortalTabActive));
            CurrentAddressBarUrl = _currentPageUrlByProfile.TryGetValue(value.Id, out var url) && !string.IsNullOrWhiteSpace(url)
                ? url
                : value.BaseUrl;

            RefreshDetectedItemsView();
            RefreshActiveSessionStatus();
            UpdateSelectionSummary();
        }
    }

    public bool IsAlHamoorTabActive => ActiveProfile.Id == AlHamoorProfile.Id;
    public bool IsSecondPortalTabActive => ActiveProfile.Id == SecondPortalProfile.Id;

    public string CurrentAddressBarUrl
    {
        get => _currentAddressBarUrl;
        set => SetProperty(ref _currentAddressBarUrl, value);
    }

    public string ActiveSessionStatusText
    {
        get => _activeSessionStatusText;
        private set => SetProperty(ref _activeSessionStatusText, value);
    }

    public bool ShowInPageOverlay
    {
        get => _showInPageOverlay;
        set => SetProperty(ref _showInPageOverlay, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set => SetProperty(ref _busyMessage, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public string DestinationDirectory
    {
        get => _destinationDirectory;
        set
        {
            if (SetProperty(ref _destinationDirectory, value))
            {
                _settings.DefaultDownloadDirectory = value;
                _settingsStore.Save(_settings);
                UpdateFreeSpaceText();
            }
        }
    }

    public string FreeSpaceText
    {
        get => _freeSpaceText;
        private set => SetProperty(ref _freeSpaceText, value);
    }

    public bool CreateSubfoldersBySeries
    {
        get => _createSubfoldersBySeries;
        set
        {
            if (SetProperty(ref _createSubfoldersBySeries, value))
            {
                _settings.CreateSubfoldersBySeries = value;
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool SkipExistingCompletedFiles
    {
        get => _skipExistingCompletedFiles;
        set
        {
            if (SetProperty(ref _skipExistingCompletedFiles, value))
            {
                _settings.SkipExistingCompletedFiles = value;
                _settingsStore.Save(_settings);
            }
        }
    }

    public ConcurrencyOption SelectedConcurrency
    {
        get => _selectedConcurrency;
        set
        {
            if (value is null || ReferenceEquals(_selectedConcurrency, value))
                return;

            SetProperty(ref _selectedConcurrency, value);
            _settings.MaxConcurrentDownloads = value.Value;
            _settingsStore.Save(_settings);
            _downloadManager.SetMaxConcurrentDownloads(value.Value);
            StatusMessage = value.Value == 1
                ? "تم ضبط التنزيل على الوضع التتابعي (ملف واحد في كل مرة)."
                : $"تم ضبط عدد التنزيلات المتزامنة إلى {value.Value} ملفات.";
        }
    }

    public double OverallProgressPercentage
    {
        get => _overallProgressPercentage;
        private set => SetProperty(ref _overallProgressPercentage, value);
    }

    public string OverallProgressText
    {
        get => _overallProgressText;
        private set => SetProperty(ref _overallProgressText, value);
    }

    public string OverallFilesSummaryText
    {
        get => _overallFilesSummaryText;
        private set => SetProperty(ref _overallFilesSummaryText, value);
    }

    public string OverallBytesAndSpeedText
    {
        get => _overallBytesAndSpeedText;
        private set => SetProperty(ref _overallBytesAndSpeedText, value);
    }

    public bool HasDownloadTasks
    {
        get => _hasDownloadTasks;
        private set => SetProperty(ref _hasDownloadTasks, value);
    }

    public int SelectedCount => _crossProfileSelections.Count;

    public string SelectionSummaryText
    {
        get
        {
            if (_crossProfileSelections.Count == 0)
            {
                return $"العناصر المكتشفة في الصفحة الحالية: {DetectedPageItems.Count}";
            }

            var byProfile = _crossProfileSelections.Values
                .GroupBy(x => x.Profile.DisplayName)
                .Select(g => $"{g.Count()} من {g.Key}")
                .ToList();

            var prefix = byProfile.Count > 1 ? "المحدد من الاستراحتين" : "المحدد";
            return $"{prefix}: {_crossProfileSelections.Count} عنصر ({string.Join(" · ", byProfile)})";
        }
    }

    public string CopySeriesButtonLabel => SelectedCount > 0
        ? $"نسخ المسلسل وحلقاته ({SelectedCount})"
        : "نسخ المسلسل وحلقاته";

    public string CopyFolderButtonLabel => SelectedCount > 0
        ? $"نسخ المجلد بالكامل ({SelectedCount})"
        : "نسخ المجلد بالكامل";

    public string DownloadSelectedButtonLabel => SelectedCount > 0
        ? $"تنزيل المحدد ({SelectedCount})"
        : "تنزيل المحدد";

    public string DownloadLogText
    {
        get => _downloadLogText;
        private set => SetProperty(ref _downloadLogText, value);
    }

    public string DiagnosticLogTabHeader => _errorLogCount > 0
        ? $"سجل التنزيل والأخطاء ({_errorLogCount})"
        : "سجل التنزيل والأخطاء";

    public RelayCommand SwitchToAlHamoorCommand { get; }
    public RelayCommand SwitchToSecondPortalCommand { get; }
    public RelayCommand SelectCurrentFolderCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand CopySeriesAndEpisodesCommand { get; }
    public AsyncRelayCommand CopyFolderCompleteCommand { get; }
    public AsyncRelayCommand DownloadSelectedCommand { get; }
    public RelayCommand CancelExpansionCommand { get; }
    public RelayCommand BrowseDestinationCommand { get; }
    public RelayCommand OpenDestinationFolderCommand { get; }
    public RelayCommand PauseDownloadCommand { get; }
    public RelayCommand ResumeDownloadCommand { get; }
    public RelayCommand CancelDownloadCommand { get; }
    public RelayCommand OpenTaskFolderCommand { get; }
    public RelayCommand PauseAllDownloadsCommand { get; }
    public RelayCommand ResumeAllDownloadsCommand { get; }
    public RelayCommand CancelAllDownloadsCommand { get; }
    public RelayCommand ClearCompletedDownloadsCommand { get; }
    public RelayCommand CopyDownloadLogCommand { get; }
    public RelayCommand ClearDownloadLogCommand { get; }

    public IEstirahaConnector GetConnector(EstirahaProfile profile) =>
        profile.Kind == EstirahaKind.EmbyServer ? _embyConnector : _portalConnector;

    public string GetProfileSecret(EstirahaProfile profile)
    {
        if (_liveSecretsByProfile.TryGetValue(profile.Id, out var live) && !string.IsNullOrWhiteSpace(live))
            return live;

        return _settingsStore.GetProfileSecret(profile);
    }

    public void SaveProfileChanges(EstirahaProfile profile, string? newSecretOrNull)
    {
        if (newSecretOrNull is not null)
        {
            _liveSecretsByProfile[profile.Id] = newSecretOrNull;
            _settingsStore.SetProfileSecret(profile, newSecretOrNull);
        }

        _settingsStore.Save(_settings);
        RefreshActiveSessionStatus();
    }

    /// <summary>
    /// Automatically captures the user's already-logged-in Emby WebView session (UserId + AccessToken)
    /// so the user never needs to sign in twice.
    /// </summary>
    public void UpdateLiveEmbySession(EstirahaProfile profile, string userId, string accessToken, string? deviceId = null)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(accessToken))
            return;

        profile.UserId = userId;
        if (!string.IsNullOrWhiteSpace(deviceId))
            profile.DeviceId = deviceId;

        _liveSecretsByProfile[profile.Id] = accessToken;

        if (profile.RememberCredentials)
        {
            _settingsStore.SetProfileSecret(profile, accessToken);
            _settingsStore.Save(_settings);
        }

        RefreshActiveSessionStatus();
        AppendDiagnosticLog("INFO", profile.DisplayName, $"تم ربط جلسة Emby المصرح بها تلقائياً (UserId: {userId}).");
        StatusMessage = $"تم التعرف تلقائياً على جلسة تسجيل الدخول في {profile.DisplayName} — يمكنك التحديد والتنزيل مباشرة.";
    }

    /// <summary>
    /// Automatically syncs live authorized cookies from WebView2 for Estiraha 2 (or cookie-authenticated portals).
    /// </summary>
    public void UpdateLivePortalCookies(EstirahaProfile profile, string cookieHeader)
    {
        if (profile.Kind != EstirahaKind.WebPortal || string.IsNullOrWhiteSpace(cookieHeader))
            return;

        _liveSecretsByProfile[profile.Id] = cookieHeader;
        profile.AuthMode = AuthMode.BrowserSessionCookies;

        if (profile.RememberCredentials)
        {
            _settingsStore.SetProfileSecret(profile, cookieHeader);
            _settingsStore.Save(_settings);
        }

        RefreshActiveSessionStatus();
    }

    public void UpdateCurrentBrowserLocation(EstirahaProfile profile, string url, string title, string? embyParentId = null)
    {
        if (!string.IsNullOrWhiteSpace(url))
            _currentPageUrlByProfile[profile.Id] = url;
        if (!string.IsNullOrWhiteSpace(title))
            _currentPageTitleByProfile[profile.Id] = title;
        if (embyParentId is not null)
            _currentEmbyParentIdByProfile[profile.Id] = embyParentId;

        if (profile.Id == ActiveProfile.Id && !string.IsNullOrWhiteSpace(url))
        {
            CurrentAddressBarUrl = url;
        }
    }

    public void SyncDetectedPageItemsFromWebView(
        EstirahaProfile profile,
        string pageUrl,
        string pageTitle,
        string? embyParentId,
        IReadOnlyList<WebViewDetectedItem> detected)
    {
        UpdateCurrentBrowserLocation(profile, pageUrl, pageTitle, embyParentId);

        var list = new List<MediaItemViewModel>(detected.Count);
        foreach (var raw in detected)
        {
            var mediaItem = WebViewSessionParser.ToMediaItem(raw, profile);
            var vm = new MediaItemViewModel(mediaItem);
            var key = BuildSelectionKey(profile.Id, mediaItem.Id);
            vm.IsSelected = raw.IsSelected || _crossProfileSelections.ContainsKey(key);

            if (vm.IsSelected)
            {
                _crossProfileSelections[key] = (profile, mediaItem);
            }

            var ownerProfile = profile;
            vm.PropertyChanged += (_, e) =>
            {
                if (_suppressSelectionNotification) return;
                if (e.PropertyName == nameof(MediaItemViewModel.IsSelected))
                {
                    var itemKey = BuildSelectionKey(ownerProfile.Id, vm.Id);
                    if (vm.IsSelected)
                        _crossProfileSelections[itemKey] = (ownerProfile, vm.Model);
                    else
                        _crossProfileSelections.Remove(itemKey);

                    SyncItemSelectionToWebView?.Invoke(ownerProfile.Id, vm.Id, vm.IsSelected);
                    UpdateSelectionSummary();
                }
            };

            list.Add(vm);
        }

        _detectedItemsByProfile[profile.Id] = list;
        if (profile.Id == ActiveProfile.Id)
        {
            RefreshDetectedItemsView();
        }
        UpdateSelectionSummary();
    }

    public void ApplySelectionFromWebView(EstirahaProfile profile, WebViewDetectedItem? rawItem, bool isSelected)
    {
        if (rawItem is null)
            return;

        var mediaItem = WebViewSessionParser.ToMediaItem(rawItem, profile);
        var key = BuildSelectionKey(profile.Id, mediaItem.Id);

        if (isSelected)
            _crossProfileSelections[key] = (profile, mediaItem);
        else
            _crossProfileSelections.Remove(key);

        if (_detectedItemsByProfile.TryGetValue(profile.Id, out var list))
        {
            var match = list.FirstOrDefault(v => string.Equals(v.Id, mediaItem.Id, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                _suppressSelectionNotification = true;
                try
                {
                    match.IsSelected = isSelected;
                }
                finally
                {
                    _suppressSelectionNotification = false;
                }
            }
        }

        UpdateSelectionSummary();
    }

    public void ClearSelectionsForProfile(EstirahaProfile profile)
    {
        var keys = _crossProfileSelections.Keys
            .Where(k => k.StartsWith(profile.Id + "::", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in keys)
            _crossProfileSelections.Remove(k);

        if (_detectedItemsByProfile.TryGetValue(profile.Id, out var list))
        {
            _suppressSelectionNotification = true;
            try
            {
                foreach (var vm in list) vm.IsSelected = false;
            }
            finally
            {
                _suppressSelectionNotification = false;
            }
        }

        UpdateSelectionSummary();
    }

    public void SelectCurrentOpenFolderForActiveProfile()
    {
        var profile = ActiveProfile;
        var pageUrl = _currentPageUrlByProfile.TryGetValue(profile.Id, out var u) ? u : CurrentAddressBarUrl;
        var pageTitle = _currentPageTitleByProfile.TryGetValue(profile.Id, out var t) ? t : profile.DisplayName;
        var embyParentId = _currentEmbyParentIdByProfile.TryGetValue(profile.Id, out var p) ? p : string.Empty;

        SelectCurrentOpenFolder(profile, pageUrl, pageTitle, embyParentId);
    }

    public void SelectCurrentOpenFolder(EstirahaProfile profile, string pageUrl, string pageTitle, string? embyParentId)
    {
        MediaItem folderItem;
        if (profile.Kind == EstirahaKind.EmbyServer)
        {
            if (string.IsNullOrWhiteSpace(embyParentId))
            {
                StatusMessage = "افتح مجلداً أو مسلسلاً أو موسماً داخل Emby أولاً ثم اضغط «تحديد المجلد بالكامل».";
                return;
            }

            folderItem = new MediaItem
            {
                Id = embyParentId,
                ProfileId = profile.Id,
                Name = string.IsNullOrWhiteSpace(pageTitle) ? embyParentId : pageTitle.Replace(" - Emby", "").Trim(),
                ItemType = MediaItemType.Folder,
                PermissionNote = "المجلد المفتوح حالياً في المتصفح"
            };
        }
        else
        {
            if (string.IsNullOrWhiteSpace(pageUrl) || !Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
            {
                StatusMessage = "افتح المجلد المطلوب داخل المتصفح أولاً.";
                return;
            }

            var folderName = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty);
            if (string.IsNullOrWhiteSpace(folderName))
                folderName = string.IsNullOrWhiteSpace(pageTitle) ? profile.DisplayName : pageTitle;

            folderItem = new MediaItem
            {
                Id = pageUrl,
                ProfileId = profile.Id,
                Name = folderName,
                ItemType = MediaItemType.Folder,
                PermissionNote = "المجلد المفتوح حالياً في المتصفح"
            };
        }

        var key = BuildSelectionKey(profile.Id, folderItem.Id);
        _crossProfileSelections[key] = (profile, folderItem);
        UpdateSelectionSummary();
        StatusMessage = $"تم تحديد المجلد المفتوح بالكامل: «{folderItem.Name}». اضغط «نسخ المجلد بالكامل» أو «تنزيل المحدد».";
    }

    public async Task CopySingleItemFromWebViewAsync(
        EstirahaProfile profile,
        WebViewDetectedItem rawItem,
        CopyOperationMode mode)
    {
        var mediaItem = WebViewSessionParser.ToMediaItem(rawItem, profile);
        var single = new List<CrossProfileSelectionItem>
        {
            new()
            {
                Profile = profile,
                Connector = GetConnector(profile),
                UnprotectedSecret = GetProfileSecret(profile),
                Item = mediaItem
            }
        };

        await ExpandAndEnqueueMultiProfileAsync(single, mode, clearSelectionAfter: false);
    }

    private async Task CopySeriesAndEpisodesAsync()
    {
        var selections = BuildCrossProfileSelections();
        if (selections.Count == 0) return;

        await ExpandAndEnqueueMultiProfileAsync(selections, CopyOperationMode.SeriesAndEpisodes, clearSelectionAfter: true);
    }

    private async Task CopyFolderCompleteAsync()
    {
        var selections = BuildCrossProfileSelections();
        if (selections.Count == 0) return;

        await ExpandAndEnqueueMultiProfileAsync(selections, CopyOperationMode.FullFolderMirror, clearSelectionAfter: true);
    }

    private async Task DownloadSelectedAutoAsync()
    {
        var selections = BuildCrossProfileSelections();
        if (selections.Count == 0) return;

        await ExpandAndEnqueueMultiProfileAsync(selections, CopyOperationMode.AutoSmart, clearSelectionAfter: true);
    }

    private List<CrossProfileSelectionItem> BuildCrossProfileSelections() =>
        _crossProfileSelections.Values
            .Select(entry => new CrossProfileSelectionItem
            {
                Profile = entry.Profile,
                Connector = GetConnector(entry.Profile),
                UnprotectedSecret = GetProfileSecret(entry.Profile),
                Item = entry.Item
            })
            .ToList();

    private async Task ExpandAndEnqueueMultiProfileAsync(
        IReadOnlyList<CrossProfileSelectionItem> selections,
        CopyOperationMode mode,
        bool clearSelectionAfter)
    {
        if (string.IsNullOrWhiteSpace(DestinationDirectory))
        {
            BrowseDestinationFolder();
            if (string.IsNullOrWhiteSpace(DestinationDirectory))
                return;
        }

        _expansionCts?.Cancel();
        _expansionCts?.Dispose();
        _expansionCts = new CancellationTokenSource();

        var modeTitle = mode switch
        {
            CopyOperationMode.SeriesAndEpisodes => "نسخ المسلسل وحلقاته",
            CopyOperationMode.FullFolderMirror => "نسخ المجلد بالكامل",
            _ => "تنزيل المحدد"
        };

        IsBusy = true;
        BusyMessage = $"جاري استكشاف المحتويات وتجهيز ({modeTitle}) لـ {selections.Count} عنصر...";
        StatusMessage = BusyMessage;

        int queuedCount = 0;
        int duplicateQueueCount = 0;
        int existingDiskCount = 0;
        int selectionDupCount = 0;
        List<string> skippedReasons = [];

        try
        {
            var progress = new Progress<BatchExpansionProgress>(p =>
            {
                BusyMessage = p.MessageArabic;
                StatusMessage = p.MessageArabic;
            });

            var expansion = await _expansionService.ExpandMultiProfileSelectionAsync(
                selections,
                mode,
                progress,
                _expansionCts.Token);

            selectionDupCount = expansion.SkippedDuplicatesInSelection;
            skippedReasons = expansion.SkippedReasons;

            bool preserveSubfolders = mode == CopyOperationMode.FullFolderMirror || CreateSubfoldersBySeries;

            foreach (var entry in expansion.Entries)
            {
                var outcome = _downloadManager.EnqueueWithResult(
                    entry.Profile,
                    entry.Item,
                    entry.Spec,
                    DestinationDirectory,
                    createSubfolders: preserveSubfolders,
                    skipIfAlreadyExists: SkipExistingCompletedFiles);

                switch (outcome.Outcome)
                {
                    case EnqueueOutcome.Queued:
                        queuedCount++;
                        break;
                    case EnqueueOutcome.SkippedAlreadyInQueue:
                        duplicateQueueCount++;
                        break;
                    case EnqueueOutcome.SkippedAlreadyExistsOnDisk:
                        existingDiskCount++;
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "تم إلغاء عملية التجهيز.";
            return;
        }
        catch (Exception ex)
        {
            StatusMessage = $"حدث خطأ أثناء التجهيز: {ex.Message}";
            return;
        }
        finally
        {
            IsBusy = false;
            BusyMessage = "جاري تجهيز ملفات التنزيل...";
        }

        if (clearSelectionAfter)
        {
            ClearAllSelections();
        }

        var summaryParts = new List<string> { $"({modeTitle}) تمت إضافة {queuedCount} ملفاً فعلياً إلى قائمة التنزيل" };
        var totalSkippedDup = duplicateQueueCount + existingDiskCount + selectionDupCount;
        if (totalSkippedDup > 0)
            summaryParts.Add($"تم منع/تخطي {totalSkippedDup} ملف مكرر أو موجود مسبقاً");
        if (skippedReasons.Count > 0)
        {
            foreach (var reason in skippedReasons)
                AppendDiagnosticLog("WARN", modeTitle, reason);
            summaryParts.Add($"لم يُسمح أو تعذّر جلب {skippedReasons.Count} عنصر ({skippedReasons[0]})");
        }

        StatusMessage = string.Join(" · ", summaryParts) + ".";
    }

    public void QueueDirectAuthorizedUrl(EstirahaProfile profile, string url, string suggestedFileName, string? cookieHeader)
    {
        if (string.IsNullOrWhiteSpace(DestinationDirectory))
        {
            DestinationDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "EstirahaLibrary");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(cookieHeader))
        {
            headers["Cookie"] = cookieHeader;
        }

        if (profile.Kind == EstirahaKind.EmbyServer)
        {
            var token = GetProfileSecret(profile);
            if (!string.IsNullOrWhiteSpace(token))
            {
                headers["X-Emby-Token"] = token;
                headers["X-Emby-Authorization"] = EmbyConnector.BuildEmbyAuthorizationHeader(profile.DeviceId, profile.UserId, token);
                if (!url.Contains("api_key=", StringComparison.OrdinalIgnoreCase))
                {
                    url += (url.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(token);
                }
            }
        }

        var cleanName = PathSanitizer.SanitizeFileName(suggestedFileName, "download.mp4");
        var mediaItem = new MediaItem
        {
            Id = url,
            ProfileId = profile.Id,
            Name = cleanName,
            FileName = cleanName,
            ItemType = MediaItemType.VideoFile,
            CanDownload = true,
            DirectDownloadUrl = url
        };

        var spec = new DownloadRequestSpec
        {
            Url = url,
            SuggestedFileName = cleanName,
            RelativeSubfolder = PathSanitizer.SanitizeFileName(profile.DisplayName, "Downloads"),
            Headers = headers
        };

        var result = _downloadManager.EnqueueWithResult(
            profile,
            mediaItem,
            spec,
            DestinationDirectory,
            CreateSubfoldersBySeries,
            SkipExistingCompletedFiles);

        StatusMessage = result.Outcome == EnqueueOutcome.Queued
            ? $"تم التقاط تنزيل مصرح به من المتصفح المدمج وإضافته للقائمة: {cleanName}"
            : $"{cleanName}: {result.ReasonArabic}";
    }

    public void QueueDirectAuthorizedUrl(string url, string suggestedFileName, string? cookieHeader) =>
        QueueDirectAuthorizedUrl(ActiveProfile, url, suggestedFileName, cookieHeader);

    private void RefreshDetectedItemsView()
    {
        DetectedPageItems.Clear();
        if (_detectedItemsByProfile.TryGetValue(ActiveProfile.Id, out var list))
        {
            foreach (var vm in list)
                DetectedPageItems.Add(vm);
        }
        OnPropertyChanged(nameof(SelectionSummaryText));
    }

    private void RefreshActiveSessionStatus()
    {
        var secret = GetProfileSecret(ActiveProfile);
        if (ActiveProfile.Kind == EstirahaKind.EmbyServer)
        {
            ActiveSessionStatusText = !string.IsNullOrWhiteSpace(secret) && !string.IsNullOrWhiteSpace(ActiveProfile.UserId)
                ? "جلسة Emby نشطة (مُلتقطة من المتصفح المدمج)"
                : "سجّل الدخول داخل صفحة Emby في المتصفح المدمج";
        }
        else
        {
            ActiveSessionStatusText = !string.IsNullOrWhiteSpace(secret)
                ? "جلسة البوابة نشطة (Cookies من المتصفح المدمج)"
                : "تصفّح أو سجّل الدخول داخل البوابة في المتصفح المدمج";
        }
    }

    private void SelectAllDetectedInActivePage()
    {
        foreach (var item in DetectedPageItems)
        {
            item.IsSelected = true;
        }
        UpdateSelectionSummary();
    }

    private void ClearAllSelections()
    {
        _crossProfileSelections.Clear();
        _suppressSelectionNotification = true;
        try
        {
            foreach (var list in _detectedItemsByProfile.Values)
            {
                foreach (var vm in list)
                    vm.IsSelected = false;
            }
        }
        finally
        {
            _suppressSelectionNotification = false;
        }

        UpdateSelectionSummary();
    }

    private string BuildSelectionKey(string profileId, string itemId) => $"{profileId}::{itemId}";

    private void UpdateSelectionSummary()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionSummaryText));
        OnPropertyChanged(nameof(CopySeriesButtonLabel));
        OnPropertyChanged(nameof(CopyFolderButtonLabel));
        OnPropertyChanged(nameof(DownloadSelectedButtonLabel));
        CopySeriesAndEpisodesCommand.RaiseCanExecuteChanged();
        CopyFolderCompleteCommand.RaiseCanExecuteChanged();
        DownloadSelectedCommand.RaiseCanExecuteChanged();
    }

    private void BrowseDestinationFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "اختر مجلد الحفظ على الكمبيوتر أو القرص الخارجي",
            InitialDirectory = Directory.Exists(DestinationDirectory)
                ? DestinationDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyComputer)
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            DestinationDirectory = dialog.FolderName;
        }
    }

    private void OpenDestinationFolder()
    {
        if (string.IsNullOrWhiteSpace(DestinationDirectory))
            return;

        Directory.CreateDirectory(DestinationDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = DestinationDirectory,
            UseShellExecute = true
        });
    }

    private void OpenTaskFolder(object? param)
    {
        if (param is not DownloadTaskViewModel vm)
            return;

        var dir = Path.GetDirectoryName(vm.DestinationPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = File.Exists(vm.DestinationPath)
                ? $"/select,\"{vm.DestinationPath}\""
                : $"\"{dir}\"",
            UseShellExecute = true
        });
    }

    private void PauseAllDownloads()
    {
        foreach (var vm in Downloads.Where(d => d.CanPause))
            _downloadManager.Pause(vm.Id);
    }

    private void ResumeAllDownloads()
    {
        foreach (var vm in Downloads.Where(d => d.CanResume))
            _downloadManager.Resume(vm.Id);
    }

    private void CancelAllDownloads() =>
        _downloadManager.CancelAll(deletePartialFiles: true);

    private void ClearCompletedDownloads()
    {
        var finished = Downloads
            .Where(d => d.Status is DownloadStatus.Completed or DownloadStatus.Cancelled)
            .ToList();

        foreach (var item in finished)
        {
            _downloadManager.Remove(item.Id);
            Downloads.Remove(item);
        }
    }

    private void CopyDownloadLog()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(DownloadLogText))
            {
                Clipboard.SetText(DownloadLogText);
                StatusMessage = "تم نسخ سجل التنزيل والأخطاء إلى الحافظة.";
            }
        }
        catch
        {
            // Ignore clipboard lock
        }
    }

    private void ClearDownloadLog()
    {
        DownloadLogText = string.Empty;
        _errorLogCount = 0;
        OnPropertyChanged(nameof(DiagnosticLogTabHeader));
    }

    private void OnDownloadLogAdded(DownloadLogEntry entry)
    {
        _dispatcher.BeginInvoke(() => AppendDiagnosticLogLine(entry.Level, entry.FormattedLine));
    }

    private void AppendDiagnosticLog(string level, string source, string message)
    {
        var entry = new DownloadLogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Level = level,
            Source = source,
            Message = message
        };
        _dispatcher.BeginInvoke(() => AppendDiagnosticLogLine(entry.Level, entry.FormattedLine));
    }

    private void AppendDiagnosticLogLine(string level, string formattedLine)
    {
        if (string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase))
        {
            _errorLogCount++;
            OnPropertyChanged(nameof(DiagnosticLogTabHeader));
        }

        var lines = string.IsNullOrEmpty(DownloadLogText)
            ? new List<string>()
            : DownloadLogText.Split(Environment.NewLine).ToList();

        lines.Add(formattedLine);
        if (lines.Count > 300)
            lines = lines.Skip(lines.Count - 300).ToList();

        DownloadLogText = string.Join(Environment.NewLine, lines);
    }

    private void OnDownloadTaskUpdated(DownloadTaskRecord record)
    {
        _dispatcher.BeginInvoke(() =>
        {
            var existing = Downloads.FirstOrDefault(d => d.Id == record.Id);
            if (existing is null)
                Downloads.Add(new DownloadTaskViewModel(record));
            else
                existing.UpdateFrom(record);

            if (record.Status == DownloadStatus.Completed)
                UpdateFreeSpaceText();
        });
    }

    private void OnBatchProgressUpdated(BatchProgressSnapshot snapshot)
    {
        _dispatcher.BeginInvoke(() =>
        {
            HasDownloadTasks = snapshot.TotalFiles > 0;
            OverallProgressPercentage = snapshot.OverallPercentage;
            OverallProgressText = $"{snapshot.OverallPercentage:0.0}%";

            if (snapshot.TotalFiles == 0)
            {
                OverallFilesSummaryText = "قائمة الانتظار فارغة";
                OverallBytesAndSpeedText = "—";
                return;
            }

            OverallFilesSummaryText =
                $"التقدم الإجمالي: مكتمل {snapshot.CompletedFiles} من {snapshot.TotalFiles} ملف · نشط: {snapshot.ActiveFiles} · في الانتظار: {snapshot.QueuedFiles}" +
                (snapshot.PausedFiles > 0 ? $" · متوقف: {snapshot.PausedFiles}" : string.Empty) +
                (snapshot.FailedFiles > 0 ? $" · فشل: {snapshot.FailedFiles}" : string.Empty);

            var sizePart = snapshot.TotalKnownBytes > 0
                ? $"{FormattingHelper.FormatBytes(snapshot.DownloadedBytes)} / {FormattingHelper.FormatBytes(snapshot.TotalKnownBytes)}"
                : FormattingHelper.FormatBytes(snapshot.DownloadedBytes);

            var speedPart = snapshot.ActiveFiles > 0
                ? $" · السرعة: {FormattingHelper.FormatSpeed(snapshot.CombinedSpeedBytesPerSecond)}"
                : string.Empty;

            var etaPart = snapshot.EstimatedTimeRemaining.HasValue
                ? $" · المتبقي: {FormattingHelper.FormatDuration(snapshot.EstimatedTimeRemaining)}"
                : string.Empty;

            OverallBytesAndSpeedText = sizePart + speedPart + etaPart;
        });
    }

    private void UpdateFreeSpaceText()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(DestinationDirectory))
            {
                FreeSpaceText = "لم يتم اختيار مجلد";
                return;
            }

            var root = Path.GetPathRoot(Path.GetFullPath(DestinationDirectory));
            if (string.IsNullOrWhiteSpace(root))
            {
                FreeSpaceText = string.Empty;
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                FreeSpaceText = $"القرص {root} غير متصل";
                return;
            }

            var driveTypeArabic = drive.DriveType == DriveType.Removable ? "قرص خارجي" : "قرص محلي";
            FreeSpaceText = $"{driveTypeArabic} ({root.TrimEnd('\\')}) — المساحة الحرة: {FormattingHelper.FormatBytes(drive.AvailableFreeSpace)}";
        }
        catch
        {
            FreeSpaceText = string.Empty;
        }
    }

    public void Dispose()
    {
        _expansionCts?.Cancel();
        _expansionCts?.Dispose();
        _downloadManager.Dispose();
        _apiHttpClient.Dispose();
        _downloadHttpClient.Dispose();
    }
}
