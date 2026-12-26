using System.Net;
using System.Text.RegularExpressions;
using EstirahaLibraryCopier.Core.Models;

namespace EstirahaLibraryCopier.Core.Connectors;

/// <summary>
/// Safely inspects unknown web portals (such as http://30.10.10.10/) from the user's local network
/// without assuming Emby, without inventing APIs, and without bypassing login.
/// </summary>
public sealed partial class PortalInspectorService
{
    private readonly HttpClient _httpClient;

    public PortalInspectorService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<PortalInspectionResult> InspectAsync(
        string portalUrl,
        string? optionalCookieHeader = null,
        CancellationToken cancellationToken = default)
    {
        var result = new PortalInspectionResult
        {
            RequestedUrl = portalUrl?.Trim() ?? string.Empty
        };

        if (string.IsNullOrWhiteSpace(result.RequestedUrl))
        {
            result.ErrorDetail = "عنوان البوابة فارغ.";
            return result;
        }

        var normalized = result.RequestedUrl;
        if (!normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "http://" + normalized;
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var currentUri))
        {
            result.ErrorDetail = "صيغة عنوان البوابة غير صالحة.";
            return result;
        }

        try
        {
            HttpResponseMessage? response = null;
            const int maxRedirects = 5;

            for (int hop = 0; hop <= maxRedirects; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.TryAddWithoutValidation("User-Agent", "EstirahaLibraryCopier-Windows/1.0");
                if (!string.IsNullOrWhiteSpace(optionalCookieHeader))
                {
                    req.Headers.TryAddWithoutValidation("Cookie", optionalCookieHeader);
                }

                response?.Dispose();
                response = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                RecordCookieNames(response, result);

                if (IsRedirect(response.StatusCode) && response.Headers.Location is not null)
                {
                    var nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentUri, response.Headers.Location);
                    result.RedirectChain.Add($"{(int)response.StatusCode} -> {nextUri}");
                    currentUri = nextUri;
                    continue;
                }

                break;
            }

            if (response is null)
            {
                result.ErrorDetail = "لم يتم استلام استجابة من البوابة.";
                return result;
            }

            using (response)
            {
                result.IsReachable = true;
                result.FinalUrl = currentUri.ToString();
                result.HttpStatusCode = (int)response.StatusCode;
                result.StatusReason = response.ReasonPhrase ?? string.Empty;
                result.ServerHeader = response.Headers.TryGetValues("Server", out var srv)
                    ? string.Join(", ", srv)
                    : string.Empty;
                result.PoweredByHeader = response.Headers.TryGetValues("X-Powered-By", out var pwr)
                    ? string.Join(", ", pwr)
                    : string.Empty;
                result.WwwAuthenticateHeader = response.Headers.TryGetValues("WWW-Authenticate", out var wwwAuth)
                    ? string.Join(", ", wwwAuth)
                    : string.Empty;
                result.ContentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;

                if (result.ContentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                    result.ContentType.Contains("text", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(result.ContentType))
                {
                    var html = await ReadSnippetAsync(response.Content, 128 * 1024, cancellationToken);
                    AnalyzeHtml(html, currentUri, result);
                }
                else if (result.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    result.DetectedPlatformHint = "استجابة JSON مباشرة";
                }

                result.RecommendedNextStepArabic = BuildRecommendation(result);
            }
        }
        catch (TaskCanceledException)
        {
            result.IsReachable = false;
            result.ErrorDetail = "انتهت مهلة الاتصال بالبوابة. تأكد أن جهازك متصل بشبكة الاستراحة المحلية.";
            result.RecommendedNextStepArabic = "تحقق من أن العنوان يفتح في متصفح Windows على نفس الشبكة أولاً.";
        }
        catch (HttpRequestException ex)
        {
            result.IsReachable = false;
            result.ErrorDetail = $"تعذّر الاتصال بالبوابة: {ex.Message}";
            result.RecommendedNextStepArabic = "تأكد من صحة العنوان والمنفذ وتوفر الشبكة المحلية ثم أعد الفحص.";
        }

