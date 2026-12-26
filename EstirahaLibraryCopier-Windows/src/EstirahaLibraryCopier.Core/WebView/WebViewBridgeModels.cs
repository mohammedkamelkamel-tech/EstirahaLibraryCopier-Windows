using System.Text.Json;
using EstirahaLibraryCopier.Core.Models;

namespace EstirahaLibraryCopier.Core.WebView;

public sealed class WebViewDetectedItem
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Href { get; set; } = string.Empty;
    public string Kind { get; set; } = "file"; // series, movie, season, episode, folder, library, file
    public string EmbyItemId { get; set; } = string.Empty;
    public string EmbyType { get; set; } = string.Empty;
    public bool IsContainer { get; set; }
    public bool IsSelected { get; set; }
}

public sealed class WebViewEmbySessionInfo
{
    public string ServerUrl { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class WebViewBridgeMessage
{
    public string Action { get; set; } = string.Empty;
    public string ProfileId { get; set; } = string.Empty;
    public string PageUrl { get; set; } = string.Empty;
    public string PageTitle { get; set; } = string.Empty;
    public string EmbyParentId { get; set; } = string.Empty;
    public string ContextCommand { get; set; } = string.Empty;
    public List<WebViewDetectedItem> Items { get; set; } = [];
    public WebViewDetectedItem? Item { get; set; }
    public bool Selected { get; set; }
    public WebViewEmbySessionInfo? EmbySession { get; set; }
}

/// <summary>
/// Parses Emby/Jellyfin WebView session credentials from browser localStorage
/// and converts WebView-detected DOM elements into unified MediaItem entries
/// without bypassing authentication or hardcoding secrets.
/// </summary>
public static class WebViewSessionParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static WebViewBridgeMessage? ParseBridgeMessage(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<WebViewBridgeMessage>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts the active signed-in user's UserId and AccessToken from Emby Web's localStorage JSON
    /// (typically stored under "emby_credentials" or "jellyfin_credentials").
    /// </summary>
    public static WebViewEmbySessionInfo? TryExtractEmbySessionFromCredentialsJson(
        string? credentialsJson,
        string? activeOriginUrl = null)
    {
        if (string.IsNullOrWhiteSpace(credentialsJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(credentialsJson);
            if (!doc.RootElement.TryGetProperty("Servers", out var servers) ||
                servers.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            Uri? targetUri = null;
            if (!string.IsNullOrWhiteSpace(activeOriginUrl))
                Uri.TryCreate(activeOriginUrl, UriKind.Absolute, out targetUri);

            WebViewEmbySessionInfo? fallback = null;

            foreach (var server in servers.EnumerateArray())
            {
                var token = TryGetString(server, "AccessToken");
                var userId = TryGetString(server, "UserId");
                if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(userId))
                    continue;

                var manualAddr = TryGetString(server, "ManualAddress");
                var localAddr = TryGetString(server, "LocalAddress");
                var remoteAddr = TryGetString(server, "RemoteAddress");

                var info = new WebViewEmbySessionInfo
                {
                    ServerUrl = manualAddr ?? localAddr ?? remoteAddr ?? string.Empty,
                    UserId = userId,
                    AccessToken = token
                };

                fallback ??= info;

                if (targetUri is not null && MatchesOrigin(targetUri, manualAddr, localAddr, remoteAddr))
                {
                    return info;
                }
            }

            return fallback;
        }
        catch
        {
            return null;
        }
    }

    public static MediaItem ToMediaItem(WebViewDetectedItem detected, EstirahaProfile profile)
    {
        if (profile.Kind == EstirahaKind.EmbyServer)
        {
            var itemType = MapKind(detected.EmbyType, detected.Kind, detected.IsContainer);
            var id = !string.IsNullOrWhiteSpace(detected.EmbyItemId)
                ? detected.EmbyItemId
                : detected.Id;

            return new MediaItem
            {
                Id = id,
                ProfileId = profile.Id,
                Name = string.IsNullOrWhiteSpace(detected.Title) ? id : detected.Title.Trim(),
                FileName = itemType is MediaItemType.Movie or MediaItemType.Episode or MediaItemType.VideoFile
                    ? detected.Title.Trim()
                    : string.Empty,
                ItemType = itemType,
                CanDownload = !IsContainerType(itemType),
                PermissionNote = IsContainerType(itemType)
                    ? "محدد من المتصفح — سيتم جلب جميع محتوياته تلقائياً"
                    : "محدد من المتصفح — جاهز للتنزيل بجلسة Emby"
            };
        }

        // Second Estiraha Web Portal item
        var portalType = MapKind(null, detected.Kind, detected.IsContainer);
        var resolvedUrl = !string.IsNullOrWhiteSpace(detected.Href) ? detected.Href : detected.Id;
        var fileName = string.Empty;
        if (!IsContainerType(portalType) && Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var uri))
        {
            fileName = Uri.UnescapeDataString(
                uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? detected.Title);
        }

        return new MediaItem
        {
            Id = resolvedUrl,
            ProfileId = profile.Id,
            Name = string.IsNullOrWhiteSpace(detected.Title) ? fileName : detected.Title.Trim(),
            FileName = fileName,
            ItemType = portalType,
            CanDownload = !IsContainerType(portalType),
            DirectDownloadUrl = IsContainerType(portalType) ? null : resolvedUrl,
            PermissionNote = IsContainerType(portalType)
                ? "مجلد محدد من المتصفح — سيتم استكشاف محتوياته تلقائياً"
                : "ملف محدد من المتصفح — جاهز للتنزيل بجلسة البوابة"
        };
    }

    private static MediaItemType MapKind(string? embyType, string? kind, bool isContainer)
    {
        var raw = (!string.IsNullOrWhiteSpace(embyType) ? embyType : kind ?? string.Empty).ToLowerInvariant();
        return raw switch
        {
            "series" => MediaItemType.Series,
            "season" => MediaItemType.Season,
            "episode" => MediaItemType.Episode,
            "movie" => MediaItemType.Movie,
            "collectionfolder" or "userview" or "library" => MediaItemType.Library,
            "folder" or "boxset" => MediaItemType.Folder,
            "video" or "videofile" => MediaItemType.VideoFile,
            "subtitle" => MediaItemType.Subtitle,
            _ => isContainer ? MediaItemType.Folder : MediaItemType.OtherFile
        };
    }

    private static bool IsContainerType(MediaItemType type) =>
        type is MediaItemType.Library or MediaItemType.Folder or MediaItemType.Series or MediaItemType.Season;

    private static string? TryGetString(JsonElement element, string prop) =>
        element.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool MatchesOrigin(Uri target, params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                string.Equals(uri.Host, target.Host, StringComparison.OrdinalIgnoreCase) &&
                uri.Port == target.Port)
            {
                return true;
            }
        }
        return false;
    }
}
