using System.Net;
using System.Text;
using EstirahaLibraryCopier.Core.Connectors;
using EstirahaLibraryCopier.Core.Models;
using Xunit;

namespace EstirahaLibraryCopier.Core.Tests;

public sealed class HttpPortalAndInspectorTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    [Fact]
    public async Task PortalInspector_DetectsLoginFormWithoutLeakingCookieValues()
    {
        var handler = new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "<html><head><title>Portal Login</title></head><body><form><input type='password' name='pw'/></form></body></html>",
                    Encoding.UTF8,
                    "text/html")
            };
            resp.Headers.TryAddWithoutValidation("Server", "nginx/1.24");
            resp.Headers.TryAddWithoutValidation("Set-Cookie", "SESSIONID=super-secret-value-do-not-expose; Path=/; HttpOnly");
            return resp;
        });

        using var client = new HttpClient(handler);
        var inspector = new PortalInspectorService(client);

        var result = await inspector.InspectAsync("http://30.10.10.10/");

        Assert.True(result.IsReachable);
        Assert.True(result.RequiresLoginForm);
        Assert.Equal("Portal Login", result.PageTitle);
        Assert.Contains("SESSIONID", result.SetCookieNames);

        var report = result.ToSafeDiagnosticReport();
        Assert.Contains("SESSIONID", report);
        Assert.DoesNotContain("super-secret-value-do-not-expose", report);
    }

    [Fact]
    public void HttpPortalConnector_ParsesDirectoryIndexAndBlocksCrossHostLinks()
    {
        var html = """
        <html>
          <head><title>Index of /movies/</title></head>
          <body>
            <a href="../">Parent Directory</a>
            <a href="Action/">Action/</a>
            <a href="Movie.2025.1080p.mkv">Movie.2025.1080p.mkv</a>
            <a href="Movie.2025.srt">Movie.2025.srt</a>
            <a href="http://evil.example.com/steal.mkv">External Link</a>
          </body>
        </html>
        """;

        var items = HttpPortalConnector.ParseHtmlLinks(
            html,
            new Uri("http://30.10.10.10/movies/"),
            "estiraha-portal-2",
            "movies");

        Assert.Equal(3, items.Count);
        Assert.Equal(MediaItemType.Folder, items[0].ItemType);
        Assert.Equal("Action", items[0].Name);
        Assert.Contains(items, i => i.ItemType == MediaItemType.VideoFile && i.FileName == "Movie.2025.1080p.mkv");
        Assert.Contains(items, i => i.ItemType == MediaItemType.Subtitle && i.FileName == "Movie.2025.srt");
        Assert.DoesNotContain(items, i => i.Id.Contains("evil.example.com", StringComparison.OrdinalIgnoreCase));
    }
}
