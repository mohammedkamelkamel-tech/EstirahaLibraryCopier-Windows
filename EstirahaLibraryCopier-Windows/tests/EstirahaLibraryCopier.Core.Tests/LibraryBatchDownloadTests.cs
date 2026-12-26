using System.Net;
using System.Text;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

public sealed class LibraryBatchDownloadTests
{
    private sealed class FakeLibraryServerHandler : HttpMessageHandler
    {
        public int PeakConcurrency => _peakConcurrency;
        public List<string> DownloadStartOrder { get; } = [];
        private int _currentConcurrency;
        private int _peakConcurrency;
        private readonly object _lock = new();
        private readonly int _downloadDelayMs;

        public FakeLibraryServerHandler(int downloadDelayMs = 0)
        {
            _downloadDelayMs = downloadDelayMs;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();

            // 1. Unified catalog: all Series + Movies
            if (url.Contains("IncludeItemTypes=Series,Movie", StringComparison.OrdinalIgnoreCase))
            {
                const string catalogJson = """
                {
                  "Items": [
                    { "Id": "ser-corona", "Name": "جمهورية كورونا", "Type": "Series", "IsFolder": true, "ProductionYear": 2020, "RecursiveItemCount": 4 },
                    { "Id": "ser-ghorba", "Name": "غربة البن", "Type": "Series", "IsFolder": true, "ProductionYear": 2019, "RecursiveItemCount": 2 },
                    { "Id": "ser-third",  "Name": "المسلسل الثالث", "Type": "Series", "IsFolder": true, "ProductionYear": 2023, "RecursiveItemCount": 1 },
                    { "Id": "mov-1", "Name": "فيلم الأكشن", "Type": "Movie", "ProductionYear": 2024, "CanDownload": true,
                      "MediaSources": [ { "Path": "/movies/action.mkv", "Container": "mkv", "Size": 1024 } ] },
                    { "Id": "mov-2", "Name": "فيلم الدراما", "Type": "Movie", "ProductionYear": 2025, "CanDownload": true,
                      "MediaSources": [ { "Path": "/movies/drama.mp4", "Container": "mp4", "Size": 1024 } ] }
                  ]
                }
                """;
                return JsonOk(catalogJson);
            }

            // 2. Seasons per Series
            if (url.Contains("ParentId=ser-corona"))
            {
                return JsonOk("""
                {
                  "Items": [
                    { "Id": "cor-s1", "Name": "الموسم 1", "Type": "Season", "IsFolder": true, "IndexNumber": 1, "SeriesName": "جمهورية كورونا" },
                    { "Id": "cor-s2", "Name": "الموسم 2", "Type": "Season", "IsFolder": true, "IndexNumber": 2, "SeriesName": "جمهورية كورونا" }
                  ]
                }
                """);
            }
            if (url.Contains("ParentId=ser-ghorba"))
            {
                return JsonOk("""
                {
                  "Items": [
                    { "Id": "gho-s1", "Name": "الموسم 1", "Type": "Season", "IsFolder": true, "IndexNumber": 1, "SeriesName": "غربة البن" }
                  ]
                }
                """);
            }
            if (url.Contains("ParentId=ser-third"))
            {
                return JsonOk("""
                {
                  "Items": [
                    { "Id": "thd-s1", "Name": "الموسم 1", "Type": "Season", "IsFolder": true, "IndexNumber": 1, "SeriesName": "المسلسل الثالث" }
                  ]
                }
                """);
            }

            // 3. Episodes per Season
            if (url.Contains("ParentId=cor-s1"))
            {
                return JsonOk("""
                {
                  "Items": [
                    { "Id": "cor-s1-e1", "Name": "الحلقة الأولى", "Type": "Episode", "IndexNumber": 1, "ParentIndexNumber": 1, "SeriesName": "جمهورية كورونا", "CanDownload": true,
                      "MediaSources": [ { "Path": "/tv/1.mkv", "Container": "mkv", "Size": 1024 } ] },
                    { "Id": "cor-s1-e2", "Name": "الحلقة الثانية", "Type": "Episode", "IndexNumber": 2, "ParentIndexNumber": 1, "SeriesName": "جمهورية كورونا", "CanDownload": true,
                      "MediaSources": [ { "Path": "/tv/2.mkv", "Container": "mkv", "Size": 1024 } ] }
                  ]
                }
                """);
            }
            if (url.Contains("ParentId=cor-s2"))
            {
                return JsonOk("""
                {
                  "Items": [
                    { "Id": "cor-s2-e1", "Name": "بداية الموسم الثاني", "Type": "Episode", "IndexNumber": 1, "ParentIndexNumber": 2, "SeriesName": "جمهورية كورونا", "CanDownload": true,
                      "MediaSources": [ { "Path": "/tv/s2e1.mkv", "Container": "mkv", "Size": 1024 } ] },
                    { "Id": "cor-s2-e2", "Name": "الحلقة الثانية م2", "Type": "Episode", "IndexNumber": 2, "ParentIndexNumber": 2, "SeriesName": "جمهورية كورونا", "CanDownload": true,
                      "MediaSources": [ { "Path": "/tv/s2e2.mkv", "Container": "mkv", "Size": 1024 } ] }
                  ]
                }
                """);
            }
            if (url.Contains("ParentId=gho-s1"))
            {
                return JsonOk("""
                {
                  "Items": [
                    { "Id": "gho-s1-e1", "Name": "الوصول", "Type": "Episode", "IndexNumber": 1, "ParentIndexNumber": 1, "SeriesName": "غربة البن", "CanDownload": true,
                      "MediaSources": [ { "Path": "/tv/g1.mp4", "Container": "mp4", "Size": 1024 } ] },
                    { "Id": "gho-s1-e2", "Name": "المواجهة", "Type": "Episode", "IndexNumber": 2, "ParentIndexNumber": 1, "SeriesName": "غربة البن", "CanDownload": true,
                      "MediaSources": [ { "Path": "/tv/g2.mp4", "Container": "mp4", "Size": 1024 } ] }
                  ]
                }
                """);
            }
            if (url.Contains("ParentId=thd-s1"))
            {
                return JsonOk("""
                {
                  "Items": [
                    { "Id": "thd-s1-e1", "Name": "الحلقة الافتتاحية", "Type": "Episode", "IndexNumber": 1, "ParentIndexNumber": 1, "SeriesName": "المسلسل الثالث", "CanDownload": true,
                      "MediaSources": [ { "Path": "/tv/t1.mkv", "Container": "mkv", "Size": 1024 } ] }
                  ]
                }
                """);
            }

            // 4. Download endpoint
            if (url.Contains("/Download", StringComparison.OrdinalIgnoreCase))
            {
                // Verify user session token header is strictly preserved
                Assert.True(request.Headers.Contains("X-Emby-Token"));

                lock (_lock)
                {
                    _currentConcurrency++;
                    if (_currentConcurrency > _peakConcurrency)
                        _peakConcurrency = _currentConcurrency;
                    DownloadStartOrder.Add(url);
                }

                try
                {
                    if (_downloadDelayMs > 0)
                        await Task.Delay(_downloadDelayMs, cancellationToken);

                    var data = new byte[1024];
                    Array.Fill(data, (byte)0x5A);
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(data)
                    };
                    resp.Headers.AcceptRanges.Add("bytes");
                    resp.Content.Headers.ContentLength = data.Length;
                    return resp;
                }
                finally
                {
                    lock (_lock)
                    {
                        _currentConcurrency--;
                    }
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public async Task MultiSeriesAndMoviesSelection_ExpandsAllSeasonsEpisodesAndOrganizesFolders()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "EstirahaBatch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var handler = new FakeLibraryServerHandler();
            using var httpClient = new HttpClient(handler);
            var connector = new EmbyConnector(httpClient);
            var expander = new LibraryBatchExpansionService();
            using var manager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 2);

            var profile = EstirahaProfile.CreateDefaultAlHamoor();
            profile.UserId = "user-1";
            const string token = "valid-session-token";

            // 1. Load entire catalog directly from main library (no need to enter each series!)
            var catalog = await connector.GetAllCatalogItemsAsync(profile, token);
            Assert.Equal(5, catalog.Count); // 3 Series + 2 Movies

            // 2. Select all 3 Series + 2 Movies in one single operation
            var expansion = await expander.ExpandSelectionAsync(connector, profile, token, catalog);
            Assert.Empty(expansion.SkippedReasons);
            Assert.Equal(9, expansion.Entries.Count); // 4 + 2 + 1 episodes + 2 movies

            // 3. Enqueue into unified download queue
            foreach (var entry in expansion.Entries)
            {
                var res = manager.EnqueueWithResult(profile, entry.Item, entry.Spec, tempDir, createSubfolders: true, skipIfAlreadyExists: true);
                Assert.Equal(EnqueueOutcome.Queued, res.Outcome);
            }

            await manager.WaitForAllAsync();

            // 4. Verify overall batch progress
            var snapshot = manager.GetBatchProgressSnapshot();
            Assert.Equal(9, snapshot.TotalFiles);
            Assert.Equal(9, snapshot.CompletedFiles);
            Assert.Equal(100.0, snapshot.OverallPercentage, precision: 2);
            Assert.Equal(9 * 1024, snapshot.DownloadedBytes);

            // 5. Verify exact folder organization:
            // Series -> المسلسلات\<SeriesName>\<SeasonFolder>\<S01E01 - ...>
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E01 - الحلقة الأولى.mkv")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 01", "S01E02 - الحلقة الثانية.mkv")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 02", "S02E01 - بداية الموسم الثاني.mkv")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "جمهورية كورونا", "الموسم 02", "S02E02 - الحلقة الثانية م2.mkv")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "غربة البن", "الموسم 01", "S01E01 - الوصول.mp4")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "غربة البن", "الموسم 01", "S01E02 - المواجهة.mp4")));
            Assert.True(File.Exists(Path.Combine(tempDir, "المسلسلات", "المسلسل الثالث", "الموسم 01", "S01E01 - الحلقة الافتتاحية.mkv")));

