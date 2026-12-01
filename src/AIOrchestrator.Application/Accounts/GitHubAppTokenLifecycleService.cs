using System.Text.Json;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.GitHub;

namespace AIOrchestrator.Application.Accounts;

public enum GitHubAppCredentialStatus
{
    Valid,
    NotConnected,
    ReauthorizationRequired,
    TemporarilyUnavailable,
    AccessRestricted
}

public sealed record GitHubAppCredentialCheckResult(
    GitHubAppCredentialStatus Status,
    string? Login,
    DateTimeOffset? AccessTokenExpiresAt,
    DateTimeOffset? RefreshTokenExpiresAt,
    DateTimeOffset CheckedAt,
    string DiagnosticCode);

/// <summary>
/// Refreshes rotating GitHub App user credentials and verifies them with GET /user.
/// No repository endpoint is called by this service.
/// </summary>
public sealed class GitHubAppTokenLifecycleService : IDisposable
{
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(2);
    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly GitHubAppDeviceFlowClient _client;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public GitHubAppTokenLifecycleService(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        GitHubAppDeviceFlowClient client,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Checks the connected user's identity. Tokens are refreshed early when the
    /// access token is near expiry. A 401 triggers one refresh attempt and one retry.
    /// </summary>
    public async Task<GitHubAppCredentialCheckResult> ValidateAndRefreshAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var account = (await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(item =>
                    string.Equals(item.ProviderId, GitHubAppConnectionService.ProviderId, StringComparison.Ordinal) &&
                    item.AuthenticationKind == ProviderAuthKind.OAuthDeviceCode);

            if (account is null)
                return Result(GitHubAppCredentialStatus.NotConnected, null, null, null, now, "github_not_connected");

            if (account.ConnectionState is ProviderConnectionState.Invalid or ProviderConnectionState.Expired)
                return Result(GitHubAppCredentialStatus.ReauthorizationRequired, account.DisplayName, null, null,
                    now, "github_reauthorization_required");

            var serialized = await _secrets.RetrieveAsync(account.SecretReferenceId, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(serialized))
                return await RequireReauthorizationAsync(account, now, "github_credential_missing", cancellationToken)
                    .ConfigureAwait(false);

            GitHubAppUserCredential? credential;
            try
            {
                credential = JsonSerializer.Deserialize<GitHubAppUserCredential>(serialized);
            }
            catch (JsonException)
            {
                credential = null;
            }

            if (!IsCredentialComplete(credential))
                return await RequireReauthorizationAsync(account, now, "github_credential_invalid", cancellationToken)
                    .ConfigureAwait(false);

            var current = credential!;
            if (current.RefreshTokenExpiresAt <= now)
                return await RequireReauthorizationAsync(account, now, "github_refresh_token_expired",
                    cancellationToken, expired: true, login: current.Login,
                    accessExpiry: current.AccessTokenExpiresAt,
                    refreshExpiry: current.RefreshTokenExpiresAt).ConfigureAwait(false);

            var refreshed = false;
            if (current.AccessTokenExpiresAt <= now.Add(RefreshSkew))
            {
                var refreshResult = await TryRefreshAsync(account, current, now, cancellationToken).ConfigureAwait(false);
                if (refreshResult.Status != RefreshAttemptStatus.Succeeded)
                    return refreshResult.Result!;
                current = refreshResult.Credential!;
                refreshed = true;
            }

            var validation = await ValidateIdentitySafelyAsync(current.AccessToken, cancellationToken)
                .ConfigureAwait(false);

            if (validation.Status == GitHubIdentityValidationStatus.Unauthorized && !refreshed)
            {
                var refreshResult = await TryRefreshAsync(account, current, now, cancellationToken).ConfigureAwait(false);
                if (refreshResult.Status != RefreshAttemptStatus.Succeeded)
                    return refreshResult.Result!;
                current = refreshResult.Credential!;
                refreshed = true;
                validation = await ValidateIdentitySafelyAsync(current.AccessToken, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (validation.Status == GitHubIdentityValidationStatus.Unauthorized)
                return await RequireReauthorizationAsync(account, _timeProvider.GetUtcNow(),
                    "github_access_token_rejected", cancellationToken, login: current.Login,
                    accessExpiry: current.AccessTokenExpiresAt,
                    refreshExpiry: current.RefreshTokenExpiresAt).ConfigureAwait(false);

            if (validation.Status == GitHubIdentityValidationStatus.Forbidden)
                return await MarkTemporarilyUnavailableAsync(account, current, "github_identity_access_restricted",
                    GitHubAppCredentialStatus.AccessRestricted, cancellationToken).ConfigureAwait(false);

            if (validation.Status == GitHubIdentityValidationStatus.TemporarilyUnavailable)
                return await MarkTemporarilyUnavailableAsync(account, current, "github_identity_service_unavailable",
                    GitHubAppCredentialStatus.TemporarilyUnavailable, cancellationToken).ConfigureAwait(false);

            if (validation.UserId != current.GitHubUserId)
                return await RequireReauthorizationAsync(account, _timeProvider.GetUtcNow(),
                    "github_identity_mismatch", cancellationToken, login: current.Login,
                    accessExpiry: current.AccessTokenExpiresAt,
                    refreshExpiry: current.RefreshTokenExpiresAt).ConfigureAwait(false);

            var validatedAt = _timeProvider.GetUtcNow();
            var updated = account with
            {
                DisplayName = "GitHub · " + (validation.Login ?? current.Login),
                ConnectionState = ProviderConnectionState.Connected,
                UpdatedAt = validatedAt,
                LastValidatedAt = validatedAt
            };
            await _accounts.SaveAsync(updated, cancellationToken).ConfigureAwait(false);

            return Result(GitHubAppCredentialStatus.Valid, validation.Login ?? current.Login,
                current.AccessTokenExpiresAt, current.RefreshTokenExpiresAt, validatedAt,
                refreshed ? "github_credentials_refreshed_and_validated" : "github_credentials_validated");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(RefreshAttemptStatus Status, GitHubAppUserCredential? Credential,
        GitHubAppCredentialCheckResult? Result)> TryRefreshAsync(
        ProviderAccount account,
        GitHubAppUserCredential current,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (current.RefreshTokenExpiresAt <= now)
        {
            var expired = await RequireReauthorizationAsync(account, now, "github_refresh_token_expired",
                cancellationToken, expired: true, login: current.Login,
                accessExpiry: current.AccessTokenExpiresAt,
                refreshExpiry: current.RefreshTokenExpiresAt).ConfigureAwait(false);
            return (RefreshAttemptStatus.RequiresReauthorization, null, expired);
        }

        GitHubAppUserCredential rotated;
        try
        {
            rotated = await _client.RefreshUserCredentialAsync(current, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubRefreshTokenInvalidException)
        {
            var invalid = await RequireReauthorizationAsync(account, _timeProvider.GetUtcNow(),
                "github_refresh_token_rejected", cancellationToken, login: current.Login,
                accessExpiry: current.AccessTokenExpiresAt,
                refreshExpiry: current.RefreshTokenExpiresAt).ConfigureAwait(false);
            return (RefreshAttemptStatus.RequiresReauthorization, null, invalid);
        }
        catch (HttpRequestException)
        {
            var unavailable = await MarkTemporarilyUnavailableAsync(account, current,
                "github_refresh_service_unavailable", GitHubAppCredentialStatus.TemporarilyUnavailable,
                cancellationToken).ConfigureAwait(false);
            return (RefreshAttemptStatus.TemporarilyUnavailable, null, unavailable);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var unavailable = await MarkTemporarilyUnavailableAsync(account, current,
                "github_refresh_timed_out", GitHubAppCredentialStatus.TemporarilyUnavailable,
                cancellationToken).ConfigureAwait(false);
            return (RefreshAttemptStatus.TemporarilyUnavailable, null, unavailable);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            var unavailable = await MarkTemporarilyUnavailableAsync(account, current,
                "github_refresh_response_unusable", GitHubAppCredentialStatus.TemporarilyUnavailable,
                cancellationToken).ConfigureAwait(false);
            return (RefreshAttemptStatus.TemporarilyUnavailable, null, unavailable);
        }

        try
        {
            // GitHub invalidates the previous pair as soon as rotation succeeds. Do not
            // cancel this vault write even if the UI was cancelled after the response:
            // preserving the newly issued single-use refresh token is mandatory.
            await _secrets.ReplaceAsync(account.SecretReferenceId, JsonSerializer.Serialize(rotated),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var unavailable = await RequireReauthorizationAsync(account, _timeProvider.GetUtcNow(),
                "github_rotated_credentials_could_not_be_saved", cancellationToken, login: current.Login,
                accessExpiry: current.AccessTokenExpiresAt,
                refreshExpiry: current.RefreshTokenExpiresAt).ConfigureAwait(false);
            return (RefreshAttemptStatus.RequiresReauthorization, null, unavailable);
        }

        return (RefreshAttemptStatus.Succeeded, rotated, null);
    }

    private async Task<GitHubIdentityValidationResult> ValidateIdentitySafelyAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ValidateIdentityAsync(accessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return new GitHubIdentityValidationResult(GitHubIdentityValidationStatus.TemporarilyUnavailable);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new GitHubIdentityValidationResult(GitHubIdentityValidationStatus.TemporarilyUnavailable);
        }
        catch (InvalidDataException)
        {
            return new GitHubIdentityValidationResult(GitHubIdentityValidationStatus.TemporarilyUnavailable);
        }
    }

    private async Task<GitHubAppCredentialCheckResult> MarkTemporarilyUnavailableAsync(
        ProviderAccount account,
        GitHubAppUserCredential credential,
        string diagnosticCode,
        GitHubAppCredentialStatus status,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        await _accounts.SaveAsync(account with
        {
            ConnectionState = ProviderConnectionState.TemporarilyUnavailable,
            UpdatedAt = now
        }, cancellationToken).ConfigureAwait(false);
        return Result(status, credential.Login, credential.AccessTokenExpiresAt,
            credential.RefreshTokenExpiresAt, now, diagnosticCode);
    }

    private async Task<GitHubAppCredentialCheckResult> RequireReauthorizationAsync(
        ProviderAccount account,
        DateTimeOffset now,
        string diagnosticCode,
        CancellationToken cancellationToken,
        bool expired = false,
        string? login = null,
        DateTimeOffset? accessExpiry = null,
        DateTimeOffset? refreshExpiry = null)
    {
        await _accounts.SaveAsync(account with
        {
            ConnectionState = expired ? ProviderConnectionState.Expired : ProviderConnectionState.Invalid,
            UpdatedAt = now
        }, cancellationToken).ConfigureAwait(false);
        return Result(GitHubAppCredentialStatus.ReauthorizationRequired, login ?? account.DisplayName,
            accessExpiry, refreshExpiry, now, diagnosticCode);
    }

    private static bool IsCredentialComplete(GitHubAppUserCredential? credential) =>
        credential is not null &&
        !string.IsNullOrWhiteSpace(credential.ClientId) && credential.ClientId.Length <= 256 &&
        credential.ClientId.All(ch => !char.IsControl(ch) && !char.IsWhiteSpace(ch)) &&
        credential.GitHubUserId > 0 &&
        !string.IsNullOrWhiteSpace(credential.Login) && credential.Login.Length <= 39 &&
        credential.Login.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') &&
        IsSafeToken(credential.AccessToken) &&
        IsSafeToken(credential.RefreshToken) &&
        credential.AccessTokenExpiresAt > DateTimeOffset.MinValue &&
        credential.RefreshTokenExpiresAt > DateTimeOffset.MinValue;

    private static bool IsSafeToken(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 4096 &&
        value.All(ch => ch is >= '!' and <= '~');

    private static GitHubAppCredentialCheckResult Result(
        GitHubAppCredentialStatus status,
        string? login,
        DateTimeOffset? accessExpiry,
        DateTimeOffset? refreshExpiry,
        DateTimeOffset checkedAt,
        string diagnosticCode) =>
        new(status, login, accessExpiry, refreshExpiry, checkedAt, diagnosticCode);

    public void Dispose() => _gate.Dispose();

    private enum RefreshAttemptStatus
    {
        Succeeded,
        RequiresReauthorization,
        TemporarilyUnavailable
    }
}
