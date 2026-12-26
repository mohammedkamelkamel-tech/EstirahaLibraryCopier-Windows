using System.Net;
using System.Text;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Models;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

public sealed class EmbyConnectorTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    [Fact]
    public async Task AuthenticateByName_ReturnsTokenAndUserId()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            captured = req;
            var json = """
            {
              "AccessToken": "session-token-123",
              "User": {
                "Id": "user-42",
                "Name": "ali",
                "Policy": { "EnableContentDownloading": true }
              }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var connector = new EmbyConnector(client);
        var profile = EstirahaProfile.CreateDefaultAlHamoor();

        var result = await connector.AuthenticateAsync(profile, "ali", "secret-pass");

        Assert.True(result.Success);
        Assert.Equal("user-42", result.UserId);
        Assert.Equal("session-token-123", result.AccessTokenOrSecret);
        Assert.NotNull(captured);
        Assert.Equal("http://30.30.30.30:8096/emby/Users/AuthenticateByName", captured!.RequestUri!.ToString());
        Assert.True(captured.Headers.Contains("X-Emby-Authorization"));
        Assert.StartsWith("MediaBrowser ", captured.Headers.GetValues("X-Emby-Authorization").First());
    }

    [Fact]
    public async Task GetChildrenAndResolveDownload_EnforcesCanDownloadPermission()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var json = """
            {
              "Items": [
                {
                  "Id": "ep-1",
                  "Name": "Pilot",
                  "Type": "Episode",
                  "IndexNumber": 1,
                  "ParentIndexNumber": 1,
                  "SeriesName": "My Show",
                  "CanDownload": true,
                  "MediaSources": [
                    {
                      "Id": "ms-ep-1",
                      "Path": "/media/My Show/S01E01.mkv",
                      "Container": "mkv",
                      "Size": 524288000,
                      "MediaStreams": [ { "Type": "Video", "Width": 1920, "Height": 1080 } ]
                    }
                  ]
                },
                {
                  "Id": "ep-2",
                  "Name": "Locked Episode",
                  "Type": "Episode",
                  "IndexNumber": 2,
                  "ParentIndexNumber": 1,
                  "CanDownload": false
                }
              ],
              "TotalRecordCount": 2
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var connector = new EmbyConnector(client);
        var profile = EstirahaProfile.CreateDefaultAlHamoor();
        profile.UserId = "user-42";

        var season = new MediaItem
        {
            Id = "season-1",
            Name = "Season 01",
            ItemType = MediaItemType.Season,
            RelativeFolderPath = "My Show"
        };

        var items = await connector.GetChildrenAsync(profile, "token-xyz", season);
        Assert.Equal(2, items.Count);
        Assert.True(items[0].CanDownload);
        Assert.Equal("ms-ep-1", items[0].MediaSourceId);
        Assert.Equal("1920x1080", items[0].Resolution);
        Assert.Equal("S01E01 - Pilot", items[0].Name);

        var spec = await connector.ResolveDownloadRequestAsync(profile, "token-xyz", items[0]);
        Assert.Equal("http://30.30.30.30:8096/emby/Items/ep-1/Download?mediaSourceId=ms-ep-1&api_key=token-xyz", spec.Url);
        Assert.Contains("http://30.30.30.30:8096/emby/Items/ep-1/Download?api_key=token-xyz", spec.FallbackUrls);
        Assert.Equal("S01E01.mkv", spec.SuggestedFileName);
        Assert.Equal("token-xyz", spec.Headers["X-Emby-Token"]);
        Assert.StartsWith("MediaBrowser ", spec.Headers["X-Emby-Authorization"]);

        // Server disallowed downloading item 2 -> must throw UnauthorizedAccessException
        Assert.False(items[1].CanDownload);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            connector.ResolveDownloadRequestAsync(profile, "token-xyz", items[1]));
    }
}
