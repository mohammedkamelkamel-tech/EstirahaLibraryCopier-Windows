namespace EstirahaLibraryCopier.Core.Models;

public enum EstirahaKind
{
    EmbyServer = 0,
    WebPortal = 1
}

public enum AuthMode
{
    None = 0,
    UsernamePassword = 1,
    ApiKeyOrToken = 2,
    BrowserSessionCookies = 3,
    HttpBasic = 4
}

/// <summary>
/// Independent profile configuration for each Estiraha source.
/// Credentials are never hardcoded; any saved secrets are encrypted via ISecretProtector.
/// </summary>
public sealed class EstirahaProfile
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public EstirahaKind Kind { get; set; } = EstirahaKind.EmbyServer;
    public AuthMode AuthMode { get; set; } = AuthMode.UsernamePassword;

    /// <summary>
    /// Optional username (not sensitive by itself; passwords/tokens are stored protected).
    /// </summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// Optional Emby User ID discovered after legitimate sign-in.
    /// </summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>
    /// Encrypted secret payload (Access Token, API Key, Basic Password, or Cookie Header).
    /// Stored encrypted via Windows DPAPI on Windows desktops.
    /// </summary>
    public string ProtectedSecret { get; set; } = string.Empty;

    /// <summary>
    /// Unique client device ID sent in X-Emby-Authorization.
    /// </summary>
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Optional subpath inside WebPortal (e.g. /movies/ or /).
    /// </summary>
    public string InitialPath { get; set; } = "/";

    public int TimeoutSeconds { get; set; } = 30;
    public bool RememberCredentials { get; set; } = true;

    public static EstirahaProfile CreateDefaultAlHamoor() => new()
    {
        Id = "alhamoor-emby",
        DisplayName = "استراحة الهامور (Emby)",
        BaseUrl = "http://30.30.30.30:8096",
        Kind = EstirahaKind.EmbyServer,
        AuthMode = AuthMode.UsernamePassword,
        InitialPath = "/",
        TimeoutSeconds = 30,
        RememberCredentials = true
    };

    public static EstirahaProfile CreateDefaultSecondEstiraha() => new()
    {
        Id = "estiraha-portal-2",
        DisplayName = "الاستراحة الثانية (بوابة ويب)",
        BaseUrl = "http://30.10.10.10/",
        Kind = EstirahaKind.WebPortal,
        AuthMode = AuthMode.BrowserSessionCookies,
        InitialPath = "/",
        TimeoutSeconds = 30,
        RememberCredentials = true
    };
}

public sealed class AppSettings
{
    public List<EstirahaProfile> Profiles { get; set; } =
    [
        EstirahaProfile.CreateDefaultAlHamoor(),
        EstirahaProfile.CreateDefaultSecondEstiraha()
    ];

    public string ActiveProfileId { get; set; } = "alhamoor-emby";
    public string DefaultDownloadDirectory { get; set; } = string.Empty;
    public int MaxConcurrentDownloads { get; set; } = 2;
    public bool CreateSubfoldersBySeries { get; set; } = true;
    public bool SkipExistingCompletedFiles { get; set; } = true;
}