        return result;
    }

    private static void AnalyzeHtml(string html, Uri baseUri, PortalInspectionResult result)
    {
        var titleMatch = TitleRegex().Match(html);
        if (titleMatch.Success)
        {
            result.PageTitle = WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim();
        }

        result.RequiresLoginForm =
            PasswordInputRegex().IsMatch(html) ||
            (result.HttpStatusCode is 401 or 403) ||
            !string.IsNullOrWhiteSpace(result.WwwAuthenticateHeader);

        var links = new List<string>();
        foreach (Match match in AnchorHrefRegex().Matches(html))
        {
            var href = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            if (string.IsNullOrWhiteSpace(href) ||
                href.StartsWith('#') ||
                href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            links.Add(href);
            if (links.Count >= 15) break;
        }
        result.SampleDiscoveredLinks = links;

        var lowerTitle = result.PageTitle.ToLowerInvariant();
        var lowerHtml = html.ToLowerInvariant();

        result.LooksLikeDirectoryIndex =
            lowerTitle.StartsWith("index of ") ||
            lowerHtml.Contains("<h1>index of ") ||
            (links.Count >= 2 && links.Any(l => l.EndsWith('/') || HasMediaExtension(l)));

        result.LooksLikeSpaApp =
            lowerHtml.Contains("id=\"root\"") ||
            lowerHtml.Contains("id=\"app\"") ||
            lowerHtml.Contains("<app-root") ||
            lowerHtml.Contains("__next_data__");

        if (lowerHtml.Contains("jellyfin") || lowerTitle.Contains("jellyfin"))
            result.DetectedPlatformHint = "تلميح: يبدو أنها بوابة Jellyfin";
        else if (lowerHtml.Contains("emby") || lowerTitle.Contains("emby"))
            result.DetectedPlatformHint = "تلميح: يبدو أنها بوابة Emby";
        else if (lowerHtml.Contains("plex") || lowerTitle.Contains("plex"))
            result.DetectedPlatformHint = "تلميح: يبدو أنها بوابة Plex";
        else if (result.LooksLikeDirectoryIndex)
            result.DetectedPlatformHint = "فهرس ملفات ومجلدات HTTP قياسي (Apache/Nginx/Autoindex)";
        else if (result.LooksLikeSpaApp)
            result.DetectedPlatformHint = "بوابة ويب تفاعلية (SPA/JavaScript)";
        else if (result.RequiresLoginForm)
            result.DetectedPlatformHint = "بوابة ويب محمية بنموذج تسجيل دخول";
        else
            result.DetectedPlatformHint = $"صفحة ويب قياسية ({baseUri.Host})";
    }

    private static string BuildRecommendation(PortalInspectionResult r)
    {
        if (!r.IsReachable)
            return "البوابة غير قابلة للوصول من هذه الشبكة حالياً.";

        if (!string.IsNullOrWhiteSpace(r.WwwAuthenticateHeader))
            return "البوابة تطلب مصادقة HTTP قياسية (Basic). أدخل بيانات حسابك في إعدادات الاستراحة الثانية.";

        if (r.RequiresLoginForm || r.LooksLikeSpaApp)
            return "استخدم تبويب (متصفح البوابة المدمج) لتسجيل الدخول بشكل نظامي بحسابك، أو انسخ التقرير أعلاه لتحديد بنية البوابة بدقة.";

        if (r.LooksLikeDirectoryIndex)
            return "يمكن تصفح المجلدات وتنزيل الملفات مباشرة من مستكشف الملفات عبر وضع (فهرس HTTP القياسي).";

        return "يمكنك فتح البوابة داخل (متصفح البوابة المدمج) أو مشاركة التقرير التشخيصي لإضافة موصّل مخصص لهذه البوابة.";
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static void RecordCookieNames(HttpResponseMessage response, PortalInspectionResult result)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return;

        foreach (var raw in setCookies)
        {
            var eqIndex = raw.IndexOf('=');
            if (eqIndex > 0)
            {
                var name = raw[..eqIndex].Trim();
                if (!string.IsNullOrWhiteSpace(name) && !result.SetCookieNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    result.SetCookieNames.Add(name);
                }
            }
        }
    }

    private static async Task<string> ReadSnippetAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[maxBytes];
        int total = 0;
        while (total < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct);
            if (read == 0) break;
            total += read;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    private static bool HasMediaExtension(string href)
    {
        var clean = href.Split('?', '#')[0];
        var ext = Path.GetExtension(clean).ToLowerInvariant();
        return ext is ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".m4v" or ".ts" or ".srt" or ".ass";
    }

    [GeneratedRegex("<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    [GeneratedRegex("<input[^>]*type\\s*=\\s*['\"]?password['\"]?", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordInputRegex();

    [GeneratedRegex("<a\\s+[^>]*href\\s*=\\s*['\"]([^'\"]+)['\"]", RegexOptions.IgnoreCase)]
    private static partial Regex AnchorHrefRegex();
}
