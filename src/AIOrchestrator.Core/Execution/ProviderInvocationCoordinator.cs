using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Core.Security;

namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Last-mile execution gate. Re-reads connected account state and probes the exact credential
/// before re-evaluating billing eligibility. A missing account/credential probe fails closed.
/// </summary>
public sealed class ProviderInvocationCoordinator
{
    private readonly ProviderRegistry _providers;
    private readonly IApprovalService _approvals;
    private readonly IProviderAccountStore? _accounts;
    private readonly IProviderCredentialAvailabilityProbe? _credentialAvailability;
    private readonly BillingPolicyEvaluator _billingPolicy;

    /// <summary>
    /// Local-only/test constructor. Connected-account candidates are denied because no live
    /// account store or credential probe is configured.
    /// </summary>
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
    /// Production constructor. Connected provider routes are re-read from the account store
    /// and their current credential is checked immediately before provider invocation.
    /// </summary>
    public ProviderInvocationCoordinator(
        ProviderRegistry providers,
        IApprovalService approvals,
        IProviderAccountStore accounts,
        IProviderCredentialAvailabilityProbe credentialAvailability,
        BillingPolicyEvaluator? billingPolicy = null)
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _credentialAvailability = credentialAvailability ?? throw new ArgumentNullException(nameof(credentialAvailability));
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
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        Action<string, string>? onRouteSucceeded = null,
        Func<ProviderCandidate, bool>? isCandidateDispatchAuthorized = null,
        Action<ProviderCandidate>? onRouteDispatching = null)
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
            var routeSucceeded = false;

            await using var enumerator = StreamAsync(
                route, candidate, plan.Policy, candidateRequest,
                paidCallApproval: null, cancellationToken, isCandidateDispatchAuthorized, onRouteDispatching)
                .GetAsyncEnumerator(cancellationToken);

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

                if (!routeSucceeded)
                {
                    onRouteSucceeded?.Invoke(providerId, modelId);
                    routeSucceeded = true;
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
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        Func<ProviderCandidate, bool>? isCandidateDispatchAuthorized = null,
        Action<ProviderCandidate>? onRouteDispatching = null)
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

        if (!_providers.TryGet(route.SelectedProviderId, out var provider) || provider is null)
            throw new InvalidOperationException("Selected provider is not registered.");

        if (candidate.Origin == ProviderCandidateOrigin.ConnectedAccount)
            candidate = await RevalidateConnectedAccountAsync(candidate, provider, cancellationToken)
                .ConfigureAwait(false);

        if (!candidate.UserEnabled || !candidate.CredentialAvailable ||
            candidate.Health != ProviderHealth.Available || !candidate.CapabilityFit)
            throw new InvalidOperationException("Provider candidate is no longer eligible for invocation.");

        var candidateIsLocal = candidate.Origin == ProviderCandidateOrigin.LocalEndpoint;
        if (candidateIsLocal != provider.IsLocalEndpoint)
            throw new UnauthorizedAccessException(
                "Provider adapter execution origin does not match the candidate's local/cloud account boundary.");

        // Do current, read-only provider probes after account and credential revalidation.
        var liveStatus = await provider.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        if (liveStatus.Health != ProviderHealth.Available)
        {
            // A failed read-only health preflight proves that a local request was not dispatched.
            // Only this positively identified local-unavailable state can advance to an explicit
            // verified-free fallback. Cloud, rate-limited, unknown, and auth failures stay terminal.
            if (candidate.Origin == ProviderCandidateOrigin.LocalEndpoint &&
                liveStatus.Health == ProviderHealth.Unavailable)
            {
                throw new ProviderInvocationException(
                    route.SelectedProviderId,
                    ProviderDispatchState.NotDispatched,
                    ProviderInvocationFailureKind.Transient,
                    "local-provider-unavailable",
                    "The local provider was unavailable before inference dispatch.");
            }

            throw new UnauthorizedAccessException(
                $"Provider invocation denied because current provider health is {liveStatus.Health}.");
        }

        candidate = candidate with { Health = liveStatus.Health };
        if (candidate.Origin == ProviderCandidateOrigin.ConnectedAccount)
        {
            // Some providers (including OpenRouter) refresh LastValidatedAt from an official
            // account metadata probe. Re-read the same account after the probe so the billing
            // evaluator receives that new timestamp, while still rejecting account replacement.
            var refreshedAccount = candidate.Account is null || _accounts is null
                ? null
                : await _accounts.GetAsync(candidate.Account.AccountId, cancellationToken).ConfigureAwait(false);
            if (refreshedAccount is null ||
                refreshedAccount.AccountId != candidate.Account!.AccountId ||
                !string.Equals(refreshedAccount.ProviderId, candidate.Account.ProviderId, StringComparison.Ordinal) ||
                refreshedAccount.AuthenticationKind != candidate.Account.AuthenticationKind ||
                !string.Equals(refreshedAccount.SecretReferenceId, candidate.Account.SecretReferenceId, StringComparison.Ordinal) ||
                refreshedAccount.ConnectionState != ProviderConnectionState.Connected)
                throw new UnauthorizedAccessException(
                    "The provider account changed during dispatch preflight. No inference request was sent.");

            candidate = candidate with { Account = refreshedAccount };

            // Model listing is metadata-only. Re-evaluate the exact model's current cost class
            // and capabilities so a stale routing plan cannot retain a former FreeVerified label.
            var liveModels = await provider.GetModelsAsync(cancellationToken).ConfigureAwait(false);
            var liveModel = liveModels.FirstOrDefault(model =>
                string.Equals(model.ProviderId, route.SelectedProviderId, StringComparison.Ordinal) &&
                string.Equals(model.ModelId, route.SelectedModelId, StringComparison.Ordinal));
            if (liveModel is null)
                throw new UnauthorizedAccessException(
                    "The selected connected-provider model is no longer present in the current model catalog.");

            if (!liveModel.Capabilities.TextInput || !liveModel.Capabilities.TextOutput ||
                HasCapabilityRegression(candidate.Model.Capabilities, liveModel.Capabilities))
                throw new UnauthorizedAccessException(
                    "The selected connected-provider model's current capabilities no longer satisfy its approved routing descriptor.");

            candidate = candidate with { Model = liveModel };

            // Limited free-tier eligibility is time-sensitive. Refresh the official quota
            // endpoint after account, credentials, health, and model metadata have been rechecked.
            // A stale plan's positive quota observation must never authorize the dispatch.
            if (liveModel.CostClass == CostClass.FreeTierWithLimits)
            {
                if (candidate.Account is null || provider is not IProviderQuotaEvidenceSource quotaSource)
                    throw new UnauthorizedAccessException(
                        "Limited free-tier invocation requires a provider-specific live quota evidence source.");

                ProviderQuotaEvidence? currentEvidence;
                try
                {
                    currentEvidence = await quotaSource.GetQuotaEvidenceAsync(
                        candidate.Account, route.SelectedModelId, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    throw new UnauthorizedAccessException(
                        "The provider's free quota could not be revalidated. No inference request was sent.", exception);
                }

                candidate = candidate with
                {
                    QuotaEvidence = currentEvidence,
                    RemainingQuota = currentEvidence?.RemainingQuota,
                    QuotaConfidence = currentEvidence?.Confidence ?? QuotaConfidence.Unknown
                };
            }
        }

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

        if (isCandidateDispatchAuthorized is not null &&
            !isCandidateDispatchAuthorized(candidate))
        {
            throw new UnauthorizedAccessException(
                "Provider invocation is no longer authorized by the current user/session consent.");
        }

        // This callback runs only after route, account, credential, health, model, quota,
        // billing, and session-consent checks have passed, immediately before adapter dispatch.
        onRouteDispatching?.Invoke(candidate);

        var providerStream = candidate.Account is not null &&
            provider is IAccountBoundAiProvider accountBoundProvider
                ? accountBoundProvider.StreamAsync(request, candidate.Account, cancellationToken)
                : provider.StreamAsync(request, cancellationToken);

        await foreach (var chunk in providerStream
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    private static bool HasCapabilityRegression(
        ModelCapabilities planned,
        ModelCapabilities current) =>
        (planned.ImageInput && !current.ImageInput) ||
        (planned.FileInput && !current.FileInput) ||
        (planned.ToolCalling && !current.ToolCalling) ||
        (planned.Streaming && !current.Streaming) ||
        (planned.ContextWindowTokens is int plannedContext &&
         (current.ContextWindowTokens is not int currentContext || currentContext < plannedContext));

    private async Task<ProviderCandidate> RevalidateConnectedAccountAsync(
        ProviderCandidate candidate,
        IAiProvider provider,
        CancellationToken cancellationToken)
    {
        if (_accounts is null || _credentialAvailability is null || candidate.Account is null)
            throw new UnauthorizedAccessException(
                "Connected provider invocation is blocked: live account and credential verification are not configured.");

        ProviderAccount? current;
        try
        {
            current = await _accounts.GetAsync(candidate.Account.AccountId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new UnauthorizedAccessException(
                "Connected provider account state could not be revalidated. No inference request was sent.", exception);
        }

        if (current is null ||
            current.AccountId != candidate.Account.AccountId ||
            !string.Equals(current.ProviderId, candidate.Account.ProviderId, StringComparison.Ordinal) ||
            current.AuthenticationKind != candidate.Account.AuthenticationKind ||
            !string.Equals(current.SecretReferenceId, candidate.Account.SecretReferenceId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException(
                "The connected provider account or credential reference changed after routing. Refresh the provider catalog and prepare a new request.");

        if (!OfficialAuthenticationPolicy.IsSupported(provider, current.AuthenticationKind))
            throw new UnauthorizedAccessException(
                "The provider adapter does not advertise this officially documented authentication method.");

        bool credentialAvailable;
        try
        {
            credentialAvailable = await _credentialAvailability.IsAvailableAsync(current, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new UnauthorizedAccessException(
                "The connected provider credential could not be revalidated. No inference request was sent.", exception);
        }

        if (!credentialAvailable)
            throw new UnauthorizedAccessException(
                "The connected provider credential is no longer available. No inference request was sent.");

        return candidate with
        {
            Account = current,
            CredentialAvailable = true
        };
    }
}
