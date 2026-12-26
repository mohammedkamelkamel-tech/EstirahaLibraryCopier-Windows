namespace EstirahaLibraryCopier.Core.Models;

public enum MediaItemType
{
    Library = 0,
    Folder = 1,
    Movie = 2,
    Series = 3,
    Season = 4,
    Episode = 5,
    VideoFile = 6,
    Subtitle = 7,
    OtherFile = 8
}

/// <summary>
/// Unified media entry displayed in the Windows Explorer-style file view.
/// </summary>
public sealed class MediaItem
{
    public string Id { get; set; } = string.Empty;
    public string ProfileId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public MediaItemType ItemType { get; set; } = MediaItemType.OtherFile;
    public string? ParentId { get; set; }
    public string RelativeFolderPath { get; set; } = string.Empty;

    public long? SizeBytes { get; set; }
    public int? ProductionYear { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? ChildCount { get; set; }
    public string SeriesName { get; set; } = string.Empty;
    public string Container { get; set; } = string.Empty;
    public string MediaSourceId { get; set; } = string.Empty;
    public string Resolution { get; set; } = string.Empty;
    public TimeSpan? Duration { get; set; }

    public bool IsContainer =>
        ItemType is MediaItemType.Library
            or MediaItemType.Folder
            or MediaItemType.Series
            or MediaItemType.Season;

    /// <summary>
    /// True only when the server explicitly permits downloading this item for the signed-in account.
    /// </summary>
    public bool CanDownload { get; set; }

    /// <summary>
    /// Direct authorized download URL (for HTTP portals or resolved Emby download endpoint).
    /// </summary>
    public string? DirectDownloadUrl { get; set; }

    /// <summary>
    /// Optional status note (e.g., "التنزيل غير مفعّل لهذا الحساب على الخادم").
    /// </summary>
    public string PermissionNote { get; set; } = string.Empty;

    public string GetArabicTypeLabel() => ItemType switch
    {
        MediaItemType.Library => "مكتبة",
        MediaItemType.Folder => "مجلد",
        MediaItemType.Movie => "فيلم",
        MediaItemType.Series => "مسلسل",
        MediaItemType.Season => "موسم",
        MediaItemType.Episode => "حلقة",
        MediaItemType.VideoFile => "ملف فيديو",
        MediaItemType.Subtitle => "ترجمة",
        _ => "ملف"
    };
}

public sealed class NavigationBreadcrumb
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public MediaItemType ItemType { get; set; } = MediaItemType.Folder;
}
