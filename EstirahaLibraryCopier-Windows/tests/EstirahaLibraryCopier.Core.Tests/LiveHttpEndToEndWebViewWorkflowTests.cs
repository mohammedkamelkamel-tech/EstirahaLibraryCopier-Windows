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
/// Real live TCP HTTP end-to-end verification tests running against local HttpListener servers
/// (Emby server simulation for Estiraha 1 + Authenticated Web Portal simulation for Estiraha 2)
/// verifying WebView2 session extraction, in-page selection bridge parsing, Method 1 (Series),
/// Method 2 (Full Nested Folder Mirror), real binary downloads with SHA-256 integrity,
/// HTTP Range 206 pause/resume, permission enforcement, and cross-Estiraha batches.
/// </summary>
public sealed class LiveHttpEndToEndWebViewWorkflowTests
{
    private const string ValidEmbyToken = "live-webview-emby-token-9911";
    private const string ValidEmbyUserId = "user-alhamoor-42";
    private const string ValidPortalCookie = "portal_session=valid-webview-cookie-7788";

    [Fact]
    public void WebViewBridge_ExtractsEmbySession_AndBuildsValidScript()
    {
        var scriptEmby = WebViewSelectionBridgeScript.Build("alhamoor-emby", isEmby: true);
        var scriptPortal = WebViewSelectionBridgeScript.Build("second-estiraha", isEmby: false);

        Assert.Contains("window.__elcBridge", scriptEmby);
        Assert.Contains("IS_EMBY = true", scriptEmby);
        Assert.Contains("IS_EMBY = false", scriptPortal);
        Assert.Contains("elc-overlay-box", scriptEmby);

        var localStorageJson = """
        {
          "Servers": [
            {
              "ManualAddress": "http://30.30.30.30:8096",
              "LocalAddress": "http://192.168.1.50:8096",
              "UserId": "user-alhamoor-42",
              "AccessToken": "live-webview-emby-token-9911"
            }
          ]
        }
        """;

        var session = WebViewSessionParser.TryExtractEmbySessionFromCredentialsJson(
            localStorageJson,
            "http://30.30.30.30:8096/web/index.html#!/home");

        Assert.NotNull(session);
        Assert.Equal(ValidEmbyUserId, session!.UserId);
        Assert.Equal(ValidEmbyToken, session.AccessToken);
    }

    [Fact]
    public async Task EndToEnd_LiveTcpHttp_BothEstirahas_SeriesAndFolderMirror_AndRange206Resume()
    {
        // Generate deterministic non-trivial binary payloads to verify full SHA-256 integrity over real TCP HTTP
        var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ep1"] = CreateDeterministicPayload(320 * 1024, seed: 101),
            ["ep2"] = CreateDeterministicPayload(280 * 1024, seed: 102),
            ["ep3"] = CreateDeterministicPayload(350 * 1024, seed: 103),
            ["emby-folder-vid"] = CreateDeterministicPayload(210 * 1024, seed: 201),
            ["emby-folder-sub"] = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:03,000\nترجمة عربية تجريبية\n"),
            ["portal-series-ep1"] = CreateDeterministicPayload(310 * 1024, seed: 301),
            ["portal-series-ep2"] = CreateDeterministicPayload(290 * 1024, seed: 302),
            ["portal-nested-video"] = CreateDeterministicPayload(260 * 1024, seed: 401),
            ["portal-nested-srt"] = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:04,000\nملف ترجمة متداخل\n"),
            ["portal-nested-zip"] = CreateDeterministicPayload(140 * 1024, seed: 402),
            ["portal-resume-file"] = CreateDeterministicPayload(512 * 1024, seed: 505),
        };

        await using var embyServer = new LiveLocalHttpServer(ctx => HandleEmbyRequestAsync(ctx, payloads));
        await using var portalServer = new LiveLocalHttpServer(ctx => HandlePortalRequestAsync(ctx, payloads));

        var embyProfile = new EstirahaProfile
        {
            Id = "alhamoor-emby",
            DisplayName = "استراحة الهامور",
            BaseUrl = embyServer.BaseUrl,
            Kind = EstirahaKind.EmbyServer,
            AuthMode = AuthMode.ApiKeyOrToken,
            DeviceId = "test-device-win10"
        };

