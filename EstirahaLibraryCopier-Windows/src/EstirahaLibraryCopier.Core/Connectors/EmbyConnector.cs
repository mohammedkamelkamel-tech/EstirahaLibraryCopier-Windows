using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EstirahaLibraryCopier.Core.Models;
using EstirahaLibraryCopier.Core.Utilities;

namespace EstirahaLibraryCopier.Core.Connectors;

/// <summary>
/// Official Emby Server REST API connector for Estiraha Al-Hamoor (http://30.30.30.30:8096).
/// Uses standard Emby MediaBrowser authentication, authoritative item/MediaSource hydration,
/// official /emby/Items/{Id}/Download endpoints with api_key + headers, and strictly honors
/// server-side download permissions (CanDownload).
/// </summary>
public sealed class EmbyConnector : IEstirahaConnector
{
    private const string ClientName = "EstirahaLibraryCopier";
    private const string ClientVersion = "1.3.1";
    private const string DeviceName = "WindowsDesktop";

    private const string StandardItemFields =
        "MediaSources,CanDownload,Path,ProductionYear,RunTimeTicks,ParentId,SeriesName,IndexNumber,ParentIndexNumber,ChildCount,RecursiveItemCount";

    private readonly HttpClient _httpClient;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public EmbyConnector(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static string BuildEmbyAuthorizationHeader(string deviceId, string? userId = null, string? token = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(userId))
            parts.Add($"UserId=\"{EscapeHeaderValue(userId)}\"");

        parts.Add($"Client=\"{ClientName}\"");
        parts.Add($"Device=\"{DeviceName}\"");
        parts.Add($"DeviceId=\"{EscapeHeaderValue(string.IsNullOrWhiteSpace(deviceId) ? "default-device" : deviceId)}\"");
        parts.Add($"Version=\"{ClientVersion}\"");

        if (!string.IsNullOrWhiteSpace(token))
            parts.Add($"Token=\"{EscapeHeaderValue(token)}\"");

        return "MediaBrowser " + string.Join(", ", parts);
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        var baseUri = NormalizeBaseUri(profile.BaseUrl);

        try
        {
            using var response = await SendEmbyGetWithRouteFallbackAsync(
                baseUri,
                "System/Info/Public",
                profile,
                unprotectedSecret,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult
                {
                    Success = false,
                    MessageArabic = $"تعذّر الاتصال بخادم Emby (رمز HTTP {(int)response.StatusCode}).",
                    RequiresSignIn = response.StatusCode == HttpStatusCode.Unauthorized
                };
            }

            var info = await response.Content.ReadFromJsonAsync<EmbyPublicSystemInfo>(JsonOptions, cancellationToken);
            var serverName = info?.ServerName ?? "Emby Server";
            var version = info?.Version ?? string.Empty;

            var hasToken = !string.IsNullOrWhiteSpace(unprotectedSecret);
            return new ConnectionTestResult
            {
                Success = true,
                ServerName = serverName,
                ServerVersion = version,
                RequiresSignIn = !hasToken,
                MessageArabic = hasToken
                    ? $"تم الاتصال بنجاح بخادم {serverName} (الإصدار {version})."
                    : $"تم العثور على خادم {serverName} (الإصدار {version}). يرجى تسجيل الدخول بحسابك."
            };
        }
        catch (TaskCanceledException)
        {
            return new ConnectionTestResult
            {
                Success = false,
                MessageArabic = "انتهت مهلة الاتصال بخادم Emby. تأكد من اتصالك بشبكة الاستراحة."
            };
        }
        catch (HttpRequestException ex)
        {
            return new ConnectionTestResult
            {
                Success = false,
                MessageArabic = $"تعذّر الوصول إلى العنوان {profile.BaseUrl}: {ex.Message}"
            };
        }
    }

