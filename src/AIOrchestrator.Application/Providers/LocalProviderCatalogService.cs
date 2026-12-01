using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Application.Providers;

/// <summary>Builds routing candidates only from the explicitly configured local Ollama endpoint.</summary>
public sealed class LocalProviderCatalogService : IProviderCandidateCatalog
{
    private readonly OllamaLocalProvider _provider;
    private readonly bool _enabled;

    public LocalProviderCatalogService(OllamaLocalProvider provider, bool enabled = true)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _enabled = enabled;
    }

    public async Task<IReadOnlyList<ProviderCandidate>> GetCandidatesAsync(
        TaskRequirements requirements,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        var status = await _provider.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        if (status.Health != ProviderHealth.Available)
            return [];

        var models = await _provider.GetModelsAsync(cancellationToken).ConfigureAwait(false);
        return models.Select(model => new ProviderCandidate(
                model,
                status.Health,
                CredentialAvailable: true,
                UserEnabled: _enabled,
                CapabilityFit: Supports(model.Capabilities, requirements),
                RemainingQuota: null,
                QuotaConfidence: QuotaConfidence.Unknown)
            {
                Origin = ProviderCandidateOrigin.LocalEndpoint
            })
            .ToArray();
    }

    private static bool Supports(ModelCapabilities capabilities, TaskRequirements requirements) =>
        (!requirements.NeedsImages || capabilities.ImageInput) &&
        (!requirements.NeedsFileInput || capabilities.FileInput) &&
        (!requirements.NeedsToolCalling || capabilities.ToolCalling) &&
        (requirements.EstimatedContextTokens is not int requested ||
         capabilities.ContextWindowTokens is int context && requested <= context);
}
