using System.Text.RegularExpressions;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.Core.Downloads;

public sealed class BatchExpansionProgress
{
    public string MessageArabic { get; init; } = string.Empty;
    public int ProcessedSelections { get; init; }
    public int TotalSelections { get; init; }
    public int DiscoveredFiles { get; init; }
}

public sealed class ResolvedBatchEntry
{
    public required MediaItem Item { get; init; }
    public required DownloadRequestSpec Spec { get; init; }
}

public sealed class BatchExpansionResult
{
    public List<ResolvedBatchEntry> Entries { get; } = [];
    public int SkippedDuplicatesInSelection { get; set; }
    public List<string> SkippedReasons { get; } = [];
}

/// <summary>
/// Recursively expands library-level selections (multiple Series + Movies + Folders/Seasons)
/// into a unified, deduplicated ordered list of downloadable files with structured folders:
/// - Series:   المسلسلات\{SeriesName}\{SeasonFolder}\{S01E01 - EpisodeName.ext}
/// - Movies:   الأفلام\{MovieFileName}
/// Strictly preserves user session and portal/Emby download permissions.
/// </summary>
public sealed partial class LibraryBatchExpansionService
{
    public const string MoviesFolderName = "الأفلام";
    public const string SeriesFolderName = "المسلسلات";
    private const int MaxRecursionDepth = 5;

    public async Task<BatchExpansionResult> ExpandSelectionAsync(
        IEstirahaConnector connector,
        EstirahaProfile profile,
        string? unprotectedSecret,
        IReadOnlyList<MediaItem> selectedItems,
        IProgress<BatchExpansionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = new BatchExpansionResult();
        var visitedContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < selectedItems.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = selectedItems[i];

            progress?.Report(new BatchExpansionProgress
            {
                MessageArabic = $"جاري تجهيز ({i + 1} من {selectedItems.Count}): {item.Name}...",
                ProcessedSelections = i + 1,
                TotalSelections = selectedItems.Count,
                DiscoveredFiles = result.Entries.Count
            });

            if (item.IsContainer)
            {
                string? seriesContext = item.ItemType == MediaItemType.Series
                    ? item.Name
                    : !string.IsNullOrWhiteSpace(item.SeriesName)
                        ? item.SeriesName
                        : null;

                string? seasonContext = item.ItemType == MediaItemType.Season
                    ? FormatSeasonFolderName(item.SeasonNumber, item.Name)
                    : null;

                await ExpandContainerRecursiveAsync(
                    connector,
                    profile,
                    unprotectedSecret,
                    item,
                    seriesContext,
                    seasonContext,
                    depth: 0,
                    visitedContainers,
                    seenFileKeys,
                    result,
                    progress,
                    i + 1,
                    selectedItems.Count,
                    cancellationToken);
            }
            else
            {
                await TryAddLeafItemAsync(
                    connector,
                    profile,
                    unprotectedSecret,
                    item,
                    seriesContext: !string.IsNullOrWhiteSpace(item.SeriesName) ? item.SeriesName : null,
                    seasonContext: item.SeasonNumber.HasValue ? FormatSeasonFolderName(item.SeasonNumber, null) : null,
                    seenFileKeys,
                    result,
                    cancellationToken);
            }
        }

        progress?.Report(new BatchExpansionProgress
        {
            MessageArabic = $"تم تجهيز {result.Entries.Count} ملفاً للتنزيل.",
            ProcessedSelections = selectedItems.Count,
            TotalSelections = selectedItems.Count,
            DiscoveredFiles = result.Entries.Count
        });

