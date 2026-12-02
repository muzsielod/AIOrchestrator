using System.Text;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Application.Accounts;

public sealed record OpenRouterApiConnectionResult(
    ProviderAccount Account,
    OpenRouterCredentialInspection Inspection);

/// <summary>
/// Stores an OpenRouter API key in the OS vault and validates it using only the documented
/// key, model-list and per-model-endpoint metadata APIs. Connecting never sends inference.
/// </summary>
public sealed class OpenRouterApiConnectionService
{
    public const string ProviderId = OpenRouterProvider.ProviderIdValue;
    private const string DisplayName = "OpenRouter";
    private const int MaximumKeyCharacters = 2_048;

    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly OpenRouterProvider _provider;
    private readonly TimeProvider _timeProvider;

    public OpenRouterApiConnectionService(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        OpenRouterProvider provider,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<OpenRouterApiConnectionResult> ConnectAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var normalizedKey = apiKey.Trim();
        if (normalizedKey.Length > MaximumKeyCharacters ||
            normalizedKey.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(normalizedKey) > 2_560)
            throw new ArgumentException("The OpenRouter API key is invalid or exceeds the supported size.", nameof(apiKey));

        var existing = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        var secretReference = await _secrets.StoreAsync(normalizedKey, cancellationToken).ConfigureAwait(false);
        var accountSaved = false;
        try
        {
            var inspection = await _provider.InspectApiKeyAsync(normalizedKey, cancellationToken)
                .ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var isFreeTier = inspection.KeyUsage.IsFreeTier;
            var account = new ProviderAccount(
                existing?.AccountId ?? Guid.NewGuid(),
                ProviderId,
                DisplayName,
                ProviderAuthKind.ApiKey,
                ProviderConnectionState.Connected,
                isFreeTier ? EntitlementState.Free : EntitlementState.Unknown,
                isFreeTier ? BillingState.FreeAllowance : BillingState.Unknown,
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
                    // Preserve the valid replacement; the old OS-vault item remains protected.
                }
            }

            return new OpenRouterApiConnectionResult(account, inspection);
        }
        catch
        {
            if (!accountSaved)
            {
                try
                {
                    await _secrets.DeleteAsync(secretReference, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Preserve the primary connection failure; any orphan remains in OS-protected storage.
                }
            }
            throw;
        }
    }

    public async Task<ProviderAccount?> GetConnectedAccountAsync(CancellationToken cancellationToken)
    {
        var accounts = await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false);
        return accounts.FirstOrDefault(account =>
            string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal) &&
            account.AuthenticationKind == ProviderAuthKind.ApiKey);
    }

    public async Task<OpenRouterCredentialInspection?> InspectConnectedAccountAsync(
        CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.ConnectionState != ProviderConnectionState.Connected)
            return null;
        return await _provider.InspectConnectedAccountAsync(account, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken) =>
        _provider.GetModelsAsync(cancellationToken);

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null)
            return;

        if (!await _accounts.DeleteAsync(account.AccountId, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The OpenRouter provider account could not be removed.");

        await _secrets.DeleteAsync(account.SecretReferenceId, cancellationToken).ConfigureAwait(false);
    }
}
