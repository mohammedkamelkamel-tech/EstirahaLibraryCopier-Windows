using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Security;
using EstirahaLibraryCopier.Core.Storage;
using EstirahaLibraryCopier.Core.WebView;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

/// <summary>
/// Comprehensive v1.4.0 practical tests verifying:
/// 1. Repeated open/close/restart cycles, crash recovery, locked WebView2 lockfile recovery, atomic settings & secret-redacted logging.
/// 2. Multi-level hierarchical navigation (Level 1 -> Level 2 -> Level 3 -> Level 4+ -> Back -> Breadcrumb jump) on BOTH Estirahas + timeout guard.
/// 3. Real live TCP HTTP downloads with SHA-256 & exact byte verification on BOTH Estirahas:
///    - Single file at Level 4
///    - Full folder with nested subfolders
///    - Subfolder ONLY after opening parent folder (excluding siblings)
///    - Full series (all seasons & episodes)
///    - Mixed cross-level selection across BOTH Estirahas into one queue
/// </summary>
public sealed class StabilityAndMultiLevelExplorerTests
{
    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static byte[] MakeDeterministicPayload(string seed, int length)
    {
        var data = new byte[length];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(hash[i % hash.Length] ^ (i * 31));
        }
        return data;
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    private static string Sha256File(string path) =>
        Sha256Hex(File.ReadAllBytes(path));

    // =========================================================================
    // Test 1: Repeated Open/Close/Restart Cycles + Crash Recovery + Safe State
    // =========================================================================
    [Fact]
    public void RepeatedRestartCycles_AndUncleanCrashRecovery_NeverHangOrRestoreCorruptState()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"elc-v140-restart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1) Simulate 5 consecutive clean open -> work -> close cycles
            for (int cycle = 1; cycle <= 5; cycle++)
            {
                var guard = new AppHealthGuard(tempDir);
                guard.BeginSession();
                Assert.False(guard.RecoveredFromUncleanExit, $"Cycle {cycle} should start cleanly after previous clean close.");

                var dataDir = guard.PrepareSafeWebViewDataFolder("alhamoor", forceFreshReset: false);
                Assert.True(Directory.Exists(dataDir));
                Assert.EndsWith("alhamoor", dataDir, StringComparison.OrdinalIgnoreCase);

                guard.Log("INFO", "RestartTest", $"Cycle {cycle} token check: ?api_key=TOP_SECRET_123&Token=\"XYZ_999\"");
                guard.EndSessionCleanly();
                Assert.False(File.Exists(Path.Combine(tempDir, "session.lock")));
            }

            // 2) Verify secrets are redacted in persistent app.log
            var logPath = Path.Combine(tempDir, "logs", "app.log");
            Assert.True(File.Exists(logPath));
            var logText = File.ReadAllText(logPath);
            Assert.DoesNotContain("TOP_SECRET_123", logText);
            Assert.DoesNotContain("XYZ_999", logText);
            Assert.Contains("api_key=***", logText);

            // 3) Simulate a frozen/force-killed session leaving session.lock + held EBWebView\Lockfile
            var crashGuard = new AppHealthGuard(tempDir);
            crashGuard.BeginSession();
            // Notice: we DO NOT call EndSessionCleanly()!
            var ebWebViewDir = Path.Combine(tempDir, "WebView2", "alhamoor", "EBWebView");
            Directory.CreateDirectory(ebWebViewDir);
            var lockFilePath = Path.Combine(ebWebViewDir, "Lockfile");
            File.WriteAllText(lockFilePath, "held-by-orphaned-webview");

            // Hold an exclusive OS file lock on EBWebView\Lockfile (simulating orphaned msedgewebview2.exe!)
            using (var heldLock = new FileStream(lockFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var recoveryGuard = new AppHealthGuard(tempDir);
                recoveryGuard.BeginSession();
                Assert.True(recoveryGuard.RecoveredFromUncleanExit);

                // Must switch to a clean recovery WebView2 folder instead of blocking on locked folder!
                var safeRecoveryDir = recoveryGuard.PrepareSafeWebViewDataFolder("alhamoor", forceFreshReset: false);
                Assert.Contains("alhamoor-recovery-", safeRecoveryDir, StringComparison.OrdinalIgnoreCase);
                Assert.True(Directory.Exists(safeRecoveryDir));

                // Manual browser reset without closing app must also allocate a clean folder
                var manualResetDir = recoveryGuard.PrepareSafeWebViewDataFolder("portal2", forceFreshReset: true);
                Assert.Contains("portal2-recovery-", manualResetDir, StringComparison.OrdinalIgnoreCase);
                Assert.True(Directory.Exists(manualResetDir));

                recoveryGuard.EndSessionCleanly();
            }

            // 4) Verify atomic SettingsStore recovery from corrupted JSON without crashing or hanging
            var settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, "{ CORRUPTED_TRUNCATED_JSON_ON_POWER_LOSS ");
            var store = new SettingsStore(settingsPath, new InMemoryPlainSecretProtector());
            var recoveredSettings = store.Load();
            Assert.NotNull(recoveredSettings);
            Assert.Equal(2, recoveredSettings.Profiles.Count);
            // Corrupt file should be quarantined as .corrupt
            Assert.True(File.Exists(settingsPath + ".corrupt"));

