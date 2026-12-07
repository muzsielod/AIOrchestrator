using System.Text.Json;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.GitHub;

namespace AIOrchestrator.Application.Accounts;

public sealed record GitHubAppConnectionResult(ProviderAccount Account, long GitHubUserId);

/// <summary>
/// Connects a GitHub App user authorization, stores its token bundle in the OS vault,
/// and persists only non-secret account metadata. This does not select repositories
/// or authorize any repository operation.
/// </summary>
public sealed class GitHubAppConnectionService
{
    public const string ProviderId = "github-app";
    private const string DisplayNamePrefix = "GitHub · ";
    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly GitHubAppDeviceFlowClient _deviceFlow;
    private readonly TimeProvider _timeProvider;

    public GitHubAppConnectionService(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        GitHubAppDeviceFlowClient deviceFlow,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _deviceFlow = deviceFlow ?? throw new ArgumentNullException(nameof(deviceFlow));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<GitHubAppConnectionResult> ConnectAsync(
        string clientId,
        IProgress<GitHubDeviceAuthorizationPrompt>? prompt,
        CancellationToken cancellationToken)
    {
        var authenticated = await _deviceFlow.AuthenticateAsync(clientId, prompt, cancellationToken)
            .ConfigureAwait(false);
        var tokenJson = JsonSerializer.Serialize(authenticated.Credential);
        var secretReference = await _secrets.StoreAsync(tokenJson, cancellationToken).ConfigureAwait(false);
        var saved = false;
        try
        {
            var existing = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var account = new ProviderAccount(
                existing?.AccountId ?? Guid.NewGuid(),
                ProviderId,
                DisplayNamePrefix + authenticated.Login,
                ProviderAuthKind.OAuthDeviceCode,
                ProviderConnectionState.Connected,
                EntitlementState.Unknown,
                BillingState.Unknown,
                secretReference,
                existing?.CreatedAt ?? now,
                now,
                now);

            await _accounts.SaveAsync(account, cancellationToken).ConfigureAwait(false);
            saved = true;

            if (existing is not null &&
                !string.Equals(existing.SecretReferenceId, secretReference, StringComparison.Ordinal))
            {
                try { await _secrets.DeleteAsync(existing.SecretReferenceId, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* The replacement account remains valid; old vault data is orphaned. */ }
            }

            return new GitHubAppConnectionResult(account, authenticated.Id);
        }
        catch
        {
            if (!saved)
            {
                try { await _secrets.DeleteAsync(secretReference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Preserve the primary error. */ }
            }
            throw;
        }
    }

    public async Task<ProviderAccount?> GetConnectedAccountAsync(CancellationToken cancellationToken)
    {
        var accounts = await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false);
        return accounts.FirstOrDefault(account =>
            string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal) &&
            account.AuthenticationKind == ProviderAuthKind.OAuthDeviceCode);
    }

    /// <summary>
    /// Returns the public GitHub App client ID from the saved token bundle so the UI can
    /// repopulate its configuration field after an application restart or upgrade.
    /// Access and refresh tokens are never returned by this method.
    /// </summary>
    public async Task<string?> GetSavedClientIdAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null)
            return null;

        var serialized = await _secrets.RetrieveAsync(account.SecretReferenceId, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(serialized))
            return null;

        GitHubAppUserCredential? credential;
        try
        {
            credential = JsonSerializer.Deserialize<GitHubAppUserCredential>(serialized);
        }
        catch (JsonException)
        {
            return null;
        }

        var clientId = credential?.ClientId;
        return !string.IsNullOrWhiteSpace(clientId) &&
               clientId.Length <= 256 &&
               clientId.All(ch => !char.IsControl(ch) && !char.IsWhiteSpace(ch))
            ? clientId
            : null;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null) return;
        if (!await _accounts.DeleteAsync(account.AccountId, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The GitHub account metadata could not be removed.");
        await _secrets.DeleteAsync(account.SecretReferenceId, cancellationToken).ConfigureAwait(false);
    }
}