        return result;
    }

    private async Task ExpandContainerRecursiveAsync(
        IEstirahaConnector connector,
        EstirahaProfile profile,
        string? unprotectedSecret,
        MediaItem container,
        string? seriesContext,
        string? seasonContext,
        int depth,
        HashSet<string> visitedContainers,
        HashSet<string> seenFileKeys,
        BatchExpansionResult result,
        IProgress<BatchExpansionProgress>? progress,
        int currentIndex,
        int totalSelections,
        CancellationToken cancellationToken)
    {
        if (depth > MaxRecursionDepth)
            return;

        if (!visitedContainers.Add(container.Id))
            return;

        IReadOnlyList<MediaItem> children;
        try
        {
            children = await connector.GetChildrenAsync(profile, unprotectedSecret, container, cancellationToken);
        }
        catch (Exception ex)
        {
            result.SkippedReasons.Add($"{container.Name}: {ex.Message}");
            return;
        }

        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (child.IsContainer)
            {
                var nextSeries = seriesContext;
                var nextSeason = seasonContext;

                if (child.ItemType == MediaItemType.Series)
                {
                    nextSeries = child.Name;
                    nextSeason = null;
                }
                else if (child.ItemType == MediaItemType.Season)
                {
                    nextSeries ??= !string.IsNullOrWhiteSpace(child.SeriesName) ? child.SeriesName : container.Name;
                    nextSeason = FormatSeasonFolderName(child.SeasonNumber, child.Name);
                }
                else if (child.ItemType == MediaItemType.Folder)
                {
                    // For HTTP web portal folders: treat top folder as series/collection and nested folder as season
                    if (nextSeries is null)
                        nextSeries = child.Name;
                    else if (nextSeason is null)
                        nextSeason = child.Name;
                }

                await ExpandContainerRecursiveAsync(
                    connector,
                    profile,
                    unprotectedSecret,
                    child,
                    nextSeries,
                    nextSeason,
                    depth + 1,
                    visitedContainers,
                    seenFileKeys,
                    result,
                    progress,
                    currentIndex,
                    totalSelections,
                    cancellationToken);
            }
            else
            {
                var effectiveSeries = !string.IsNullOrWhiteSpace(child.SeriesName)
                    ? child.SeriesName
                    : seriesContext;

                var effectiveSeason = child.SeasonNumber.HasValue
                    ? FormatSeasonFolderName(child.SeasonNumber, seasonContext)
                    : seasonContext;

                await TryAddLeafItemAsync(
                    connector,
                    profile,
                    unprotectedSecret,
                    child,
                    effectiveSeries,
                    effectiveSeason,
                    seenFileKeys,
                    result,
                    cancellationToken);

                progress?.Report(new BatchExpansionProgress
                {
                    MessageArabic = $"جاري فحص ({currentIndex} من {totalSelections}): {effectiveSeries ?? container.Name} — تم العثور على {result.Entries.Count} ملف",
                    ProcessedSelections = currentIndex,
                    TotalSelections = totalSelections,
                    DiscoveredFiles = result.Entries.Count
                });
            }
        }
    }

    private static async Task TryAddLeafItemAsync(
        IEstirahaConnector connector,
        EstirahaProfile profile,
        string? unprotectedSecret,
        MediaItem item,
        string? seriesContext,
        string? seasonContext,
        HashSet<string> seenFileKeys,
        BatchExpansionResult result,
        CancellationToken cancellationToken)
    {
        var itemKey = $"{profile.Id}::{item.Id}";
        if (!seenFileKeys.Add(itemKey))
        {
            result.SkippedDuplicatesInSelection++;
            return;
        }

        try
        {
            var rawSpec = await connector.ResolveDownloadRequestAsync(profile, unprotectedSecret, item, cancellationToken);
            if (!seenFileKeys.Add($"URL::{rawSpec.Url}"))
            {
                result.SkippedDuplicatesInSelection++;
                return;
            }

            var organizedSubfolder = BuildOrganizedSubfolder(item, seriesContext, seasonContext, rawSpec.RelativeSubfolder);
            var formattedFileName = BuildStructuredFileName(item, rawSpec.SuggestedFileName);

            var structuredSpec = new DownloadRequestSpec
            {
                Url = rawSpec.Url,
                SuggestedFileName = PathSanitizer.SanitizeFileName(formattedFileName),
                RelativeSubfolder = organizedSubfolder,
                ExpectedSizeBytes = rawSpec.ExpectedSizeBytes ?? item.SizeBytes,
                Headers = rawSpec.Headers
            };

            result.Entries.Add(new ResolvedBatchEntry
            {
                Item = item,
                Spec = structuredSpec
            });
        }
        catch (Exception ex)
        {
            result.SkippedReasons.Add($"{item.Name}: {ex.Message}");
        }
    }

    public static string BuildOrganizedSubfolder(
        MediaItem item,
        string? seriesContext,
        string? seasonContext,
        string? fallbackSubfolder)
    {
        if (item.ItemType == MediaItemType.Movie)
        {
            return MoviesFolderName;
        }

        var seriesName = !string.IsNullOrWhiteSpace(seriesContext)
            ? seriesContext
            : item.SeriesName;

        if (item.ItemType == MediaItemType.Episode || !string.IsNullOrWhiteSpace(seriesName))
        {
            var safeSeries = PathSanitizer.SanitizeFileName(
                string.IsNullOrWhiteSpace(seriesName) ? "مسلسل غير مصنف" : seriesName,
                "Series");

            var seasonFolder = !string.IsNullOrWhiteSpace(seasonContext)
                ? PathSanitizer.SanitizeFileName(seasonContext, "Season 01")
                : FormatSeasonFolderName(item.SeasonNumber, null);

            return Path.Combine(SeriesFolderName, safeSeries, seasonFolder);
        }

        if (!string.IsNullOrWhiteSpace(fallbackSubfolder))
        {
            return fallbackSubfolder;
        }

        return MoviesFolderName;
    }

    public static string FormatSeasonFolderName(int? seasonNumber, string? rawSeasonName)
    {
        if (seasonNumber.HasValue && seasonNumber.Value >= 0)
        {
            return seasonNumber.Value == 0
                ? "حلقات خاصة"
                : $"الموسم {seasonNumber.Value:00}";
        }

        if (!string.IsNullOrWhiteSpace(rawSeasonName))
        {
            return PathSanitizer.SanitizeFileName(rawSeasonName.Trim(), "الموسم 01");
        }

        return "الموسم 01";
    }

    public static string BuildStructuredFileName(MediaItem item, string suggestedFileName)
    {
        var ext = Path.GetExtension(suggestedFileName);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = string.IsNullOrWhiteSpace(item.Container)
                ? ".mkv"
                : "." + item.Container.Split(',')[0].Trim().TrimStart('.');
        }

        if (item.ItemType == MediaItemType.Episode)
        {
            var baseTitle = item.Name.Trim();
            if (item.EpisodeNumber.HasValue && !SeasonEpisodePrefixRegex().IsMatch(baseTitle))
            {
                var seasonNum = item.SeasonNumber ?? 1;
                baseTitle = $"S{seasonNum:00}E{item.EpisodeNumber.Value:00} - {baseTitle}";
            }

            return PathSanitizer.SanitizeFileName(baseTitle + ext);
        }

        if (item.ItemType == MediaItemType.Movie)
        {
            var baseName = item.Name.Trim();
            if (item.ProductionYear.HasValue && !baseName.Contains(item.ProductionYear.Value.ToString()))
            {
                baseName = $"{baseName} ({item.ProductionYear.Value})";
            }

            return PathSanitizer.SanitizeFileName(baseName + ext);
        }

        return PathSanitizer.SanitizeFileName(suggestedFileName);
    }

    [GeneratedRegex(@"^S\d{1,2}E\d{1,3}\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisodePrefixRegex();
}
