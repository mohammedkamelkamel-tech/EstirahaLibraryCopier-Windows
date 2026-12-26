using System.Text.RegularExpressions;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.Core.Downloads;

public enum CopyOperationMode
{
    /// <summary>
    /// Smart library batch mode: Series -> المسلسلات\Series\Season, Movies -> الأفلام, Folders -> mirrored.
    /// </summary>
    AutoSmart = 0,

    /// <summary>
    /// Method 1: Copy Series & All Seasons/Episodes (supports whole series, single season, or specific episodes).
    /// </summary>
    SeriesAndEpisodes = 1,

    /// <summary>
    /// Method 2: Copy Entire Folder recursively preserving exact nested folder tree, original filenames, and order.
    /// </summary>
    FullFolderMirror = 2
}

public sealed class CrossProfileSelectionItem
{
    public required EstirahaProfile Profile { get; init; }
    public required IEstirahaConnector Connector { get; init; }
    public string? UnprotectedSecret { get; init; }
    public required MediaItem Item { get; init; }
}

public sealed class BatchExpansionProgress
{
    public string MessageArabic { get; init; } = string.Empty;
    public int ProcessedSelections { get; init; }
    public int TotalSelections { get; init; }
    public int DiscoveredFiles { get; init; }
}

public sealed class ResolvedBatchEntry
{
    public required EstirahaProfile Profile { get; init; }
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
/// Dual-mode, cross-Estiraha recursive expansion engine supporting:
/// - Method 1 (SeriesAndEpisodes): Expands one or more Series / Seasons / Episodes on Emby or Web Portal
///   into المسلسلات\{SeriesName}\{SeasonFolder}\{EpisodeFile} at original quality.
/// - Method 2 (FullFolderMirror): Mirrors one or more Folders recursively (all nested subfolders,
///   videos, and other permitted files) preserving exact names, hierarchy, and original order.
/// - Cross-Estiraha batches: Combines selections from Estiraha 1 and Estiraha 2 in one unified pass
///   while keeping each Estiraha's session credentials and permissions strictly isolated.
/// </summary>
public sealed partial class LibraryBatchExpansionService
{
    public const string MoviesFolderName = "الأفلام";
    public const string SeriesFolderName = "المسلسلات";
    private const int MaxSeriesDepth = 6;
    private const int MaxFolderMirrorDepth = 20;

    public Task<BatchExpansionResult> ExpandSelectionAsync(
        IEstirahaConnector connector,
        EstirahaProfile profile,
        string? unprotectedSecret,
        IReadOnlyList<MediaItem> selectedItems,
        IProgress<BatchExpansionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        CopyOperationMode mode = CopyOperationMode.AutoSmart)
    {
        var wrapped = selectedItems.Select(item => new CrossProfileSelectionItem
        {
            Profile = profile,
            Connector = connector,
            UnprotectedSecret = unprotectedSecret,
            Item = item
        }).ToList();

        return ExpandMultiProfileSelectionAsync(wrapped, mode, progress, cancellationToken);
    }

