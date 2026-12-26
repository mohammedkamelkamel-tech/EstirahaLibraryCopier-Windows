using System.Net;
using System.Text;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

/// <summary>
/// Practical end-to-end tests verifying BOTH copy methods independently on:
/// - Estiraha 1 (Emby: http://30.30.30.30:8096)
/// - Estiraha 2 (Web Portal: http://30.10.10.10/ - NOT Emby)
/// - Combined Cross-Estiraha selection in a single unified batch operation.
/// </summary>
public sealed class DualModeAndBothEstirahasTests
{
    private sealed class DualEstirahaServerHandler : HttpMessageHandler
    {
        public List<(string Url, bool HasEmbyToken, bool HasCookie)> RecordedRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var url = uri.ToString();
            bool hasEmbyToken = request.Headers.Contains("X-Emby-Token");
            bool hasCookie = request.Headers.Contains("Cookie");
            RecordedRequests.Add((url, hasEmbyToken, hasCookie));

            // ================== ESTIRAHA 1: Emby (30.30.30.30:8096) ==================
            if (uri.Host == "30.30.30.30" && uri.Port == 8096)
            {
                // Ensure cookie from Estiraha 2 is NEVER leaked to Emby
                Assert.False(hasCookie);
                Assert.True(hasEmbyToken);

                if (url.Contains("ParentId=emby-ser-corona"))
                {
                    return Task.FromResult(JsonOk("""
                    {
                      "Items": [
                        { "Id": "emby-cor-s1", "Name": "الموسم 1", "Type": "Season", "IsFolder": true, "IndexNumber": 1, "SeriesName": "جمهورية كورونا" },
                        { "Id": "emby-cor-s2", "Name": "الموسم 2", "Type": "Season", "IsFolder": true, "IndexNumber": 2, "SeriesName": "جمهورية كورونا" }
                      ]
                    }
                    """));
                }

                if (url.Contains("ParentId=emby-cor-s1"))
                {
                    return Task.FromResult(JsonOk("""
                    {
                      "Items": [
                        { "Id": "emby-ep-1", "Name": "البداية", "Type": "Episode", "IndexNumber": 1, "ParentIndexNumber": 1, "SeriesName": "جمهورية كورونا", "CanDownload": true,
                          "MediaSources": [ { "Path": "/tv/corona/s1e1.mkv", "Container": "mkv", "Size": 2048 } ] },
                        { "Id": "emby-ep-2", "Name": "التصعيد", "Type": "Episode", "IndexNumber": 2, "ParentIndexNumber": 1, "SeriesName": "جمهورية كورونا", "CanDownload": true,
                          "MediaSources": [ { "Path": "/tv/corona/s1e2.mkv", "Container": "mkv", "Size": 2048 } ] },
                        { "Id": "emby-ep-locked", "Name": "حلقة مقفلة", "Type": "Episode", "IndexNumber": 3, "ParentIndexNumber": 1, "SeriesName": "جمهورية كورونا", "CanDownload": false }
                      ]
                    }
                    """));
                }

                if (url.Contains("ParentId=emby-cor-s2"))
                {
                    return Task.FromResult(JsonOk("""
                    {
                      "Items": [
                        { "Id": "emby-ep-3", "Name": "عودة", "Type": "Episode", "IndexNumber": 1, "ParentIndexNumber": 2, "SeriesName": "جمهورية كورونا", "CanDownload": true,
                          "MediaSources": [ { "Path": "/tv/corona/s2e1.mkv", "Container": "mkv", "Size": 2048 } ] }
                      ]
                    }
                    """));
                }

                // Nested folder hierarchy on Estiraha 1 (Emby)
                if (url.Contains("ParentId=emby-folder-docs"))
                {
                    return Task.FromResult(JsonOk("""
                    {
                      "Items": [
                        { "Id": "emby-sub-nature", "Name": "الطبيعة", "Type": "Folder", "IsFolder": true },
                        { "Id": "emby-sub-history", "Name": "التاريخ", "Type": "Folder", "IsFolder": true },
                        { "Id": "emby-file-readme", "Name": "readme.nfo", "Type": "Other", "IsFolder": false, "Path": "/docs/readme.nfo", "CanDownload": true, "Size": 512 }
                      ]
                    }
                    """));
                }

                if (url.Contains("ParentId=emby-sub-nature"))
                {
                    return Task.FromResult(JsonOk("""
                    {
                      "Items": [
                        { "Id": "emby-sub-oceans", "Name": "البحار", "Type": "Folder", "IsFolder": true }
                      ]
                    }
                    """));
                }

                if (url.Contains("ParentId=emby-sub-oceans"))
                {
                    return Task.FromResult(JsonOk("""
                    {
                      "Items": [
                        { "Id": "emby-vid-ocean", "Name": "deep_ocean", "Type": "Video", "IsFolder": false, "CanDownload": true,
                          "MediaSources": [ { "Path": "/docs/nature/oceans/deep_ocean.mkv", "Container": "mkv", "Size": 4096 } ] },
                        { "Id": "emby-srt-ocean", "Name": "deep_ocean.srt", "Type": "Other", "IsFolder": false, "Path": "/docs/nature/oceans/deep_ocean.srt", "CanDownload": true, "Size": 256 }
                      ]
                    }
                    """));
                }

                if (url.Contains("ParentId=emby-sub-history"))
                {
                    return Task.FromResult(JsonOk("""
                    {
                      "Items": [
                        { "Id": "emby-vid-ancient", "Name": "ancient_world", "Type": "Video", "IsFolder": false, "CanDownload": true,
                          "MediaSources": [ { "Path": "/docs/history/ancient_world.mkv", "Container": "mkv", "Size": 4096 } ] }
                      ]
                    }
                    """));
                }

                if (url.Contains("/Download"))
                {
                    int len = url.Contains("readme") ? 512 : url.Contains("srt") ? 256 : url.Contains("ep-") ? 2048 : 4096;
                    return Task.FromResult(BinaryOk(BuildDeterministicBytes(url, len)));
                }
            }

