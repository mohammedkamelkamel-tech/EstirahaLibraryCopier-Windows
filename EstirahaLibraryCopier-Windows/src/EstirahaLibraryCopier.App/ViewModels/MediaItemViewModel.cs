using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.App.ViewModels;

public sealed class MediaItemViewModel : ObservableObject
{
    private bool _isSelected;

    public MediaItemViewModel(MediaItem model)
    {
        Model = model;
    }

    public MediaItem Model { get; }

    public string Id => Model.Id;
    public string Name => Model.Name;
    public string FileName => Model.FileName;
    public MediaItemType ItemType => Model.ItemType;
    public bool IsContainer => Model.IsContainer;
    public bool CanDownload => Model.CanDownload;
    public string TypeLabel => Model.GetArabicTypeLabel();

    public string SizeText
    {
        get
        {
            if (Model.ItemType == MediaItemType.Series)
            {
                return Model.ChildCount.HasValue && Model.ChildCount.Value > 0
                    ? $"{Model.ChildCount.Value} حلقة/موسم"
                    : "مسلسل كامل";
            }

            if (Model.ItemType == MediaItemType.Season && Model.ChildCount.HasValue && Model.ChildCount.Value > 0)
            {
                return $"{Model.ChildCount.Value} حلقة";
            }

            return Model.IsContainer ? "مجلد" : FormattingHelper.FormatBytes(Model.SizeBytes);
        }
    }

    public string YearText => Model.ProductionYear?.ToString() ?? "—";

    public string QualityText => !string.IsNullOrWhiteSpace(Model.Resolution)
        ? $"{Model.Resolution} {Model.Container}".Trim()
        : string.IsNullOrWhiteSpace(Model.Container) ? "—" : Model.Container.ToUpperInvariant();

    public string DurationText => FormattingHelper.FormatDuration(Model.Duration);

    public string PermissionNote => Model.ItemType switch
    {
        MediaItemType.Series => "يُدرج جميع المواسم والحلقات تلقائياً",
        MediaItemType.Season => "يُدرج جميع حلقات الموسم",
        MediaItemType.Folder => "يُدرج ملفات المجلد ومجلداته الفرعية",
        _ => Model.PermissionNote
    };

    public string TypeGlyph => Model.ItemType switch
    {
        MediaItemType.Library => "\uE8F1",
        MediaItemType.Folder => "\uE8B7",
        MediaItemType.Series => "\uE7F4",
        MediaItemType.Season => "\uE8B7",
        MediaItemType.Movie => "\uE8B2",
        MediaItemType.Episode => "\uE714",
        MediaItemType.VideoFile => "\uE714",
        MediaItemType.Subtitle => "\uE8A5",
        _ => "\uE7C3"
    };

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
