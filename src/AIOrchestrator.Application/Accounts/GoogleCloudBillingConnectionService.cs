using System.Text.Json;
using System.Text.RegularExpressions;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;

namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Maintains a separate read-only Google Cloud authorization for inspecting a
/// user-specified project's billing flag. This diagnostic never changes Gemini
/// entitlement, billing state, model cost, or inference authorization.
/// </summary>
public sealed class GoogleCloudBillingConnectionService
{
    public const string ProviderId = "google-cloud-billing-readonly";
    private const string DisplayName = "Google Cloud Billing (read-only)";
    private static readonly Regex ClientIdPattern = new(
        @"^[0-9]+-[A-Za-z0-9_-]+\.apps\.googleusercontent\.com$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ProjectIdPattern = new(
        @"^[a-z][a-z0-9-]{4,28}[a-z0-9]$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly JsonSerializerOptions SecretJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly IGoogleCloudOAuthClient _oauth;
    private readonly IGoogleCloudProjectBillingReader _billingReader;
    private readonly TimeProvider _timeProvider;

    public GoogleCloudBillingConnectionService(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        IGoogleCloudOAuthClient oauth,
        IGoogleCloudProjectBillingReader billingReader,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _oauth = oauth ?? throw new ArgumentNullException(nameof(oauth));
        _billingReader = billingReader ?? throw new ArgumentNullException(nameof(billingReader));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ProviderAccount> ConnectAsync(
        string clientId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var normalizedClientId = clientId.Trim();
        if (normalizedClientId.Length > 256 || !ClientIdPattern.IsMatch(normalizedClientId))
            throw new ArgumentException("Enter a Google OAuth client ID for a Desktop app.", nameof(clientId));

        var credentials = await _oauth.AuthorizeAsync(normalizedClientId, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(credentials.ClientId, normalizedClientId, StringComparison.Ordinal))
            throw new InvalidOperationException("The Google OAuth client returned mismatched credentials.");

        var serializedCredentials = JsonSerializer.Serialize(credentials, SecretJsonOptions);
        var secretReference = await _secrets.StoreAsync(serializedCredentials, cancellationToken)
            .ConfigureAwait(false);
        var accountSaved = false;
        try
        {
            var existing = await FindAccountAsync(cancellationToken).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var account = new ProviderAccount(
                existing?.AccountId ?? Guid.NewGuid(),
                ProviderId,
                DisplayName,
                ProviderAuthKind.OAuthAuthorizationCode,
                ProviderConnectionState.Connected,
                EntitlementState.Unknown,
                BillingState.Unknown,
                secretReference,
                existing?.CreatedAt ?? now,
                now,
                now);

            await _accounts.SaveAsync(account, cancellationToken).ConfigureAwait(false);
            accountSaved = true;

            if (existing is not null &&
                !string.Equals(existing.SecretReferenceId, secretReference, StringComparison.Ordinal))
            {
                try
                {
                    await _secrets.DeleteAsync(existing.SecretReferenceId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The replacement credential is valid; the old vault entry is an orphan.
                }
            }

            return account;
        }
        catch
        {
            if (!accountSaved)
            {
                try { await _secrets.DeleteAsync(secretReference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Preserve the original failure; never expose the orphaned secret. */ }
            }
            throw;
        }
    }

    public async Task<ProviderAccount?> GetConnectedAccountAsync(CancellationToken cancellationToken)
    {
        var account = await FindAccountAsync(cancellationToken).ConfigureAwait(false);
        return account?.ConnectionState == ProviderConnectionState.Connected ? account : null;
    }

    private async Task<ProviderAccount?> FindAccountAsync(CancellationToken cancellationToken)
    {
        var accounts = await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false);
        return accounts.FirstOrDefault(account =>
            string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal) &&
            account.AuthenticationKind == ProviderAuthKind.OAuthAuthorizationCode);
    }

    public async Task<GoogleCloudProjectBillingStatus> InspectProjectBillingAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var normalizedProjectId = projectId.Trim();
        if (normalizedProjectId.Length > 30 || !ProjectIdPattern.IsMatch(normalizedProjectId))
            throw new ArgumentException("Enter a valid Google Cloud project ID (6–30 lowercase letters, digits, or hyphens).",
                nameof(projectId));

        var accessToken = await GetReadOnlyAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _billingReader.GetBillingStatusAsync(
            normalizedProjectId, accessToken, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<string> GetReadOnlyAccessTokenAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Connect a Google Cloud read-only account first.");
        var serializedCredentials = await _secrets.RetrieveAsync(account.SecretReferenceId, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(serializedCredentials))
            throw new InvalidOperationException("The Google Cloud refresh credential is unavailable from the OS vault.");

        GoogleCloudOAuthCredentials credentials;
        try
        {
            credentials = JsonSerializer.Deserialize<GoogleCloudOAuthCredentials>(
                serializedCredentials, SecretJsonOptions)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The saved Google Cloud credential record is invalid. Reconnect the account.");
        }

        if (!string.Equals(credentials.ClientId, credentials.ClientId.Trim(), StringComparison.Ordinal) ||
            !ClientIdPattern.IsMatch(credentials.ClientId))
            throw new InvalidOperationException("The saved Google Cloud credential record is invalid. Reconnect the account.");

        var accessToken = await _oauth.GetAccessTokenAsync(credentials, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new InvalidOperationException("Google did not provide a usable read-only access token.");

        return accessToken;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null) return;

        if (!await _accounts.DeleteAsync(account.AccountId, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The Google Cloud diagnostic account could not be removed.");

        await _secrets.DeleteAsync(account.SecretReferenceId, cancellationToken).ConfigureAwait(false);
    }
}
