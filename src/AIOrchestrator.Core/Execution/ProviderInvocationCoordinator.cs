using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;

namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Last-mile execution gate. Re-evaluates candidate eligibility and billing policy
/// immediately before invocation instead of trusting a caller-supplied approval flag.
/// </summary>
public sealed class ProviderInvocationCoordinator
{
    private readonly ProviderRegistry _providers;
    private readonly IApprovalService _approvals;
    private readonly BillingPolicyEvaluator _billingPolicy;

    public ProviderInvocationCoordinator(
        ProviderRegistry providers,
        IApprovalService approvals,
        BillingPolicyEvaluator? billingPolicy = null)
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _billingPolicy = billingPolicy ?? new BillingPolicyEvaluator();
    }

    public async IAsyncEnumerable<string> StreamAsync(
        RoutingDecision route,
        ProviderCandidate candidate,
        UsagePolicyMode policy,
        ProviderRequest request,
        ProposedAction? paidCallApproval,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(route.SelectedProviderId) ||
            string.IsNullOrWhiteSpace(route.SelectedModelId))
            throw new InvalidOperationException("No provider route has been selected.");

        if (!string.Equals(candidate.Model.ProviderId, route.SelectedProviderId, StringComparison.Ordinal) ||
            !string.Equals(candidate.Model.ModelId, route.SelectedModelId, StringComparison.Ordinal) ||
            !string.Equals(request.ModelId, route.SelectedModelId, StringComparison.Ordinal))
            throw new InvalidOperationException("Route, candidate, and request model/provider must match exactly.");

        if (!candidate.UserEnabled || !candidate.CredentialAvailable ||
            candidate.Health != ProviderHealth.Available || !candidate.CapabilityFit)
            throw new InvalidOperationException("Provider candidate is no longer eligible for invocation.");

        var billing = _billingPolicy.Evaluate(candidate, policy);
        if (billing.Disposition == BillingDisposition.Denied)
            throw new UnauthorizedAccessException($"Provider invocation denied by billing policy. {billing.Reason}");

        if (billing.Disposition == BillingDisposition.RequiresExplicitApproval)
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
                    "Provider invocation blocked: explicit approval for this exact paid or uncertain-cost call is required.");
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