        // Simulate WebView2 capturing the live Emby localStorage session
        var embyCredsJson = JsonSerializer.Serialize(new
        {
            Servers = new[]
            {
                new
                {
                    ManualAddress = embyServer.BaseUrl,
                    UserId = ValidEmbyUserId,
                    AccessToken = ValidEmbyToken
                }
            }
        });
        var extractedEmbySession = WebViewSessionParser.TryExtractEmbySessionFromCredentialsJson(
            embyCredsJson,
            embyServer.BaseUrl + "/web/index.html");
        Assert.NotNull(extractedEmbySession);
        embyProfile.UserId = extractedEmbySession!.UserId;

        var portalProfile = new EstirahaProfile
        {
            Id = "second-estiraha",
            DisplayName = "الاستراحة الثانية",
            BaseUrl = portalServer.BaseUrl,
            Kind = EstirahaKind.WebPortal,
            AuthMode = AuthMode.BrowserSessionCookies
        };

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var embyConnector = new EmbyConnector(httpClient);
        var portalConnector = new HttpPortalConnector(httpClient);
        var expansionService = new LibraryBatchExpansionService();

        var tempRoot = Path.Combine(Path.GetTempPath(), "EstirahaLiveE2E_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            // ------------------------------------------------------------------
            // TEST A: WebView selection JSON -> Method 1 (Series) on BOTH Estirahas
            // ------------------------------------------------------------------
            var embyBridgeJson = JsonSerializer.Serialize(new
            {
                action = "selectionChanged",
                profileId = embyProfile.Id,
                selected = true,
                item = new
                {
                    id = "series-corona",
                    title = "جمهورية كورونا",
                    kind = "series",
                    embyItemId = "series-corona",
                    embyType = "Series",
                    isContainer = true,
                    isSelected = true
                }
            });
            var parsedEmbyMsg = WebViewSessionParser.ParseBridgeMessage(embyBridgeJson);
            Assert.NotNull(parsedEmbyMsg?.Item);
            var embySeriesItem = WebViewSessionParser.ToMediaItem(parsedEmbyMsg!.Item!, embyProfile);

            var portalBridgeJson = JsonSerializer.Serialize(new
            {
                action = "selectionChanged",
                profileId = portalProfile.Id,
                selected = true,
                item = new
                {
                    id = portalServer.BaseUrl + "/series/Ghorbat-Al-Bun/",
                    title = "غربة البن",
                    href = portalServer.BaseUrl + "/series/Ghorbat-Al-Bun/",
                    kind = "folder",
                    isContainer = true,
                    isSelected = true
                }
            });
            var parsedPortalMsg = WebViewSessionParser.ParseBridgeMessage(portalBridgeJson);
            Assert.NotNull(parsedPortalMsg?.Item);
            var portalSeriesItem = WebViewSessionParser.ToMediaItem(parsedPortalMsg!.Item!, portalProfile);

            var combinedSeriesSelections = new List<CrossProfileSelectionItem>
            {
                new()
                {
                    Profile = embyProfile,
                    Connector = embyConnector,
                    UnprotectedSecret = extractedEmbySession.AccessToken,
                    Item = embySeriesItem
                },
                new()
                {
                    Profile = portalProfile,
                    Connector = portalConnector,
                    UnprotectedSecret = ValidPortalCookie,
                    Item = portalSeriesItem
                }
            };

            var seriesExpansion = await expansionService.ExpandMultiProfileSelectionAsync(
                combinedSeriesSelections,
                CopyOperationMode.SeriesAndEpisodes);

            // 3 allowed Emby episodes (1 locked episode with CanDownload=false must be skipped) + 2 Portal episodes = 5
            Assert.Equal(5, seriesExpansion.Entries.Count);
            Assert.Single(seriesExpansion.SkippedReasons);

            var seriesDest = Path.Combine(tempRoot, "SeriesBatch");
            using (var dlManager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 2))
            {
                foreach (var entry in seriesExpansion.Entries)
                {
                    var enq = dlManager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, seriesDest);
                    Assert.Equal(EnqueueOutcome.Queued, enq.Outcome);
                }

