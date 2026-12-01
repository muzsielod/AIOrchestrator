using System.Text;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Application.Accounts;

public sealed record AnthropicApiConnectionResult(
    ProviderAccount Account,
    IReadOnlyList<AnthropicApiModel> Models);

public sealed class AnthropicApiConnectionService
{
    public const string ProviderId = "anthropic-api";
    private const string DisplayName = "Anthropic API";
    private const int MaximumKeyCharacters = 2_048;

    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly Func<HttpMessageHandler>? _handlerFactory;
    private readonly TimeProvider _timeProvider;

    public AnthropicApiConnectionService(
        IProviderAccountStore accounts,
        ISecretStore secrets,
        Func<HttpMessageHandler>? handlerFactory = null,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _handlerFactory = handlerFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<AnthropicApiConnectionResult> ConnectAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var normalizedKey = apiKey.Trim();
        if (normalizedKey.Length > MaximumKeyCharacters ||
            normalizedKey.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(normalizedKey) > 2_560)
            throw new ArgumentException("The Anthropic API key is invalid or exceeds the supported size.", nameof(apiKey));

        var existing = (await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(account =>
                string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal) &&
                account.AuthenticationKind == ProviderAuthKind.ApiKey);

        var secretReference = await _secrets.StoreAsync(normalizedKey, cancellationToken).ConfigureAwait(false);
        var accountSaved = false;
        try
        {
            IReadOnlyList<AnthropicApiModel> models;
            using (var client = CreateClient(secretReference))
            {
                models = await client.GetModelsAsync(cancellationToken).ConfigureAwait(false);
            }

            var now = _timeProvider.GetUtcNow();
            var account = new ProviderAccount(
                existing?.AccountId ?? Guid.NewGuid(),
                ProviderId,
                DisplayName,
                ProviderAuthKind.ApiKey,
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
                    // Preserve the valid replacement; the old OS-vault item is an orphan.
                }
            }

            return new AnthropicApiConnectionResult(account, models);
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
                    // Preserve the connection failure; any orphan remains in OS-protected storage.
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

    public async Task<IReadOnlyList<AnthropicApiModel>> GetModelsAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.ConnectionState != ProviderConnectionState.Connected)
            return [];

        using var client = CreateClient(account.SecretReferenceId);
        return await client.GetModelsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null)
            return;

        if (!await _accounts.DeleteAsync(account.AccountId, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The Anthropic provider account could not be removed.");

        await _secrets.DeleteAsync(account.SecretReferenceId, cancellationToken).ConfigureAwait(false);
    }

    private AnthropicApiModelCatalogClient CreateClient(string secretReference) =>
        new(
            cancellationToken => _secrets.RetrieveAsync(secretReference, cancellationToken),
            _handlerFactory?.Invoke());
}
