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
using Microsoft.Win32;

namespace EstirahaLibraryCopier.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly HttpClient _apiHttpClient;
    private readonly HttpClient _downloadHttpClient;
    private readonly EmbyConnector _embyConnector;
    private readonly HttpPortalConnector _portalConnector;
    private readonly PortalInspectorService _portalInspector;
    private readonly ResumableDownloadManager _downloadManager;
    private readonly Dispatcher _dispatcher;

    private AppSettings _settings;
    private EstirahaProfile _activeProfile;
    private bool _isBusy;
    private string _statusMessage = "جاهز — اختر استراحة وقم بتسجيل الدخول لعرض المكتبة.";
    private string _searchQuery = string.Empty;
    private string _destinationDirectory = string.Empty;
    private string _freeSpaceText = string.Empty;
    private bool _createSubfoldersBySeries = true;

    private readonly Stack<MediaItem?> _backStack = new();
    private MediaItem? _currentFolder;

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
            Timeout = TimeSpan.FromSeconds(30)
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

        _settings = _settingsStore.Load();
        _downloadManager = new ResumableDownloadManager(_downloadHttpClient, _settings.MaxConcurrentDownloads);
        _downloadManager.TaskUpdated += OnDownloadTaskUpdated;

        Profiles = new ObservableCollection<EstirahaProfile>(_settings.Profiles);
        _activeProfile = Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId) ?? Profiles[0];

        _destinationDirectory = _settings.DefaultDownloadDirectory;
        _createSubfoldersBySeries = _settings.CreateSubfoldersBySeries;
        UpdateFreeSpaceText();

        RootLibraries = new ObservableCollection<MediaItemViewModel>();
        CurrentItems = new ObservableCollection<MediaItemViewModel>();
        Breadcrumbs = new ObservableCollection<NavigationBreadcrumb>();
        Downloads = new ObservableCollection<DownloadTaskViewModel>();

        RefreshCommand = new AsyncRelayCommand(RefreshCurrentAsync);
        NavigateBackCommand = new AsyncRelayCommand(NavigateBackAsync, () => _backStack.Count > 0);
        NavigateUpCommand = new AsyncRelayCommand(NavigateUpAsync, () => Breadcrumbs.Count > 1);
        NavigateRootCommand = new AsyncRelayCommand(LoadRootAsync);
        SearchCommand = new AsyncRelayCommand(ExecuteSearchAsync);
        SelectAllCommand = new RelayCommand(SelectAllDownloadable);
        ClearSelectionCommand = new RelayCommand(ClearSelection);
        DownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAsync, () => SelectedCount > 0);
        BrowseDestinationCommand = new RelayCommand(BrowseDestinationFolder);
        OpenDestinationFolderCommand = new RelayCommand(OpenDestinationFolder);
        PauseDownloadCommand = new RelayCommand(p => { if (p is DownloadTaskViewModel vm) _downloadManager.Pause(vm.Id); });
        ResumeDownloadCommand = new RelayCommand(p => { if (p is DownloadTaskViewModel vm) _downloadManager.Resume(vm.Id); });
        CancelDownloadCommand = new RelayCommand(p => { if (p is DownloadTaskViewModel vm) _downloadManager.Cancel(vm.Id, deletePartialFile: true); });
        OpenTaskFolderCommand = new RelayCommand(OpenTaskFolder);
        PauseAllDownloadsCommand = new RelayCommand(PauseAllDownloads);
        ResumeAllDownloadsCommand = new RelayCommand(ResumeAllDownloads);
        ClearCompletedDownloadsCommand = new RelayCommand(ClearCompletedDownloads);
    }

    public ObservableCollection<EstirahaProfile> Profiles { get; }
    public ObservableCollection<MediaItemViewModel> RootLibraries { get; }
    public ObservableCollection<MediaItemViewModel> CurrentItems { get; }
    public ObservableCollection<NavigationBreadcrumb> Breadcrumbs { get; }
    public ObservableCollection<DownloadTaskViewModel> Downloads { get; }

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

            OnPropertyChanged(nameof(IsSecondPortalActive));
            OnPropertyChanged(nameof(ActiveProfileUrl));
            _backStack.Clear();
            _currentFolder = null;
            Breadcrumbs.Clear();
            RootLibraries.Clear();
            CurrentItems.Clear();
            UpdateSelectionSummary();
            _ = LoadRootAsync();
        }
    }

    public bool IsSecondPortalActive => ActiveProfile.Kind == EstirahaKind.WebPortal;
    public string ActiveProfileUrl => ActiveProfile.BaseUrl;

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set => SetProperty(ref _searchQuery, value);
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

    public int SelectedCount => CurrentItems.Count(i => i.IsSelected);

    public string SelectionSummaryText
    {
        get
        {
            var selected = CurrentItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0)
                return $"عدد العناصر: {CurrentItems.Count}";

            var knownBytes = selected.Where(i => i.Model.SizeBytes.HasValue).Sum(i => i.Model.SizeBytes!.Value);
            return knownBytes > 0
                ? $"المحدد: {selected.Count} ملف ({FormattingHelper.FormatBytes(knownBytes)})"
                : $"المحدد: {selected.Count} عنصر";
        }
    }

    public string DownloadButtonLabel => SelectedCount > 0
        ? $"تنزيل المحدد ({SelectedCount})"
        : "تنزيل المحدد";

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand NavigateBackCommand { get; }
    public AsyncRelayCommand NavigateUpCommand { get; }
    public AsyncRelayCommand NavigateRootCommand { get; }
    public AsyncRelayCommand SearchCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand DownloadSelectedCommand { get; }
    public RelayCommand BrowseDestinationCommand { get; }
    public RelayCommand OpenDestinationFolderCommand { get; }
    public RelayCommand PauseDownloadCommand { get; }
    public RelayCommand ResumeDownloadCommand { get; }
    public RelayCommand CancelDownloadCommand { get; }
    public RelayCommand OpenTaskFolderCommand { get; }
    public RelayCommand PauseAllDownloadsCommand { get; }
    public RelayCommand ResumeAllDownloadsCommand { get; }
    public RelayCommand ClearCompletedDownloadsCommand { get; }

    public IEstirahaConnector GetConnector(EstirahaProfile profile) =>
        profile.Kind == EstirahaKind.EmbyServer ? _embyConnector : _portalConnector;

    public string GetProfileSecret(EstirahaProfile profile) =>
        _settingsStore.GetProfileSecret(profile);

    public void SaveProfileChanges(EstirahaProfile profile, string? newSecretOrNull)
    {
        if (newSecretOrNull is not null)
        {
            _settingsStore.SetProfileSecret(profile, newSecretOrNull);
        }

        _settingsStore.Save(_settings);
        OnPropertyChanged(nameof(ActiveProfileUrl));
        OnPropertyChanged(nameof(IsSecondPortalActive));
    }

    public async Task LoadRootAsync()
    {
        IsBusy = true;
        StatusMessage = $"جاري الاتصال بـ {ActiveProfile.DisplayName}...";

        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var items = await connector.GetRootItemsAsync(ActiveProfile, secret);

            _currentFolder = null;
            _backStack.Clear();
            Breadcrumbs.Clear();
            Breadcrumbs.Add(new NavigationBreadcrumb
            {
                Id = "__ROOT__",
                Title = ActiveProfile.DisplayName,
                ItemType = MediaItemType.Library
            });

            RootLibraries.Clear();
            foreach (var item in items.Where(i => i.IsContainer))
            {
                RootLibraries.Add(new MediaItemViewModel(item));
            }

            PopulateCurrentItems(items);
            StatusMessage = items.Count > 0
                ? $"تم تحميل {items.Count} عنصر من {ActiveProfile.DisplayName}."
                : $"تم الاتصال بـ {ActiveProfile.DisplayName}، لا توجد عناصر مباشرة في الصفحة الرئيسية.";
        }
        catch (UnauthorizedAccessException ex)
        {
            CurrentItems.Clear();
            RootLibraries.Clear();
            UpdateSelectionSummary();
            StatusMessage = ex.Message;
        }
        catch (Exception ex)
        {
            CurrentItems.Clear();
            UpdateSelectionSummary();
            StatusMessage = $"تعذّر تحميل المحتوى: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            RaiseNavCommands();
        }
    }

    public async Task OpenItemAsync(MediaItemViewModel itemVm)
    {
        if (!itemVm.IsContainer)
            return;

        IsBusy = true;
        StatusMessage = $"جاري فتح {itemVm.Name}...";

        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var children = await connector.GetChildrenAsync(ActiveProfile, secret, itemVm.Model);

            _backStack.Push(_currentFolder);
            _currentFolder = itemVm.Model;

            // Update breadcrumb trail
            var existingIndex = -1;
            for (int i = 0; i < Breadcrumbs.Count; i++)
            {
                if (Breadcrumbs[i].Id == itemVm.Id)
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                while (Breadcrumbs.Count > existingIndex + 1)
                    Breadcrumbs.RemoveAt(Breadcrumbs.Count - 1);
            }
            else
            {
                Breadcrumbs.Add(new NavigationBreadcrumb
                {
                    Id = itemVm.Id,
                    Title = itemVm.Name,
                    ItemType = itemVm.ItemType
                });
            }

            PopulateCurrentItems(children);
            StatusMessage = $"المجلد: {itemVm.Name} — {children.Count} عنصر.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"تعذّر فتح {itemVm.Name}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            RaiseNavCommands();
        }
    }

    public async Task NavigateToBreadcrumbAsync(NavigationBreadcrumb crumb)
    {
        if (crumb.Id == "__ROOT__")
        {
            await LoadRootAsync();
            return;
        }

        var idx = Breadcrumbs.IndexOf(crumb);
        if (idx < 0) return;

        while (Breadcrumbs.Count > idx + 1)
            Breadcrumbs.RemoveAt(Breadcrumbs.Count - 1);

        var targetModel = new MediaItem
        {
            Id = crumb.Id,
            ProfileId = ActiveProfile.Id,
            Name = crumb.Title,
            ItemType = crumb.ItemType
        };

        await OpenItemAsync(new MediaItemViewModel(targetModel));
    }

    private async Task RefreshCurrentAsync()
    {
        if (_currentFolder is null)
        {
            await LoadRootAsync();
            return;
        }

        IsBusy = true;
        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var children = await connector.GetChildrenAsync(ActiveProfile, secret, _currentFolder);
            PopulateCurrentItems(children);
            StatusMessage = $"تم تحديث {_currentFolder.Name} ({children.Count} عنصر).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"تعذّر التحديث: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task NavigateBackAsync()
    {
        if (_backStack.Count == 0)
            return;

        var previous = _backStack.Pop();
        if (previous is null)
        {
            await LoadRootAsync();
            return;
        }

        IsBusy = true;
        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var children = await connector.GetChildrenAsync(ActiveProfile, secret, previous);
            _currentFolder = previous;
            if (Breadcrumbs.Count > 1)
                Breadcrumbs.RemoveAt(Breadcrumbs.Count - 1);

            PopulateCurrentItems(children);
            StatusMessage = $"تم الرجوع إلى {previous.Name}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"تعذّر الرجوع: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            RaiseNavCommands();
        }
    }

    private async Task NavigateUpAsync()
    {
        if (Breadcrumbs.Count <= 1)
            return;

        var parentCrumb = Breadcrumbs[Breadcrumbs.Count - 2];
        await NavigateToBreadcrumbAsync(parentCrumb);
    }

    private async Task ExecuteSearchAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            await RefreshCurrentAsync();
            return;
        }

        IsBusy = true;
        StatusMessage = $"جاري البحث عن \"{SearchQuery}\" في {ActiveProfile.DisplayName}...";

        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var results = await connector.SearchAsync(ActiveProfile, secret, SearchQuery);
            PopulateCurrentItems(results);
            StatusMessage = $"نتائج البحث عن \"{SearchQuery}\": {results.Count} عنصر.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"تعذّر البحث: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DownloadSelectedAsync()
    {
        if (string.IsNullOrWhiteSpace(DestinationDirectory))
        {
            BrowseDestinationFolder();
            if (string.IsNullOrWhiteSpace(DestinationDirectory))
                return;
        }

        var selectedItems = CurrentItems.Where(i => i.IsSelected).ToList();
        if (selectedItems.Count == 0)
            return;

        var connector = GetConnector(ActiveProfile);
        var secret = GetProfileSecret(ActiveProfile);

        int queuedCount = 0;
        var skippedReasons = new List<string>();

        IsBusy = true;
        try
        {
            foreach (var vm in selectedItems)
            {
                if (vm.IsContainer)
                {
                    // Expand one level if the user selected a Season/Folder containing episodes/files
                    var children = await connector.GetChildrenAsync(ActiveProfile, secret, vm.Model);
                    foreach (var child in children.Where(c => !c.IsContainer))
                    {
                        if (TryQueueItem(connector, secret, child, out var reason))
                            queuedCount++;
                        else if (!string.IsNullOrWhiteSpace(reason))
                            skippedReasons.Add($"{child.Name}: {reason}");
                    }
                }
                else
                {
                    if (TryQueueItem(connector, secret, vm.Model, out var reason))
                        queuedCount++;
                    else if (!string.IsNullOrWhiteSpace(reason))
                        skippedReasons.Add($"{vm.Name}: {reason}");
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        ClearSelection();
        StatusMessage = skippedReasons.Count == 0
            ? $"تمت إضافة {queuedCount} ملف إلى قائمة التنزيل."
            : $"تمت إضافة {queuedCount} ملف، وتعذّر إضافة {skippedReasons.Count} ملف ({skippedReasons[0]}).";
    }

    public void QueueDirectAuthorizedUrl(string url, string suggestedFileName, string? cookieHeader)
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

        var cleanName = PathSanitizer.SanitizeFileName(suggestedFileName, "portal_download.mp4");
        var mediaItem = new MediaItem
        {
            Id = url,
            ProfileId = ActiveProfile.Id,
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
            RelativeSubfolder = PathSanitizer.SanitizeFileName(ActiveProfile.DisplayName, "Portal"),
            Headers = headers
        };

        _downloadManager.Enqueue(
            ActiveProfile,
            mediaItem,
            spec,
            DestinationDirectory,
            CreateSubfoldersBySeries,
            _settings.SkipExistingCompletedFiles);

        StatusMessage = $"تم التقاط تنزيل مصرح به من البوابة وإضافته للقائمة: {cleanName}";
    }

    private bool TryQueueItem(IEstirahaConnector connector, string secret, MediaItem item, out string errorReason)
    {
        errorReason = string.Empty;
        try
        {
            var spec = connector.ResolveDownloadRequestAsync(ActiveProfile, secret, item).GetAwaiter().GetResult();
            _downloadManager.Enqueue(
                ActiveProfile,
                item,
                spec,
                DestinationDirectory,
                CreateSubfoldersBySeries,
                _settings.SkipExistingCompletedFiles);
            return true;
        }
        catch (Exception ex)
        {
            errorReason = ex.Message;
            return false;
        }
    }

    private void PopulateCurrentItems(IReadOnlyList<MediaItem> items)
    {
        CurrentItems.Clear();
        foreach (var item in items)
        {
            var vm = new MediaItemViewModel(item);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MediaItemViewModel.IsSelected))
                {
                    UpdateSelectionSummary();
                }
            };
            CurrentItems.Add(vm);
        }

        UpdateSelectionSummary();
    }

    private void SelectAllDownloadable()
    {
        foreach (var item in CurrentItems)
        {
            if (item.CanDownload || item.ItemType == MediaItemType.Season)
                item.IsSelected = true;
        }
        UpdateSelectionSummary();
    }

    private void ClearSelection()
    {
        foreach (var item in CurrentItems)
        {
            item.IsSelected = false;
        }
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionSummaryText));
        OnPropertyChanged(nameof(DownloadButtonLabel));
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

    private void OnDownloadTaskUpdated(DownloadTaskRecord record)
    {
        _dispatcher.BeginInvoke(() =>
        {
            var existing = Downloads.FirstOrDefault(d => d.Id == record.Id);
            if (existing is null)
            {
                Downloads.Insert(0, new DownloadTaskViewModel(record));
            }
            else
            {
                existing.UpdateFrom(record);
            }

            if (record.Status == DownloadStatus.Completed)
            {
                UpdateFreeSpaceText();
            }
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

    private void RaiseNavCommands()
    {
        NavigateBackCommand.RaiseCanExecuteChanged();
        NavigateUpCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        _downloadManager.Dispose();
        _apiHttpClient.Dispose();
        _downloadHttpClient.Dispose();
    }
}