                await dlManager.WaitForAllAsync();
                var snap = dlManager.GetBatchProgressSnapshot();
                Assert.Equal(5, snap.CompletedFiles);
                Assert.Equal(0, snap.FailedFiles);
                Assert.Equal(100.0, snap.OverallPercentage, 1);

                // Verify exact folder tree & SHA-256 for every single downloaded episode!
                var ep1Path = Path.Combine(seriesDest, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E01 - البداية.mkv");
                var ep2Path = Path.Combine(seriesDest, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E02 - الحجر.mkv");
                var ep3Path = Path.Combine(seriesDest, "المسلسلات", "جمهورية كورونا", "الموسم 02", "S02E01 - العودة.mkv");
                var pEp1Path = Path.Combine(seriesDest, "المسلسلات", "غربة البن", "الموسم 01", "Episode_01.mp4");
                var pEp2Path = Path.Combine(seriesDest, "المسلسلات", "غربة البن", "الموسم 02", "Episode_02.mp4");

                AssertFileSha256Matches(ep1Path, payloads["ep1"]);
                AssertFileSha256Matches(ep2Path, payloads["ep2"]);
                AssertFileSha256Matches(ep3Path, payloads["ep3"]);
                AssertFileSha256Matches(pEp1Path, payloads["portal-series-ep1"]);
                AssertFileSha256Matches(pEp2Path, payloads["portal-series-ep2"]);
            }

            // ------------------------------------------------------------------
            // TEST B: Method 2 (Full Nested Folder Mirror) on BOTH Estirahas
            // ------------------------------------------------------------------
            var embyFolderItem = WebViewSessionParser.ToMediaItem(new WebViewDetectedItem
            {
                Id = "folder-docs-root",
                Title = "وثائقيات مختارة",
                Kind = "folder",
                EmbyItemId = "folder-docs-root",
                EmbyType = "Folder",
                IsContainer = true
            }, embyProfile);

            var portalFolderItem = WebViewSessionParser.ToMediaItem(new WebViewDetectedItem
            {
                Id = portalServer.BaseUrl + "/archive/Arabic-Pack/",
                Title = "Arabic-Pack",
                Href = portalServer.BaseUrl + "/archive/Arabic-Pack/",
                Kind = "folder",
                IsContainer = true
            }, portalProfile);

            var folderExpansion = await expansionService.ExpandMultiProfileSelectionAsync(
                [
                    new()
                    {
                        Profile = embyProfile,
                        Connector = embyConnector,
                        UnprotectedSecret = extractedEmbySession.AccessToken,
                        Item = embyFolderItem
                    },
                    new()
                    {
                        Profile = portalProfile,
                        Connector = portalConnector,
                        UnprotectedSecret = ValidPortalCookie,
                        Item = portalFolderItem
                    }
                ],
                CopyOperationMode.FullFolderMirror);

            // Emby folder (2 files in nested subfolder) + Portal folder (3 files across nested subfolders; 1 403 restricted dir skipped) = 5 files
            Assert.Equal(5, folderExpansion.Entries.Count);
            Assert.Contains(folderExpansion.SkippedReasons, r => r.Contains("Restricted-VIP", StringComparison.OrdinalIgnoreCase));

            var mirrorDest = Path.Combine(tempRoot, "FolderMirrorBatch");
            using (var dlManager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 3))
            {
                foreach (var entry in folderExpansion.Entries)
                {
                    var enq = dlManager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, mirrorDest);
                    Assert.Equal(EnqueueOutcome.Queued, enq.Outcome);
                }

                await dlManager.WaitForAllAsync();
                Assert.Equal(5, dlManager.GetBatchProgressSnapshot().CompletedFiles);

