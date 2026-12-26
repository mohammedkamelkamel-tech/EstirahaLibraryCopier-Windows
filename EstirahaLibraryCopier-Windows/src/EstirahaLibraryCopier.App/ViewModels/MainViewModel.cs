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

public enum CatalogFilterMode
{
    All = 0,
    SeriesOnly = 1,
    MoviesOnly = 2
}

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

    private AppSettings _settings;
    private EstirahaProfile _activeProfile;
    private bool _isBusy;
    private string _busyMessage = "جاري تحميل البيانات من الاستراحة...";
    private string _statusMessage = "جاهز — اختر استراحة وقم بتسجيل الدخول لعرض جميع المسلسلات والأفلام.";
    private string _searchQuery = string.Empty;
    private string _destinationDirectory = string.Empty;
    private string _freeSpaceText = string.Empty;
    private bool _createSubfoldersBySeries = true;
    private bool _skipExistingCompletedFiles = true;
    private CatalogFilterMode _filterMode = CatalogFilterMode.All;
    private ConcurrencyOption _selectedConcurrency;

    private double _overallProgressPercentage;
    private string _overallProgressText = "0.0%";
    private string _overallFilesSummaryText = "قائمة الانتظار فارغة";
    private string _overallBytesAndSpeedText = "—";
    private bool _hasDownloadTasks;

    private readonly Stack<MediaItem?> _backStack = new();
    private readonly List<MediaItemViewModel> _loadedItems = [];
    private MediaItem? _currentFolder;
    private bool _isShowingUnifiedCatalog = true;
    private CancellationTokenSource? _expansionCts;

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
            Timeout = TimeSpan.FromSeconds(40)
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
        _activeProfile = Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId) ?? Profiles[0];

        _destinationDirectory = _settings.DefaultDownloadDirectory;
        _createSubfoldersBySeries = _settings.CreateSubfoldersBySeries;
        _skipExistingCompletedFiles = _settings.SkipExistingCompletedFiles;
        UpdateFreeSpaceText();

        RootLibraries = new ObservableCollection<MediaItemViewModel>();
        CurrentItems = new ObservableCollection<MediaItemViewModel>();
        Breadcrumbs = new ObservableCollection<NavigationBreadcrumb>();
        Downloads = new ObservableCollection<DownloadTaskViewModel>();

        RefreshCommand = new AsyncRelayCommand(RefreshCurrentAsync);
        NavigateBackCommand = new AsyncRelayCommand(NavigateBackAsync, () => _backStack.Count > 0);
        NavigateUpCommand = new AsyncRelayCommand(NavigateUpAsync, () => Breadcrumbs.Count > 1);
        NavigateAllCatalogCommand = new AsyncRelayCommand(LoadAllCatalogAsync);
        NavigateRootLibrariesCommand = new AsyncRelayCommand(LoadRootLibrariesViewAsync);
        SearchCommand = new AsyncRelayCommand(ExecuteSearchAsync);
        SetFilterAllCommand = new RelayCommand(() => FilterMode = CatalogFilterMode.All);
        SetFilterSeriesCommand = new RelayCommand(() => FilterMode = CatalogFilterMode.SeriesOnly);
        SetFilterMoviesCommand = new RelayCommand(() => FilterMode = CatalogFilterMode.MoviesOnly);
        SelectAllCommand = new RelayCommand(SelectAllVisible);
        ClearSelectionCommand = new RelayCommand(ClearSelection);
        DownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAsync, () => SelectedCount > 0);
        DownloadEntireLibraryCommand = new AsyncRelayCommand(DownloadEntireLibraryAsync);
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
    }

    public ObservableCollection<EstirahaProfile> Profiles { get; }
    public ObservableCollection<MediaItemViewModel> RootLibraries { get; }
    public ObservableCollection<MediaItemViewModel> CurrentItems { get; }
    public ObservableCollection<NavigationBreadcrumb> Breadcrumbs { get; }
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

            OnPropertyChanged(nameof(IsSecondPortalActive));
            OnPropertyChanged(nameof(ActiveProfileUrl));
            _backStack.Clear();
            _currentFolder = null;
            Breadcrumbs.Clear();
            RootLibraries.Clear();
            _loadedItems.Clear();
            CurrentItems.Clear();
            UpdateSelectionSummary();
            _ = LoadAllCatalogAsync();
        }
    }

    public bool IsSecondPortalActive => ActiveProfile.Kind == EstirahaKind.WebPortal;
    public string ActiveProfileUrl => ActiveProfile.BaseUrl;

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

    public CatalogFilterMode FilterMode
    {
        get => _filterMode;
        set
        {
            if (SetProperty(ref _filterMode, value))
            {
                ApplyFilterToVisibleItems();
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterSeries));
                OnPropertyChanged(nameof(IsFilterMovies));
            }
        }
    }

    public bool IsFilterAll => _filterMode == CatalogFilterMode.All;
    public bool IsFilterSeries => _filterMode == CatalogFilterMode.SeriesOnly;
    public bool IsFilterMovies => _filterMode == CatalogFilterMode.MoviesOnly;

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

    public int SelectedCount => _loadedItems.Count(i => i.IsSelected);

    public string SelectionSummaryText
    {
        get
        {
            var selected = _loadedItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0)
            {
                var seriesCount = _loadedItems.Count(i => i.ItemType == MediaItemType.Series);
                var moviesCount = _loadedItems.Count(i => i.ItemType == MediaItemType.Movie);
                return seriesCount > 0 || moviesCount > 0
                    ? $"المعروض: {CurrentItems.Count} عنصر ({seriesCount} مسلسل · {moviesCount} فيلم)"
                    : $"عدد العناصر: {CurrentItems.Count}";
            }

            var selSeries = selected.Count(i => i.ItemType == MediaItemType.Series);
            var selMovies = selected.Count(i => i.ItemType == MediaItemType.Movie);
            var selOther = selected.Count - selSeries - selMovies;

            var parts = new List<string>();
            if (selSeries > 0) parts.Add($"{selSeries} مسلسل");
            if (selMovies > 0) parts.Add($"{selMovies} فيلم");
            if (selOther > 0) parts.Add($"{selOther} عنصر");

            return $"المحدد: {string.Join(" و ", parts)} (إجمالي {selected.Count})";
        }
    }

    public string DownloadButtonLabel => SelectedCount > 0
        ? $"تنزيل المحدد ({SelectedCount})"
        : "تنزيل المحدد";

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand NavigateBackCommand { get; }
    public AsyncRelayCommand NavigateUpCommand { get; }
    public AsyncRelayCommand NavigateAllCatalogCommand { get; }
    public AsyncRelayCommand NavigateRootLibrariesCommand { get; }
    public AsyncRelayCommand SearchCommand { get; }
    public RelayCommand SetFilterAllCommand { get; }
    public RelayCommand SetFilterSeriesCommand { get; }
    public RelayCommand SetFilterMoviesCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand DownloadSelectedCommand { get; }
    public AsyncRelayCommand DownloadEntireLibraryCommand { get; }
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

    /// <summary>
    /// Loads the unified library-wide catalog (ALL Series + ALL Movies directly on the main screen)
    /// while also populating the sidebar libraries list.
    /// </summary>
    public async Task LoadAllCatalogAsync()
    {
        IsBusy = true;
        BusyMessage = $"جاري جلب جميع المسلسلات والأفلام من {ActiveProfile.DisplayName}...";
        StatusMessage = BusyMessage;

        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);

            var rootsTask = connector.GetRootItemsAsync(ActiveProfile, secret);
            var catalogTask = connector.GetAllCatalogItemsAsync(ActiveProfile, secret);

            var roots = await rootsTask;
            var catalog = await catalogTask;

            _currentFolder = null;
            _isShowingUnifiedCatalog = true;
            _backStack.Clear();
            Breadcrumbs.Clear();
            Breadcrumbs.Add(new NavigationBreadcrumb
            {
                Id = "__ALL_CATALOG__",
                Title = $"{ActiveProfile.DisplayName} — كل المسلسلات والأفلام",
                ItemType = MediaItemType.Library
            });

            RootLibraries.Clear();
            foreach (var item in roots.Where(i => i.IsContainer))
            {
                RootLibraries.Add(new MediaItemViewModel(item));
            }

            PopulateLoadedItems(catalog.Count > 0 ? catalog : roots);

            var seriesCount = _loadedItems.Count(i => i.ItemType == MediaItemType.Series);
            var moviesCount = _loadedItems.Count(i => i.ItemType == MediaItemType.Movie);
            StatusMessage = _loadedItems.Count > 0
                ? $"تم تحميل المكتبة الشاملة: {seriesCount} مسلسل و {moviesCount} فيلم (المجموع {_loadedItems.Count} عنصر). حدّد ما تريد ثم اضغط تنزيل المحدد."
                : $"تم الاتصال بـ {ActiveProfile.DisplayName}، لا توجد عناصر مباشرة في الصفحة الرئيسية.";
        }
        catch (UnauthorizedAccessException ex)
        {
            _loadedItems.Clear();
            CurrentItems.Clear();
            RootLibraries.Clear();
            UpdateSelectionSummary();
            StatusMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _loadedItems.Clear();
            CurrentItems.Clear();
            UpdateSelectionSummary();
            StatusMessage = $"تعذّر تحميل المكتبة: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            RaiseNavCommands();
        }
    }

    public async Task LoadRootLibrariesViewAsync()
    {
        IsBusy = true;
        BusyMessage = $"جاري تحميل مجلدات {ActiveProfile.DisplayName}...";
        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var items = await connector.GetRootItemsAsync(ActiveProfile, secret);

            _currentFolder = null;
            _isShowingUnifiedCatalog = false;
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
                RootLibraries.Add(new MediaItemViewModel(item));

            PopulateLoadedItems(items);
            StatusMessage = $"تم تحميل {items.Count} مكتبة/مجلد رئيسي.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"تعذّر تحميل المجلدات: {ex.Message}";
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
        BusyMessage = $"جاري فتح {itemVm.Name}...";
        StatusMessage = BusyMessage;

        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var children = await connector.GetChildrenAsync(ActiveProfile, secret, itemVm.Model);

            _backStack.Push(_currentFolder);
            _currentFolder = itemVm.Model;
            _isShowingUnifiedCatalog = false;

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

            PopulateLoadedItems(children);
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
        if (crumb.Id == "__ALL_CATALOG__")
        {
            await LoadAllCatalogAsync();
            return;
        }

        if (crumb.Id == "__ROOT__")
        {
            await LoadRootLibrariesViewAsync();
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
            if (_isShowingUnifiedCatalog)
                await LoadAllCatalogAsync();
            else
                await LoadRootLibrariesViewAsync();
            return;
        }

        IsBusy = true;
        BusyMessage = $"جاري تحديث {_currentFolder.Name}...";
        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var children = await connector.GetChildrenAsync(ActiveProfile, secret, _currentFolder);
            PopulateLoadedItems(children);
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
            await LoadAllCatalogAsync();
            return;
        }

        IsBusy = true;
        BusyMessage = $"جاري الرجوع إلى {previous.Name}...";
        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var children = await connector.GetChildrenAsync(ActiveProfile, secret, previous);
            _currentFolder = previous;
            if (Breadcrumbs.Count > 1)
                Breadcrumbs.RemoveAt(Breadcrumbs.Count - 1);

            PopulateLoadedItems(children);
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
        BusyMessage = $"جاري البحث عن \"{SearchQuery}\"...";
        StatusMessage = BusyMessage;

        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            var results = await connector.SearchAsync(ActiveProfile, secret, SearchQuery);
            PopulateLoadedItems(results);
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
        var selectedModels = _loadedItems
            .Where(i => i.IsSelected)
            .Select(i => i.Model)
            .ToList();

        if (selectedModels.Count == 0)
            return;

        await ExpandAndEnqueueBatchAsync(selectedModels, clearSelectionAfter: true);
    }

    private async Task DownloadEntireLibraryAsync()
    {
        var confirm = MessageBox.Show(
            $"سيقوم البرنامج بجلب جميع المسلسلات (بكل مواسمها وحلقاتها) وجميع الأفلام في \"{ActiveProfile.DisplayName}\" وإضافتها إلى قائمة التنزيل الموحدة مع تخطي الملفات المكررة.\n\nهل تريد المتابعة؟",
            "تأكيد تنزيل جميع محتويات المكتبة",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No,
            MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);

        if (confirm != MessageBoxResult.Yes)
            return;

        IReadOnlyList<MediaItem> allCatalog;
        IsBusy = true;
        BusyMessage = "جاري قراءة جميع محتويات المكتبة...";
        try
        {
            var connector = GetConnector(ActiveProfile);
            var secret = GetProfileSecret(ActiveProfile);
            allCatalog = await connector.GetAllCatalogItemsAsync(ActiveProfile, secret);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            StatusMessage = $"تعذّر جلب محتويات المكتبة: {ex.Message}";
            return;
        }
        finally
        {
            IsBusy = false;
        }

        if (allCatalog.Count == 0)
        {
            StatusMessage = "لا توجد مسلسلات أو أفلام متاحة للتنزيل في هذه المكتبة.";
            return;
        }

        await ExpandAndEnqueueBatchAsync(allCatalog, clearSelectionAfter: false);
    }

    private async Task ExpandAndEnqueueBatchAsync(IReadOnlyList<MediaItem> targetItems, bool clearSelectionAfter)
    {
        if (string.IsNullOrWhiteSpace(DestinationDirectory))
        {
            BrowseDestinationFolder();
            if (string.IsNullOrWhiteSpace(DestinationDirectory))
                return;
        }

        var connector = GetConnector(ActiveProfile);
        var secret = GetProfileSecret(ActiveProfile);

        _expansionCts?.Cancel();
        _expansionCts?.Dispose();
        _expansionCts = new CancellationTokenSource();

        IsBusy = true;
        BusyMessage = $"جاري فحص وتجهيز {targetItems.Count} عنصر محدد (المواسم والحلقات والأفلام)...";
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

            var expansion = await _expansionService.ExpandSelectionAsync(
                connector,
                ActiveProfile,
                secret,
                targetItems,
                progress,
                _expansionCts.Token);

            selectionDupCount = expansion.SkippedDuplicatesInSelection;
            skippedReasons = expansion.SkippedReasons;

            foreach (var entry in expansion.Entries)
            {
                var outcome = _downloadManager.EnqueueWithResult(
                    ActiveProfile,
                    entry.Item,
                    entry.Spec,
                    DestinationDirectory,
                    CreateSubfoldersBySeries,
                    SkipExistingCompletedFiles);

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
            StatusMessage = "تم إلغاء عملية تجهيز التنزيل الجماعي.";
            return;
        }
        catch (Exception ex)
        {
            StatusMessage = $"حدث خطأ أثناء تجهيز القائمة: {ex.Message}";
            return;
        }
        finally
        {
            IsBusy = false;
            BusyMessage = "جاري تحميل البيانات من الاستراحة...";
        }

        if (clearSelectionAfter)
        {
            ClearSelection();
        }

        var summaryParts = new List<string> { $"تمت إضافة {queuedCount} ملفاً إلى قائمة التنزيل الموحدة" };
        var totalSkippedDup = duplicateQueueCount + existingDiskCount + selectionDupCount;
        if (totalSkippedDup > 0)
        {
            summaryParts.Add($"تم منع/تخطي {totalSkippedDup} ملف مكرر أو موجود مسبقاً");
        }
        if (skippedReasons.Count > 0)
        {
            summaryParts.Add($"تعذّر إدراج {skippedReasons.Count} ملف ({skippedReasons[0]})");
        }

        StatusMessage = string.Join(" · ", summaryParts) + ".";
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
            RelativeSubfolder = Path.Combine(
                LibraryBatchExpansionService.MoviesFolderName,
                PathSanitizer.SanitizeFileName(ActiveProfile.DisplayName, "Portal")),
            Headers = headers
        };

        var result = _downloadManager.EnqueueWithResult(
            ActiveProfile,
            mediaItem,
            spec,
            DestinationDirectory,
            CreateSubfoldersBySeries,
            SkipExistingCompletedFiles);

        StatusMessage = result.Outcome == EnqueueOutcome.Queued
            ? $"تم التقاط تنزيل مصرح به من البوابة وإضافته للقائمة: {cleanName}"
            : $"{cleanName}: {result.ReasonArabic}";
    }

    private void PopulateLoadedItems(IReadOnlyList<MediaItem> items)
    {
        _loadedItems.Clear();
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
            _loadedItems.Add(vm);
        }

        ApplyFilterToVisibleItems();
        UpdateSelectionSummary();
    }

    private void ApplyFilterToVisibleItems()
    {
        CurrentItems.Clear();
        IEnumerable<MediaItemViewModel> filtered = _filterMode switch
        {
            CatalogFilterMode.SeriesOnly => _loadedItems.Where(i =>
                i.ItemType is MediaItemType.Series or MediaItemType.Season or MediaItemType.Episode),
            CatalogFilterMode.MoviesOnly => _loadedItems.Where(i =>
                i.ItemType is MediaItemType.Movie or MediaItemType.VideoFile),
            _ => _loadedItems
        };

        foreach (var vm in filtered)
        {
            CurrentItems.Add(vm);
        }

        OnPropertyChanged(nameof(SelectionSummaryText));
    }

    private void SelectAllVisible()
    {
        foreach (var item in CurrentItems)
        {
            item.IsSelected = true;
        }
        UpdateSelectionSummary();
    }

    private void ClearSelection()
    {
        foreach (var item in _loadedItems)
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

    private void CancelAllDownloads()
    {
        _downloadManager.CancelAll(deletePartialFiles: true);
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
                Downloads.Add(new DownloadTaskViewModel(record));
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

    private void RaiseNavCommands()
    {
        NavigateBackCommand.RaiseCanExecuteChanged();
        NavigateUpCommand.RaiseCanExecuteChanged();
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
