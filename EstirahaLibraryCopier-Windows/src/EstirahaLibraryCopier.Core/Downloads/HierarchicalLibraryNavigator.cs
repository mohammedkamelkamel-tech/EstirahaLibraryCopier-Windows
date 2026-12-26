using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Models;

namespace EstirahaLibraryCopier.Core.Downloads;

public sealed class ExplorerNavigationSnapshot
{
    public required string ProfileId { get; init; }
    public required int DepthLevel { get; init; }
    public required string DepthDescriptionArabic { get; init; }
    public MediaItem? CurrentFolder { get; init; }
    public required IReadOnlyList<NavigationBreadcrumb> Breadcrumbs { get; init; }
    public required IReadOnlyList<MediaItem> Items { get; init; }
    public bool CanGoBack => Breadcrumbs.Count > 1;
}

/// <summary>
/// Thread-safe, async, multi-level hierarchical library & folder navigator supporting unlimited depth:
/// Level 1 (Root Sections) -> Level 2 (Subsections) -> Level 3 (Folders/Seasons) -> Level 4+ (Nested Subfolders & Files)
/// independently for BOTH Estiraha 1 (Emby) and Estiraha 2 (Web Portal).
/// Every network request enforces an explicit timeout and supports cancellation without ever blocking the UI thread.
/// </summary>
public sealed class HierarchicalLibraryNavigator
{
    private sealed class ProfileNavState
    {
        public List<MediaItem> Stack { get; } = [];
        public IReadOnlyList<MediaItem> LastItems { get; set; } = [];
    }

    private readonly Dictionary<string, ProfileNavState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _stateLock = new();

    public TimeSpan DefaultRequestTimeout { get; set; } = TimeSpan.FromSeconds(25);

