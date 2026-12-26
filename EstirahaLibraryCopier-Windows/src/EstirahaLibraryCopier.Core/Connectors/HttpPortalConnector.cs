using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.Core.Connectors;

/// <summary>
/// Authorized HTTP Web Portal / Directory Index connector for the second Estiraha (http://30.10.10.10/).
/// Does NOT assume Emby or invent undocumented APIs. Works with standard directory indexes and
/// authorized HTML pages using the user's legitimate session cookies or HTTP Basic credentials.
/// </summary>
public sealed partial class HttpPortalConnector : IEstirahaConnector
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".m4v", ".webm", ".ts", ".wmv", ".flv"
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub"
    };

    private readonly HttpClient _httpClient;
    private readonly PortalInspectorService _inspector;

    public HttpPortalConnector(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _inspector = new PortalInspectorService(httpClient);
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        var cookieHeader = profile.AuthMode == AuthMode.BrowserSessionCookies ? unprotectedSecret : null;
        var report = await _inspector.InspectAsync(profile.BaseUrl, cookieHeader, cancellationToken);

        if (!report.IsReachable)
        {
            return new ConnectionTestResult
            {
                Success = false,
                MessageArabic = report.ErrorDetail
            };
        }

        return new ConnectionTestResult
        {
            Success = true,
            ServerName = string.IsNullOrWhiteSpace(report.PageTitle) ? report.DetectedPlatformHint : report.PageTitle,
            ServerVersion = report.ServerHeader,
            RequiresSignIn = report.RequiresLoginForm,
            MessageArabic = $"{report.DetectedPlatformHint}. {report.RecommendedNextStepArabic}"
        };
    }

    public async Task<AuthenticationResult> AuthenticateAsync(
        EstirahaProfile profile,
        string username,
        string passwordOrSecret,
        CancellationToken cancellationToken = default)
    {
        var baseUri = NormalizeBaseUri(profile.BaseUrl);
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUri);
        ApplyPortalAuth(req, profile, username, passwordOrSecret);

        try
        {
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new AuthenticationResult
                {
                    Success = false,
                    MessageArabic = "البوابة رفضت بيانات الدخول أو انتهت صلاحية الجلسة. سجّل الدخول عبر متصفح البوابة المدمج."
                };
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new AuthenticationResult
                {
                    Success = false,
                    MessageArabic = $"ردّت البوابة بالحالة HTTP {(int)resp.StatusCode}."
                };
            }

            return new AuthenticationResult
            {
                Success = true,
                Username = username,
                AccessTokenOrSecret = passwordOrSecret,
                MessageArabic = "تم التحقق من الاتصال بالبوابة بنجاح."
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new AuthenticationResult
            {
                Success = false,
                MessageArabic = $"تعذّر الاتصال بالبوابة الثانية: {ex.Message}"
            };
        }
    }

    public Task<IReadOnlyList<MediaItem>> GetRootItemsAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        var baseUri = NormalizeBaseUri(profile.BaseUrl);
        var startPath = string.IsNullOrWhiteSpace(profile.InitialPath) ? "/" : profile.InitialPath.Trim();
        var startUri = new Uri(baseUri, startPath.TrimStart('/'));
        return FetchDirectoryPageAsync(profile, unprotectedSecret, startUri, relativeFolder: string.Empty, cancellationToken);
    }

    public Task<IReadOnlyList<MediaItem>> GetAllCatalogItemsAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        // For standard HTTP web portals, the catalog root lists all top-level folders (series/categories)
        // and movies directly exposed to the user's authorized session.
        return GetRootItemsAsync(profile, unprotectedSecret, cancellationToken);
    }

    public Task<IReadOnlyList<MediaItem>> GetChildrenAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        MediaItem parent,
        CancellationToken cancellationToken = default)
    {
        var baseUri = NormalizeBaseUri(profile.BaseUrl);
        if (!Uri.TryCreate(parent.Id, UriKind.Absolute, out var targetUri))
        {
            targetUri = new Uri(baseUri, parent.Id);
        }

        EnsureSameOrigin(baseUri, targetUri);

        var nextFolder = string.IsNullOrWhiteSpace(parent.RelativeFolderPath)
            ? PathSanitizer.SanitizeFileName(parent.Name, "Folder")
            : Path.Combine(parent.RelativeFolderPath, PathSanitizer.SanitizeFileName(parent.Name, "Folder"));

        return FetchDirectoryPageAsync(profile, unprotectedSecret, targetUri, nextFolder, cancellationToken);
    }

    public async Task<IReadOnlyList<MediaItem>> SearchAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        string query,
        CancellationToken cancellationToken = default)
    {
        // Standard HTTP directory portals do not guarantee a server-side search API;
        // filter the root page entries safely without inventing undocumented search endpoints.
        var rootItems = await GetRootItemsAsync(profile, unprotectedSecret, cancellationToken);
        if (string.IsNullOrWhiteSpace(query))
            return rootItems;

        var needle = query.Trim();
        return rootItems
            .Where(i => i.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                        i.FileName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public Task<DownloadRequestSpec> ResolveDownloadRequestAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        MediaItem item,
        CancellationToken cancellationToken = default)
    {
        if (item.IsContainer)
            throw new InvalidOperationException("اختر الملفات القابلة للتنزيل داخل المجلد.");

        var url = item.DirectDownloadUrl ?? item.Id;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var downloadUri))
            throw new InvalidOperationException("رابط التنزيل غير صالح.");

        var baseUri = NormalizeBaseUri(profile.BaseUrl);
        EnsureSameOrigin(baseUri, downloadUri);

        var headers = BuildAuthHeadersDictionary(profile, profile.Username, unprotectedSecret);

        return Task.FromResult(new DownloadRequestSpec
        {
            Url = downloadUri.ToString(),
            SuggestedFileName = PathSanitizer.SanitizeFileName(
                string.IsNullOrWhiteSpace(item.FileName) ? item.Name : item.FileName),
            RelativeSubfolder = item.RelativeFolderPath,
            ExpectedSizeBytes = item.SizeBytes,
            Headers = headers
        });
    }

    private async Task<IReadOnlyList<MediaItem>> FetchDirectoryPageAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        Uri pageUri,
        string relativeFolder,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, pageUri);
        ApplyPortalAuth(request, profile, profile.Username, unprotectedSecret);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnauthorizedAccessException(
                "البوابة تتطلب تسجيل الدخول أولاً. افتح (فحص البوابة / المتصفح المدمج) وسجّل الدخول بحسابك.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"تعذّر قراءة صفحة البوابة (HTTP {(int)response.StatusCode}).");
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);

        if (PasswordFormRegex().IsMatch(html))
        {
            throw new UnauthorizedAccessException(
                "تعرض البوابة صفحة تسجيل دخول. افتح (فحص البوابة / المتصفح المدمج) لتسجيل الدخول بحسابك ثم استأنف التصفح.");
        }

        return ParseHtmlLinks(html, pageUri, profile.Id, relativeFolder);
    }

    private static readonly HashSet<string> NonDownloadablePageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".php", ".asp", ".aspx", ".jsp", ".cgi"
    };

    public static IReadOnlyList<MediaItem> ParseHtmlLinks(
        string html,
        Uri pageUri,
        string profileId,
        string relativeFolder)
    {
        var results = new List<MediaItem>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in AnchorRegex().Matches(html))
        {
            var rawHref = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            var rawLabel = StripHtmlTags(WebUtility.HtmlDecode(match.Groups[2].Value)).Trim();

            if (string.IsNullOrWhiteSpace(rawHref) ||
                rawHref.StartsWith('#') ||
                rawHref.StartsWith('?') ||
                rawHref.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                rawHref.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                rawHref is "../" or ".." or "./" or ".")
            {
                continue;
            }

            if (!Uri.TryCreate(pageUri, rawHref, out var resolvedUri))
                continue;

            // Security: strictly keep links within the same portal host and http/https
            if (resolvedUri.Scheme is not ("http" or "https") ||
                !string.Equals(resolvedUri.Host, pageUri.Host, StringComparison.OrdinalIgnoreCase) ||
                resolvedUri.Port != pageUri.Port)
            {
                continue;
            }

            // Skip navigating back to parent directory
            if (resolvedUri.AbsolutePath.Length < pageUri.AbsolutePath.Length &&
                pageUri.AbsolutePath.StartsWith(resolvedUri.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(resolvedUri.AbsoluteUri, pageUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!seenUrls.Add(resolvedUri.AbsoluteUri))
                continue;

            var isFolder = resolvedUri.AbsolutePath.EndsWith('/');
            var decodedSegment = Uri.UnescapeDataString(
                resolvedUri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty);

            var ext = isFolder ? string.Empty : Path.GetExtension(decodedSegment);

            // Skip non-file web navigation pages when listing directory contents
            if (!isFolder && (string.IsNullOrWhiteSpace(ext) || NonDownloadablePageExtensions.Contains(ext)))
            {
                continue;
            }

            var itemType = isFolder
                ? MediaItemType.Folder
                : VideoExtensions.Contains(ext)
                    ? MediaItemType.VideoFile
                    : SubtitleExtensions.Contains(ext)
                        ? MediaItemType.Subtitle
                        : MediaItemType.OtherFile;

            var displayName = !string.IsNullOrWhiteSpace(rawLabel) && rawLabel != rawHref
                ? rawLabel.TrimEnd('/')
                : decodedSegment;

            if (string.IsNullOrWhiteSpace(displayName))
                displayName = resolvedUri.AbsolutePath;

            results.Add(new MediaItem
            {
                Id = resolvedUri.AbsoluteUri,
                ProfileId = profileId,
                Name = displayName,
                FileName = isFolder ? string.Empty : decodedSegment,
                ItemType = itemType,
                ParentId = pageUri.AbsoluteUri,
                RelativeFolderPath = relativeFolder,
                Container = ext.TrimStart('.'),
                CanDownload = !isFolder,
                DirectDownloadUrl = isFolder ? null : resolvedUri.AbsoluteUri,
                PermissionNote = isFolder ? "مجلد قابل للنسخ بالكامل" : "ملف متاح للتنزيل من البوابة"
            });
        }

        // Also detect direct <video src="..."> and <source src="..."> links on portal pages (same-origin only)
        foreach (Match mediaMatch in MediaSourceRegex().Matches(html))
        {
            var rawSrc = WebUtility.HtmlDecode(mediaMatch.Groups[1].Value).Trim();
            if (string.IsNullOrWhiteSpace(rawSrc) ||
                !Uri.TryCreate(pageUri, rawSrc, out var resolvedMedia))
            {
                continue;
            }

            if (resolvedMedia.Scheme is not ("http" or "https") ||
                !string.Equals(resolvedMedia.Host, pageUri.Host, StringComparison.OrdinalIgnoreCase) ||
                resolvedMedia.Port != pageUri.Port)
            {
                continue;
            }

            if (!seenUrls.Add(resolvedMedia.AbsoluteUri))
                continue;

            var fileName = Uri.UnescapeDataString(
                resolvedMedia.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "video.mp4");
            var ext = Path.GetExtension(fileName);

            results.Add(new MediaItem
            {
                Id = resolvedMedia.AbsoluteUri,
                ProfileId = profileId,
                Name = fileName,
                FileName = fileName,
                ItemType = VideoExtensions.Contains(ext) ? MediaItemType.VideoFile : MediaItemType.OtherFile,
                ParentId = pageUri.AbsoluteUri,
                RelativeFolderPath = relativeFolder,
                Container = ext.TrimStart('.'),
                CanDownload = true,
                DirectDownloadUrl = resolvedMedia.AbsoluteUri,
                PermissionNote = "رابط فيديو مباشر من البوابة"
            });
        }

        // Preserve original server order
        return results;
    }

    private static void ApplyPortalAuth(
        HttpRequestMessage request,
        EstirahaProfile profile,
        string? username,
        string? secret)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", "EstirahaLibraryCopier-Windows/1.0");
        foreach (var kvp in BuildAuthHeadersDictionary(profile, username, secret))
        {
            request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
        }
    }

    private static Dictionary<string, string> BuildAuthHeadersDictionary(
        EstirahaProfile profile,
        string? username,
        string? secret)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(secret))
            return headers;

        switch (profile.AuthMode)
        {
            case AuthMode.BrowserSessionCookies:
                headers["Cookie"] = secret;
                break;
            case AuthMode.ApiKeyOrToken:
                headers["Authorization"] = $"Bearer {secret}";
                break;
            case AuthMode.HttpBasic:
                var raw = $"{username ?? string.Empty}:{secret}";
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
                headers["Authorization"] = $"Basic {b64}";
                break;
        }

        return headers;
    }

    private static Uri NormalizeBaseUri(string rawUrl)
    {
        var trimmed = rawUrl.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }
        if (!trimmed.EndsWith('/')) trimmed += "/";
        return new Uri(trimmed, UriKind.Absolute);
    }

    private static void EnsureSameOrigin(Uri baseUri, Uri targetUri)
    {
        if (!string.Equals(baseUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) ||
            baseUri.Port != targetUri.Port)
        {
            throw new InvalidOperationException("تم رفض الرابط لأنه يشير إلى خادم خارج نطاق البوابة المحددة.");
        }
    }

    private static string StripHtmlTags(string input) => HtmlTagRegex().Replace(input, string.Empty);

    [GeneratedRegex("<a\\s+[^>]*href\\s*=\\s*['\"]([^'\"]+)['\"][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex("<input[^>]*type\\s*=\\s*['\"]?password['\"]?", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordFormRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("<(?:video|source)\\s+[^>]*src\\s*=\\s*['\"]([^'\"]+)['\"]", RegexOptions.IgnoreCase)]
    private static partial Regex MediaSourceRegex();
}
