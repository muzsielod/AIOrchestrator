using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;

namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Last-mile execution gate. A routing proposal marked as approval-required cannot
/// invoke a provider until the exact immutable paid-call action is approved and unexpired.
/// </summary>
public sealed class ProviderInvocationCoordinator
{
    private readonly ProviderRegistry _providers;
    private readonly IApprovalService _approvals;

    public ProviderInvocationCoordinator(ProviderRegistry providers, IApprovalService approvals)
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
    }

    public async IAsyncEnumerable<string> StreamAsync(
        RoutingDecision route,
        ProviderRequest request,
        ProposedAction? paidCallApproval,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(route.SelectedProviderId) ||
            string.IsNullOrWhiteSpace(route.SelectedModelId))
            throw new InvalidOperationException("No provider route has been selected.");

        if (!string.Equals(request.ModelId, route.SelectedModelId, StringComparison.Ordinal))
            throw new InvalidOperationException("Request model does not match the selected route.");

        if (route.RequiresPaidApproval)
        {
            if (paidCallApproval is null ||
                paidCallApproval.Kind != ProposedActionKind.PaidProviderCall ||
                !string.Equals(paidCallApproval.Target,
                    $"{route.SelectedProviderId}/{route.SelectedModelId}", StringComparison.Ordinal) ||
                !ActionFingerprint.IsValid(paidCallApproval) ||
                !await _approvals.IsApprovedForExactActionAsync(
                    paidCallApproval.Id, paidCallApproval.ActionHash, cancellationToken).ConfigureAwait(false))
            {
                throw new UnauthorizedAccessException(
                    "Provider invocation blocked: explicit approval for this exact paid call is required.");
            }
        }

        if (!_providers.TryGet(route.SelectedProviderId, out var provider) || provider is null)
            throw new InvalidOperationException("Selected provider is not registered.");

        await foreach (var chunk in provider.StreamAsync(request, cancellationToken)
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }
}