    public async Task<AuthenticationResult> AuthenticateAsync(
        EstirahaProfile profile,
        string username,
        string passwordOrSecret,
        CancellationToken cancellationToken = default)
    {
        var baseUri = NormalizeBaseUri(profile.BaseUrl);

        if (profile.AuthMode == AuthMode.ApiKeyOrToken)
        {
            return await AuthenticateWithTokenAsync(baseUri, profile, passwordOrSecret, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            return new AuthenticationResult
            {
                Success = false,
                MessageArabic = "يرجى إدخال اسم المستخدم لحساب Emby."
            };
        }

        var payloadJson = JsonSerializer.Serialize(new
        {
            Username = username.Trim(),
            Pw = passwordOrSecret ?? string.Empty
        });

        try
        {
            using var response = await SendEmbyPostWithRouteFallbackAsync(
                baseUri,
                "Users/AuthenticateByName",
                payloadJson,
                profile,
                token: null,
                cancellationToken);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new AuthenticationResult
                {
                    Success = false,
                    MessageArabic = "اسم المستخدم أو كلمة المرور غير صحيحة أو الحساب غير مخوّل."
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await ReadSafeErrorSnippetAsync(response, cancellationToken);
                return new AuthenticationResult
                {
                    Success = false,
                    MessageArabic = $"فشل تسجيل الدخول في Emby (HTTP {(int)response.StatusCode}): {body}"
                };
            }

            var authResponse = await response.Content.ReadFromJsonAsync<EmbyAuthResponse>(JsonOptions, cancellationToken);
            if (authResponse is null || string.IsNullOrWhiteSpace(authResponse.AccessToken) || authResponse.User is null)
            {
                return new AuthenticationResult
                {
                    Success = false,
                    MessageArabic = "استجابة تسجيل الدخول من خادم Emby غير مكتملة."
                };
            }

            var canDownload = authResponse.User.Policy?.EnableContentDownloading ?? true;
            var msg = canDownload
                ? $"تم تسجيل الدخول بنجاح باسم {authResponse.User.Name}."
                : $"تم تسجيل الدخول باسم {authResponse.User.Name}، لكن صلاحية التنزيل غير مفعّلة لهذا الحساب على الخادم.";

            return new AuthenticationResult
            {
                Success = true,
                UserId = authResponse.User.Id ?? string.Empty,
                Username = authResponse.User.Name ?? username.Trim(),
                AccessTokenOrSecret = authResponse.AccessToken,
                EnableContentDownloading = canDownload,
                MessageArabic = msg
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new AuthenticationResult
            {
                Success = false,
                MessageArabic = $"تعذّر الاتصال بخادم Emby أثناء تسجيل الدخول: {ex.Message}"
            };
        }
    }

    private async Task<AuthenticationResult> AuthenticateWithTokenAsync(
        Uri baseUri,
        EstirahaProfile profile,
        string token,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new AuthenticationResult
            {
                Success = false,
                MessageArabic = "يرجى إدخال رمز الوصول (Token / API Key)."
            };
        }

        var cleanToken = token.Trim();

        // Validate token legitimately against /emby/Users/Me or /emby/Users
        using var meResp = await SendEmbyGetWithRouteFallbackAsync(baseUri, "Users/Me", profile, cleanToken, cancellationToken);
        if (meResp.IsSuccessStatusCode)
        {
            var user = await meResp.Content.ReadFromJsonAsync<EmbyUserDto>(JsonOptions, cancellationToken);
            if (user is not null && !string.IsNullOrWhiteSpace(user.Id))
            {
                return new AuthenticationResult
                {
                    Success = true,
                    UserId = user.Id,
                    Username = user.Name ?? profile.Username,
                    AccessTokenOrSecret = cleanToken,
                    EnableContentDownloading = user.Policy?.EnableContentDownloading ?? true,
                    MessageArabic = $"تم التحقق من الرمز بنجاح للحساب {user.Name}."
                };
            }
        }

        using var usersResp = await SendEmbyGetWithRouteFallbackAsync(baseUri, "Users", profile, cleanToken, cancellationToken);
        if (!usersResp.IsSuccessStatusCode)
        {
            return new AuthenticationResult
            {
                Success = false,
                MessageArabic = $"رمز الوصول غير صالح أو غير مخوّل (HTTP {(int)usersResp.StatusCode})."
            };
        }

        var users = await usersResp.Content.ReadFromJsonAsync<List<EmbyUserDto>>(JsonOptions, cancellationToken) ?? [];
        var matched = users.FirstOrDefault(u =>
                          !string.IsNullOrWhiteSpace(profile.Username) &&
                          string.Equals(u.Name, profile.Username, StringComparison.OrdinalIgnoreCase))
                      ?? users.FirstOrDefault();

        if (matched is null || string.IsNullOrWhiteSpace(matched.Id))
        {
            return new AuthenticationResult
            {
                Success = false,
                MessageArabic = "لم يتم العثور على مستخدم مرتبط بهذا الرمز."
            };
        }

        return new AuthenticationResult
        {
            Success = true,
            UserId = matched.Id,
            Username = matched.Name ?? profile.Username,
            AccessTokenOrSecret = cleanToken,
            EnableContentDownloading = matched.Policy?.EnableContentDownloading ?? true,
            MessageArabic = $"تم التحقق من مفتاح API بنجاح (المستخدم: {matched.Name})."
        };
    }

    public async Task<IReadOnlyList<MediaItem>> GetRootItemsAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated(profile, unprotectedSecret);
        var baseUri = NormalizeBaseUri(profile.BaseUrl);
        var endpoint = $"Users/{Uri.EscapeDataString(profile.UserId)}/Views";

        using var response = await SendEmbyGetWithRouteFallbackAsync(baseUri, endpoint, profile, unprotectedSecret, cancellationToken);
        await EnsureSuccessOrThrowArabicAsync(response, cancellationToken);

        var query = await response.Content.ReadFromJsonAsync<EmbyItemsResult>(JsonOptions, cancellationToken);
        var items = query?.Items ?? [];

        return items.Select(dto => MapItem(dto, profile.Id, relativeFolder: string.Empty, isRootLibrary: true)).ToList();
    }

