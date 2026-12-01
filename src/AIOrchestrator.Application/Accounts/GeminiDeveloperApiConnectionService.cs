using System.Text;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Application.Accounts;

public sealed record GeminiDeveloperApiConnectionResult(
    ProviderAccount Account,
    IReadOnlyList<ModelDescriptor> Models);

/// <summary>
/// Stores a Gemini API key in the OS vault and validates it using only the read-only
/// models.list endpoint. Authentication never establishes free entitlement or billing state.
/// </summary>
public sealed class GeminiDeveloperApiConnectionService
{
    public const string ProviderId = "google-gemini-api";
    private const string DisplayName = "Google Gemini Developer API";
    private const int MaximumKeyCharacters = 2048;

    private readonly IProviderAccountStore _accounts;
    private readonly ISecretStore _secrets;
    private readonly Func<HttpMessageHandler>? _handlerFactory;
    private readonly TimeProvider _timeProvider;

    public GeminiDeveloperApiConnectionService(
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

    public async Task<GeminiDeveloperApiConnectionResult> ConnectAsync(
        string apiKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var normalizedKey = apiKey.Trim();
        if (normalizedKey.Length > MaximumKeyCharacters ||
            normalizedKey.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(normalizedKey) > 2560)
            throw new ArgumentException("The Gemini API key is invalid or exceeds the supported size.", nameof(apiKey));

        var existing = (await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(account =>
                string.Equals(account.ProviderId, ProviderId, StringComparison.Ordinal) &&
                account.AuthenticationKind == ProviderAuthKind.ApiKey);

        var secretReference = await _secrets.StoreAsync(normalizedKey, cancellationToken).ConfigureAwait(false);
        var accountSaved = false;
        try
        {
            IReadOnlyList<ModelDescriptor> models;
            using (var provider = CreateProvider(secretReference))
            {
                models = await provider.GetModelsAsync(cancellationToken).ConfigureAwait(false);
            }

            if (models.Count == 0)
                throw new InvalidOperationException(
                    "The Gemini API key was accepted, but no text-generation models were returned for this project.");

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
                try { await _secrets.DeleteAsync(existing.SecretReferenceId, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Keep the replacement account valid; the old vault entry is an orphan. */ }
            }

            return new GeminiDeveloperApiConnectionResult(account, models);
        }
        catch
        {
            if (!accountSaved)
            {
                try { await _secrets.DeleteAsync(secretReference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Preserve the connection failure; the orphan remains in OS-protected storage. */ }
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

    public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.ConnectionState != ProviderConnectionState.Connected)
            return [];

        using var provider = CreateProvider(account.SecretReferenceId);
        return await provider.GetModelsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Revalidates the connected account and model immediately before making one generation call.
    /// No retries are performed because the provider may have accepted a request before a transport failure.
    /// </summary>
    internal async Task<string> GenerateTextOnceAsync(
        Guid expectedAccountId,
        ProviderRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null || account.AccountId != expectedAccountId ||
            account.ConnectionState != ProviderConnectionState.Connected)
            throw new UnauthorizedAccessException("The Gemini account changed or is no longer connected.");

        if (account.Entitlement != EntitlementState.Unknown || account.Billing != BillingState.Unknown)
            throw new UnauthorizedAccessException(
                "This Gemini integration only supports unknown-cost requests behind explicit per-request approval.");

        using var provider = CreateProvider(account.SecretReferenceId);
        var models = await provider.GetModelsAsync(cancellationToken).ConfigureAwait(false);
        var model = models.FirstOrDefault(candidate =>
            string.Equals(candidate.ModelId, request.ModelId, StringComparison.Ordinal));
        if (model is null || model.CostClass != CostClass.Unknown ||
            !model.Capabilities.TextInput || !model.Capabilities.TextOutput)
            throw new UnauthorizedAccessException(
                "The approved Gemini model is no longer available for text generation.");

        var output = new StringBuilder();
        await foreach (var chunk in provider.StreamAsync(request, cancellationToken)
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (chunk is null || output.Length > 256 * 1024 - chunk.Length)
                throw new InvalidDataException("Gemini output exceeded the configured response limit.");
            output.Append(chunk);
        }

        if (output.Length == 0)
            throw new InvalidDataException("Gemini returned an empty response.");
        return output.ToString();
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null)
            return;

        if (!await _accounts.DeleteAsync(account.AccountId, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The Gemini provider account could not be removed.");

        await _secrets.DeleteAsync(account.SecretReferenceId, cancellationToken).ConfigureAwait(false);
    }

    private GeminiDeveloperApiProvider CreateProvider(string secretReference) =>
        new(
            cancellationToken => _secrets.RetrieveAsync(secretReference, cancellationToken),
            _handlerFactory?.Invoke());
}