            // Atomic save and clean reload
            recoveredSettings.MaxConcurrentDownloads = 4;
            store.Save(recoveredSettings);
            var reloaded = store.Load();
            Assert.Equal(4, reloaded.MaxConcurrentDownloads);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Test 2: WebView2 Bridge Script Anti-Freeze Structure Check
    // =========================================================================
    [Fact]
    public void WebViewBridgeScript_PreventsMutationObserverInfiniteLoop()
    {
        var script = WebViewSelectionBridgeScript.Build("alhamoor-emby", isEmby: true);
        Assert.Contains("elc-overlay-box", script);
        Assert.Contains("isOwnOverlayNode", script);
        Assert.Contains("isScanning", script);
        Assert.Contains("observer.disconnect()", script);
        Assert.DoesNotContain("getBoundingClientRect()", script);
    }

    // =========================================================================
    // Test 3: Multi-Level Navigation (Level 1 -> 2 -> 3 -> 4+ -> Back -> Breadcrumb)
    //         AND Live HTTP Downloads on BOTH Estirahas (Single File, Full Folder,
    //         Subfolder Only, Full Series, Mixed Cross-Level Queue)
    // =========================================================================
    [Fact]
    public async Task MultiLevelExplorer_AndAllDownloadModes_WorkOnBothEstirahas_WithLiveHttpAndSha256()
    {
        var embyPort = GetFreePort();
        var portalPort = GetFreePort();
        var embyBaseUrl = $"http://127.0.0.1:{embyPort}/";
        var portalBaseUrl = $"http://127.0.0.1:{portalPort}/";

        const string embyToken = "live-emby-v140-token";
        const string embyUserId = "user-v140-01";
        const string portalCookie = "ESTIRAHA_SESS=v140_authorized_cookie";

        // Payloads for real SHA-256 verification
        var embySingleFileBytes = MakeDeterministicPayload("emby-level4-single", 96 * 1024);
        var embySubAFile1Bytes = MakeDeterministicPayload("emby-subA-f1", 80 * 1024);
        var embySubBFile1Bytes = MakeDeterministicPayload("emby-subB-f1", 72 * 1024);
        var embySeriesS1E1Bytes = MakeDeterministicPayload("emby-corona-s1e1", 110 * 1024);
        var embySeriesS1E2Bytes = MakeDeterministicPayload("emby-corona-s1e2", 104 * 1024);
        var embySeriesS2E1Bytes = MakeDeterministicPayload("emby-corona-s2e1", 118 * 1024);

        var portalSingleFileBytes = MakeDeterministicPayload("portal-level4-single", 88 * 1024);
        var portalSubAFile1Bytes = MakeDeterministicPayload("portal-subA-f1", 64 * 1024);
        var portalSubBFile1Bytes = MakeDeterministicPayload("portal-subB-f1", 70 * 1024);
        var portalSeriesS1E1Bytes = MakeDeterministicPayload("portal-series-s1e1", 92 * 1024);
        var portalSeriesS2E1Bytes = MakeDeterministicPayload("portal-series-s2e1", 98 * 1024);

        using var embyListener = new HttpListener();
        embyListener.Prefixes.Add(embyBaseUrl);
        embyListener.Start();

        using var portalListener = new HttpListener();
        portalListener.Prefixes.Add(portalBaseUrl);
        portalListener.Start();

        using var serverCts = new CancellationTokenSource();

        // Start Live Estiraha 1 (Emby) 4-Level Server
        var embyServerTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await embyListener.GetContextAsync(); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var req = ctx.Request;
                        var res = ctx.Response;
                        var path = req.Url!.AbsolutePath;
                        var query = req.QueryString;

                        // Validate authorization header or api_key query
                        var tokenHdr = req.Headers["X-Emby-Token"] ?? query["api_key"];
                        if (!string.Equals(tokenHdr, embyToken, StringComparison.Ordinal))
                        {
                            res.StatusCode = 401;
                            res.Close();
                            return;
                        }

                        if (path.EndsWith($"/Users/{embyUserId}/Views", StringComparison.OrdinalIgnoreCase))
                        {
                            // Level 1: Root Libraries
                            var json = JsonSerializer.Serialize(new
                            {
                                Items = new object[]
                                {
                                    new { Id = "lib-archive", Name = "أرشيف الاستراحة", Type = "CollectionFolder", IsFolder = true, ChildCount = 2 },
                                    new { Id = "lib-series", Name = "المسلسلات العربية", Type = "CollectionFolder", IsFolder = true, ChildCount = 1 }
                                }
                            });
                            await WriteJsonAsync(res, json);
                            return;
                        }

                        if (path.EndsWith($"/Users/{embyUserId}/Items", StringComparison.OrdinalIgnoreCase))
                        {
                            var parentId = query["ParentId"];
                            var ids = query["Ids"];

                            // Single-item metadata hydration lookup
                            if (!string.IsNullOrWhiteSpace(ids))
                            {
                                var hydrated = BuildEmbyHydratedItem(ids, embySingleFileBytes.Length, embySubAFile1Bytes.Length, embySubBFile1Bytes.Length, embySeriesS1E1Bytes.Length, embySeriesS1E2Bytes.Length, embySeriesS2E1Bytes.Length);
                                await WriteJsonAsync(res, JsonSerializer.Serialize(new { Items = hydrated is null ? Array.Empty<object>() : new[] { hydrated } }));
                                return;
                            }

                            object[] children = parentId switch
                            {
                                // Level 2 under lib-archive
                                "lib-archive" => new object[]
                                {
                                    new { Id = "sub-docs", Name = "قسم الوثائقيات", Type = "Folder", IsFolder = true, ChildCount = 2 }
                                },
                                // Level 3 under sub-docs (two sibling folders!)
                                "sub-docs" => new object[]
                                {
                                    new { Id = "folder-space", Name = "مجلد الفضاء", Type = "Folder", IsFolder = true, ChildCount = 2 },
                                    new { Id = "folder-oceans", Name = "مجلد المحيطات", Type = "Folder", IsFolder = true, ChildCount = 1 }
                                },
                                // Level 4 under folder-space (nested subfolder + single video file)
                                "folder-space" => new object[]
                                {
                                    new { Id = "folder-space-hd", Name = "نسخة 4K", Type = "Folder", IsFolder = true, ChildCount = 1 },
                                    new { Id = "vid-single-l4", Name = "رحلة المريخ", Type = "Movie", IsFolder = false, CanDownload = true, Path = "/media/Mars_Trip.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-single-l4", Size = (long)embySingleFileBytes.Length, Container = "mp4", Path = "/media/Mars_Trip.mp4" } } }
                                },
                                // Level 5 under folder-space-hd
                                "folder-space-hd" => new object[]
                                {
                                    new { Id = "vid-subA-f1", Name = "الكواكب العملاقة", Type = "Video", IsFolder = false, CanDownload = true, Path = "/media/Giant_Planets.mkv", Container = "mkv", MediaSources = new[] { new { Id = "ms-subA-f1", Size = (long)embySubAFile1Bytes.Length, Container = "mkv", Path = "/media/Giant_Planets.mkv" } } }
                                },
                                // Level 4 under folder-oceans
                                "folder-oceans" => new object[]
                                {
                                    new { Id = "vid-subB-f1", Name = "أعماق البحار", Type = "Video", IsFolder = false, CanDownload = true, Path = "/media/Deep_Sea.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-subB-f1", Size = (long)embySubBFile1Bytes.Length, Container = "mp4", Path = "/media/Deep_Sea.mp4" } } }
                                },
                                // Level 2 under lib-series
                                "lib-series" => new object[]
                                {
                                    new { Id = "series-corona", Name = "جمهورية كورونا", Type = "Series", IsFolder = true, ChildCount = 2 }
                                },
                                // Level 3 under series-corona (Seasons)
                                "series-corona" => new object[]
                                {
                                    new { Id = "season-1", Name = "الموسم 1", Type = "Season", IsFolder = true, IndexNumber = 1, SeriesName = "جمهورية كورونا", ChildCount = 2 },
                                    new { Id = "season-2", Name = "الموسم 2", Type = "Season", IsFolder = true, IndexNumber = 2, SeriesName = "جمهورية كورونا", ChildCount = 1 }
                                },
                                // Level 4 under seasons (Episodes)
                                "season-1" => new object[]
                                {
                                    new { Id = "ep-s1e1", Name = "البداية", Type = "Episode", IsFolder = false, CanDownload = true, ParentIndexNumber = 1, IndexNumber = 1, SeriesName = "جمهورية كورونا", SeasonName = "الموسم 1", Path = "/tv/S01E01.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-s1e1", Size = (long)embySeriesS1E1Bytes.Length, Container = "mp4", Path = "/tv/S01E01.mp4" } } },
                                    new { Id = "ep-s1e2", Name = "التحول", Type = "Episode", IsFolder = false, CanDownload = true, ParentIndexNumber = 1, IndexNumber = 2, SeriesName = "جمهورية كورونا", SeasonName = "الموسم 1", Path = "/tv/S01E02.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-s1e2", Size = (long)embySeriesS1E2Bytes.Length, Container = "mp4", Path = "/tv/S01E02.mp4" } } }
                                },
                                "season-2" => new object[]
                                {
                                    new { Id = "ep-s2e1", Name = "العودة", Type = "Episode", IsFolder = false, CanDownload = true, ParentIndexNumber = 2, IndexNumber = 1, SeriesName = "جمهورية كورونا", SeasonName = "الموسم 2", Path = "/tv/S02E01.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-s2e1", Size = (long)embySeriesS2E1Bytes.Length, Container = "mp4", Path = "/tv/S02E01.mp4" } } }
                                },
                                _ => Array.Empty<object>()
                            };

                            await WriteJsonAsync(res, JsonSerializer.Serialize(new { Items = children }));
                            return;
                        }

                        if (path.EndsWith("/Download", StringComparison.OrdinalIgnoreCase))
                        {
                            // Emby /emby/Items/{id}/Download?mediaSourceId=...&api_key=...
                            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                            var itemId = parts.Length >= 3 ? parts[^2] : string.Empty;
                            var payload = itemId switch
                            {
                                "vid-single-l4" => embySingleFileBytes,
                                "vid-subA-f1" => embySubAFile1Bytes,
                                "vid-subB-f1" => embySubBFile1Bytes,
                                "ep-s1e1" => embySeriesS1E1Bytes,
                                "ep-s1e2" => embySeriesS1E2Bytes,
                                "ep-s2e1" => embySeriesS2E1Bytes,
                                _ => null
                            };

                            if (payload is null)
                            {
                                res.StatusCode = 404;
                                res.Close();
                                return;
                            }

                            res.StatusCode = 200;
                            res.ContentType = "video/mp4";
                            res.ContentLength64 = payload.Length;
                            await res.OutputStream.WriteAsync(payload);
                            res.Close();
                            return;
                        }

                        res.StatusCode = 404;
                        res.Close();
                    }
                    catch
                    {
                        try { ctx.Response.Close(); } catch { }
                    }
                });
            }
        });

        // Start Live Estiraha 2 (Web Portal HTML Directory) 4-Level Server
        var portalServerTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await portalListener.GetContextAsync(); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var req = ctx.Request;
                        var res = ctx.Response;
                        var cookieHdr = req.Headers["Cookie"] ?? string.Empty;
                        if (!cookieHdr.Contains("ESTIRAHA_SESS=v140_authorized_cookie", StringComparison.Ordinal))
                        {
                            res.StatusCode = 403;
                            res.Close();
                            return;
                        }

                        var path = Uri.UnescapeDataString(req.Url!.AbsolutePath);

                        if (path == "/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="/archive/">Archive</a>
                                  <a href="/series/">Series</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/archive/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/archive/docs/">Docs</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/archive/docs/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/archive/docs/nature/">Nature</a>
                                  <a href="/archive/docs/history/">History</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/archive/docs/nature/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/archive/docs/nature/4k/">4K</a>
                                  <a href="/archive/docs/nature/Wild_Earth.mp4">Wild_Earth.mp4</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/archive/docs/nature/4k/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/archive/docs/nature/4k/Forest_4K.mkv">Forest_4K.mkv</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/archive/docs/history/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/archive/docs/history/Ancient_World.mp4">Ancient_World.mp4</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/series/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/series/Desert_Storm/">Desert_Storm</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/series/Desert_Storm/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/series/Desert_Storm/Season 1/">Season 1</a>
                                  <a href="/series/Desert_Storm/Season 2/">Season 2</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/series/Desert_Storm/Season 1/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/series/Desert_Storm/Season 1/S01E01_Pilot.mp4">S01E01_Pilot.mp4</a>
                                </body></html>
                                """);
                            return;
                        }
                        if (path == "/series/Desert_Storm/Season 2/")
                        {
                            await WriteHtmlAsync(res, """
                                <html><body>
                                  <a href="../">Parent</a>
                                  <a href="/series/Desert_Storm/Season 2/S02E01_Return.mp4">S02E01_Return.mp4</a>
                                </body></html>
                                """);
                            return;
                        }

                        var filePayload = path switch
                        {
                            "/archive/docs/nature/Wild_Earth.mp4" => portalSingleFileBytes,
                            "/archive/docs/nature/4k/Forest_4K.mkv" => portalSubAFile1Bytes,
                            "/archive/docs/history/Ancient_World.mp4" => portalSubBFile1Bytes,
                            "/series/Desert_Storm/Season 1/S01E01_Pilot.mp4" => portalSeriesS1E1Bytes,
                            "/series/Desert_Storm/Season 2/S02E01_Return.mp4" => portalSeriesS2E1Bytes,
                            _ => null
                        };

                        if (filePayload is not null)
                        {
                            res.StatusCode = 200;
                            res.ContentType = "video/mp4";
                            res.ContentLength64 = filePayload.Length;
                            await res.OutputStream.WriteAsync(filePayload);
                            res.Close();
                            return;
                        }

                        res.StatusCode = 404;
                        res.Close();
                    }
                    catch
                    {
                        try { ctx.Response.Close(); } catch { }
                    }
                });
            }
        });

        var tempDownloadDir = Path.Combine(Path.GetTempPath(), $"elc-v140-dl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDownloadDir);

        try
        {
            using var httpClient = new HttpClient(new HttpClientHandler { UseCookies = false });
            var embyConnector = new EmbyConnector(httpClient);
            var portalConnector = new HttpPortalConnector(httpClient);
            var navigator = new HierarchicalLibraryNavigator();
            var expander = new LibraryBatchExpansionService();

            var embyProfile = new EstirahaProfile
            {
                Id = "alhamoor-emby",
                DisplayName = "استراحة الهامور",
                Kind = EstirahaKind.EmbyServer,
                BaseUrl = embyBaseUrl,
                UserId = embyUserId,
                DeviceId = "test-device-v140"
            };

            var portalProfile = new EstirahaProfile
            {
                Id = "estiraha-portal-2",
                DisplayName = "الاستراحة الثانية",
                Kind = EstirahaKind.WebPortal,
                BaseUrl = portalBaseUrl,
                AuthMode = AuthMode.BrowserSessionCookies
            };

            // -----------------------------------------------------------------
            // A. Verify 4-Level Multi-Level Navigation + Back + Breadcrumb on Estiraha 1 (Emby)
            // -----------------------------------------------------------------
            var eL1 = await navigator.LoadRootAsync(embyProfile, embyConnector, embyToken);
            Assert.Equal(1, eL1.DepthLevel);
            Assert.False(eL1.CanGoBack);
            Assert.Equal(2, eL1.Items.Count);

            var eArchive = eL1.Items.Single(x => x.Id == "lib-archive");
            var eL2 = await navigator.OpenFolderAsync(embyProfile, embyConnector, embyToken, eArchive);
            Assert.Equal(2, eL2.DepthLevel);
            Assert.True(eL2.CanGoBack);
            Assert.Equal(2, eL2.Breadcrumbs.Count);

            var eSubDocs = eL2.Items.Single(x => x.Id == "sub-docs");
            var eL3 = await navigator.OpenFolderAsync(embyProfile, embyConnector, embyToken, eSubDocs);
            Assert.Equal(3, eL3.DepthLevel);
            Assert.Equal(2, eL3.Items.Count); // folder-space + folder-oceans

            var eFolderSpace = eL3.Items.Single(x => x.Id == "folder-space");
            var eL4 = await navigator.OpenFolderAsync(embyProfile, embyConnector, embyToken, eFolderSpace);
            Assert.Equal(4, eL4.DepthLevel);
            Assert.Equal(4, eL4.Breadcrumbs.Count);
            var eSingleFileL4 = eL4.Items.Single(x => x.Id == "vid-single-l4");
            var eNestedSubFolderL4 = eL4.Items.Single(x => x.Id == "folder-space-hd");

            // Level 5 drill-down!
            var eL5 = await navigator.OpenFolderAsync(embyProfile, embyConnector, embyToken, eNestedSubFolderL4);
            Assert.Equal(5, eL5.DepthLevel);
            Assert.Single(eL5.Items, x => x.Id == "vid-subA-f1");

            // Back from Level 5 -> Level 4
            var eBack4 = await navigator.NavigateBackAsync(embyProfile, embyConnector, embyToken);
            Assert.Equal(4, eBack4.DepthLevel);

            // Breadcrumb jump directly from Level 4 -> Level 1 (index 0)
            var eJumpRoot = await navigator.NavigateToBreadcrumbAsync(embyProfile, embyConnector, embyToken, 0);
            Assert.Equal(1, eJumpRoot.DepthLevel);
            var eSeriesLib = eJumpRoot.Items.Single(x => x.Id == "lib-series");
            var eSeriesList = await navigator.OpenFolderAsync(embyProfile, embyConnector, embyToken, eSeriesLib);
            var eSeriesCorona = eSeriesList.Items.Single(x => x.Id == "series-corona");

            // -----------------------------------------------------------------
            // B. Verify 4-Level Multi-Level Navigation + Back + Breadcrumb on Estiraha 2 (Portal)
            // -----------------------------------------------------------------
            var pL1 = await navigator.LoadRootAsync(portalProfile, portalConnector, portalCookie);
            Assert.Equal(1, pL1.DepthLevel);
            var pArchive = pL1.Items.Single(x => x.Name.Equals("Archive", StringComparison.OrdinalIgnoreCase));
            var pL2 = await navigator.OpenFolderAsync(portalProfile, portalConnector, portalCookie, pArchive);
            Assert.Equal(2, pL2.DepthLevel);
            var pDocs = pL2.Items.Single(x => x.Name.Equals("Docs", StringComparison.OrdinalIgnoreCase));
            var pL3 = await navigator.OpenFolderAsync(portalProfile, portalConnector, portalCookie, pDocs);
            Assert.Equal(3, pL3.DepthLevel);
            Assert.Equal(2, pL3.Items.Count); // Nature + History
            var pNature = pL3.Items.Single(x => x.Name.Equals("Nature", StringComparison.OrdinalIgnoreCase));
            var pL4 = await navigator.OpenFolderAsync(portalProfile, portalConnector, portalCookie, pNature);
            Assert.Equal(4, pL4.DepthLevel);
            var pSingleFileL4 = pL4.Items.Single(x => x.FileName.Equals("Wild_Earth.mp4", StringComparison.OrdinalIgnoreCase));
            var pSub4kL4 = pL4.Items.Single(x => x.Name.Equals("4K", StringComparison.OrdinalIgnoreCase));
            var pL5 = await navigator.OpenFolderAsync(portalProfile, portalConnector, portalCookie, pSub4kL4);
            Assert.Equal(5, pL5.DepthLevel);
            Assert.Single(pL5.Items, x => x.FileName.Equals("Forest_4K.mkv", StringComparison.OrdinalIgnoreCase));

            var pRootAgain = await navigator.NavigateToBreadcrumbAsync(portalProfile, portalConnector, portalCookie, 0);
            var pSeriesLib = pRootAgain.Items.Single(x => x.Name.Equals("Series", StringComparison.OrdinalIgnoreCase));
            var pSeriesList = await navigator.OpenFolderAsync(portalProfile, portalConnector, portalCookie, pSeriesLib);
            var pSeriesDesert = pSeriesList.Items.Single(x => x.Name.Equals("Desert_Storm", StringComparison.OrdinalIgnoreCase));

            // -----------------------------------------------------------------
            // C. Practical Download Scenario 1: Single File at Level 4 (BOTH Estirahas)
            // -----------------------------------------------------------------
            var singleDest = Path.Combine(tempDownloadDir, "1_SingleFiles");
            await ExecuteBatchAndVerifyAllCompletedAsync(
                httpClient,
                expander,
                [
                    new CrossProfileSelectionItem { Profile = embyProfile, Connector = embyConnector, UnprotectedSecret = embyToken, Item = eSingleFileL4 },
                    new CrossProfileSelectionItem { Profile = portalProfile, Connector = portalConnector, UnprotectedSecret = portalCookie, Item = pSingleFileL4 }
                ],
                CopyOperationMode.AutoSmart,
                singleDest,
                expectedSha256ByFileName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["رحلة المريخ.mp4"] = Sha256Hex(embySingleFileBytes),
                    ["Wild_Earth.mp4"] = Sha256Hex(portalSingleFileBytes)
                });

            // -----------------------------------------------------------------
            // D. Practical Download Scenario 2: Full Folder with Nested Subfolders (BOTH Estirahas)
            // -----------------------------------------------------------------
            var fullFolderDest = Path.Combine(tempDownloadDir, "2_FullFolder");
            await ExecuteBatchAndVerifyAllCompletedAsync(
                httpClient,
                expander,
                [
                    new CrossProfileSelectionItem { Profile = embyProfile, Connector = embyConnector, UnprotectedSecret = embyToken, Item = eSubDocs },
                    new CrossProfileSelectionItem { Profile = portalProfile, Connector = portalConnector, UnprotectedSecret = portalCookie, Item = pDocs }
                ],
                CopyOperationMode.FullFolderMirror,
                fullFolderDest,
                expectedSha256ByFileName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Mars_Trip.mp4"] = Sha256Hex(embySingleFileBytes),
                    ["Giant_Planets.mkv"] = Sha256Hex(embySubAFile1Bytes),
                    ["Deep_Sea.mp4"] = Sha256Hex(embySubBFile1Bytes),
                    ["Wild_Earth.mp4"] = Sha256Hex(portalSingleFileBytes),
                    ["Forest_4K.mkv"] = Sha256Hex(portalSubAFile1Bytes),
                    ["Ancient_World.mp4"] = Sha256Hex(portalSubBFile1Bytes)
                });

            // Verify mirrored nested folder structure was preserved!
            Assert.True(File.Exists(Path.Combine(fullFolderDest, "قسم الوثائقيات", "مجلد الفضاء", "نسخة 4K", "Giant_Planets.mkv")));
            Assert.True(File.Exists(Path.Combine(fullFolderDest, "قسم الوثائقيات", "مجلد المحيطات", "Deep_Sea.mp4")));
            Assert.True(File.Exists(Path.Combine(fullFolderDest, "Docs", "Nature", "4K", "Forest_4K.mkv")));
            Assert.True(File.Exists(Path.Combine(fullFolderDest, "Docs", "History", "Ancient_World.mp4")));

            // -----------------------------------------------------------------
            // E. Practical Download Scenario 3: Subfolder ONLY (after drilling inside parent!)
            //    Must download ONLY the selected subfolder, NEVER its sibling!
            // -----------------------------------------------------------------
            var subFolderOnlyDest = Path.Combine(tempDownloadDir, "3_SubFolderOnly");
            await ExecuteBatchAndVerifyAllCompletedAsync(
                httpClient,
                expander,
                [
                    new CrossProfileSelectionItem { Profile = embyProfile, Connector = embyConnector, UnprotectedSecret = embyToken, Item = eNestedSubFolderL4 },
                    new CrossProfileSelectionItem { Profile = portalProfile, Connector = portalConnector, UnprotectedSecret = portalCookie, Item = pSub4kL4 }
                ],
                CopyOperationMode.FullFolderMirror,
                subFolderOnlyDest,
                expectedSha256ByFileName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Giant_Planets.mkv"] = Sha256Hex(embySubAFile1Bytes),
                    ["Forest_4K.mkv"] = Sha256Hex(portalSubAFile1Bytes)
                });

            var subOnlyFiles = Directory.GetFiles(subFolderOnlyDest, "*", SearchOption.AllDirectories);
            Assert.Equal(2, subOnlyFiles.Length); // Sibling folders (Deep_Sea, Ancient_World) strictly excluded!

            // -----------------------------------------------------------------
            // F. Practical Download Scenario 4: Full Series (All Seasons & Episodes on BOTH Estirahas)
            // -----------------------------------------------------------------
            var seriesDest = Path.Combine(tempDownloadDir, "4_FullSeries");
            await ExecuteBatchAndVerifyAllCompletedAsync(
                httpClient,
                expander,
                [
                    new CrossProfileSelectionItem { Profile = embyProfile, Connector = embyConnector, UnprotectedSecret = embyToken, Item = eSeriesCorona },
                    new CrossProfileSelectionItem { Profile = portalProfile, Connector = portalConnector, UnprotectedSecret = portalCookie, Item = pSeriesDesert }
                ],
                CopyOperationMode.SeriesAndEpisodes,
                seriesDest,
                expectedSha256ByFileName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["S01E01 - البداية.mp4"] = Sha256Hex(embySeriesS1E1Bytes),
                    ["S01E02 - التحول.mp4"] = Sha256Hex(embySeriesS1E2Bytes),
                    ["S02E01 - العودة.mp4"] = Sha256Hex(embySeriesS2E1Bytes),
                    ["S01E01_Pilot.mp4"] = Sha256Hex(portalSeriesS1E1Bytes),
                    ["S02E01_Return.mp4"] = Sha256Hex(portalSeriesS2E1Bytes)
                });

            // -----------------------------------------------------------------
            // G. Practical Download Scenario 5: Mixed Multi-Level Selection + Duplicate Prevention
            // -----------------------------------------------------------------
            var mixedDest = Path.Combine(tempDownloadDir, "5_MixedMultiLevel");
            var mixedSelections = new[]
            {
                // Level 4 single file from Emby + Level 3 subfolder from Portal + Level 2 full series from Emby
                new CrossProfileSelectionItem { Profile = embyProfile, Connector = embyConnector, UnprotectedSecret = embyToken, Item = eSingleFileL4 },
                new CrossProfileSelectionItem { Profile = portalProfile, Connector = portalConnector, UnprotectedSecret = portalCookie, Item = pSub4kL4 },
                new CrossProfileSelectionItem { Profile = embyProfile, Connector = embyConnector, UnprotectedSecret = embyToken, Item = eSeriesCorona }
            };

            await ExecuteBatchAndVerifyAllCompletedAsync(
                httpClient,
                expander,
                mixedSelections,
                CopyOperationMode.AutoSmart,
                mixedDest,
                expectedSha256ByFileName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["رحلة المريخ.mp4"] = Sha256Hex(embySingleFileBytes),
                    ["Forest_4K.mkv"] = Sha256Hex(portalSubAFile1Bytes),
                    ["S01E01 - البداية.mp4"] = Sha256Hex(embySeriesS1E1Bytes),
                    ["S01E02 - التحول.mp4"] = Sha256Hex(embySeriesS1E2Bytes),
                    ["S02E01 - العودة.mp4"] = Sha256Hex(embySeriesS2E1Bytes)
                });
        }
        finally
        {
            serverCts.Cancel();
            try { embyListener.Stop(); } catch { }
            try { portalListener.Stop(); } catch { }
            try { await Task.WhenAll(embyServerTask, portalServerTask); } catch { }
            try { Directory.Delete(tempDownloadDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Test 4: Request Timeout Guard Never Hangs the Navigator
    // =========================================================================
    [Fact]
    public async Task HierarchicalNavigator_EnforcesTimeoutWithoutHanging()
    {
        var navigator = new HierarchicalLibraryNavigator
        {
            DefaultRequestTimeout = TimeSpan.FromMilliseconds(250)
        };

        var slowConnector = new HangingTestConnector();
        var profile = new EstirahaProfile
        {
            Id = "slow-portal",
            DisplayName = "بوابة بطيئة",
            Kind = EstirahaKind.WebPortal,
            BaseUrl = "http://127.0.0.1:9999/",
            TimeoutSeconds = 30
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            navigator.LoadRootAsync(profile, slowConnector, unprotectedSecret: null));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Navigator waited too long ({sw.Elapsed.TotalSeconds:0.0}s) instead of respecting timeout.");
    }

    private static async Task ExecuteBatchAndVerifyAllCompletedAsync(
        HttpClient httpClient,
        LibraryBatchExpansionService expander,
        IReadOnlyList<CrossProfileSelectionItem> selections,
        CopyOperationMode mode,
        string destinationDir,
        Dictionary<string, string> expectedSha256ByFileName)
    {
        Directory.CreateDirectory(destinationDir);
        var expanded = await expander.ExpandMultiProfileSelectionAsync(selections, mode);
        Assert.Equal(expectedSha256ByFileName.Count, expanded.Entries.Count);

        using var manager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 3);
        var allDoneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taskIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        manager.TaskUpdated += t =>
        {
            if (taskIds.Count > 0 && manager.Tasks.All(x => x.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled))
            {
                allDoneTcs.TrySetResult();
            }
        };

        foreach (var entry in expanded.Entries)
        {
            var t = manager.Enqueue(entry.Profile, entry.Item, entry.Spec, destinationDir, createSubfolders: true, skipIfAlreadyExists: true);
            taskIds.Add(t.Id);
        }

        if (manager.Tasks.All(x => x.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled))
            allDoneTcs.TrySetResult();

        await allDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));

        foreach (var task in manager.Tasks)
        {
            Assert.Equal(DownloadStatus.Completed, task.Status);
            Assert.True(File.Exists(task.DestinationPath), $"Missing downloaded file: {task.DestinationPath}");
            Assert.True(task.DownloadedBytes > 0);
            Assert.Equal(task.DownloadedBytes, new FileInfo(task.DestinationPath).Length);

            var fileName = Path.GetFileName(task.DestinationPath);
            Assert.True(expectedSha256ByFileName.TryGetValue(fileName, out var expectedHash), $"Unexpected downloaded file: {fileName}");
            Assert.Equal(expectedHash, Sha256File(task.DestinationPath));
        }
    }

    private static object? BuildEmbyHydratedItem(
        string id,
        int singleLen,
        int subALen,
        int subBLen,
        int s1e1Len,
        int s1e2Len,
        int s2e1Len) => id switch
    {
        "vid-single-l4" => new { Id = "vid-single-l4", Name = "رحلة المريخ", Type = "Movie", IsFolder = false, CanDownload = true, Path = "/media/Mars_Trip.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-single-l4", Size = (long)singleLen, Container = "mp4", Path = "/media/Mars_Trip.mp4" } } },
        "vid-subA-f1" => new { Id = "vid-subA-f1", Name = "الكواكب العملاقة", Type = "Video", IsFolder = false, CanDownload = true, Path = "/media/Giant_Planets.mkv", Container = "mkv", MediaSources = new[] { new { Id = "ms-subA-f1", Size = (long)subALen, Container = "mkv", Path = "/media/Giant_Planets.mkv" } } },
        "vid-subB-f1" => new { Id = "vid-subB-f1", Name = "أعماق البحار", Type = "Video", IsFolder = false, CanDownload = true, Path = "/media/Deep_Sea.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-subB-f1", Size = (long)subBLen, Container = "mp4", Path = "/media/Deep_Sea.mp4" } } },
        "ep-s1e1" => new { Id = "ep-s1e1", Name = "البداية", Type = "Episode", IsFolder = false, CanDownload = true, ParentIndexNumber = 1, IndexNumber = 1, SeriesName = "جمهورية كورونا", SeasonName = "الموسم 1", Path = "/tv/S01E01.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-s1e1", Size = (long)s1e1Len, Container = "mp4", Path = "/tv/S01E01.mp4" } } },
        "ep-s1e2" => new { Id = "ep-s1e2", Name = "التحول", Type = "Episode", IsFolder = false, CanDownload = true, ParentIndexNumber = 1, IndexNumber = 2, SeriesName = "جمهورية كورونا", SeasonName = "الموسم 1", Path = "/tv/S01E02.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-s1e2", Size = (long)s1e2Len, Container = "mp4", Path = "/tv/S01E02.mp4" } } },
        "ep-s2e1" => new { Id = "ep-s2e1", Name = "العودة", Type = "Episode", IsFolder = false, CanDownload = true, ParentIndexNumber = 2, IndexNumber = 1, SeriesName = "جمهورية كورونا", SeasonName = "الموسم 2", Path = "/tv/S02E01.mp4", Container = "mp4", MediaSources = new[] { new { Id = "ms-s2e1", Size = (long)s2e1Len, Container = "mp4", Path = "/tv/S02E01.mp4" } } },
        "sub-docs" => new { Id = "sub-docs", Name = "قسم الوثائقيات", Type = "Folder", IsFolder = true, ChildCount = 2 },
        "folder-space" => new { Id = "folder-space", Name = "مجلد الفضاء", Type = "Folder", IsFolder = true, ChildCount = 2 },
        "folder-space-hd" => new { Id = "folder-space-hd", Name = "نسخة 4K", Type = "Folder", IsFolder = true, ChildCount = 1 },
        "series-corona" => new { Id = "series-corona", Name = "جمهورية كورونا", Type = "Series", IsFolder = true, ChildCount = 2 },
        _ => null
    };

    private static async Task WriteJsonAsync(HttpListenerResponse res, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        res.StatusCode = 200;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse res, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        res.StatusCode = 200;
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private sealed class HangingTestConnector : IEstirahaConnector
    {
        public Task<ConnectionTestResult> TestConnectionAsync(EstirahaProfile profile, string? unprotectedSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(new ConnectionTestResult { Success = true, MessageArabic = "OK" });

        public Task<AuthenticationResult> AuthenticateAsync(EstirahaProfile profile, string username, string passwordOrSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(new AuthenticationResult { Success = true, MessageArabic = "OK" });

        public async Task<IReadOnlyList<MediaItem>> GetRootItemsAsync(EstirahaProfile profile, string? unprotectedSecret, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return [];
        }

        public async Task<IReadOnlyList<MediaItem>> GetAllCatalogItemsAsync(EstirahaProfile profile, string? unprotectedSecret, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return [];
        }

        public async Task<IReadOnlyList<MediaItem>> GetChildrenAsync(EstirahaProfile profile, string? unprotectedSecret, MediaItem parent, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return [];
        }

        public async Task<IReadOnlyList<MediaItem>> SearchAsync(EstirahaProfile profile, string? unprotectedSecret, string query, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return [];
        }

        public Task<DownloadRequestSpec> ResolveDownloadRequestAsync(EstirahaProfile profile, string? unprotectedSecret, MediaItem item, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
