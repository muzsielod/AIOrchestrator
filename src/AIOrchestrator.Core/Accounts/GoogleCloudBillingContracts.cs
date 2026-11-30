namespace AIOrchestrator.Core.Accounts;

/// <summary>
/// OAuth refresh credentials for read-only Google Cloud project diagnostics.
/// This object must only be serialized into the OS-backed secret store and must never
/// be written to provider-account metadata, logs, audit events, or user-visible output.
/// </summary>
public sealed class GoogleCloudOAuthCredentials
{
    public GoogleCloudOAuthCredentials(string clientId, string refreshToken)
    {
        ClientId = string.IsNullOrWhiteSpace(clientId)
            ? throw new ArgumentException("A Google OAuth client ID is required.", nameof(clientId))
            : clientId;
        RefreshToken = string.IsNullOrWhiteSpace(refreshToken)
            ? throw new ArgumentException("A Google OAuth refresh token is required.", nameof(refreshToken))
            : refreshToken;
    }

    public string ClientId { get; }
    public string RefreshToken { get; }

    public override string ToString() => "GoogleCloudOAuthCredentials ([REDACTED])";
}

public sealed record GoogleCloudProjectBillingStatus(
    string ProjectId,
    bool BillingEnabled,
    DateTimeOffset CheckedAt);

/// <summary>
/// Performs Google's installed-desktop OAuth authorization-code flow using PKCE,
/// and refreshes access tokens without exposing or persisting them in application metadata.
/// Implementations must not log authorization codes, tokens, or callback URLs.
/// </summary>
public interface IGoogleCloudOAuthClient
{
    Task<GoogleCloudOAuthCredentials> AuthorizeAsync(
        string clientId,
        CancellationToken cancellationToken);

    Task<string> GetAccessTokenAsync(
        GoogleCloudOAuthCredentials credentials,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reads a project's Cloud Billing enabled flag. Implementations must be GET-only,
/// use the OAuth bearer token in an Authorization header, and never modify billing.
/// </summary>
public interface IGoogleCloudProjectBillingReader
{
    Task<GoogleCloudProjectBillingStatus> GetBillingStatusAsync(
        string projectId,
        string accessToken,
        CancellationToken cancellationToken);
}
