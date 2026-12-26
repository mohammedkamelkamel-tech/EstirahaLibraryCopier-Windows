using System.Net;
using System.Net.Http.Headers;
using EstirahaLibraryCopier.Core.Downloads;
using EstirahaLibraryCopier.Core.Models;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

public sealed class ResumableDownloadManagerTests
{
    private sealed class RangeSupportingHandler(byte[] payload) : HttpMessageHandler
    {
        public bool ReceivedRangeRequest { get; private set; }
        public long? RequestedRangeStart { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Range?.Ranges.FirstOrDefault() is { From: long start } && start > 0 && start < payload.Length)
            {
                ReceivedRangeRequest = true;
                RequestedRangeStart = start;

                var slice = payload[(int)start..];
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice)
                };
                partial.Headers.AcceptRanges.Add("bytes");
                partial.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, payload.Length - 1, payload.Length);
                partial.Content.Headers.ContentLength = slice.Length;
                return Task.FromResult(partial);
            }

            var full = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            full.Headers.AcceptRanges.Add("bytes");
            full.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            full.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(full);
        }
    }

    [Fact]
    public async Task Enqueue_ResumesFromExistingPartFileViaHttpRange()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "EstirahaTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var payload = new byte[64 * 1024];
            new Random(1234).NextBytes(payload);

            // Simulate an interrupted download with the first 20 KB already written to .part
            var targetFile = Path.Combine(tempRoot, "sample_movie.mkv");
            var partFile = targetFile + ".part";
            await File.WriteAllBytesAsync(partFile, payload[..20480]);

            var handler = new RangeSupportingHandler(payload);
            using var httpClient = new HttpClient(handler);
            using var manager = new ResumableDownloadManager(httpClient, maxConcurrentDownloads: 2);

            var profile = EstirahaProfile.CreateDefaultAlHamoor();
            var item = new MediaItem
            {
                Id = "movie-1",
                Name = "Sample Movie",
                FileName = "sample_movie.mkv",
                ItemType = MediaItemType.Movie,
                CanDownload = true,
                SizeBytes = payload.Length
            };
            var spec = new DownloadRequestSpec
            {
                Url = "http://30.30.30.30:8096/Items/movie-1/Download",
                SuggestedFileName = "sample_movie.mkv",
                ExpectedSizeBytes = payload.Length
            };

            var task = manager.Enqueue(profile, item, spec, tempRoot, createSubfolders: false, skipIfAlreadyExists: false);
            await manager.WaitForTaskAsync(task.Id);

            Assert.True(handler.ReceivedRangeRequest);
            Assert.Equal(20480, handler.RequestedRangeStart);
            Assert.Equal(DownloadStatus.Completed, task.Status);
            Assert.True(task.SupportsResume);
            Assert.True(File.Exists(targetFile));
            Assert.False(File.Exists(partFile));

            var written = await File.ReadAllBytesAsync(targetFile);
            Assert.Equal(payload, written);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