    public async Task<BatchExpansionResult> ExpandMultiProfileSelectionAsync(
        IReadOnlyList<CrossProfileSelectionItem> selections,
        CopyOperationMode mode,
        IProgress<BatchExpansionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = new BatchExpansionResult();
        var visitedContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < selections.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = selections[i];
            var item = target.Item;

            try
            {
                var hydrated = await target.Connector.RefreshItemMetadataAsync(
                    target.Profile,
                    target.UnprotectedSecret,
                    item,
                    cancellationToken);
                if (hydrated is not null)
                    item = hydrated;
            }
            catch (Exception ex)
            {
                result.SkippedReasons.Add($"{item.Name} ({target.Profile.DisplayName}): {ex.Message}");
                continue;
            }

            progress?.Report(new BatchExpansionProgress
            {
                MessageArabic = $"جاري تجهيز ({i + 1} من {selections.Count}) من {target.Profile.DisplayName}: {item.Name}...",
                ProcessedSelections = i + 1,
                TotalSelections = selections.Count,
                DiscoveredFiles = result.Entries.Count
            });

            if (mode == CopyOperationMode.FullFolderMirror)
            {
                await ExpandForFullFolderMirrorAsync(
                    target,
                    item,
                    currentMirrorPath: item.IsContainer
                        ? PathSanitizer.SanitizeFileName(item.Name, "Folder")
                        : item.RelativeFolderPath,
                    depth: 0,
                    visitedContainers,
                    seenFileKeys,
                    result,
                    progress,
                    i + 1,
                    selections.Count,
                    cancellationToken);
            }
            else if (mode == CopyOperationMode.SeriesAndEpisodes)
            {
                await ExpandForSeriesModeAsync(
                    target,
                    item,
                    visitedContainers,
                    seenFileKeys,
                    result,
                    progress,
                    i + 1,
                    selections.Count,
                    cancellationToken);
            }
            else
            {
                // AutoSmart: Folders mirror cleanly; Series expand into المسلسلات\Series\Season; Movies go to الأفلام
                if (item.ItemType is MediaItemType.Folder or MediaItemType.Library &&
                    string.IsNullOrWhiteSpace(item.SeriesName))
                {
                    await ExpandForFullFolderMirrorAsync(
                        target,
                        item,
                        currentMirrorPath: PathSanitizer.SanitizeFileName(item.Name, "Folder"),
                        depth: 0,
                        visitedContainers,
                        seenFileKeys,
                        result,
                        progress,
                        i + 1,
                        selections.Count,
                        cancellationToken);
                }
                else
                {
                    await ExpandForSeriesModeAsync(
                        target,
                        item,
                        visitedContainers,
                        seenFileKeys,
                        result,
                        progress,
                        i + 1,
                        selections.Count,
                        cancellationToken);
                }
            }
        }

        progress?.Report(new BatchExpansionProgress
        {
            MessageArabic = $"تم تجهيز {result.Entries.Count} ملفاً للتنزيل.",
            ProcessedSelections = selections.Count,
            TotalSelections = selections.Count,
            DiscoveredFiles = result.Entries.Count
        });

        return result;
    }

    private async Task ExpandForFullFolderMirrorAsync(
        CrossProfileSelectionItem target,
        MediaItem node,
        string currentMirrorPath,
        int depth,
        HashSet<string> visitedContainers,
        HashSet<string> seenFileKeys,
        BatchExpansionResult result,
        IProgress<BatchExpansionProgress>? progress,
        int currentIndex,
        int totalSelections,
        CancellationToken cancellationToken)
    {
        if (depth > MaxFolderMirrorDepth)
            return;

        if (!node.IsContainer)
        {
            await TryAddLeafForFolderMirrorAsync(
                target,
                node,
                currentMirrorPath,
                seenFileKeys,
                result,
                cancellationToken);
            return;
        }

        var containerKey = $"{target.Profile.Id}::MIRROR::{node.Id}";
        if (!visitedContainers.Add(containerKey))
            return;

        IReadOnlyList<MediaItem> children;
        try
        {
            children = await target.Connector.GetChildrenAsync(
                target.Profile,
                target.UnprotectedSecret,
                node,
                cancellationToken);
        }
        catch (Exception ex)
        {
            result.SkippedReasons.Add($"{node.Name} ({target.Profile.DisplayName}): {ex.Message}");
            return;
        }

        // Preserve exact server ordering while recursively mirroring all nested folders and files
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (child.IsContainer)
            {
                var safeChildDir = PathSanitizer.SanitizeFileName(child.Name, "Subfolder");
                var nextMirrorPath = string.IsNullOrWhiteSpace(currentMirrorPath)
                    ? safeChildDir
                    : Path.Combine(currentMirrorPath, safeChildDir);

                await ExpandForFullFolderMirrorAsync(
                    target,
                    child,
                    nextMirrorPath,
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
                await TryAddLeafForFolderMirrorAsync(
                    target,
                    child,
                    currentMirrorPath,
                    seenFileKeys,
                    result,
                    cancellationToken);

                progress?.Report(new BatchExpansionProgress
                {
                    MessageArabic = $"جاري نسخ هيكل المجلد ({currentIndex} من {totalSelections}): {node.Name} — تم اكتشاف {result.Entries.Count} ملف",
                    ProcessedSelections = currentIndex,
                    TotalSelections = totalSelections,
                    DiscoveredFiles = result.Entries.Count
                });
            }
        }
    }

