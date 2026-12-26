using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.Core.Downloads;

/// <summary>
/// Batch download manager supporting concurrent transfers, live speed/progress reporting,
/// pause/resume via HTTP Range (206 Partial Content), ETag validation, and disk space checks.
/// </summary>
public sealed class ResumableDownloadManager : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<string, DownloadTaskRecord> _tasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTokens = new();
    private readonly ConcurrentDictionary<string, Task> _runningWorkers = new();

    public event Action<DownloadTaskRecord>? TaskUpdated;

    public ResumableDownloadManager(HttpClient httpClient, int maxConcurrentDownloads = 2)
    {
        _httpClient = httpClient;
        var limit = Math.Clamp(maxConcurrentDownloads, 1, 6);
        _concurrencyGate = new SemaphoreSlim(limit, limit);
    }

    public IReadOnlyCollection<DownloadTaskRecord> Tasks => _tasks.Values.ToList();

    public DownloadTaskRecord Enqueue(
        EstirahaProfile profile,
        MediaItem item,
        DownloadRequestSpec spec,
        string destinationRootDirectory,
        bool createSubfolders = true,
        bool skipIfAlreadyExists = true)
    {
        var subfolder = createSubfolders ? spec.RelativeSubfolder : string.Empty;
        var destinationPath = PathSanitizer.CombineSafeDestination(
            destinationRootDirectory,
            subfolder,
            spec.SuggestedFileName);

        var tempPath = destinationPath + ".part";

        var record = new DownloadTaskRecord
        {
            ProfileId = profile.Id,
            ProfileName = profile.DisplayName,
            ItemId = item.Id,
            DisplayName = string.IsNullOrWhiteSpace(item.Name) ? spec.SuggestedFileName : item.Name,
            FileName = Path.GetFileName(destinationPath),
            DestinationPath = destinationPath,
            TempFilePath = tempPath,
            DownloadUrl = spec.Url,
            RequestHeaders = new Dictionary<string, string>(spec.Headers, StringComparer.OrdinalIgnoreCase),
            TotalBytes = spec.ExpectedSizeBytes ?? item.SizeBytes,
            Status = DownloadStatus.Queued
        };

        if (skipIfAlreadyExists && File.Exists(destinationPath))
        {
            var existingInfo = new FileInfo(destinationPath);
            if (!record.TotalBytes.HasValue || existingInfo.Length == record.TotalBytes.Value)
            {
                record.DownloadedBytes = existingInfo.Length;
                record.TotalBytes = existingInfo.Length;
                record.Status = DownloadStatus.Completed;
                record.CompletedAt = DateTimeOffset.UtcNow;
                _tasks[record.Id] = record;
                Notify(record);
                return record;
            }
        }

        if (File.Exists(tempPath))
        {
            record.DownloadedBytes = new FileInfo(tempPath).Length;
        }

        _tasks[record.Id] = record;
        Notify(record);
        StartWorker(record);
        return record;
    }

    public void Pause(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var record))
            return;

        if (record.Status is not (DownloadStatus.Downloading or DownloadStatus.Queued))
            return;

        record.Status = DownloadStatus.Paused;
        record.SpeedBytesPerSecond = 0;

        if (_activeTokens.TryRemove(taskId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }

        Notify(record);
    }

    public void Resume(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var record))
            return;

        if (record.Status is not (DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled))
            return;

        record.ErrorMessage = string.Empty;
        record.Status = DownloadStatus.Queued;
        if (File.Exists(record.TempFilePath))
        {
            record.DownloadedBytes = new FileInfo(record.TempFilePath).Length;
        }
        else
        {
            record.DownloadedBytes = 0;
        }

        Notify(record);
        StartWorker(record);
    }

    public void Cancel(string taskId, bool deletePartialFile = true)
    {
        if (!_tasks.TryGetValue(taskId, out var record))
            return;

        record.Status = DownloadStatus.Cancelled;
        record.SpeedBytesPerSecond = 0;

        if (_activeTokens.TryRemove(taskId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }

        if (deletePartialFile)
        {
            TryDeleteFile(record.TempFilePath);
            record.DownloadedBytes = 0;
        }

        Notify(record);
    }

    public void Remove(string taskId)
    {
        Cancel(taskId, deletePartialFile: false);
        _tasks.TryRemove(taskId, out _);
        _runningWorkers.TryRemove(taskId, out _);
    }

    public async Task WaitForTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (_runningWorkers.TryGetValue(taskId, out var worker))
        {
            await worker.WaitAsync(cancellationToken);
        }
    }

    private void StartWorker(DownloadTaskRecord record)
    {
        var cts = new CancellationTokenSource();
        if (_activeTokens.TryRemove(record.Id, out var oldCts))
        {
            oldCts.Cancel();
            oldCts.Dispose();
        }
        _activeTokens[record.Id] = cts;

        var worker = Task.Run(() => ExecuteDownloadAsync(record, cts.Token));
        _runningWorkers[record.Id] = worker;
    }

    private async Task ExecuteDownloadAsync(DownloadTaskRecord record, CancellationToken cancellationToken)
    {
        bool gateAcquired = false;
        try
        {
            await _concurrencyGate.WaitAsync(cancellationToken);
            gateAcquired = true;

            if (record.Status is DownloadStatus.Paused or DownloadStatus.Cancelled)
                return;

            var targetDir = Path.GetDirectoryName(record.DestinationPath);
            if (!string.IsNullOrWhiteSpace(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            long existingBytes = 0;
            if (File.Exists(record.TempFilePath))
            {
                existingBytes = new FileInfo(record.TempFilePath).Length;
                record.DownloadedBytes = existingBytes;
            }

            CheckAvailableDiskSpace(record.DestinationPath, record.TotalBytes, existingBytes);

            record.Status = DownloadStatus.Downloading;
            record.ErrorMessage = string.Empty;
            Notify(record);

            using var request = new HttpRequestMessage(HttpMethod.Get, record.DownloadUrl);
            foreach (var header in record.RequestHeaders)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            bool requestedResume = existingBytes > 0;
            if (requestedResume)
            {
                request.Headers.Range = new RangeHeaderValue(existingBytes, null);
                if (!string.IsNullOrWhiteSpace(record.ETag))
                {
                    request.Headers.TryAddWithoutValidation("If-Range", record.ETag);
                }
            }

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            // Handle case where file already completed on disk and server replies 416
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
                record.TotalBytes.HasValue &&
                existingBytes >= record.TotalBytes.Value)
            {
                FinalizeCompletedFile(record);
                return;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new UnauthorizedAccessException("الخادم رفض التنزيل (انتهت الجلسة أو ليست لديك صلاحية).");
            }

            response.EnsureSuccessStatusCode();

            var acceptRanges = response.Headers.AcceptRanges;
            bool serverAdvertisesRange = acceptRanges.Any(r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));
            bool isPartial = response.StatusCode == HttpStatusCode.PartialContent;
            record.SupportsResume = isPartial || serverAdvertisesRange;

            if (response.Headers.ETag is not null)
            {
                record.ETag = response.Headers.ETag.Tag;
            }

            FileMode fileMode;
            if (requestedResume && isPartial)
            {
                fileMode = FileMode.Append;
                if (response.Content.Headers.ContentRange?.Length is long fullLen)
                {
                    record.TotalBytes = fullLen;
                }
                else if (response.Content.Headers.ContentLength is long remainingLen)
                {
                    record.TotalBytes = existingBytes + remainingLen;
                }
            }
            else
            {
                // Either fresh download or server ignored Range and returned 200 OK
                fileMode = FileMode.Create;
                existingBytes = 0;
                record.DownloadedBytes = 0;
                if (response.Content.Headers.ContentLength is long contentLen)
                {
                    record.TotalBytes = contentLen;
                }
            }

            CheckAvailableDiskSpace(record.DestinationPath, record.TotalBytes, existingBytes);

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = new FileStream(
                record.TempFilePath,
                fileMode,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 128 * 1024,
                useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                var sw = Stopwatch.StartNew();
                long bytesSinceLastTick = 0;
                long lastNotifyMs = 0;

                while (true)
                {
                    int read = await remoteStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    record.DownloadedBytes += read;
                    bytesSinceLastTick += read;

                    var elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastNotifyMs >= 250)
                    {
                        var deltaSec = Math.Max(0.05, (elapsedMs - lastNotifyMs) / 1000.0);
                        record.SpeedBytesPerSecond = bytesSinceLastTick / deltaSec;
                        bytesSinceLastTick = 0;
                        lastNotifyMs = elapsedMs;
                        Notify(record);
                    }
                }

                await fileStream.FlushAsync(cancellationToken);
            }

            FinalizeCompletedFile(record);
        }
        catch (OperationCanceledException)
        {
            record.SpeedBytesPerSecond = 0;
            if (record.Status != DownloadStatus.Paused && record.Status != DownloadStatus.Cancelled)
            {
                record.Status = DownloadStatus.Paused;
            }
            Notify(record);
        }
        catch (Exception ex)
        {
            record.SpeedBytesPerSecond = 0;
            record.Status = DownloadStatus.Failed;
            record.ErrorMessage = ex.Message;
            Notify(record);
        }
        finally
        {
            if (_activeTokens.TryRemove(record.Id, out var cts))
            {
                cts.Dispose();
            }

            if (gateAcquired)
            {
                _concurrencyGate.Release();
            }
        }
    }

    private void FinalizeCompletedFile(DownloadTaskRecord record)
    {
        if (File.Exists(record.TempFilePath))
        {
            File.Move(record.TempFilePath, record.DestinationPath, overwrite: true);
        }

        if (File.Exists(record.DestinationPath))
        {
            var finalSize = new FileInfo(record.DestinationPath).Length;
            record.DownloadedBytes = finalSize;
            record.TotalBytes = finalSize;
        }

        record.SpeedBytesPerSecond = 0;
        record.Status = DownloadStatus.Completed;
        record.CompletedAt = DateTimeOffset.UtcNow;
        Notify(record);
    }

    private static void CheckAvailableDiskSpace(string destinationPath, long? totalBytes, long alreadyDownloaded)
    {
        if (!totalBytes.HasValue || totalBytes.Value <= alreadyDownloaded)
            return;

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(destinationPath));
            if (string.IsNullOrWhiteSpace(root))
                return;

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return;

            var needed = totalBytes.Value - alreadyDownloaded;
            if (drive.AvailableFreeSpace < needed)
            {
                throw new IOException(
                    $"المساحة الحرة على القرص ({FormattingHelper.FormatBytes(drive.AvailableFreeSpace)}) " +
                    $"غير كافية لتنزيل الملف ({FormattingHelper.FormatBytes(needed)}).");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Ignore DriveInfo failures on non-standard mounts
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup lock races
        }
    }

    private void Notify(DownloadTaskRecord record) => TaskUpdated?.Invoke(record);

    public void Dispose()
    {
        foreach (var cts in _activeTokens.Values)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
                // Ignore
            }
        }
        _activeTokens.Clear();
        _concurrencyGate.Dispose();
    }
}