            // ================== ESTIRAHA 2: Web Portal (30.10.10.10 - NOT Emby) ==================
            if (uri.Host == "30.10.10.10")
            {
                // Ensure Emby token is NEVER leaked to Estiraha 2!
                Assert.False(hasEmbyToken);
                Assert.True(hasCookie);

                var path = Uri.UnescapeDataString(uri.AbsolutePath);

                // Series folder on Estiraha 2 Web Portal
                if (path == "/series/جمهورية كورونا/")
                {
                    return Task.FromResult(HtmlOk("""
                    <html><head><title>Index of /series/جمهورية كورونا/</title></head><body>
                      <a href="../">../</a>
                      <a href="Season%2001/">Season 01/</a>
                      <a href="Season%2002/">Season 02/</a>
                    </body></html>
                    """));
                }

                if (path == "/series/جمهورية كورونا/Season 01/")
                {
                    return Task.FromResult(HtmlOk("""
                    <html><body>
                      <a href="../">../</a>
                      <a href="S01E01.mp4">S01E01.mp4</a>
                      <a href="S01E02.mp4">S01E02.mp4</a>
                    </body></html>
                    """));
                }

                if (path == "/series/جمهورية كورونا/Season 02/")
                {
                    return Task.FromResult(HtmlOk("""
                    <html><body>
                      <a href="../">../</a>
                      <a href="S02E01.mp4">S02E01.mp4</a>
                    </body></html>
                    """));
                }

                // Nested general folder on Estiraha 2 Web Portal (videos + subtitles + pdf + zip + forbidden folder)
                if (path == "/مكتبة_الملفات/")
                {
                    return Task.FromResult(HtmlOk("""
                    <html><body>
                      <a href="../">../</a>
                      <a href="التحديثات/">التحديثات/</a>
                      <a href="الترجمات/">الترجمات/</a>
                      <a href="مجلد_محمي/">مجلد_محمي/</a>
                      <a href="intro.mp4">intro.mp4</a>
                      <a href="guide.pdf">guide.pdf</a>
                    </body></html>
                    """));
                }

                if (path == "/مكتبة_الملفات/التحديثات/")
                {
                    return Task.FromResult(HtmlOk("""
                    <html><body>
                      <a href="../">../</a>
                      <a href="2026/">2026/</a>
                    </body></html>
                    """));
                }

                if (path == "/مكتبة_الملفات/التحديثات/2026/")
                {
                    return Task.FromResult(HtmlOk("""
                    <html><body>
                      <a href="../">../</a>
                      <a href="patch_v2.zip">patch_v2.zip</a>
                      <a href="notes.txt">notes.txt</a>
                    </body></html>
                    """));
                }

                if (path == "/مكتبة_الملفات/الترجمات/")
                {
                    return Task.FromResult(HtmlOk("""
                    <html><body>
                      <a href="../">../</a>
                      <a href="ar_sub.srt">ar_sub.srt</a>
                    </body></html>
                    """));
                }

                if (path == "/مكتبة_الملفات/مجلد_محمي/")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                // Direct file download from Estiraha 2 portal
                if (!path.EndsWith('/'))
                {
                    return Task.FromResult(BinaryOk(BuildDeterministicBytes(url, 1536)));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static byte[] BuildDeterministicBytes(string seed, int length)
        {
            var data = new byte[length];
            var hash = Encoding.UTF8.GetBytes(seed);
            for (int i = 0; i < length; i++)
                data[i] = (byte)(hash[i % hash.Length] ^ (i & 0xFF));
            return data;
        }

        private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        private static HttpResponseMessage HtmlOk(string html) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };

        private static HttpResponseMessage BinaryOk(byte[] bytes)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
            resp.Headers.AcceptRanges.Add("bytes");
            resp.Content.Headers.ContentLength = bytes.Length;
            return resp;
        }
    }