                AssertFileSha256Matches(
                    Path.Combine(mirrorDest, "وثائقيات مختارة", "الطبيعة", "Nature_4K.mkv"),
                    payloads["emby-folder-vid"]);
                AssertFileSha256Matches(
                    Path.Combine(mirrorDest, "وثائقيات مختارة", "الطبيعة", "Nature_4K.ar.srt"),
                    payloads["emby-folder-sub"]);
                AssertFileSha256Matches(
                    Path.Combine(mirrorDest, "Arabic-Pack", "Videos", "Clip_01.mp4"),
                    payloads["portal-nested-video"]);
                AssertFileSha256Matches(
                    Path.Combine(mirrorDest, "Arabic-Pack", "Videos", "Subtitles", "Clip_01.srt"),
                    payloads["portal-nested-srt"]);
                AssertFileSha256Matches(
                    Path.Combine(mirrorDest, "Arabic-Pack", "Extras", "Bonus_Pack.zip"),
                    payloads["portal-nested-zip"]);
            }

            // ------------------------------------------------------------------
            // TEST C: Real TCP HTTP Range 206 Partial Content Resume Verification
            // ------------------------------------------------------------------
            var resumeDest = Path.Combine(tempRoot, "ResumeTest");
            Directory.CreateDirectory(resumeDest);
            var targetFile = Path.Combine(resumeDest, "Large_Movie.mp4");
            var partFile = targetFile + ".part";

            // Pre-seed the first 200 KB of the 512 KB payload to simulate a paused transfer
            var fullResumeBytes = payloads["portal-resume-file"];
            await File.WriteAllBytesAsync(partFile, fullResumeBytes[..(200 * 1024)]);

            var resumeItem = new MediaItem
            {
                Id = portalServer.BaseUrl + "/resume/Large_Movie.mp4",
                ProfileId = portalProfile.Id,
                Name = "Large_Movie.mp4",
                FileName = "Large_Movie.mp4",
                ItemType = MediaItemType.VideoFile,
                CanDownload = true,
                DirectDownloadUrl = portalServer.BaseUrl + "/resume/Large_Movie.mp4"
            };

            var resumeSpec = await portalConnector.ResolveDownloadRequestAsync(
                portalProfile,
                ValidPortalCookie,
                resumeItem);

            using (var resumeManager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 1))
            {
                var task = resumeManager.Enqueue(portalProfile, resumeItem, resumeSpec, resumeDest, createSubfolders: false);
                await resumeManager.WaitForTaskAsync(task.Id);

                Assert.Equal(DownloadStatus.Completed, task.Status);
                Assert.True(task.SupportsResume);
                Assert.False(File.Exists(partFile));
                AssertFileSha256Matches(targetFile, fullResumeBytes);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task HandleEmbyRequestAsync(
        HttpListenerContext ctx,
        Dictionary<string, byte[]> payloads)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var token = req.Headers["X-Emby-Token"] ?? req.QueryString["api_key"];

        if (!string.Equals(token, ValidEmbyToken, StringComparison.Ordinal))
        {
            res.StatusCode = 401;
            res.Close();
            return;
        }

        var path = req.Url!.AbsolutePath;
        if (path.EndsWith("/Items", StringComparison.OrdinalIgnoreCase))
        {
            var parentId = req.QueryString["ParentId"] ?? string.Empty;
            object body = parentId switch
            {
                "series-corona" => new
                {
                    Items = new object[]
                    {
                        new { Id = "season-1", Name = "Season 1", Type = "Season", SeriesName = "جمهورية كورونا", IndexNumber = 1, IsFolder = true, CanDownload = false },
                        new { Id = "season-2", Name = "Season 2", Type = "Season", SeriesName = "جمهورية كورونا", IndexNumber = 2, IsFolder = true, CanDownload = false }
                    }
                },
                "season-1" => new
                {
                    Items = new object[]
                    {
                        new { Id = "ep1", Name = "البداية", Type = "Episode", SeriesName = "جمهورية كورونا", ParentIndexNumber = 1, IndexNumber = 1, Container = "mkv", CanDownload = true, MediaSources = new[] { new { Path = "/media/ep1.mkv", Size = (long)payloads["ep1"].Length } } },
                        new { Id = "ep2", Name = "الحجر", Type = "Episode", SeriesName = "جمهورية كورونا", ParentIndexNumber = 1, IndexNumber = 2, Container = "mkv", CanDownload = true, MediaSources = new[] { new { Path = "/media/ep2.mkv", Size = (long)payloads["ep2"].Length } } },
                        new { Id = "ep-locked", Name = "حلقة محمية", Type = "Episode", SeriesName = "جمهورية كورونا", ParentIndexNumber = 1, IndexNumber = 3, Container = "mkv", CanDownload = false }
                    }
                },
                "season-2" => new
                {
                    Items = new object[]
                    {
                        new { Id = "ep3", Name = "العودة", Type = "Episode", SeriesName = "جمهورية كورونا", ParentIndexNumber = 2, IndexNumber = 1, Container = "mkv", CanDownload = true, MediaSources = new[] { new { Path = "/media/ep3.mkv", Size = (long)payloads["ep3"].Length } } }
                    }
                },
                "folder-docs-root" => new
                {
                    Items = new object[]
                    {
                        new { Id = "folder-docs-nature", Name = "الطبيعة", Type = "Folder", IsFolder = true, CanDownload = false }
                    }
                },
                "folder-docs-nature" => new
                {
                    Items = new object[]
                    {
                        new { Id = "emby-folder-vid", Name = "Nature_4K", Type = "Video", Container = "mkv", CanDownload = true, MediaSources = new[] { new { Path = "/docs/Nature_4K.mkv", Size = (long)payloads["emby-folder-vid"].Length } } },
                        new { Id = "emby-folder-sub", Name = "Nature_4K.ar.srt", Type = "Subtitle", Container = "srt", CanDownload = true, MediaSources = new[] { new { Path = "/docs/Nature_4K.ar.srt", Size = (long)payloads["emby-folder-sub"].Length } } }
                    }
                },
                _ => new { Items = Array.Empty<object>() }
            };

            var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = jsonBytes.Length;
            await res.OutputStream.WriteAsync(jsonBytes);
            res.Close();
            return;
        }

        // Emby official download endpoint: /Items/{id}/Download
        if (path.StartsWith("/Items/", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith("/Download", StringComparison.OrdinalIgnoreCase))
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var itemId = segments.Length >= 2 ? segments[1] : string.Empty;
            if (payloads.TryGetValue(itemId, out var data))
            {
                await WriteBinaryWithRangeSupportAsync(req, res, data, $"\"{itemId}-etag\"");
                return;
            }
        }

        res.StatusCode = 404;
        res.Close();
    }

    private static async Task HandlePortalRequestAsync(
        HttpListenerContext ctx,
        Dictionary<string, byte[]> payloads)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var cookieHeader = req.Headers["Cookie"] ?? string.Empty;

        if (!cookieHeader.Contains("portal_session=valid-webview-cookie-7788", StringComparison.Ordinal))
        {
            res.StatusCode = 401;
            res.Close();
            return;
        }

        var path = Uri.UnescapeDataString(req.Url!.AbsolutePath);

        if (path.Equals("/series/Ghorbat-Al-Bun/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(res, """
                <html><body>
                <a href="../">Parent Directory</a>
                <a href="Season 1/">Season 1/</a>
                <a href="Season 2/">Season 2/</a>
                </body></html>
                """);
            return;
        }
        if (path.Equals("/series/Ghorbat-Al-Bun/Season 1/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(res, """
                <html><body>
                <a href="../">Parent Directory</a>
                <a href="Episode_01.mp4">Episode_01.mp4</a>
                </body></html>
                """);
            return;
        }
        if (path.Equals("/series/Ghorbat-Al-Bun/Season 2/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(res, """
                <html><body>
                <a href="../">Parent Directory</a>
                <video controls><source src="Episode_02.mp4" type="video/mp4"></video>
                </body></html>
                """);
            return;
        }
        if (path.Equals("/series/Ghorbat-Al-Bun/Season 1/Episode_01.mp4", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBinaryWithRangeSupportAsync(req, res, payloads["portal-series-ep1"], "\"p-ep1\"");
            return;
        }
        if (path.Equals("/series/Ghorbat-Al-Bun/Season 2/Episode_02.mp4", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBinaryWithRangeSupportAsync(req, res, payloads["portal-series-ep2"], "\"p-ep2\"");
            return;
        }

        // Nested folder mirror routes on Portal 2
        if (path.Equals("/archive/Arabic-Pack/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(res, """
                <html><body>
                <a href="Videos/">Videos/</a>
                <a href="Extras/">Extras/</a>
                <a href="Restricted-VIP/">Restricted-VIP/</a>
                </body></html>
                """);
            return;
        }
        if (path.Equals("/archive/Arabic-Pack/Restricted-VIP/", StringComparison.OrdinalIgnoreCase))
        {
            res.StatusCode = 403;
            res.Close();
            return;
        }
        if (path.Equals("/archive/Arabic-Pack/Videos/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(res, """
                <html><body>
                <a href="Clip_01.mp4">Clip_01.mp4</a>
                <a href="Subtitles/">Subtitles/</a>
                </body></html>
                """);
            return;
        }
        if (path.Equals("/archive/Arabic-Pack/Videos/Subtitles/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(res, """
                <html><body><a href="Clip_01.srt">Clip_01.srt</a></body></html>
                """);
            return;
        }
        if (path.Equals("/archive/Arabic-Pack/Extras/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(res, """
                <html><body><a href="Bonus_Pack.zip">Bonus_Pack.zip</a></body></html>
                """);
            return;
        }
        if (path.Equals("/archive/Arabic-Pack/Videos/Clip_01.mp4", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBinaryWithRangeSupportAsync(req, res, payloads["portal-nested-video"], "\"p-vid\"");
            return;
        }
        if (path.Equals("/archive/Arabic-Pack/Videos/Subtitles/Clip_01.srt", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBinaryWithRangeSupportAsync(req, res, payloads["portal-nested-srt"], "\"p-srt\"");
            return;
        }
        if (path.Equals("/archive/Arabic-Pack/Extras/Bonus_Pack.zip", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBinaryWithRangeSupportAsync(req, res, payloads["portal-nested-zip"], "\"p-zip\"");
            return;
        }
        if (path.Equals("/resume/Large_Movie.mp4", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBinaryWithRangeSupportAsync(req, res, payloads["portal-resume-file"], "\"p-resume\"");
            return;
        }

        res.StatusCode = 404;
        res.Close();
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse res, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static async Task WriteBinaryWithRangeSupportAsync(
        HttpListenerRequest req,
        HttpListenerResponse res,
        byte[] data,
        string etag)
    {
        res.AddHeader("Accept-Ranges", "bytes");
        res.AddHeader("ETag", etag);
        res.ContentType = "application/octet-stream";

        var rangeHeader = req.Headers["Range"];
        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var rangeSpec = rangeHeader["bytes=".Length..].Split('-');
            if (long.TryParse(rangeSpec[0], out long start) && start >= 0 && start < data.Length)
            {
                long end = (rangeSpec.Length > 1 && long.TryParse(rangeSpec[1], out long parsedEnd))
                    ? Math.Min(parsedEnd, data.Length - 1)
                    : data.Length - 1;
                int count = (int)(end - start + 1);

                res.StatusCode = 206;
                res.AddHeader("Content-Range", $"bytes {start}-{end}/{data.Length}");
                res.ContentLength64 = count;
                await res.OutputStream.WriteAsync(data.AsMemory((int)start, count));
                res.Close();
                return;
            }
        }

        res.StatusCode = 200;
        res.ContentLength64 = data.Length;
        await res.OutputStream.WriteAsync(data);
        res.Close();
    }

    private static byte[] CreateDeterministicPayload(int sizeBytes, int seed)
    {
        var buffer = new byte[sizeBytes];
        new Random(seed).NextBytes(buffer);
        return buffer;
    }

    private static void AssertFileSha256Matches(string filePath, byte[] expectedBytes)
    {
        Assert.True(File.Exists(filePath), $"Expected downloaded file not found: {filePath}");
        var actualBytes = File.ReadAllBytes(filePath);
        Assert.Equal(expectedBytes.Length, actualBytes.Length);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(expectedBytes)),
            Convert.ToHexString(SHA256.HashData(actualBytes)));
    }

    private sealed class LiveLocalHttpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public string BaseUrl { get; }

        public LiveLocalHttpServer(Func<HttpListenerContext, Task> handler)
        {
            var port = GetAvailablePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener = new HttpListener();
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();

            _loopTask = Task.Run(async () =>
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
                                try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                            }
                        });
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                }
            });
        }

        private static int GetAvailablePort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            return ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
