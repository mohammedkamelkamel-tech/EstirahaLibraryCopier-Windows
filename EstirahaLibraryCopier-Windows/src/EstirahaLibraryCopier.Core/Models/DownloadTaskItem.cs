namespace EstirahaLibraryCopier.Core.Models;

public enum DownloadStatus
{
    Queued = 0,
    Downloading = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5
}

public sealed class DownloadRequestSpec
{
    public required string Url { get; init; }
    public List<string> FallbackUrls { get; init; } = [];
    public required string SuggestedFileName { get; init; }
    public string RelativeSubfolder { get; init; } = string.Empty;
    public long? ExpectedSizeBytes { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DownloadLogEntry
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public string Level { get; init; } = "INFO"; // INFO, WARN, ERROR, SUCCESS
    public string Source { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;

    public string FormattedLine => $"[{Timestamp:HH:mm:ss}] [{Level}] {(string.IsNullOrWhiteSpace(Source) ? string.Empty : Source + " — ")}{Message}";
}

public sealed class DownloadTaskRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProfileId { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public string TempFilePath { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public List<string> FallbackUrls { get; set; } = [];
    public Dictionary<string, string> RequestHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public long? ExpectedMetadataSizeBytes { get; set; }
    public long? TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public double SpeedBytesPerSecond { get; set; }
    public bool SupportsResume { get; set; }
    public string? ETag { get; set; }
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public string ErrorMessage { get; set; } = string.Empty;
    public string DiagnosticDetails { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }

    public double ProgressPercentage
    {
        get
        {
            if (Status == DownloadStatus.Completed) return 100.0;
            if (!TotalBytes.HasValue || TotalBytes.Value <= 0) return 0.0;
            return Math.Clamp((double)DownloadedBytes / TotalBytes.Value * 100.0, 0.0, 100.0);
        }
    }

    public TimeSpan? EstimatedTimeRemaining
    {
        get
        {
            if (Status != DownloadStatus.Downloading) return null;
            if (!TotalBytes.HasValue || SpeedBytesPerSecond <= 1) return null;
            var remainingBytes = Math.Max(0, TotalBytes.Value - DownloadedBytes);
            return TimeSpan.FromSeconds(remainingBytes / SpeedBytesPerSecond);
        }
    }
}

public enum EnqueueOutcome
{
    Queued = 0,
    SkippedAlreadyInQueue = 1,
    SkippedAlreadyExistsOnDisk = 2
}

public sealed class EnqueueResult
{
    public EnqueueOutcome Outcome { get; init; }
    public DownloadTaskRecord? Record { get; init; }
    public string ReasonArabic { get; init; } = string.Empty;
}

public sealed class BatchProgressSnapshot
{
    public int TotalFiles { get; init; }
    public int CompletedFiles { get; init; }
    public int ActiveFiles { get; init; }
    public int QueuedFiles { get; init; }
    public int PausedFiles { get; init; }
    public int FailedFiles { get; init; }
    public long TotalKnownBytes { get; init; }
    public long DownloadedBytes { get; init; }
    public double CombinedSpeedBytesPerSecond { get; init; }
    public double OverallPercentage { get; init; }
    public TimeSpan? EstimatedTimeRemaining { get; init; }
}