    [Fact]
    public async Task Estiraha1_Emby_Method1_SeriesAndEpisodes_And_Method2_FullFolderMirror()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Estiraha1_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var handler = new DualEstirahaServerHandler();
            using var client = new HttpClient(handler);
            var emby = new EmbyConnector(client);
            var expander = new LibraryBatchExpansionService();
            using var manager = new ResumableDownloadManager(client, maxConcurrentDownloads: 2);

            var profile1 = EstirahaProfile.CreateDefaultAlHamoor();
            profile1.UserId = "emby-user-1";
            const string embyToken = "emby-secret-token";

            // --- Method 1: Select Series "جمهورية كورونا" -> download all seasons & permitted episodes ---
            var series = new MediaItem
            {
                Id = "emby-ser-corona",
                ProfileId = profile1.Id,
                Name = "جمهورية كورونا",
                ItemType = MediaItemType.Series
            };

            var seriesResult = await expander.ExpandSelectionAsync(
                emby, profile1, embyToken, [series], mode: CopyOperationMode.SeriesAndEpisodes);

            Assert.Equal(3, seriesResult.Entries.Count); // 2 episodes in S1 + 1 episode in S2
            Assert.Single(seriesResult.SkippedReasons);  // Locked episode (CanDownload=false) cleanly reported, never bypassed!

