using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.App.ViewModels;

public sealed class DownloadTaskViewModel : ObservableObject
{
    private long? _totalBytes;
    private long _downloadedBytes;
    private double _speedBytesPerSecond;
    private double _progressPercentage;
    private DownloadStatus _status;
    private bool _supportsResume;
    private string _errorMessage = string.Empty;
    private string _diagnosticDetails = string.Empty;
    private string _etaText = "—";

    public DownloadTaskViewModel(DownloadTaskRecord record)
    {
        Id = record.Id;
        ProfileName = record.ProfileName;
        DisplayName = record.DisplayName;
        FileName = record.FileName;
        DestinationPath = record.DestinationPath;
        UpdateFrom(record);
    }

    public string Id { get; }
    public string ProfileName { get; }
    public string DisplayName { get; }
    public string FileName { get; }
    public string DestinationPath { get; }
    public string DestinationFolderSummary => System.IO.Path.GetDirectoryName(DestinationPath) ?? string.Empty;

    public long? TotalBytes
    {
        get => _totalBytes;
        private set
        {
            if (SetProperty(ref _totalBytes, value))
                OnPropertyChanged(nameof(SizeProgressText));
        }
    }

    public long DownloadedBytes
    {
        get => _downloadedBytes;
        private set
        {
            if (SetProperty(ref _downloadedBytes, value))
                OnPropertyChanged(nameof(SizeProgressText));
        }
    }

    public double SpeedBytesPerSecond
    {
        get => _speedBytesPerSecond;
        private set
        {
            if (SetProperty(ref _speedBytesPerSecond, value))
                OnPropertyChanged(nameof(SpeedText));
        }
    }

    public double ProgressPercentage
    {
        get => _progressPercentage;
        private set
        {
            if (SetProperty(ref _progressPercentage, value))
                OnPropertyChanged(nameof(ProgressText));
        }
    }

    public DownloadStatus Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusArabic));
                OnPropertyChanged(nameof(StatusToolTip));
                OnPropertyChanged(nameof(CanPause));
                OnPropertyChanged(nameof(CanResume));
                OnPropertyChanged(nameof(CanCancel));
            }
        }
    }

    public bool SupportsResume
    {
        get => _supportsResume;
        private set
        {
            if (SetProperty(ref _supportsResume, value))
                OnPropertyChanged(nameof(ResumeSupportText));
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(StatusArabic));
                OnPropertyChanged(nameof(StatusToolTip));
            }
        }
    }

    public string DiagnosticDetails
    {
        get => _diagnosticDetails;
        private set
        {
            if (SetProperty(ref _diagnosticDetails, value))
                OnPropertyChanged(nameof(StatusToolTip));
        }
    }

    public string EtaText
    {
        get => _etaText;
        private set => SetProperty(ref _etaText, value);
    }

    public string SizeProgressText => TotalBytes.HasValue
        ? $"{FormattingHelper.FormatBytes(DownloadedBytes)} / {FormattingHelper.FormatBytes(TotalBytes)}"
        : FormattingHelper.FormatBytes(DownloadedBytes);

    public string SpeedText => Status == DownloadStatus.Downloading
        ? FormattingHelper.FormatSpeed(SpeedBytesPerSecond)
        : "—";

    public string ProgressText => $"{ProgressPercentage:0.0}%";

    public string ResumeSupportText => SupportsResume ? "يدعم الاستكمال" : "قياسي";

    public string StatusArabic => Status switch
    {
        DownloadStatus.Queued => "في الانتظار",
        DownloadStatus.Downloading => "جاري التنزيل",
        DownloadStatus.Paused => "متوقف مؤقتاً",
        DownloadStatus.Completed => "مكتمل (تم التحقق)",
        DownloadStatus.Failed => string.IsNullOrWhiteSpace(ErrorMessage) ? "فشل" : $"فشل: {ErrorMessage}",
        DownloadStatus.Cancelled => "ملغى",
        _ => "—"
    };

    public string StatusToolTip => string.IsNullOrWhiteSpace(DiagnosticDetails)
        ? StatusArabic
        : $"{StatusArabic}\n{DiagnosticDetails}";

    public bool CanPause => Status is DownloadStatus.Downloading or DownloadStatus.Queued;
    public bool CanResume => Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool CanCancel => Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused;

    public void UpdateFrom(DownloadTaskRecord record)
    {
        TotalBytes = record.TotalBytes;
        DownloadedBytes = record.DownloadedBytes;
        SpeedBytesPerSecond = record.SpeedBytesPerSecond;
        ProgressPercentage = record.ProgressPercentage;
        SupportsResume = record.SupportsResume;
        ErrorMessage = record.ErrorMessage;
        DiagnosticDetails = record.DiagnosticDetails;
        Status = record.Status;
        EtaText = FormattingHelper.FormatDuration(record.EstimatedTimeRemaining);
    }
}
