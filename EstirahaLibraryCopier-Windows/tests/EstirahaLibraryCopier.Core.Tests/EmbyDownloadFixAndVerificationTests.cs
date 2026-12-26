using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.WebView;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

/// <summary>
/// Targeted real live TCP HTTP tests for the v1.3.1 Emby HTTP 400 Bad Request fix:
/// 1. Downloading an Emby Movie (direct WebView DOM selection -> Emby API hydration -> /emby/Items/{id}/Download).
/// 2. Downloading an Emby Episode (direct WebView DOM selection -> Emby API hydration -> organized folder).
/// 3. Downloading an Emby Folder containing files (even when DOM data-type is missing -> hydrated as Folder).
/// 4. Fallback recovery when primary /Download returns 400 Bad Request (e.g., server requires /File or no mediaSourceId).
/// 5. Strict completion & size verification: 0-byte, truncated Content-Length, and HTML error pages MUST fail.
/// 6. Real diagnostic error details with secret redaction (api_key=***) in DownloadLogEntry and ErrorMessage.
/// </summary>
public sealed class EmbyDownloadFixAndVerificationTests
{
    private const string EmbyToken = "secret-emby-session-token-999";
    private const string EmbyUserId = "u-alhamoor-7";

    [Fact]
    public void NormalizeBaseUri_StripsWebAndEmbyPathsCleanly()
    {
        Assert.Equal("http://30.30.30.30:8096/", EmbyConnector.NormalizeBaseUri("http://30.30.30.30:8096/web/index.html#!/home").ToString());
        Assert.Equal("http://30.30.30.30:8096/", EmbyConnector.NormalizeBaseUri("http://30.30.30.30:8096/emby/").ToString());
        Assert.Equal("http://30.30.30.30:8096/", EmbyConnector.NormalizeBaseUri("30.30.30.30:8096").ToString());
    }

