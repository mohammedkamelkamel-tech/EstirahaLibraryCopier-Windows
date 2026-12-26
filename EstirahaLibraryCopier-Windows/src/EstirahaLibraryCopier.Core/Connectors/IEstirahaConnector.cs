using EstirahaLibraryCopier.Core.Models;

namespace EstirahaLibraryCopier.Core.Connectors;

public sealed class ConnectionTestResult
{
    public bool Success { get; init; }
    public string MessageArabic { get; init; } = string.Empty;
    public string ServerName { get; init; } = string.Empty;
    public string ServerVersion { get; init; } = string.Empty;
    public bool RequiresSignIn { get; init; }
}

public sealed class AuthenticationResult
{
    public bool Success { get; init; }
    public string MessageArabic { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public string AccessTokenOrSecret { get; init; } = string.Empty;
    public bool EnableContentDownloading { get; init; } = true;
}

public interface IEstirahaConnector
{
    Task<ConnectionTestResult> TestConnectionAsync(EstirahaProfile profile, string? unprotectedSecret, CancellationToken cancellationToken = default);
    Task<AuthenticationResult> AuthenticateAsync(EstirahaProfile profile, string username, string passwordOrSecret, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaItem>> GetRootItemsAsync(EstirahaProfile profile, string? unprotectedSecret, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaItem>> GetAllCatalogItemsAsync(EstirahaProfile profile, string? unprotectedSecret, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaItem>> GetChildrenAsync(EstirahaProfile profile, string? unprotectedSecret, MediaItem parent, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaItem>> SearchAsync(EstirahaProfile profile, string? unprotectedSecret, string query, CancellationToken cancellationToken = default);
    Task<MediaItem?> RefreshItemMetadataAsync(EstirahaProfile profile, string? unprotectedSecret, MediaItem item, CancellationToken cancellationToken = default) =>
        Task.FromResult<MediaItem?>(item);
    Task<DownloadRequestSpec> ResolveDownloadRequestAsync(EstirahaProfile profile, string? unprotectedSecret, MediaItem item, CancellationToken cancellationToken = default);
}