    private static async Task TryAddLeafForFolderMirrorAsync(
        CrossProfileSelectionItem target,
        MediaItem item,
        string mirrorSubfolder,
        HashSet<string> seenFileKeys,
        BatchExpansionResult result,
        CancellationToken cancellationToken)
    {
        var itemKey = $"{target.Profile.Id}::{item.Id}";
        if (!seenFileKeys.Add(itemKey))
        {
            result.SkippedDuplicatesInSelection++;
            return;
        }

        try
        {
            var rawSpec = await target.Connector.ResolveDownloadRequestAsync(
                target.Profile,
                target.UnprotectedSecret,
                item,
                cancellationToken);

            if (!seenFileKeys.Add($"URL::{rawSpec.Url}"))
            {
                result.SkippedDuplicatesInSelection++;
                return;
            }

            // Preserve the EXACT original filename (only sanitizing invalid Windows characters)
            var exactOriginalFileName = !string.IsNullOrWhiteSpace(item.FileName)
                ? item.FileName
                : rawSpec.SuggestedFileName;

            var mirroredSpec = new DownloadRequestSpec
            {
                Url = rawSpec.Url,
                FallbackUrls = rawSpec.FallbackUrls,
                SuggestedFileName = PathSanitizer.SanitizeFileName(exactOriginalFileName),
                RelativeSubfolder = mirrorSubfolder,
                ExpectedSizeBytes = rawSpec.ExpectedSizeBytes ?? item.SizeBytes,
                Headers = rawSpec.Headers
            };

            result.Entries.Add(new ResolvedBatchEntry
            {
                Profile = target.Profile,
                Item = item,
                Spec = mirroredSpec
            });
        }
        catch (Exception ex)
        {
            result.SkippedReasons.Add($"{item.Name} ({target.Profile.DisplayName}): {ex.Message}");
        }
    }