    [Fact]
    public async Task LiveTcpHttp_Emby_Movie_Episode_And_FolderWithFiles_And_400Fallback()
    {
        var movieBytes = CreateBytes(384 * 1024, seed: 11);
        var episodeBytes = CreateBytes(256 * 1024, seed: 22);
        var folderVideoBytes = CreateBytes(192 * 1024, seed: 33);
        var folderSubBytes = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:03,000\nترجمة اختبارية\n");

        await using var server = new EphemeralHttpServer(async ctx =>
        {
            var req = ctx.Request;
            var res = ctx.Response;
            var authHeader = req.Headers["X-Emby-Authorization"] ?? string.Empty;
            var tokenHeader = req.Headers["X-Emby-Token"] ?? string.Empty;
            var apiKeyQuery = req.QueryString["api_key"] ?? string.Empty;

            // Enforce valid Emby auth on every request
            bool validAuth = authHeader.StartsWith("MediaBrowser ", StringComparison.Ordinal) &&
                             tokenHeader == EmbyToken &&
                             (req.Url!.AbsolutePath.Contains("/Users/") || apiKeyQuery == EmbyToken);

            if (!validAuth)
            {
                res.StatusCode = 401;
                await WriteTextAsync(res, "Missing or invalid Emby MediaBrowser auth / api_key", "text/plain");
                return;
            }

            var path = req.Url!.AbsolutePath;

            // Single-item hydration endpoints: /emby/Users/{userId}/Items/{itemId}
            if (path.Equals($"/emby/Users/{EmbyUserId}/Items/movie-100", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, new
                {
                    Id = "movie-100",
                    Name = "الرسالة",
                    Type = "Movie",
                    ProductionYear = 1976,
                    IsFolder = false,
                    CanDownload = true,
                    MediaSources = new[]
                    {
                        new { Id = "ms-movie-100", Path = "/movies/Al-Risalah.1976.mkv", Container = "mkv", Size = (long)movieBytes.Length }
                    }
                });
                return;
            }

            if (path.Equals($"/emby/Users/{EmbyUserId}/Items/ep-200", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, new
                {
                    Id = "ep-200",
                    Name = "الحلقة الأولى",
                    Type = "Episode",
                    SeriesName = "عمر",
                    ParentIndexNumber = 1,
                    IndexNumber = 1,
                    IsFolder = false,
                    CanDownload = true,
                    MediaSources = new[]
                    {
                        new { Id = "ms-ep-200", Path = "/tv/Omar/S01E01.mp4", Container = "mp4", Size = (long)episodeBytes.Length }
                    }
                });
                return;
            }

            if (path.Equals($"/emby/Users/{EmbyUserId}/Items/folder-300", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, new
                {
                    Id = "folder-300",
                    Name = "مجلد الوثائقيات",
                    Type = "Folder",
                    IsFolder = true,
                    CanDownload = false
                });
                return;
            }

            // Children listing for folder-300
            if (path.Equals($"/emby/Users/{EmbyUserId}/Items", StringComparison.OrdinalIgnoreCase) &&
                req.QueryString["ParentId"] == "folder-300")
            {
                await WriteJsonAsync(res, new
                {
                    Items = new object[]
                    {
                        new
                        {
                            Id = "vid-301",
                            Name = "Wild_Arabia",
                            Type = "Video",
                            IsFolder = false,
                            CanDownload = true,
                            MediaSources = new[]
                            {
                                new { Id = "ms-vid-301", Path = "/docs/Wild_Arabia.mkv", Container = "mkv", Size = (long)folderVideoBytes.Length }
                            }
                        },
                        new
                        {
                            Id = "sub-302",
                            Name = "Wild_Arabia.srt",
                            Type = "Subtitle",
                            IsFolder = false,
                            CanDownload = true,
                            Path = "/docs/Wild_Arabia.srt",
                            Size = (long)folderSubBytes.Length
                        }
                    }
                });
                return;
            }

            // Movie download: succeeds on /emby/Items/movie-100/Download?mediaSourceId=ms-movie-100&api_key=...
            if (path.Equals("/emby/Items/movie-100/Download", StringComparison.OrdinalIgnoreCase))
            {
                await WriteBinaryAsync(res, movieBytes);
                return;
            }

            // Episode download: simulate an Emby build that returns 400 Bad Request when mediaSourceId is passed,
            // and succeeds on /emby/Items/ep-200/Download?api_key=... (verifies automatic authorized fallback!)
            if (path.Equals("/emby/Items/ep-200/Download", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(req.QueryString["mediaSourceId"]))
                {
                    res.StatusCode = 400;
                    await WriteTextAsync(res, "mediaSourceId parameter not supported on this build", "text/plain");
                    return;
                }
                await WriteBinaryAsync(res, episodeBytes);
                return;
            }

            // Folder video: simulate /Download returning 400, succeeding on /emby/Items/vid-301/File?api_key=...
            if (path.Equals("/emby/Items/vid-301/Download", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/Items/vid-301/Download", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 400;
                await WriteTextAsync(res, "Download endpoint unavailable for container", "text/plain");
                return;
            }
            if (path.Equals("/emby/Items/vid-301/File", StringComparison.OrdinalIgnoreCase))
            {
                await WriteBinaryAsync(res, folderVideoBytes);
                return;
            }

            if (path.Equals("/emby/Items/sub-302/Download", StringComparison.OrdinalIgnoreCase))
            {
                await WriteBinaryAsync(res, folderSubBytes);
                return;
            }

            res.StatusCode = 404;
            res.Close();
        });

        var profile = new EstirahaProfile
        {
            Id = "alhamoor-emby",
            DisplayName = "استراحة الهامور",
            // Intentionally include /web/index.html to verify NormalizeBaseUri handles it!
            BaseUrl = server.BaseUrl + "/web/index.html",
            Kind = EstirahaKind.EmbyServer,
            UserId = EmbyUserId,
            DeviceId = "webview-device-42"
        };

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var connector = new EmbyConnector(client);
        var expander = new LibraryBatchExpansionService();
        var logs = new List<DownloadLogEntry>();

        var tempDir = Path.Combine(Path.GetTempPath(), "EmbyFixTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // Simulate raw unhydrated WebView DOM selections:
            // 1) Movie, 2) Episode, 3) Folder (intentionally missing data-type so hydration MUST fix IsContainer=true!)
            var movieWebItem = WebViewSessionParser.ToMediaItem(new WebViewDetectedItem
            {
                Id = "movie-100",
                Title = "الرسالة",
                Kind = "movie",
                EmbyItemId = "movie-100",
                EmbyType = "Movie",
                IsContainer = false
            }, profile);

            var episodeWebItem = WebViewSessionParser.ToMediaItem(new WebViewDetectedItem
            {
                Id = "ep-200",
                Title = "الحلقة الأولى",
                Kind = "episode",
                EmbyItemId = "ep-200",
                EmbyType = "Episode",
                IsContainer = false
            }, profile);

            var unhydratedFolderWebItem = WebViewSessionParser.ToMediaItem(new WebViewDetectedItem
            {
                Id = "folder-300",
                Title = "مجلد الوثائقيات",
                Kind = "file", // Deliberately wrong from missing DOM data-type!
                EmbyItemId = "folder-300",
                EmbyType = "",
                IsContainer = false
            }, profile);

            var expansion = await expander.ExpandSelectionAsync(
                connector,
                profile,
                EmbyToken,
                [movieWebItem, episodeWebItem, unhydratedFolderWebItem],
                mode: CopyOperationMode.AutoSmart);

            Assert.Empty(expansion.SkippedReasons);
            Assert.Equal(4, expansion.Entries.Count); // Movie + Episode + 2 files inside hydrated Folder

            using var manager = new ResumableDownloadManager(client, maxConcurrentDownloads: 2);
            manager.LogAdded += entry => logs.Add(entry);

            foreach (var entry in expansion.Entries)
            {
                var res = manager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, tempDir);
                Assert.Equal(EnqueueOutcome.Queued, res.Outcome);
            }

            await manager.WaitForAllAsync();

            var snap = manager.GetBatchProgressSnapshot();
            Assert.Equal(4, snap.CompletedFiles);
            Assert.Equal(0, snap.FailedFiles);

            // Verify every file exists with exact SHA-256 and non-zero size
            AssertSha256(Path.Combine(tempDir, "الأفلام", "الرسالة (1976).mkv"), movieBytes);
            AssertSha256(Path.Combine(tempDir, "المسلسلات", "عمر", "الموسم 01", "S01E01 - الحلقة الأولى.mp4"), episodeBytes);
            AssertSha256(Path.Combine(tempDir, "مجلد الوثائقيات", "Wild_Arabia.mkv"), folderVideoBytes);
            AssertSha256(Path.Combine(tempDir, "مجلد الوثائقيات", "Wild_Arabia.srt"), folderSubBytes);

            // Ensure api_key secret is NEVER leaked into diagnostic logs!
            Assert.DoesNotContain(logs, l => l.Message.Contains(EmbyToken, StringComparison.Ordinal));
            Assert.Contains(logs, l => l.Message.Contains("api_key=***", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task StrictValidation_RejectsZeroByte_Truncated_HtmlErrorPage_AndLogsReal400Details()
    {
        await using var server = new EphemeralHttpServer(async ctx =>
        {
            var path = ctx.Request.Url!.AbsolutePath;
            var res = ctx.Response;

            if (path == "/zero-byte.mp4")
            {
                res.StatusCode = 200;
                res.ContentType = "video/mp4";
                res.ContentLength64 = 0;
                res.Close();
                return;
            }

            if (path == "/html-error-as-200.mp4")
            {
                res.StatusCode = 200;
                await WriteTextAsync(res, "<html><body>Session Expired - Please Sign In</body></html>", "text/html");
                return;
            }

            if (path == "/bad-request-400.mp4")
            {
                res.StatusCode = 400;
                await WriteTextAsync(res, "Invalid item id: item cannot be downloaded directly", "text/plain");
                return;
            }

            if (path == "/truncated.mp4")
            {
                // Advertise 20000 bytes in Content-Length, write only 4096 bytes and abort connection!
                res.StatusCode = 200;
                res.ContentType = "application/octet-stream";
                res.ContentLength64 = 20000;
                var partial = CreateBytes(4096, seed: 77);
                await res.OutputStream.WriteAsync(partial);
                await res.OutputStream.FlushAsync();
                res.Abort();
                return;
            }

            res.StatusCode = 404;
            res.Close();
        });

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var manager = new ResumableDownloadManager(client, maxConcurrentDownloads: 2);
        var logs = new List<DownloadLogEntry>();
        manager.LogAdded += entry => logs.Add(entry);

        var profile = new EstirahaProfile
        {
            Id = "alhamoor-emby",
            DisplayName = "استراحة الهامور",
            BaseUrl = server.BaseUrl,
            Kind = EstirahaKind.EmbyServer
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "StrictValTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var zeroTask = manager.Enqueue(
                profile,
                new MediaItem { Id = "z1", Name = "zero-byte.mp4", FileName = "zero-byte.mp4", CanDownload = true },
                new DownloadRequestSpec { Url = server.BaseUrl + "/zero-byte.mp4", SuggestedFileName = "zero-byte.mp4" },
                tempDir,
                createSubfolders: false);

            var htmlTask = manager.Enqueue(
                profile,
                new MediaItem { Id = "h1", Name = "html-error-as-200.mp4", FileName = "html-error-as-200.mp4", CanDownload = true },
                new DownloadRequestSpec { Url = server.BaseUrl + "/html-error-as-200.mp4", SuggestedFileName = "html-error-as-200.mp4" },
                tempDir,
                createSubfolders: false);

            var badReqTask = manager.Enqueue(
                profile,
                new MediaItem { Id = "b1", Name = "bad-request-400.mp4", FileName = "bad-request-400.mp4", CanDownload = true },
                new DownloadRequestSpec { Url = server.BaseUrl + "/bad-request-400.mp4?api_key=TOPSECRET123", SuggestedFileName = "bad-request-400.mp4" },
                tempDir,
                createSubfolders: false);

            var truncatedTask = manager.Enqueue(
                profile,
                new MediaItem { Id = "t1", Name = "truncated.mp4", FileName = "truncated.mp4", CanDownload = true },
                new DownloadRequestSpec { Url = server.BaseUrl + "/truncated.mp4", SuggestedFileName = "truncated.mp4" },
                tempDir,
                createSubfolders: false);

            await manager.WaitForAllAsync();

            // NONE of these 4 broken responses may EVER be marked Completed!
            Assert.Equal(DownloadStatus.Failed, zeroTask.Status);
            Assert.False(File.Exists(zeroTask.DestinationPath));

            Assert.Equal(DownloadStatus.Failed, htmlTask.Status);
            Assert.Contains("text/html", htmlTask.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(htmlTask.DestinationPath));

            Assert.Equal(DownloadStatus.Failed, badReqTask.Status);
            Assert.Contains("HTTP 400", badReqTask.ErrorMessage);
            Assert.Contains("Invalid item id", badReqTask.ErrorMessage);
            Assert.DoesNotContain("TOPSECRET123", badReqTask.DiagnosticDetails);
            Assert.Contains("api_key=***", badReqTask.DiagnosticDetails);
            Assert.False(File.Exists(badReqTask.DestinationPath));

            Assert.Equal(DownloadStatus.Failed, truncatedTask.Status);
            Assert.False(File.Exists(truncatedTask.DestinationPath));

            // Confirm logs captured real error messages without leaking secret api_key
            Assert.Contains(logs, l => l.Level == "ERROR" && l.Message.Contains("Invalid item id"));
            Assert.DoesNotContain(logs, l => l.Message.Contains("TOPSECRET123"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] CreateBytes(int len, int seed)
    {
        var b = new byte[len];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static void AssertSha256(string path, byte[] expected)
    {
        Assert.True(File.Exists(path), $"Missing expected file: {path}");
        var actual = File.ReadAllBytes(path);
        Assert.Equal(expected.Length, actual.Length);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(expected)),
            Convert.ToHexString(SHA256.HashData(actual)));
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, object obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static async Task WriteTextAsync(HttpListenerResponse res, string text, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        res.ContentType = contentType;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static async Task WriteBinaryAsync(HttpListenerResponse res, byte[] data)
    {
        res.StatusCode = 200;
        res.AddHeader("Accept-Ranges", "bytes");
        res.ContentType = "application/octet-stream";
        res.ContentLength64 = data.Length;
        await res.OutputStream.WriteAsync(data);
        res.Close();
    }

    private sealed class EphemeralHttpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public EphemeralHttpServer(Func<HttpListenerContext, Task> handler)
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            BaseUrl = $"http://127.0.0.1:{port}";
            _listener = new HttpListener();
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();

            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        var ctx = await _listener.GetContextAsync();
                        _ = Task.Run(async () =>
                        {
                            try { await handler(ctx); }
                            catch
                            {
                                try { ctx.Response.Abort(); } catch { }
                            }
                        });
                    }
                    catch { break; }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
