using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Application.Providers;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Routes and executes text tasks against the local Ollama pool. Cloud providers
/// are not registered by this service; FreeOnly is the default policy.
/// </summary>
public sealed class LocalTaskExecutionService
{
    private readonly LocalProviderCatalogService _catalog;
    private readonly IProviderRouter _router;
    private readonly ProviderInvocationCoordinator _invocations;

    public LocalTaskExecutionService(
        LocalProviderCatalogService catalog,
        IProviderRouter router,
        ProviderInvocationCoordinator invocations)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _invocations = invocations ?? throw new ArgumentNullException(nameof(invocations));
    }

    public async IAsyncEnumerable<string> StreamAsync(
        TaskRequirements requirements,
        ProviderRequest request,
        UsagePolicyMode policy = UsagePolicyMode.FreeOnly,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var candidates = await _catalog.GetCandidatesAsync(requirements, cancellationToken).ConfigureAwait(false);
        var route = _router.Select(requirements, candidates, policy);
        if (route.SelectedProviderId is null || route.SelectedModelId is null)
            throw new InvalidOperationException(route.Explanation);

        var candidate = candidates.Single(item =>
            string.Equals(item.Model.ProviderId, route.SelectedProviderId, StringComparison.Ordinal) &&
            string.Equals(item.Model.ModelId, route.SelectedModelId, StringComparison.Ordinal));

        await foreach (var chunk in _invocations.StreamAsync(
            route, candidate, policy, request, paidCallApproval: null, cancellationToken)
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }
}