            foreach (var entry in seriesResult.Entries)
            {
                var enq = manager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, tempDir, createSubfolders: true);
                Assert.Equal(EnqueueOutcome.Queued, enq.Outcome);
            }

            // --- Method 2: Select Nested Folder "أرشيف الوثائقيات" -> exact nested mirror ---
            var folder = new MediaItem
            {
                Id = "emby-folder-docs",
                ProfileId = profile1.Id,
                Name = "أرشيف الوثائقيات",
                ItemType = MediaItemType.Folder
            };

            var folderResult = await expander.ExpandSelectionAsync(
                emby, profile1, embyToken, [folder], mode: CopyOperationMode.FullFolderMirror);

            Assert.Empty(folderResult.SkippedReasons);
            Assert.Equal(4, folderResult.Entries.Count);

            foreach (var entry in folderResult.Entries)
            {
                var enq = manager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, tempDir, createSubfolders: true);
                Assert.Equal(EnqueueOutcome.Queued, enq.Outcome);
            }

            await manager.WaitForAllAsync();

            // Verify Method 1 files & binary lengths on disk
            var ep1Path = Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E01 - البداية.mkv");
            var ep2Path = Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E02 - التصعيد.mkv");
            var ep3Path = Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 02", "S02E01 - عودة.mkv");
            Assert.True(File.Exists(ep1Path) && new FileInfo(ep1Path).Length == 2048);
            Assert.True(File.Exists(ep2Path) && new FileInfo(ep2Path).Length == 2048);
            Assert.True(File.Exists(ep3Path) && new FileInfo(ep3Path).Length == 2048);

            // Verify Method 2 exact nested folder structure & original filenames & file sizes
            var oceanMkv = Path.Combine(tempDir, "أرشيف الوثائقيات", "الطبيعة", "البحار", "deep_ocean.mkv");
            var oceanSrt = Path.Combine(tempDir, "أرشيف الوثائقيات", "الطبيعة", "البحار", "deep_ocean.srt");
            var ancientMkv = Path.Combine(tempDir, "أرشيف الوثائقيات", "التاريخ", "ancient_world.mkv");
            var readmeNfo = Path.Combine(tempDir, "أرشيف الوثائقيات", "readme.nfo");
            Assert.True(File.Exists(oceanMkv) && new FileInfo(oceanMkv).Length == 4096);
            Assert.True(File.Exists(oceanSrt) && new FileInfo(oceanSrt).Length == 256);
            Assert.True(File.Exists(ancientMkv) && new FileInfo(ancientMkv).Length == 4096);
            Assert.True(File.Exists(readmeNfo) && new FileInfo(readmeNfo).Length == 512);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Estiraha2_WebPortal_Method1_SeriesAndEpisodes_And_Method2_FullFolderMirror()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Estiraha2_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var handler = new DualEstirahaServerHandler();
            using var client = new HttpClient(handler);
            var portal = new HttpPortalConnector(client);
            var expander = new LibraryBatchExpansionService();
            using var manager = new ResumableDownloadManager(client, maxConcurrentDownloads: 2);

            var profile2 = EstirahaProfile.CreateDefaultSecondEstiraha();
            profile2.AuthMode = AuthMode.BrowserSessionCookies;
            const string portalCookie = "PORTAL_SESSION=valid-portal-session";

            // --- Method 1 on Estiraha 2 (Web Portal): Select Series Folder "جمهورية كورونا" ---
            var portalSeries = new MediaItem
            {
                Id = "http://30.10.10.10/series/%D8%AC%D9%85%D9%87%D9%88%D8%B1%D9%8A%D8%A9%20%D9%83%D9%88%D8%B1%D9%88%D9%86%D8%A7/",
                ProfileId = profile2.Id,
                Name = "جمهورية كورونا",
                ItemType = MediaItemType.Folder
            };

            var seriesExp = await expander.ExpandSelectionAsync(
                portal, profile2, portalCookie, [portalSeries], mode: CopyOperationMode.SeriesAndEpisodes);

            Assert.Empty(seriesExp.SkippedReasons);
            Assert.Equal(3, seriesExp.Entries.Count); // S01E01, S01E02, S02E01

            foreach (var entry in seriesExp.Entries)
                manager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, tempDir, createSubfolders: true);

            // --- Method 2 on Estiraha 2 (Web Portal): Select Nested Folder "مكتبة_الملفات" ---
            var portalFolder = new MediaItem
            {
                Id = "http://30.10.10.10/%D9%85%D9%83%D8%AA%D8%A8%D8%A9_%D8%A7%D9%84%D9%85%D9%84%D9%81%D8%A7%D8%AA/",
                ProfileId = profile2.Id,
                Name = "مكتبة_الملفات",
                ItemType = MediaItemType.Folder
            };

            var folderExp = await expander.ExpandSelectionAsync(
                portal, profile2, portalCookie, [portalFolder], mode: CopyOperationMode.FullFolderMirror);

            // Protected subfolder (403) cleanly reported in SkippedReasons without bypassing!
            Assert.Single(folderExp.SkippedReasons);
            Assert.Contains("مجلد_محمي", folderExp.SkippedReasons[0]);
            Assert.Equal(5, folderExp.Entries.Count); // patch_v2.zip, notes.txt, ar_sub.srt, intro.mp4, guide.pdf

            foreach (var entry in folderExp.Entries)
                manager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, tempDir, createSubfolders: true);

            await manager.WaitForAllAsync();

            // Verify Method 1 outputs on disk
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E01.mp4")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E02.mp4")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 02", "S02E01.mp4")));

            // Verify Method 2 exact nested mirror (including nested 2026/, videos, subtitles, zip, txt, pdf)
            Assert.True(File.Exists(Path.Combine(tempDir, "مكتبة_الملفات", "التحديثات", "2026", "patch_v2.zip")));
            Assert.True(File.Exists(Path.Combine(tempDir, "مكتبة_الملفات", "التحديثات", "2026", "notes.txt")));
            Assert.True(File.Exists(Path.Combine(tempDir, "مكتبة_الملفات", "الترجمات", "ar_sub.srt")));
            Assert.True(File.Exists(Path.Combine(tempDir, "مكتبة_الملفات", "intro.mp4")));
            Assert.True(File.Exists(Path.Combine(tempDir, "مكتبة_الملفات", "guide.pdf")));
            Assert.Equal(1536, new FileInfo(Path.Combine(tempDir, "مكتبة_الملفات", "intro.mp4")).Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CrossEstiraha_SelectFromBothEstirahasInOneBatch_IsolatesSessionsAndDownloadsAll()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "CrossEstiraha_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var handler = new DualEstirahaServerHandler();
            using var client = new HttpClient(handler);
            var emby = new EmbyConnector(client);
            var portal = new HttpPortalConnector(client);
            var expander = new LibraryBatchExpansionService();
            using var manager = new ResumableDownloadManager(client, maxConcurrentDownloads: 3);

            var profile1 = EstirahaProfile.CreateDefaultAlHamoor();
            profile1.UserId = "emby-user-1";
            var profile2 = EstirahaProfile.CreateDefaultSecondEstiraha();
            profile2.AuthMode = AuthMode.BrowserSessionCookies;

            // Select from BOTH Estiraha 1 AND Estiraha 2 in ONE single unified operation
            var combinedSelections = new List<CrossProfileSelectionItem>
            {
                new()
                {
                    Profile = profile1,
                    Connector = emby,
                    UnprotectedSecret = "emby-secret-token",
                    Item = new MediaItem
                    {
                        Id = "emby-ser-corona",
                        ProfileId = profile1.Id,
                        Name = "جمهورية كورونا",
                        ItemType = MediaItemType.Series
                    }
                },
                new()
                {
                    Profile = profile2,
                    Connector = portal,
                    UnprotectedSecret = "PORTAL_SESSION=valid-portal-session",
                    Item = new MediaItem
                    {
                        Id = "http://30.10.10.10/%D9%85%D9%83%D8%AA%D8%A8%D8%A9_%D8%A7%D9%84%D9%85%D9%84%D9%81%D8%A7%D8%AA/",
                        ProfileId = profile2.Id,
                        Name = "مكتبة_الملفات",
                        ItemType = MediaItemType.Folder
                    }
                }
            };

            var expanded = await expander.ExpandMultiProfileSelectionAsync(
                combinedSelections,
                CopyOperationMode.AutoSmart);

            Assert.Equal(8, expanded.Entries.Count); // 3 episodes from Estiraha 1 + 5 files from Estiraha 2

            foreach (var entry in expanded.Entries)
            {
                var enq = manager.EnqueueWithResult(entry.Profile, entry.Item, entry.Spec, tempDir, createSubfolders: true);
                Assert.Equal(EnqueueOutcome.Queued, enq.Outcome);
            }

            await manager.WaitForAllAsync();

            var snapshot = manager.GetBatchProgressSnapshot();
            Assert.Equal(8, snapshot.TotalFiles);
            Assert.Equal(8, snapshot.CompletedFiles);
            Assert.Equal(100.0, snapshot.OverallPercentage, precision: 2);

            // Verify both Estirahas' outputs exist cleanly on disk
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E01 - البداية.mkv")));
            Assert.True(File.Exists(Path.Combine(tempDir, "مكتبة_الملفات", "التحديثات", "2026", "patch_v2.zip")));

            // Verify strict session isolation in recorded HTTP traffic
            Assert.Contains(handler.RecordedRequests, r => r.Url.Contains("30.30.30.30:8096") && r.HasEmbyToken && !r.HasCookie);
            Assert.Contains(handler.RecordedRequests, r => r.Url.Contains("30.10.10.10") && r.HasCookie && !r.HasEmbyToken);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