    public async Task<IReadOnlyList<MediaItem>> GetAllCatalogItemsAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated(profile, unprotectedSecret);
        var baseUri = NormalizeBaseUri(profile.BaseUrl);

        var endpoint = $"Users/{Uri.EscapeDataString(profile.UserId)}/Items" +
                       $"?Recursive=true" +
                       $"&IncludeItemTypes=Series,Movie" +
                       $"&Fields={Uri.EscapeDataString(StandardItemFields)}" +
                       $"&SortBy=IsFolder,SortName&SortOrder=Ascending";

        using var response = await SendEmbyGetWithRouteFallbackAsync(baseUri, endpoint, profile, unprotectedSecret, cancellationToken);
        await EnsureSuccessOrThrowArabicAsync(response, cancellationToken);

        var query = await response.Content.ReadFromJsonAsync<EmbyItemsResult>(JsonOptions, cancellationToken);
        var items = query?.Items ?? [];

        return items.Select(dto => MapItem(dto, profile.Id, relativeFolder: string.Empty, isRootLibrary: false)).ToList();
    }

    public async Task<IReadOnlyList<MediaItem>> GetChildrenAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        MediaItem parent,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated(profile, unprotectedSecret);
        var baseUri = NormalizeBaseUri(profile.BaseUrl);

        var endpoint = $"Users/{Uri.EscapeDataString(profile.UserId)}/Items" +
                       $"?ParentId={Uri.EscapeDataString(parent.Id)}" +
                       $"&Fields={Uri.EscapeDataString(StandardItemFields)}" +
                       $"&SortBy=IsFolder,ParentIndexNumber,IndexNumber,SortName&SortOrder=Ascending";

        using var response = await SendEmbyGetWithRouteFallbackAsync(baseUri, endpoint, profile, unprotectedSecret, cancellationToken);
        await EnsureSuccessOrThrowArabicAsync(response, cancellationToken);

        var query = await response.Content.ReadFromJsonAsync<EmbyItemsResult>(JsonOptions, cancellationToken);
        var items = query?.Items ?? [];

        var nextFolder = BuildNextRelativeFolder(parent);
        return items.Select(dto => MapItem(dto, profile.Id, nextFolder, isRootLibrary: false)).ToList();
    }

    public async Task<IReadOnlyList<MediaItem>> SearchAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        string queryText,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated(profile, unprotectedSecret);
        if (string.IsNullOrWhiteSpace(queryText))
            return [];

        var baseUri = NormalizeBaseUri(profile.BaseUrl);
        var endpoint = $"Users/{Uri.EscapeDataString(profile.UserId)}/Items" +
                       $"?Recursive=true" +
                       $"&SearchTerm={Uri.EscapeDataString(queryText.Trim())}" +
                       $"&IncludeItemTypes=Movie,Series,Season,Episode,Video" +
                       $"&Fields={Uri.EscapeDataString(StandardItemFields)}" +
                       $"&Limit=100";

        using var response = await SendEmbyGetWithRouteFallbackAsync(baseUri, endpoint, profile, unprotectedSecret, cancellationToken);
        await EnsureSuccessOrThrowArabicAsync(response, cancellationToken);

        var query = await response.Content.ReadFromJsonAsync<EmbyItemsResult>(JsonOptions, cancellationToken);
        var items = query?.Items ?? [];
        return items.Select(dto => MapItem(dto, profile.Id, BuildSearchSubfolder(dto), isRootLibrary: false)).ToList();
    }

    /// <summary>
    /// Hydrates authoritative item details (real ItemType, IsFolder, CanDownload, MediaSourceId,
    /// original FileName, Container, SizeBytes) directly from Emby Server.
    /// Prevents HTTP 400 Bad Request caused by unhydrated WebView DOM elements or missing MediaSourceId.
    /// </summary>
    public async Task<MediaItem?> RefreshItemMetadataAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        MediaItem item,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(item.Id))
            return item;

        // Skip redundant network roundtrip if item already has authoritative metadata from GetChildrenAsync
        if (!item.IsContainer &&
            ((item.SizeBytes.HasValue &&
              item.SizeBytes.Value > 0 &&
              !string.IsNullOrWhiteSpace(item.FileName) &&
              !string.IsNullOrWhiteSpace(Path.GetExtension(item.FileName))) ||
             (!item.CanDownload &&
              string.Equals(item.PermissionNote, "التنزيل غير مفعّل من الخادم", StringComparison.Ordinal))))
        {
            return item;
        }

        EnsureAuthenticated(profile, unprotectedSecret);
        var baseUri = NormalizeBaseUri(profile.BaseUrl);

        // 1. Official single-item lookup: /emby/Users/{userId}/Items/{itemId}
        var singleEndpoint = $"Users/{Uri.EscapeDataString(profile.UserId)}/Items/{Uri.EscapeDataString(item.Id)}" +
                             $"?Fields={Uri.EscapeDataString(StandardItemFields)}";

        try
        {
            using var resp = await SendEmbyGetWithRouteFallbackAsync(baseUri, singleEndpoint, profile, unprotectedSecret, cancellationToken);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new UnauthorizedAccessException("انتهت جلسة الدخول أو ليست لديك صلاحية للوصول إلى هذا العنصر في Emby.");
            }

            if (resp.IsSuccessStatusCode)
            {
                var dto = await resp.Content.ReadFromJsonAsync<EmbyItemDto>(JsonOptions, cancellationToken);
                if (dto is not null && string.Equals(dto.Id, item.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return MapItem(dto, profile.Id, item.RelativeFolderPath, isRootLibrary: false);
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch
        {
            // Fall through to ?Ids= batch endpoint
        }

        // 2. Alternate Emby query: /emby/Users/{userId}/Items?Ids={itemId}&Fields=...
        var queryEndpoint = $"Users/{Uri.EscapeDataString(profile.UserId)}/Items" +
                            $"?Ids={Uri.EscapeDataString(item.Id)}" +
                            $"&Fields={Uri.EscapeDataString(StandardItemFields)}";

        try
        {
            using var queryResp = await SendEmbyGetWithRouteFallbackAsync(baseUri, queryEndpoint, profile, unprotectedSecret, cancellationToken);
            if (queryResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new UnauthorizedAccessException("انتهت جلسة الدخول أو ليست لديك صلاحية للوصول إلى هذا العنصر في Emby.");
            }

            if (queryResp.IsSuccessStatusCode)
            {
                var list = await queryResp.Content.ReadFromJsonAsync<EmbyItemsResult>(JsonOptions, cancellationToken);
                var dto = list?.Items?.FirstOrDefault(d => string.Equals(d.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                if (dto is not null && !string.IsNullOrWhiteSpace(dto.Id))
                {
                    return MapItem(dto, profile.Id, item.RelativeFolderPath, isRootLibrary: false);
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch
        {
            // Keep original item if metadata endpoint isn't available on mock/legacy servers
        }

        return item;
    }

    public async Task<DownloadRequestSpec> ResolveDownloadRequestAsync(
        EstirahaProfile profile,
        string? unprotectedSecret,
        MediaItem item,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated(profile, unprotectedSecret);

        // Always hydrate WebView-selected items lacking MediaSourceId/SizeBytes before requesting download
        var effectiveItem = await RefreshItemMetadataAsync(profile, unprotectedSecret, item, cancellationToken) ?? item;

        if (effectiveItem.IsContainer)
            throw new InvalidOperationException("لا يمكن تنزيل المجلد كملف واحد مباشرة؛ اختر الحلقات أو الملفات داخله.");

        if (!effectiveItem.CanDownload)
        {
            throw new UnauthorizedAccessException(
                "خادم Emby لا يمنح صلاحية التنزيل (CanDownload=false) لحسابك على هذا العنصر.");
        }

        var baseUri = NormalizeBaseUri(profile.BaseUrl);
        var cleanToken = unprotectedSecret!.Trim();
        var escapedId = Uri.EscapeDataString(effectiveItem.Id.Trim());
        var escapedToken = Uri.EscapeDataString(cleanToken);
        var hasMediaSourceId = !string.IsNullOrWhiteSpace(effectiveItem.MediaSourceId);
        var escapedMsId = hasMediaSourceId ? Uri.EscapeDataString(effectiveItem.MediaSourceId.Trim()) : string.Empty;

        // Build ordered, authorized Emby download URLs:
        // 1) Official Emby Web download URL: /emby/Items/{id}/Download?api_key={token}
        // 2) With explicit mediaSourceId (required on multi-version / Emby 4.8+ builds)
        // 3) Root-level /Items/{id}/Download?api_key={token} (for servers without /emby prefix)
        // 4) Authorized original file endpoint: /emby/Items/{id}/File?api_key={token}
        // 5) Authorized static original stream for video items (only if CanDownload == true)
        var candidates = new List<string>();
        void AddUnique(string candidateUrl)
        {
            if (!candidates.Contains(candidateUrl, StringComparer.OrdinalIgnoreCase))
                candidates.Add(candidateUrl);
        }

        if (hasMediaSourceId)
        {
            AddUnique(new Uri(baseUri, $"emby/Items/{escapedId}/Download?mediaSourceId={escapedMsId}&api_key={escapedToken}").ToString());
        }
        AddUnique(new Uri(baseUri, $"emby/Items/{escapedId}/Download?api_key={escapedToken}").ToString());
        if (hasMediaSourceId)
        {
            AddUnique(new Uri(baseUri, $"Items/{escapedId}/Download?mediaSourceId={escapedMsId}&api_key={escapedToken}").ToString());
        }
        AddUnique(new Uri(baseUri, $"Items/{escapedId}/Download?api_key={escapedToken}").ToString());
        AddUnique(new Uri(baseUri, $"emby/Items/{escapedId}/File?api_key={escapedToken}").ToString());
        AddUnique(new Uri(baseUri, $"Items/{escapedId}/File?api_key={escapedToken}").ToString());

        if (effectiveItem.ItemType is MediaItemType.Movie or MediaItemType.Episode or MediaItemType.VideoFile)
        {
            var streamQuery = hasMediaSourceId
                ? $"static=true&MediaSourceId={escapedMsId}&api_key={escapedToken}"
                : $"static=true&api_key={escapedToken}";
            AddUnique(new Uri(baseUri, $"emby/Videos/{escapedId}/stream?{streamQuery}").ToString());
        }

        var suggestedName = !string.IsNullOrWhiteSpace(effectiveItem.FileName)
            ? effectiveItem.FileName
            : BuildFallbackFileName(effectiveItem);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Emby-Token"] = cleanToken,
            ["X-Emby-Authorization"] = BuildEmbyAuthorizationHeader(profile.DeviceId, profile.UserId, cleanToken)
        };

        return new DownloadRequestSpec
        {
            Url = candidates[0],
            FallbackUrls = candidates.Skip(1).ToList(),
            SuggestedFileName = PathSanitizer.SanitizeFileName(suggestedName),
            RelativeSubfolder = effectiveItem.RelativeFolderPath,
            ExpectedSizeBytes = effectiveItem.SizeBytes,
            Headers = headers
        };
    }

    private async Task<HttpResponseMessage> SendEmbyGetWithRouteFallbackAsync(
        Uri baseUri,
        string relativeEndpoint,
        EstirahaProfile profile,
        string? token,
        CancellationToken ct)
    {
        var primaryUri = new Uri(baseUri, "emby/" + relativeEndpoint.TrimStart('/'));
        var primaryReq = new HttpRequestMessage(HttpMethod.Get, primaryUri);
        ApplyHeaders(primaryReq, profile, token);

        var resp = await _httpClient.SendAsync(primaryReq, ct);
        primaryReq.Dispose();

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            resp.Dispose();
            var fallbackUri = new Uri(baseUri, relativeEndpoint.TrimStart('/'));
            using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, fallbackUri);
            ApplyHeaders(fallbackReq, profile, token);
            return await _httpClient.SendAsync(fallbackReq, ct);
        }

        return resp;
    }

    private async Task<HttpResponseMessage> SendEmbyPostWithRouteFallbackAsync(
        Uri baseUri,
        string relativeEndpoint,
        string jsonPayload,
        EstirahaProfile profile,
        string? token,
        CancellationToken ct)
    {
        var primaryUri = new Uri(baseUri, "emby/" + relativeEndpoint.TrimStart('/'));
        using var primaryReq = new HttpRequestMessage(HttpMethod.Post, primaryUri)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        ApplyHeaders(primaryReq, profile, token);

        var resp = await _httpClient.SendAsync(primaryReq, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            resp.Dispose();
            var fallbackUri = new Uri(baseUri, relativeEndpoint.TrimStart('/'));
            using var fallbackReq = new HttpRequestMessage(HttpMethod.Post, fallbackUri)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            ApplyHeaders(fallbackReq, profile, token);
            return await _httpClient.SendAsync(fallbackReq, ct);
        }

        return resp;
    }

    private static MediaItem MapItem(EmbyItemDto dto, string profileId, string relativeFolder, bool isRootLibrary)
    {
        var itemType = MapItemType(dto.Type, dto.IsFolder, isRootLibrary);
        var primarySource = dto.MediaSources?.FirstOrDefault();

        var fileName = ExtractFileName(primarySource?.Path ?? dto.Path);
        var container = primarySource?.Container ?? dto.Container ?? string.Empty;
        if (string.IsNullOrWhiteSpace(fileName) && itemType is MediaItemType.Movie or MediaItemType.Episode or MediaItemType.VideoFile)
        {
            var ext = string.IsNullOrWhiteSpace(container) ? "mkv" : container.Split(',')[0].Trim();
            fileName = $"{dto.Name}.{ext}";
        }

        var videoStream = primarySource?.MediaStreams?.FirstOrDefault(s =>
            string.Equals(s.Type, "Video", StringComparison.OrdinalIgnoreCase));
        var resolution = videoStream is { Width: > 0, Height: > 0 }
            ? $"{videoStream.Width}x{videoStream.Height}"
            : string.Empty;

        var isContainer = itemType is MediaItemType.Library or MediaItemType.Folder or MediaItemType.Series or MediaItemType.Season;
        var canDownload = !isRootLibrary && !isContainer && dto.CanDownload == true;

        var displayName = dto.Name ?? "بدون اسم";
        if (itemType == MediaItemType.Episode && dto.IndexNumber.HasValue)
        {
            var sPrefix = dto.ParentIndexNumber.HasValue ? $"S{dto.ParentIndexNumber.Value:00}" : string.Empty;
            displayName = $"{sPrefix}E{dto.IndexNumber.Value:00} - {displayName}";
        }

        return new MediaItem
        {
            Id = dto.Id ?? string.Empty,
            ProfileId = profileId,
            Name = displayName,
            FileName = fileName,
            ItemType = itemType,
            ParentId = dto.ParentId,
            RelativeFolderPath = relativeFolder,
            SizeBytes = primarySource?.Size ?? dto.Size,
            ProductionYear = dto.ProductionYear,
            SeasonNumber = dto.ParentIndexNumber ?? (itemType == MediaItemType.Season ? dto.IndexNumber : null),
            EpisodeNumber = itemType == MediaItemType.Episode ? dto.IndexNumber : null,
            ChildCount = dto.RecursiveItemCount ?? dto.ChildCount,
            SeriesName = dto.SeriesName ?? string.Empty,
            Container = container,
            MediaSourceId = primarySource?.Id ?? string.Empty,
            Resolution = resolution,
            Duration = dto.RunTimeTicks.HasValue && dto.RunTimeTicks.Value > 0
                ? TimeSpan.FromTicks(dto.RunTimeTicks.Value)
                : null,
            CanDownload = canDownload,
            PermissionNote = isContainer
                ? string.Empty
                : canDownload
                    ? "مسموح بالتنزيل"
                    : "التنزيل غير مفعّل من الخادم"
        };
    }

    private static MediaItemType MapItemType(string? embyType, bool? isFolder, bool isRootLibrary)
    {
        if (isRootLibrary) return MediaItemType.Library;

        return embyType?.ToLowerInvariant() switch
        {
            "collectionfolder" or "userview" => MediaItemType.Library,
            "folder" or "boxset" or "playlist" => MediaItemType.Folder,
            "movie" => MediaItemType.Movie,
            "series" => MediaItemType.Series,
            "season" => MediaItemType.Season,
            "episode" => MediaItemType.Episode,
            "video" or "musicvideo" => MediaItemType.VideoFile,
            "subtitle" => MediaItemType.Subtitle,
            _ => isFolder == true ? MediaItemType.Folder : MediaItemType.OtherFile
        };
    }

    private static string BuildNextRelativeFolder(MediaItem parent)
    {
        if (parent.ItemType == MediaItemType.Library)
            return string.Empty;

        var safeName = PathSanitizer.SanitizeFileName(parent.Name, "Folder");
        return string.IsNullOrWhiteSpace(parent.RelativeFolderPath)
            ? safeName
            : Path.Combine(parent.RelativeFolderPath, safeName);
    }

    private static string BuildSearchSubfolder(EmbyItemDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.SeriesName))
        {
            var series = PathSanitizer.SanitizeFileName(dto.SeriesName, "Series");
            if (dto.ParentIndexNumber.HasValue)
            {
                return Path.Combine(series, $"Season {dto.ParentIndexNumber.Value:00}");
            }
            return series;
        }
        return string.Empty;
    }

    private static string BuildFallbackFileName(MediaItem item)
    {
        var ext = string.IsNullOrWhiteSpace(item.Container) ? "mkv" : item.Container.Split(',')[0].Trim().TrimStart('.');
        return $"{item.Name}.{ext}";
    }

    private static string ExtractFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var normalized = path.Replace('\\', '/');
        var idx = normalized.LastIndexOf('/');
        return idx >= 0 ? normalized[(idx + 1)..] : normalized;
    }

    private static void EnsureAuthenticated(EstirahaProfile profile, string? unprotectedSecret)
    {
        if (string.IsNullOrWhiteSpace(unprotectedSecret) || string.IsNullOrWhiteSpace(profile.UserId))
        {
            throw new UnauthorizedAccessException("يرجى تسجيل الدخول إلى خادم Emby أولاً داخل المتصفح المدمج أو من إعدادات الاستراحة.");
        }
    }

    private static void ApplyHeaders(HttpRequestMessage request, EstirahaProfile profile, string? token)
    {
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            BuildEmbyAuthorizationHeader(profile.DeviceId, profile.UserId, token));

        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation("X-Emby-Token", token.Trim());
        }
    }

    /// <summary>
    /// Normalizes the Emby server root URL, cleanly stripping /web/... or /emby/... suffixes,
    /// query parameters, and hash fragments so API and download URLs are always well-formed.
    /// </summary>
    public static Uri NormalizeBaseUri(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new ArgumentException("عنوان الخادم مطلوب.");

        var trimmed = rawUrl.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        var parsed = new Uri(trimmed, UriKind.Absolute);
        var path = parsed.AbsolutePath;

        var webIdx = path.IndexOf("/web", StringComparison.OrdinalIgnoreCase);
        if (webIdx >= 0)
            path = path[..webIdx];

        var embyIdx = path.IndexOf("/emby", StringComparison.OrdinalIgnoreCase);
        if (embyIdx >= 0)
            path = path[..embyIdx];

        if (!path.EndsWith('/'))
            path += "/";

        var builder = new UriBuilder(parsed.Scheme, parsed.Host, parsed.Port, path);
        return builder.Uri;
    }

    private static string EscapeHeaderValue(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
        {
            if (ch >= 0x20 && ch <= 0x7E && ch != '\\' && ch != '"')
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static async Task<string> ReadSafeErrorSnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var raw = (await response.Content.ReadAsStringAsync(ct)).Trim();
            raw = raw.Replace('\r', ' ').Replace('\n', ' ');
            return raw.Length > 200 ? raw[..200] + "..." : raw;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task EnsureSuccessOrThrowArabicAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var snippet = await ReadSafeErrorSnippetAsync(response, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var detail = string.IsNullOrWhiteSpace(snippet) ? string.Empty : $" ({snippet})";
            throw new UnauthorizedAccessException(
                $"انتهت جلسة الدخول أو ليست لديك صلاحية للوصول إلى هذا القسم في Emby (HTTP {(int)response.StatusCode}){detail}.");
        }

        throw new HttpRequestException(
            $"خطأ من خادم Emby (HTTP {(int)response.StatusCode} {response.ReasonPhrase})" +
            (string.IsNullOrWhiteSpace(snippet) ? string.Empty : $": {snippet}"));
    }

    // Internal DTOs matching official Emby REST responses
    private sealed class EmbyPublicSystemInfo
    {
        public string? ServerName { get; set; }
        public string? Version { get; set; }
        public string? Id { get; set; }
    }

    private sealed class EmbyAuthResponse
    {
        public EmbyUserDto? User { get; set; }
        public string? AccessToken { get; set; }
    }

    private sealed class EmbyUserDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public EmbyUserPolicyDto? Policy { get; set; }
    }

    private sealed class EmbyUserPolicyDto
    {
        public bool? EnableContentDownloading { get; set; }
    }

    private sealed class EmbyItemsResult
    {
        public List<EmbyItemDto>? Items { get; set; }
        public int TotalRecordCount { get; set; }
    }

    private sealed class EmbyItemDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Type { get; set; }
        public bool? IsFolder { get; set; }
        public string? ParentId { get; set; }
        public string? Path { get; set; }
        public string? Container { get; set; }
        public long? Size { get; set; }
        public int? ProductionYear { get; set; }
        public int? IndexNumber { get; set; }
        public int? ParentIndexNumber { get; set; }
        public int? ChildCount { get; set; }
        public int? RecursiveItemCount { get; set; }
        public string? SeriesName { get; set; }
        public long? RunTimeTicks { get; set; }
        public bool? CanDownload { get; set; }
        public List<EmbyMediaSourceDto>? MediaSources { get; set; }
    }

    private sealed class EmbyMediaSourceDto
    {
        public string? Id { get; set; }
        public string? Path { get; set; }
        public string? Container { get; set; }
        public long? Size { get; set; }
        public List<EmbyMediaStreamDto>? MediaStreams { get; set; }
    }

    private sealed class EmbyMediaStreamDto
    {
        public string? Type { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
    }
}
