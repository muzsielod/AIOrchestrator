using System.Diagnostics;
using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Diagnostics;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;

namespace AIOrchestrator.Application.Execution;

public sealed class LocalTaskExecutionService
{
    private readonly IProviderCandidateCatalog _catalog;
    private readonly IProviderRouter _router;
    private readonly ProviderInvocationCoordinator _invocations;
    private readonly IOperationalLogger? _logger;

    public LocalTaskExecutionService(IProviderCandidateCatalog catalog, IProviderRouter router,
        ProviderInvocationCoordinator invocations, IOperationalLogger? logger = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _invocations = invocations ?? throw new ArgumentNullException(nameof(invocations));
        _logger = logger;
    }

    public async IAsyncEnumerable<string> StreamAsync(
        TaskRequirements requirements, ProviderRequest request,
        UsagePolicyMode policy = UsagePolicyMode.FreeOnly,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
        string? requiredModelId = null,
        string? requiredProviderId = null,
        string? automaticFallbackModelId = null,
        string? automaticFallbackProviderId = null,
        Action<string, string>? onRouteSucceeded = null,
        Guid? requiredAccountId = null,
        string? requiredCredentialReferenceId = null,
        Action<ProviderCandidate>? onRouteDispatching = null)
    {
        if (requiredAccountId.HasValue != !string.IsNullOrWhiteSpace(requiredCredentialReferenceId) ||
            requiredAccountId == Guid.Empty)
            throw new ArgumentException("An exact cloud resume requires both an account ID and credential reference.");

        var hasFallbackModel = !string.IsNullOrWhiteSpace(automaticFallbackModelId);
        var hasFallbackProvider = !string.IsNullOrWhiteSpace(automaticFallbackProviderId);
        if (hasFallbackModel != hasFallbackProvider)
            throw new ArgumentException("An automatic fallback requires both an exact provider ID and model ID.");
        if (hasFallbackModel &&
            (string.IsNullOrWhiteSpace(requiredModelId) ||
             string.IsNullOrWhiteSpace(requiredProviderId) ||
             string.Equals(requiredProviderId, automaticFallbackProviderId, StringComparison.Ordinal) &&
             string.Equals(requiredModelId, automaticFallbackModelId, StringComparison.Ordinal)))
            throw new ArgumentException("An automatic fallback requires a distinct, explicitly selected primary route.");

        var operationId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();
        await TryLogAsync(new OperationalLogEvent(operationId,
            OperationalEventCode.LocalTaskStarted, OperationalOutcome.Started)).ConfigureAwait(false);
        var completed = false;
        try
        {
            var discoveredCandidates = await _catalog.GetCandidatesAsync(requirements, cancellationToken).ConfigureAwait(false);
            var hasExactPrimary = !string.IsNullOrWhiteSpace(requiredModelId) &&
                !string.IsNullOrWhiteSpace(requiredProviderId);
            IReadOnlyList<ProviderCandidate> candidates = discoveredCandidates
                .Where(candidate =>
                {
                    // Without an exact provider/model selection or an explicit fallback pair,
                    // generic local task calls may not pick up connected cloud accounts solely
                    // because a session-level consent flag happens to be enabled.
                    if (!hasFallbackModel && !hasExactPrimary &&
                        candidate.Origin == ProviderCandidateOrigin.ConnectedAccount)
                        return false;

                    var matchesPrimary =
                        (string.IsNullOrWhiteSpace(requiredModelId) ||
                         string.Equals(candidate.Model.ModelId, requiredModelId, StringComparison.Ordinal)) &&
                        (string.IsNullOrWhiteSpace(requiredProviderId) ||
                         string.Equals(candidate.Model.ProviderId, requiredProviderId, StringComparison.Ordinal)) &&
                        (!requiredAccountId.HasValue ||
                         candidate.Account is ProviderAccount account &&
                         account.AccountId == requiredAccountId.Value &&
                         string.Equals(account.SecretReferenceId, requiredCredentialReferenceId, StringComparison.Ordinal));
                    var matchesExplicitFallback = hasFallbackModel &&
                        string.Equals(candidate.Model.ModelId, automaticFallbackModelId, StringComparison.Ordinal) &&
                        string.Equals(candidate.Model.ProviderId, automaticFallbackProviderId, StringComparison.Ordinal);
                    return matchesPrimary || matchesExplicitFallback;
                })
                .ToArray();

            if (candidates.Count == 0)
                throw new InvalidOperationException("The requested model is not currently eligible for this task.");

            var plan = _router.Plan(requirements, candidates, policy);
            if (hasFallbackModel && !plan.AutomaticFallbackCandidates.Any(option =>
                string.Equals(option.Candidate.Model.ProviderId, requiredProviderId, StringComparison.Ordinal) &&
                string.Equals(option.Candidate.Model.ModelId, requiredModelId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    "The selected primary model is not currently a verified-free, healthy route. The explicitly selected fallback will not be used without an eligible primary route.");
            }

            if (plan.AutomaticFallbackCandidates.Count > 0)
            {
                await foreach (var chunk in _invocations.StreamWithSafeFallbackAsync(
                    plan, request, cancellationToken, onRouteSucceeded,
                    _catalog.IsCandidateDispatchAuthorized, onRouteDispatching)
                    .WithCancellation(cancellationToken).ConfigureAwait(false))
                    yield return chunk;
            }
            else
            {
                var route = _router.Select(requirements, candidates, policy);
                if (route.SelectedProviderId is null || route.SelectedModelId is null)
                    throw new InvalidOperationException(route.Explanation);

                var candidate = candidates.Single(item =>
                    string.Equals(item.Model.ProviderId, route.SelectedProviderId, StringComparison.Ordinal) &&
                    string.Equals(item.Model.ModelId, route.SelectedModelId, StringComparison.Ordinal));
                var routedRequest = request with { ModelId = route.SelectedModelId };

                // Paid and unknown-cost proposals remain blocked; this service has no approval input.
                await foreach (var chunk in _invocations.StreamAsync(
                    route, candidate, policy, routedRequest, paidCallApproval: null, cancellationToken,
                    _catalog.IsCandidateDispatchAuthorized, onRouteDispatching)
                    .WithCancellation(cancellationToken).ConfigureAwait(false))
                    yield return chunk;
            }

            completed = true;
        }
        finally
        {
            stopwatch.Stop();
            var eventCode = completed ? OperationalEventCode.LocalTaskCompleted :
                cancellationToken.IsCancellationRequested ? OperationalEventCode.LocalTaskCancelled :
                OperationalEventCode.LocalTaskFailed;
            var outcome = completed ? OperationalOutcome.Succeeded :
                cancellationToken.IsCancellationRequested ? OperationalOutcome.Cancelled :
                OperationalOutcome.Failed;
            await TryLogAsync(new OperationalLogEvent(operationId, eventCode, outcome,
                stopwatch.ElapsedMilliseconds,
                outcome == OperationalOutcome.Failed ? OperationalFailureCode.UnexpectedFailure : null))
                .ConfigureAwait(false);
        }
    }

    private async Task TryLogAsync(OperationalLogEvent entry)
    {
        if (_logger is null) return;
        try { await _logger.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { /* Diagnostics must never alter task execution or billing policy. */ }
    }
}
