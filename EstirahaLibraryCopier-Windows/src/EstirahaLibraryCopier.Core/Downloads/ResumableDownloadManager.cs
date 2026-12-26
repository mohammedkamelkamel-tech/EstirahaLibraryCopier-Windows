using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.Core.Downloads;

/// <summary>
/// Unified FIFO batch download manager supporting sequential or configurable concurrent transfers,
/// live per-file and overall batch progress, pause/resume/cancel via HTTP Range (206 Partial Content),
/// duplicate prevention (in-queue & on-disk), authorized endpoint fallbacks (never on 401/403),
/// strict post-download size/integrity verification, and redacted real-time diagnostic logging.
/// </summary>
public sealed partial class ResumableDownloadManager : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly object _schedulerLock = new();
    private readonly Queue<string> _pendingQueue = new();
    private readonly List<string> _insertionOrder = [];
    private readonly ConcurrentDictionary<string, DownloadTaskRecord> _tasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTokens = new();
    private readonly ConcurrentDictionary<string, Task> _runningWorkers = new();

    private int _maxConcurrentDownloads;
    private int _activeWorkerCount;
    private bool _disposed;

    public event Action<DownloadTaskRecord>? TaskUpdated;
    public event Action<BatchProgressSnapshot>? BatchProgressUpdated;
    public event Action<DownloadLogEntry>? LogAdded;

    public ResumableDownloadManager(HttpClient httpClient, int maxConcurrentDownloads = 2)
    {
        _httpClient = httpClient;
        _maxConcurrentDownloads = Math.Clamp(maxConcurrentDownloads, 1, 6);
    }

    public int MaxConcurrentDownloads
    {
        get
        {
            lock (_schedulerLock)
            {
                return _maxConcurrentDownloads;
            }
        }
    }

    public void SetMaxConcurrentDownloads(int maxConcurrentDownloads)
    {
        lock (_schedulerLock)
        {
            _maxConcurrentDownloads = Math.Clamp(maxConcurrentDownloads, 1, 6);
            DispatchPendingLocked();
        }
    }

    public IReadOnlyList<DownloadTaskRecord> Tasks
    {
        get
        {
            lock (_schedulerLock)
            {
                var ordered = new List<DownloadTaskRecord>(_insertionOrder.Count);
                foreach (var id in _insertionOrder)
                {
                    if (_tasks.TryGetValue(id, out var rec))
                        ordered.Add(rec);
                }
                return ordered;
            }
        }
    }

    public DownloadTaskRecord Enqueue(
        EstirahaProfile profile,
        MediaItem item,
        DownloadRequestSpec spec,
        string destinationRootDirectory,
        bool createSubfolders = true,
        bool skipIfAlreadyExists = true)
    {
        var result = EnqueueWithResult(
            profile,
            item,
            spec,
            destinationRootDirectory,
            createSubfolders,
            skipIfAlreadyExists);

        return result.Record!;
    }

    public EnqueueResult EnqueueWithResult(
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

        // 1. Prevent duplicates already in queue / downloading / paused / completed
        lock (_schedulerLock)
        {
            var duplicate = _tasks.Values.FirstOrDefault(existing =>
                existing.Status is DownloadStatus.Queued
                    or DownloadStatus.Downloading
                    or DownloadStatus.Paused
                    or DownloadStatus.Completed &&
                (string.Equals(existing.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(item.Id) &&
                  string.Equals(existing.ProfileId, profile.Id, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(existing.ItemId, item.Id, StringComparison.OrdinalIgnoreCase)) ||
                 string.Equals(existing.DownloadUrl, spec.Url, StringComparison.OrdinalIgnoreCase)));

            if (duplicate is not null)
            {
                return new EnqueueResult
                {
                    Outcome = EnqueueOutcome.SkippedAlreadyInQueue,
                    Record = duplicate,
                    ReasonArabic = "الملف موجود بالفعل في قائمة التنزيل."
                };
            }
        }

        // 2. Prevent re-downloading files that already exist completely on disk
        if (skipIfAlreadyExists && File.Exists(destinationPath))
        {
            var existingInfo = new FileInfo(destinationPath);
            var expectedSize = spec.ExpectedSizeBytes ?? item.SizeBytes;
            bool isAlreadyComplete = expectedSize.HasValue && expectedSize.Value > 0
                ? existingInfo.Length == expectedSize.Value
                : existingInfo.Length > 0;

            if (isAlreadyComplete)
            {
                var skippedRecord = new DownloadTaskRecord
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.DisplayName,
                    ItemId = item.Id,
                    DisplayName = string.IsNullOrWhiteSpace(item.Name) ? spec.SuggestedFileName : item.Name,
                    FileName = Path.GetFileName(destinationPath),
                    DestinationPath = destinationPath,
                    TempFilePath = tempPath,
                    DownloadUrl = spec.Url,
                    TotalBytes = existingInfo.Length,
                    ExpectedMetadataSizeBytes = expectedSize,
                    DownloadedBytes = existingInfo.Length,
                    Status = DownloadStatus.Completed,
                    CompletedAt = DateTimeOffset.UtcNow
                };

                EmitLog("INFO", skippedRecord.FileName, $"تخطي الملف الموجود مسبقاً على القرص ({FormattingHelper.FormatBytes(existingInfo.Length)}).");

                return new EnqueueResult
                {
                    Outcome = EnqueueOutcome.SkippedAlreadyExistsOnDisk,
                    Record = skippedRecord,
                    ReasonArabic = "الملف موجود مسبقاً على القرص."
                };
            }
        }

        var metadataSize = spec.ExpectedSizeBytes ?? item.SizeBytes;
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
            FallbackUrls = [.. spec.FallbackUrls],
            RequestHeaders = new Dictionary<string, string>(spec.Headers, StringComparer.OrdinalIgnoreCase),
            ExpectedMetadataSizeBytes = metadataSize > 0 ? metadataSize : null,
            TotalBytes = metadataSize > 0 ? metadataSize : null,
            Status = DownloadStatus.Queued
        };

        if (File.Exists(tempPath))
        {
            record.DownloadedBytes = new FileInfo(tempPath).Length;
        }

        lock (_schedulerLock)
        {
            _tasks[record.Id] = record;
            _insertionOrder.Add(record.Id);
            _pendingQueue.Enqueue(record.Id);
            Notify(record);
            DispatchPendingLocked();
        }

        return new EnqueueResult
        {
            Outcome = EnqueueOutcome.Queued,
            Record = record
        };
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

        EmitLog("INFO", record.FileName, $"تم إيقاف التنزيل مؤقتاً عند {FormattingHelper.FormatBytes(record.DownloadedBytes)}.");
        Notify(record);
    }

    public void Resume(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var record))
            return;

        if (record.Status is not (DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled))
            return;

        record.ErrorMessage = string.Empty;
        record.DiagnosticDetails = string.Empty;
        record.Status = DownloadStatus.Queued;
        record.DownloadedBytes = File.Exists(record.TempFilePath)
            ? new FileInfo(record.TempFilePath).Length
            : 0;

        lock (_schedulerLock)
        {
            _pendingQueue.Enqueue(record.Id);
            Notify(record);
            DispatchPendingLocked();
        }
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

    public void CancelAll(bool deletePartialFiles = true)
    {
        foreach (var record in _tasks.Values.ToList())
        {
            if (record.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused)
            {
                Cancel(record.Id, deletePartialFiles);
            }
        }
    }

    public void Remove(string taskId)
    {
        Cancel(taskId, deletePartialFile: false);
        lock (_schedulerLock)
        {
            _tasks.TryRemove(taskId, out _);
            _insertionOrder.Remove(taskId);
            _runningWorkers.TryRemove(taskId, out _);
        }
        BatchProgressUpdated?.Invoke(GetBatchProgressSnapshot());
    }

    public BatchProgressSnapshot GetBatchProgressSnapshot()
    {
        var all = _tasks.Values
            .Where(t => t.Status != DownloadStatus.Cancelled)
            .ToList();

        if (all.Count == 0)
        {
            return new BatchProgressSnapshot();
        }

        int totalFiles = all.Count;
        int completedFiles = all.Count(t => t.Status == DownloadStatus.Completed);
        int activeFiles = all.Count(t => t.Status == DownloadStatus.Downloading);
        int queuedFiles = all.Count(t => t.Status == DownloadStatus.Queued);
        int pausedFiles = all.Count(t => t.Status == DownloadStatus.Paused);
        int failedFiles = all.Count(t => t.Status == DownloadStatus.Failed);

        long totalKnownBytes = all.Where(t => t.TotalBytes.HasValue && t.TotalBytes.Value > 0)
            .Sum(t => t.TotalBytes!.Value);
        long downloadedBytes = all.Sum(t => t.DownloadedBytes);
        double combinedSpeed = all.Where(t => t.Status == DownloadStatus.Downloading)
            .Sum(t => t.SpeedBytesPerSecond);

        double overallPct;
        bool allSizesKnown = all.All(t => t.TotalBytes.HasValue && t.TotalBytes.Value > 0);
        if (allSizesKnown && totalKnownBytes > 0)
        {
            overallPct = Math.Clamp((double)downloadedBytes / totalKnownBytes * 100.0, 0.0, 100.0);
        }
        else
        {
            overallPct = Math.Clamp(all.Average(t => t.ProgressPercentage), 0.0, 100.0);
        }

        TimeSpan? eta = null;
        if (activeFiles > 0 && combinedSpeed > 1 && totalKnownBytes > downloadedBytes)
        {
            eta = TimeSpan.FromSeconds((totalKnownBytes - downloadedBytes) / combinedSpeed);
        }

        return new BatchProgressSnapshot
        {
            TotalFiles = totalFiles,
            CompletedFiles = completedFiles,
            ActiveFiles = activeFiles,
            QueuedFiles = queuedFiles,
            PausedFiles = pausedFiles,
            FailedFiles = failedFiles,
            TotalKnownBytes = totalKnownBytes,
            DownloadedBytes = downloadedBytes,
            CombinedSpeedBytesPerSecond = combinedSpeed,
            OverallPercentage = overallPct,
            EstimatedTimeRemaining = eta
        };
    }

    public async Task WaitForTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_tasks.TryGetValue(taskId, out var record))
                return;

            if (record.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled or DownloadStatus.Paused)
                return;

            if (_runningWorkers.TryGetValue(taskId, out var worker))
            {
                await worker.WaitAsync(cancellationToken);
                return;
            }

            await Task.Delay(25, cancellationToken);
        }
    }

    public async Task WaitForAllAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool hasPendingOrRunning = _tasks.Values.Any(t =>
                t.Status is DownloadStatus.Queued or DownloadStatus.Downloading);

            if (!hasPendingOrRunning)
                return;

            await Task.Delay(30, cancellationToken);
        }
    }

    public static string RedactSensitiveQueryParams(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        return SensitiveQueryRegex().Replace(url, "$1***");
    }

    private void DispatchPendingLocked()
    {
        if (_disposed)
            return;

        while (_activeWorkerCount < _maxConcurrentDownloads && _pendingQueue.Count > 0)
        {
            var nextId = _pendingQueue.Dequeue();
            if (!_tasks.TryGetValue(nextId, out var record))
                continue;

            if (record.Status != DownloadStatus.Queued)
                continue;

            _activeWorkerCount++;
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
    }

    private async Task ExecuteDownloadAsync(DownloadTaskRecord record, CancellationToken cancellationToken)
    {
        try
        {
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
            record.DiagnosticDetails = string.Empty;
            Notify(record);

            var candidateUrls = new List<string> { record.DownloadUrl };
            foreach (var fb in record.FallbackUrls)
            {
                if (!string.IsNullOrWhiteSpace(fb) &&
                    !candidateUrls.Contains(fb, StringComparer.OrdinalIgnoreCase))
                {
                    candidateUrls.Add(fb);
                }
            }

            var attemptErrors = new List<string>();
            HttpResponseMessage? selectedResponse = null;
            string selectedUrl = record.DownloadUrl;
            bool requestedResume = existingBytes > 0;

            for (int attemptIdx = 0; attemptIdx < candidateUrls.Count; attemptIdx++)
            {
                var candidateUrl = candidateUrls[attemptIdx];
                var redactedUrl = RedactSensitiveQueryParams(candidateUrl);

                EmitLog(
                    "INFO",
                    record.FileName,
                    attemptIdx == 0
                        ? $"بدء طلب التنزيل من ({record.ProfileName}): {redactedUrl}"
                        : $"تجربة رابط تنزيل بديل مصرح به ({attemptIdx + 1}/{candidateUrls.Count}): {redactedUrl}");

                using var request = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                foreach (var header in record.RequestHeaders)
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                if (requestedResume)
                {
                    request.Headers.Range = new RangeHeaderValue(existingBytes, null);
                    if (!string.IsNullOrWhiteSpace(record.ETag))
                    {
                        request.Headers.TryAddWithoutValidation("If-Range", record.ETag);
                    }
                }

                var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                // Range 416 when partial file already equals expected full size
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
                    record.TotalBytes.HasValue &&
                    record.TotalBytes.Value > 0 &&
                    existingBytes == record.TotalBytes.Value)
                {
                    response.Dispose();
                    FinalizeAndVerifyCompletedFile(record, expectedTransferTotalBytes: record.TotalBytes.Value);
                    return;
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    var body = await ReadSafeErrorSnippetAsync(response, cancellationToken);
                    var statusNum = (int)response.StatusCode;
                    response.Dispose();

                    var authMsg = $"رفض الخادم التنزيل (HTTP {statusNum} {response.ReasonPhrase})" +
                                  (string.IsNullOrWhiteSpace(body) ? " — انتهت الجلسة أو ليست لديك صلاحية." : $" — {body}");
                    record.DiagnosticDetails = $"URL: {redactedUrl} | HTTP {statusNum} | {body}";
                    EmitLog("ERROR", record.FileName, $"{authMsg} | الرابط: {redactedUrl}");
                    throw new UnauthorizedAccessException(authMsg);
                }

                if (response.IsSuccessStatusCode)
                {
                    // Guard against servers returning an HTML/JSON error page with HTTP 200 for binary media downloads
                    var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                    if (IsUnexpectedErrorPayloadContentType(mediaType, record.FileName))
                    {
                        var body = await ReadSafeErrorSnippetAsync(response, cancellationToken);
                        response.Dispose();

                        var msg = $"أرجع الخادم صفحة غير صالحة للتنزيل ({mediaType}) بدلاً من الملف: {body}";
                        attemptErrors.Add($"[{redactedUrl}] {msg}");
                        EmitLog("WARN", record.FileName, msg);

                        if (attemptIdx + 1 < candidateUrls.Count)
                            continue;

                        record.DiagnosticDetails = string.Join(" || ", attemptErrors);
                        throw new InvalidOperationException(msg);
                    }

                    selectedResponse = response;
                    selectedUrl = candidateUrl;
                    if (!string.Equals(record.DownloadUrl, selectedUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        record.DownloadUrl = selectedUrl;
                    }
                    break;
                }

                // Non-2xx error: capture REAL HTTP status code + server body message!
                var errStatusNum = (int)response.StatusCode;
                var errReason = response.ReasonPhrase ?? response.StatusCode.ToString();
                var errBody = await ReadSafeErrorSnippetAsync(response, cancellationToken);
                var statusCode = response.StatusCode;
                response.Dispose();

                var detailLine = $"HTTP {errStatusNum} ({errReason})" +
                                 (string.IsNullOrWhiteSpace(errBody) ? string.Empty : $": {errBody}");
                attemptErrors.Add($"[{redactedUrl}] {detailLine}");
                EmitLog("WARN", record.FileName, $"فشل الطلب ({detailLine}) على {redactedUrl}");

                // Only try alternate authorized endpoint candidates on 400 / 404 / 405
                bool canTryFallback = statusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.NotFound
                    or HttpStatusCode.MethodNotAllowed;

                if (!canTryFallback || attemptIdx + 1 >= candidateUrls.Count)
                {
                    record.DiagnosticDetails = string.Join(" || ", attemptErrors);
                    throw new HttpRequestException(detailLine);
                }
            }

            if (selectedResponse is null)
            {
                record.DiagnosticDetails = string.Join(" || ", attemptErrors);
                throw new HttpRequestException(
                    attemptErrors.LastOrDefault() ?? "تعذّر الحصول على استجابة صالحة من الخادم.");
            }

            using (selectedResponse)
            {
                var acceptRanges = selectedResponse.Headers.AcceptRanges;
                bool serverAdvertisesRange = acceptRanges.Any(r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));
                bool isPartial = selectedResponse.StatusCode == HttpStatusCode.PartialContent;
                record.SupportsResume = isPartial || serverAdvertisesRange;

                if (selectedResponse.Headers.ETag is not null)
                {
                    record.ETag = selectedResponse.Headers.ETag.Tag;
                }

                FileMode fileMode;
                long? authoritativeTransferTotalBytes = null;

                if (requestedResume && isPartial)
                {
                    fileMode = FileMode.Append;
                    if (selectedResponse.Content.Headers.ContentRange?.Length is long fullLen && fullLen > 0)
                    {
                        record.TotalBytes = fullLen;
                        authoritativeTransferTotalBytes = fullLen;
                    }
                    else if (selectedResponse.Content.Headers.ContentLength is long remainingLen && remainingLen > 0)
                    {
                        record.TotalBytes = existingBytes + remainingLen;
                        authoritativeTransferTotalBytes = existingBytes + remainingLen;
                    }
                }
                else
                {
                    fileMode = FileMode.Create;
                    existingBytes = 0;
                    record.DownloadedBytes = 0;
                    if (selectedResponse.Content.Headers.ContentLength is long contentLen)
                    {
                        if (contentLen == 0)
                        {
                            var emptyMsg = "أرجع الخادم ملفاً فارغاً بحجم 0 بايت (Content-Length: 0).";
                            record.DiagnosticDetails = $"URL: {RedactSensitiveQueryParams(selectedUrl)} | {emptyMsg}";
                            EmitLog("ERROR", record.FileName, emptyMsg);
                            throw new IOException(emptyMsg);
                        }

                        record.TotalBytes = contentLen;
                        authoritativeTransferTotalBytes = contentLen;
                    }
                }

                CheckAvailableDiskSpace(record.DestinationPath, record.TotalBytes, existingBytes);

                await using (var remoteStream = await selectedResponse.Content.ReadAsStreamAsync(cancellationToken))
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

                FinalizeAndVerifyCompletedFile(record, authoritativeTransferTotalBytes);
            }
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
            if (string.IsNullOrWhiteSpace(record.DiagnosticDetails))
            {
                record.DiagnosticDetails = $"URL: {RedactSensitiveQueryParams(record.DownloadUrl)} | {ex.GetType().Name}: {ex.Message}";
            }
            EmitLog("ERROR", record.FileName, $"{ex.Message} ({record.DiagnosticDetails})");
            Notify(record);
        }
        finally
        {
            if (_activeTokens.TryRemove(record.Id, out var cts))
            {
                cts.Dispose();
            }

            lock (_schedulerLock)
            {
                _activeWorkerCount = Math.Max(0, _activeWorkerCount - 1);
                DispatchPendingLocked();
            }
        }
    }

    /// <summary>
    /// Strictly verifies that the downloaded file is non-empty and matches the expected size
    /// before moving it from .part to its final path and marking the task Completed.
    /// </summary>
    private void FinalizeAndVerifyCompletedFile(DownloadTaskRecord record, long? expectedTransferTotalBytes)
    {
        if (!File.Exists(record.TempFilePath))
        {
            throw new IOException("لم يتم إنشاء الملف المؤقت أثناء التنزيل — تم إلغاء إكمال المهمة.");
        }

        var actualSize = new FileInfo(record.TempFilePath).Length;
        record.DownloadedBytes = actualSize;

        // 1. Never accept a 0-byte download as Completed!
        if (actualSize <= 0)
        {
            TryDeleteFile(record.TempFilePath);
            throw new IOException("فشل التحقق من الملف: الحجم المنزّل 0 بايت ولا يمكن اعتبار المهمة مكتملة.");
        }

        // 2. Verify authoritative Content-Length / Content-Range size
        if (expectedTransferTotalBytes.HasValue && expectedTransferTotalBytes.Value > 0 &&
            actualSize != expectedTransferTotalBytes.Value)
        {
            throw new IOException(
                $"التنزيل غير مكتمل: تم استلام {FormattingHelper.FormatBytes(actualSize)} " +
                $"من أصل {FormattingHelper.FormatBytes(expectedTransferTotalBytes.Value)} (اضغط استكمال للمتابعة).");
        }

        // 3. If server did not send Content-Length, verify against known Emby/portal metadata size
        if (!expectedTransferTotalBytes.HasValue &&
            record.ExpectedMetadataSizeBytes.HasValue &&
            record.ExpectedMetadataSizeBytes.Value > 0 &&
            actualSize < record.ExpectedMetadataSizeBytes.Value)
        {
            throw new IOException(
                $"التنزيل غير مكتمل مقارنة بحجم الملف الأصلي: تم استلام {FormattingHelper.FormatBytes(actualSize)} " +
                $"من أصل {FormattingHelper.FormatBytes(record.ExpectedMetadataSizeBytes.Value)}.");
        }

        File.Move(record.TempFilePath, record.DestinationPath, overwrite: true);

        var verifiedFinalSize = new FileInfo(record.DestinationPath).Length;
        if (verifiedFinalSize != actualSize || verifiedFinalSize <= 0)
        {
            throw new IOException("فشل التحقق النهائي من حجم الملف بعد الحفظ على القرص.");
        }

        record.DownloadedBytes = verifiedFinalSize;
        record.TotalBytes = verifiedFinalSize;
        record.SpeedBytesPerSecond = 0;
        record.Status = DownloadStatus.Completed;
        record.CompletedAt = DateTimeOffset.UtcNow;
        record.DiagnosticDetails = $"مكتمل وتم التحقق من الحجم ({verifiedFinalSize:N0} بايت)";

        EmitLog("SUCCESS", record.FileName, $"اكتمل التنزيل وتم التحقق من الحجم بنجاح ({FormattingHelper.FormatBytes(verifiedFinalSize)}).");
        Notify(record);
    }

    private static bool IsUnexpectedErrorPayloadContentType(string mediaType, string fileName)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return false;

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".html" or ".htm" or ".json" or ".xml")
            return false;

        return mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Contains("application/json", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Contains("application/problem+json", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ReadSafeErrorSnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buf = new byte[1024];
            var read = await stream.ReadAsync(buf, ct);
            if (read <= 0) return string.Empty;

            var text = System.Text.Encoding.UTF8.GetString(buf, 0, read);
            text = HtmlTagRegex().Replace(text, " ");
            text = WhitespaceRegex().Replace(text, " ").Trim();
            return text.Length > 260 ? text[..260] + "..." : text;
        }
        catch
        {
            return string.Empty;
        }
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

    private void EmitLog(string level, string source, string message)
    {
        LogAdded?.Invoke(new DownloadLogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Level = level,
            Source = source,
            Message = message
        });
    }

    private void Notify(DownloadTaskRecord record)
    {
        TaskUpdated?.Invoke(record);
        BatchProgressUpdated?.Invoke(GetBatchProgressSnapshot());
    }

    public void Dispose()
    {
        lock (_schedulerLock)
        {
            _disposed = true;
            _pendingQueue.Clear();
        }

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
    }

    [GeneratedRegex(@"([?&](?:api_key|token|access_token)=)([^&]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveQueryRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
