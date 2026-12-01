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

    /// <summary>
    /// Attempts the routing plan's automatic candidates in rank order. The plan contains only
    /// positively verified-free candidates. It advances only when an adapter proves a transient
    /// failure happened before dispatch and no output has been emitted. It never retries a
    /// candidate, follows an HTTP 429 immediately, or fails over after a possibly-dispatched call.
    /// </summary>
    public async IAsyncEnumerable<string> StreamWithSafeFallbackAsync(
        RoutingPlan plan,
        ProviderRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(request);

        if (plan.AutomaticFallbackCandidates.Count == 0)
            throw new InvalidOperationException("The routing plan contains no verified-free automatic candidates.");

        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ProviderInvocationException? lastSafeFailure = null;

        foreach (var option in plan.AutomaticFallbackCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = option.Candidate;
            var providerId = candidate.Model.ProviderId;
            var modelId = candidate.Model.ModelId;
            if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId) ||
                !attempted.Add($"{providerId}/{modelId}"))
                continue;

            var route = new RoutingDecision(
                providerId,
                modelId,
                plan.RejectedCandidates,
                "Selected a positively verified-free candidate from the routing plan.",
                RequiresPaidApproval: false);
            var candidateRequest = request with { ModelId = modelId };
            var emittedChunk = false;

            await using var enumerator = StreamAsync(
                route, candidate, plan.Policy, candidateRequest,
                paidCallApproval: null, cancellationToken).GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (ProviderInvocationException exception)
                    when (!emittedChunk && exception.IsSafeForAutomaticFailover)
                {
                    lastSafeFailure = exception;
                    break;
                }

                if (!hasNext)
                    yield break;

                emittedChunk = true;
                yield return enumerator.Current;
            }
        }

        if (lastSafeFailure is not null)
            throw lastSafeFailure;

        throw new InvalidOperationException("No verified-free automatic candidate could be invoked.");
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
