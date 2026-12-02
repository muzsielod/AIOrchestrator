using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Core.Security;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Application.Providers;

/// <summary>
/// Combines local Ollama candidates with OpenRouter :free candidates. Cloud candidates are
/// invisible to automatic chat routing until the user explicitly enables session-only consent.
/// </summary>
public sealed class OpenRouterProviderCandidateCatalog : IProviderCandidateCatalog
{
    private readonly LocalProviderCatalogService _local;
    private readonly OpenRouterProvider _openRouter;
    private readonly IProviderAccountStore _accounts;
    private readonly IProviderCredentialAvailabilityProbe _credentialAvailability;
    private int _sessionConsent;

    public OpenRouterProviderCandidateCatalog(
        LocalProviderCatalogService local,
        OpenRouterProvider openRouter,
        IProviderAccountStore accounts,
        IProviderCredentialAvailabilityProbe credentialAvailability)
    {
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _openRouter = openRouter ?? throw new ArgumentNullException(nameof(openRouter));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _credentialAvailability = credentialAvailability ?? throw new ArgumentNullException(nameof(credentialAvailability));
        _openRouter.SetSessionConsentCheck(() => IsSessionConsentEnabled);
    }

    public bool IsSessionConsentEnabled => Volatile.Read(ref _sessionConsent) == 1;

    public void SetSessionConsent(bool enabled) =>
        Volatile.Write(ref _sessionConsent, enabled ? 1 : 0);

    public bool IsCandidateDispatchAuthorized(ProviderCandidate candidate) =>
        !string.Equals(candidate.Model.ProviderId, OpenRouterProvider.ProviderIdValue, StringComparison.Ordinal) ||
        IsSessionConsentEnabled;

    public async Task<IReadOnlyList<ProviderCandidate>> GetCandidatesAsync(
        TaskRequirements requirements,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        var candidates = (await _local.GetCandidatesAsync(requirements, cancellationToken)
            .ConfigureAwait(false)).ToList();

        if (!IsSessionConsentEnabled)
            return candidates;

        try
        {
            var account = (await _accounts.GetAllAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(item =>
                    string.Equals(item.ProviderId, OpenRouterProvider.ProviderIdValue, StringComparison.Ordinal) &&
                    item.AuthenticationKind == ProviderAuthKind.ApiKey &&
                    item.ConnectionState == ProviderConnectionState.Connected);
            if (account is null ||
                account.Entitlement != EntitlementState.Free ||
                account.Billing != BillingState.FreeAllowance ||
                !OfficialAuthenticationPolicy.IsSupported(_openRouter, account.AuthenticationKind))
                return candidates;

            if (!await _credentialAvailability.IsAvailableAsync(account, cancellationToken).ConfigureAwait(false))
                return candidates;

            var health = await _openRouter.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
            if (health.Health != ProviderHealth.Available)
                return candidates;

            // CheckHealthAsync persists the timestamp of this official key validation.
            // Use the refreshed account snapshot rather than the older plan-time metadata.
            account = await _accounts.GetAsync(account.AccountId, cancellationToken).ConfigureAwait(false);
            if (account is null ||
                account.ConnectionState != ProviderConnectionState.Connected ||
                account.Entitlement != EntitlementState.Free ||
                account.Billing != BillingState.FreeAllowance)
                return candidates;

            var models = await _openRouter.GetModelsAsync(cancellationToken).ConfigureAwait(false);
            var textModels = models.Where(model =>
                model.CostClass == CostClass.FreeTierWithLimits &&
                model.Capabilities.TextInput && model.Capabilities.TextOutput &&
                Supports(model.Capabilities, requirements)).ToArray();
            if (textModels.Length == 0)
                return candidates;

            var quota = await _openRouter.GetQuotaEvidenceForModelsAsync(
                account, textModels.Select(model => model.ModelId).ToArray(), cancellationToken)
                .ConfigureAwait(false);

            foreach (var model in textModels)
            {
                quota.TryGetValue(model.ModelId, out var evidence);
                candidates.Add(new ProviderCandidate(
                    model,
                    health.Health,
                    CredentialAvailable: true,
                    UserEnabled: true,
                    CapabilityFit: true,
                    RemainingQuota: evidence?.RemainingQuota,
                    QuotaConfidence: evidence?.Confidence ?? QuotaConfidence.Unknown)
                {
                    Origin = ProviderCandidateOrigin.ConnectedAccount,
                    Account = account,
                    QuotaEvidence = evidence
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A cloud metadata outage must not make an otherwise available local route unusable.
            // Provider details are surfaced separately on the Providers page.
        }

        return candidates;
    }

    private static bool Supports(ModelCapabilities capabilities, TaskRequirements requirements) =>
        (!requirements.NeedsImages || capabilities.ImageInput) &&
        (!requirements.NeedsFileInput || capabilities.FileInput) &&
        (!requirements.NeedsToolCalling || capabilities.ToolCalling) &&
        (requirements.EstimatedContextTokens is not int requested ||
         capabilities.ContextWindowTokens is int context && requested <= context);
}