    public async Task<ExplorerNavigationSnapshot> LoadRootAsync(
        EstirahaProfile profile,
        IEstirahaConnector connector,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        using var linkedCts = CreateTimeoutCts(profile, cancellationToken);
        var items = await Task.Run(
            () => connector.GetRootItemsAsync(profile, unprotectedSecret, linkedCts.Token),
            linkedCts.Token).ConfigureAwait(false);

        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            state.Stack.Clear();
            state.LastItems = items;
            return BuildSnapshotLocked(profile, state);
        }
    }

    public async Task<ExplorerNavigationSnapshot> OpenFolderAsync(
        EstirahaProfile profile,
        IEstirahaConnector connector,
        string? unprotectedSecret,
        MediaItem folderItem,
        CancellationToken cancellationToken = default)
    {
        if (!folderItem.IsContainer)
            throw new InvalidOperationException("العنصر المحدد هو ملف وليس مجلداً قابلاً للفتح.");

        using var linkedCts = CreateTimeoutCts(profile, cancellationToken);
        var children = await Task.Run(
            () => connector.GetChildrenAsync(profile, unprotectedSecret, folderItem, linkedCts.Token),
            linkedCts.Token).ConfigureAwait(false);

        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            // Avoid pushing duplicate consecutive entries
            if (state.Stack.Count == 0 ||
                !string.Equals(state.Stack[^1].Id, folderItem.Id, StringComparison.OrdinalIgnoreCase))
            {
                state.Stack.Add(folderItem);
            }
            state.LastItems = children;
            return BuildSnapshotLocked(profile, state);
        }
    }

    public async Task<ExplorerNavigationSnapshot> NavigateBackAsync(
        EstirahaProfile profile,
        IEstirahaConnector connector,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        MediaItem? targetParent;
        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            if (state.Stack.Count <= 1)
            {
                targetParent = null;
            }
            else
            {
                targetParent = state.Stack[^2];
            }
        }

        if (targetParent is null)
        {
            return await LoadRootAsync(profile, connector, unprotectedSecret, cancellationToken).ConfigureAwait(false);
        }

        using var linkedCts = CreateTimeoutCts(profile, cancellationToken);
        var children = await Task.Run(
            () => connector.GetChildrenAsync(profile, unprotectedSecret, targetParent, linkedCts.Token),
            linkedCts.Token).ConfigureAwait(false);

        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            if (state.Stack.Count > 0)
                state.Stack.RemoveAt(state.Stack.Count - 1);
            state.LastItems = children;
            return BuildSnapshotLocked(profile, state);
        }
    }

    public async Task<ExplorerNavigationSnapshot> NavigateToBreadcrumbAsync(
        EstirahaProfile profile,
        IEstirahaConnector connector,
        string? unprotectedSecret,
        int breadcrumbIndex,
        CancellationToken cancellationToken = default)
    {
        if (breadcrumbIndex <= 0)
        {
            return await LoadRootAsync(profile, connector, unprotectedSecret, cancellationToken).ConfigureAwait(false);
        }

        MediaItem? targetFolder;
        int stackTargetLength;
        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            stackTargetLength = Math.Clamp(breadcrumbIndex, 1, state.Stack.Count);
            targetFolder = stackTargetLength > 0 ? state.Stack[stackTargetLength - 1] : null;
        }

        if (targetFolder is null)
        {
            return await LoadRootAsync(profile, connector, unprotectedSecret, cancellationToken).ConfigureAwait(false);
        }

        using var linkedCts = CreateTimeoutCts(profile, cancellationToken);
        var children = await Task.Run(
            () => connector.GetChildrenAsync(profile, unprotectedSecret, targetFolder, linkedCts.Token),
            linkedCts.Token).ConfigureAwait(false);

        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            while (state.Stack.Count > stackTargetLength)
                state.Stack.RemoveAt(state.Stack.Count - 1);
            state.LastItems = children;
            return BuildSnapshotLocked(profile, state);
        }
    }

    public async Task<ExplorerNavigationSnapshot> RefreshCurrentAsync(
        EstirahaProfile profile,
        IEstirahaConnector connector,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        MediaItem? current;
        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            current = state.Stack.Count > 0 ? state.Stack[^1] : null;
        }

        if (current is null)
        {
            return await LoadRootAsync(profile, connector, unprotectedSecret, cancellationToken).ConfigureAwait(false);
        }

        using var linkedCts = CreateTimeoutCts(profile, cancellationToken);
        var children = await Task.Run(
            () => connector.GetChildrenAsync(profile, unprotectedSecret, current, linkedCts.Token),
            linkedCts.Token).ConfigureAwait(false);

        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            state.LastItems = children;
            return BuildSnapshotLocked(profile, state);
        }
    }

    public ExplorerNavigationSnapshot GetCachedSnapshot(EstirahaProfile profile)
    {
        lock (_stateLock)
        {
            var state = GetOrCreateStateLocked(profile.Id);
            return BuildSnapshotLocked(profile, state);
        }
    }

    public MediaItem? GetCurrentOpenFolder(string profileId)
    {
        lock (_stateLock)
        {
            if (_states.TryGetValue(profileId, out var state) && state.Stack.Count > 0)
                return state.Stack[^1];
            return null;
        }
    }

    private CancellationTokenSource CreateTimeoutCts(EstirahaProfile profile, CancellationToken external)
    {
        var profileTimeout = profile.TimeoutSeconds > 0
            ? TimeSpan.FromSeconds(Math.Clamp(profile.TimeoutSeconds, 1, 90))
            : DefaultRequestTimeout;
        var effectiveTimeout = DefaultRequestTimeout < profileTimeout ? DefaultRequestTimeout : profileTimeout;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        cts.CancelAfter(effectiveTimeout);
        return cts;
    }

    private ProfileNavState GetOrCreateStateLocked(string profileId)
    {
        if (!_states.TryGetValue(profileId, out var state))
        {
            state = new ProfileNavState();
            _states[profileId] = state;
        }
        return state;
    }

    private static ExplorerNavigationSnapshot BuildSnapshotLocked(EstirahaProfile profile, ProfileNavState state)
    {
        var breadcrumbs = new List<NavigationBreadcrumb>
        {
            new()
            {
                Id = "__ROOT__",
                Title = "الأقسام الرئيسية",
                ItemType = MediaItemType.Library
            }
        };

        foreach (var node in state.Stack)
        {
            breadcrumbs.Add(new NavigationBreadcrumb
            {
                Id = node.Id,
                Title = node.Name,
                ItemType = node.ItemType
            });
        }

        int depth = state.Stack.Count + 1;
        var depthLabel = depth switch
        {
            1 => "المستوى 1: الأقسام الرئيسية",
            2 => "المستوى 2: الأقسام الفرعية",
            3 => "المستوى 3: المجلدات الداخلية",
            _ => $"المستوى {depth}: مجلدات وملفات متداخلة"
        };

        return new ExplorerNavigationSnapshot
        {
            ProfileId = profile.Id,
            DepthLevel = depth,
            DepthDescriptionArabic = depthLabel,
            CurrentFolder = state.Stack.Count > 0 ? state.Stack[^1] : null,
            Breadcrumbs = breadcrumbs,
            Items = state.LastItems
        };
    }
}