            // Movies -> الأفلام\<MovieName (Year).ext>
            Assert.True(File.Exists(Path.Combine(tempDir, "الأفلام", "فيلم الأكشن (2024).mkv")));
            Assert.True(File.Exists(Path.Combine(tempDir, "الأفلام", "فيلم الدراما (2025).mp4")));

            // 6. Re-enqueuing the same files must be prevented (in-queue duplicate detection)
            var dupResult = manager.EnqueueWithResult(
                profile,
                expansion.Entries[0].Item,
                expansion.Entries[0].Spec,
                tempDir,
                createSubfolders: true,
                skipIfAlreadyExists: true);
            Assert.Equal(EnqueueOutcome.SkippedAlreadyInQueue, dupResult.Outcome);

            // 7. A fresh manager pointed at the same folder must skip files already downloaded on disk
            using var freshManager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 2);
            var diskDupResult = freshManager.EnqueueWithResult(
                profile,
                expansion.Entries[0].Item,
                expansion.Entries[0].Spec,
                tempDir,
                createSubfolders: true,
                skipIfAlreadyExists: true);
            Assert.Equal(EnqueueOutcome.SkippedAlreadyExistsOnDisk, diskDupResult.Outcome);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialConcurrencyMode_DownloadsOneFileAtATimeInFifoOrder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "EstirahaSeq_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var handler = new FakeLibraryServerHandler(downloadDelayMs: 35);
            using var httpClient = new HttpClient(handler);
            var connector = new EmbyConnector(httpClient);
            var expander = new LibraryBatchExpansionService();
            using var manager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 1);

            var profile = EstirahaProfile.CreateDefaultAlHamoor();
            profile.UserId = "user-1";
            const string token = "valid-session-token";

            var catalog = await connector.GetAllCatalogItemsAsync(profile, token);
            var selected = catalog.Where(c => c.Id is "ser-ghorba" or "mov-1").ToList();

            var expansion = await expander.ExpandSelectionAsync(connector, profile, token, selected);
            Assert.Equal(3, expansion.Entries.Count); // 2 episodes + 1 movie

            foreach (var entry in expansion.Entries)
            {
                manager.EnqueueWithResult(profile, entry.Item, entry.Spec, tempDir, createSubfolders: true, skipIfAlreadyExists: true);
            }

            await manager.WaitForAllAsync();

            Assert.Equal(1, handler.PeakConcurrency);
            Assert.Equal(3, handler.DownloadStartOrder.Count);
            Assert.Contains("gho-s1-e1", handler.DownloadStartOrder[0]);
            Assert.Contains("gho-s1-e2", handler.DownloadStartOrder[1]);
            Assert.Contains("mov-1", handler.DownloadStartOrder[2]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