    private async Task ExpandForSeriesModeAsync(
        CrossProfileSelectionItem target,
        MediaItem item,
        HashSet<string> visitedContainers,
        HashSet<string> seenFileKeys,
        BatchExpansionResult result,
        IProgress<BatchExpansionProgress>? progress,
        int currentIndex,
        int totalSelections,
        CancellationToken cancellationToken)
    {
        if (item.IsContainer)
        {
            string? seriesContext = item.ItemType is MediaItemType.Series or MediaItemType.Folder
                ? item.Name
                : !string.IsNullOrWhiteSpace(item.SeriesName)
                    ? item.SeriesName
                    : null;

            string? seasonContext = item.ItemType == MediaItemType.Season
                ? FormatSeasonFolderName(item.SeasonNumber, item.Name)
                : null;

            await ExpandSeriesContainerRecursiveAsync(
                target,
                item,
                seriesContext,
                seasonContext,
                depth: 0,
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
            var seriesCtx = !string.IsNullOrWhiteSpace(item.SeriesName)
                ? item.SeriesName
                : ExtractSeriesNameFromPath(item.RelativeFolderPath);

            var seasonCtx = item.SeasonNumber.HasValue
                ? FormatSeasonFolderName(item.SeasonNumber, null)
                : ExtractSeasonFromPath(item.RelativeFolderPath);

            await TryAddLeafForSeriesModeAsync(
                target,
                item,
                seriesCtx,
                seasonCtx,
                seenFileKeys,
                result,
                cancellationToken);
        }
    }

    private async Task ExpandSeriesContainerRecursiveAsync(
        CrossProfileSelectionItem target,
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
        if (depth > MaxSeriesDepth)
            return;

        var containerKey = $"{target.Profile.Id}::SERIES::{container.Id}";
        if (!visitedContainers.Add(containerKey))
            return;

        IReadOnlyList<MediaItem> children;
        try
        {
            children = await target.Connector.GetChildrenAsync(
                target.Profile,
                target.UnprotectedSecret,
                container,
                cancellationToken);
        }
        catch (Exception ex)
        {
            result.SkippedReasons.Add($"{container.Name} ({target.Profile.DisplayName}): {ex.Message}");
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
                    if (nextSeries is null)
                        nextSeries = child.Name;
                    else if (nextSeason is null)
                        nextSeason = NormalizePortalSeasonName(child.Name);
                    else
                        nextSeason = Path.Combine(nextSeason, PathSanitizer.SanitizeFileName(child.Name, "Sub"));
                }

                await ExpandSeriesContainerRecursiveAsync(
                    target,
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

                await TryAddLeafForSeriesModeAsync(
                    target,
                    child,
                    effectiveSeries,
                    effectiveSeason,
                    seenFileKeys,
                    result,
                    cancellationToken);

                progress?.Report(new BatchExpansionProgress
                {
                    MessageArabic = $"جاري تجهيز المسلسل ({currentIndex} من {totalSelections}): {effectiveSeries ?? container.Name} — تم العثور على {result.Entries.Count} ملف",
                    ProcessedSelections = currentIndex,
                    TotalSelections = totalSelections,
                    DiscoveredFiles = result.Entries.Count
                });
            }
        }
    }

    private static async Task TryAddLeafForSeriesModeAsync(
        CrossProfileSelectionItem target,
        MediaItem item,
        string? seriesContext,
        string? seasonContext,
        HashSet<string> seenFileKeys,
        BatchExpansionResult result,
        CancellationToken cancellationToken)
    {
        var itemKey = $"{target.Profile.Id}::{item.Id}";
        if (!seenFileKeys.Add(itemKey))
        {
            result.SkippedDuplicatesInSelection++;
            return;
        }

        try
        {
            var rawSpec = await target.Connector.ResolveDownloadRequestAsync(
                target.Profile,
                target.UnprotectedSecret,
                item,
                cancellationToken);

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
                FallbackUrls = rawSpec.FallbackUrls,
                SuggestedFileName = PathSanitizer.SanitizeFileName(formattedFileName),
                RelativeSubfolder = organizedSubfolder,
                ExpectedSizeBytes = rawSpec.ExpectedSizeBytes ?? item.SizeBytes,
                Headers = rawSpec.Headers
            };

            result.Entries.Add(new ResolvedBatchEntry
            {
                Profile = target.Profile,
                Item = item,
                Spec = structuredSpec
            });
        }
        catch (Exception ex)
        {
            result.SkippedReasons.Add($"{item.Name} ({target.Profile.DisplayName}): {ex.Message}");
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
                ? PathSanitizer.SanitizeFileName(seasonContext, "الموسم 01")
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
            return NormalizePortalSeasonName(rawSeasonName);
        }

        return "الموسم 01";
    }

    private static string NormalizePortalSeasonName(string rawName)
    {
        var trimmed = rawName.Trim();
        var match = SeasonNumberInTextRegex().Match(trimmed);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int num) && num > 0)
        {
            return $"الموسم {num:00}";
        }

        return PathSanitizer.SanitizeFileName(trimmed, "الموسم 01");
    }

    private static string? ExtractSeriesNameFromPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0] : null;
    }

    private static string? ExtractSeasonFromPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? NormalizePortalSeasonName(parts[1]) : null;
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

    [GeneratedRegex(@"(?:season|الموسم|موسم|s)\s*0*(\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonNumberInTextRegex();
}
