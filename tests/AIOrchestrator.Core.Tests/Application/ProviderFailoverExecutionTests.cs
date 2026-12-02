using System.Runtime.CompilerServices;
using AIOrchestrator.Application.Execution;
using AIOrchestrator.Application.Providers;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class ProviderFailoverExecutionTests
{
    private static readonly TaskRequirements Requirements = new(false, false, false, null, "test");

    [Fact]
    public async Task ProvenPreDispatchTransientFailureFallsThroughToNextVerifiedFreeCandidate()
    {
        var primary = new StubProvider("provider-a", Throw(
            Failure("provider-a", ProviderDispatchState.NotDispatched, ProviderInvocationFailureKind.Transient)));
        var fallback = new StubProvider("provider-b", Return("fallback result"));
        var service = CreateService([primary, fallback]);

        var chunks = await CollectAsync(service.StreamAsync(
            Requirements, Request(), UsagePolicyMode.FreeOnly, CancellationToken.None));

        Assert.Equal(new[] { "fallback result" }, chunks);
        Assert.Equal(1, primary.InvocationCount);
        Assert.Equal(1, fallback.InvocationCount);
        Assert.Equal("model-b", fallback.LastModelId);
    }

    [Fact]
    public async Task LocalHealthFailureBeforeDispatchFallsThroughAndReportsTheActualRoute()
    {
        var primary = new StubProvider("provider-a", Return("must not run"), ProviderHealth.Unavailable);
        var fallback = new StubProvider("provider-b", Return("fallback result"));
        var service = CreateService([primary, fallback]);
        string? invokedProviderId = null;
        string? invokedModelId = null;

        var chunks = await CollectAsync(service.StreamAsync(
            Requirements,
            Request(),
            UsagePolicyMode.FreeOnly,
            CancellationToken.None,
            requiredModelId: "model-a",
            requiredProviderId: "provider-a",
            automaticFallbackModelId: "model-b",
            automaticFallbackProviderId: "provider-b",
            onRouteSucceeded: (providerId, modelId) =>
            {
                invokedProviderId = providerId;
                invokedModelId = modelId;
            }));

        Assert.Equal(new[] { "fallback result" }, chunks);
        Assert.Equal(0, primary.InvocationCount);
        Assert.Equal(1, fallback.InvocationCount);
        Assert.Equal("model-b", fallback.LastModelId);
        Assert.Equal("provider-b", invokedProviderId);
        Assert.Equal("model-b", invokedModelId);
    }

    [Fact]
    public async Task RevokedFallbackConsentBlocksTheSecondaryProviderAtDispatch()
    {
        var primary = new StubProvider("provider-a", Throw(
            Failure("provider-a", ProviderDispatchState.NotDispatched, ProviderInvocationFailureKind.Transient)));
        var fallback = new StubProvider("provider-b", Return("must not run"));
        var catalog = new FixedCatalog([
            Candidate("provider-a", "model-a", CostClass.FreeVerified),
            Candidate("provider-b", "model-b", CostClass.FreeVerified)
        ])
        {
            DispatchAuthorization = candidate =>
                !string.Equals(candidate.Model.ProviderId, "provider-b", StringComparison.Ordinal)
        };
        var service = CreateService([primary, fallback], catalog);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(service.StreamAsync(
                Requirements,
                Request(),
                UsagePolicyMode.FreeOnly,
                CancellationToken.None,
                requiredModelId: "model-a",
                requiredProviderId: "provider-a",
                automaticFallbackModelId: "model-b",
                automaticFallbackProviderId: "provider-b")));

        Assert.Equal(1, primary.InvocationCount);
        Assert.Equal(0, fallback.InvocationCount);
    }

    [Fact]
    public async Task RateLimitedLocalHealthPreflightDoesNotTriggerFallback()
    {
        var primary = new StubProvider("provider-a", Return("must not run"), ProviderHealth.RateLimited);
        var fallback = new StubProvider("provider-b", Return("must not run"));
        var service = CreateService([primary, fallback]);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(service.StreamAsync(
                Requirements,
                Request(),
                UsagePolicyMode.FreeOnly,
                CancellationToken.None,
                requiredModelId: "model-a",
                requiredProviderId: "provider-a",
                automaticFallbackModelId: "model-b",
                automaticFallbackProviderId: "provider-b")));

        Assert.Equal(0, primary.InvocationCount);
        Assert.Equal(0, fallback.InvocationCount);
    }

    [Fact]
    public async Task MissingPrimaryCandidateDoesNotInvokeExplicitFallback()
    {
        var primary = new StubProvider("provider-a", Return("primary must not run"));
        var fallback = new StubProvider("provider-b", Return("fallback must not run"));
        var catalog = new FixedCatalog([
            Candidate("provider-b", "model-b", CostClass.FreeVerified)
        ]);
        var service = CreateService([primary, fallback], catalog);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.StreamAsync(
                Requirements,
                Request(),
                UsagePolicyMode.FreeOnly,
                CancellationToken.None,
                requiredModelId: "model-a",
                requiredProviderId: "provider-a",
                automaticFallbackModelId: "model-b",
                automaticFallbackProviderId: "provider-b")));

        Assert.Equal(0, primary.InvocationCount);
        Assert.Equal(0, fallback.InvocationCount);
    }

    [Fact]
    public async Task PossiblyDispatchedTransientFailureDoesNotTryAnotherProvider()
    {
        var primary = new StubProvider("provider-a", Throw(
            Failure("provider-a", ProviderDispatchState.MayHaveBeenDispatched, ProviderInvocationFailureKind.Transient)));
        var fallback = new StubProvider("provider-b", Return("must not run"));
        var service = CreateService([primary, fallback]);

        var exception = await Assert.ThrowsAsync<ProviderInvocationException>(async () =>
            await CollectAsync(service.StreamAsync(
                Requirements, Request(), UsagePolicyMode.FreeOnly, CancellationToken.None)));

        Assert.False(exception.IsSafeForAutomaticFailover);
        Assert.Equal(1, primary.InvocationCount);
        Assert.Equal(0, fallback.InvocationCount);
    }

    [Fact]
    public async Task ProviderRateLimitStopsImmediateFailoverAndPreservesRetryAfter()
    {
        var primary = new StubProvider("provider-a", Throw(
            new ProviderInvocationException(
                "provider-a", ProviderDispatchState.ResponseReceived,
                ProviderInvocationFailureKind.RateLimited, "test_rate_limited",
                "Provider explicitly rate-limited the request.", TimeSpan.FromSeconds(75))));
        var fallback = new StubProvider("provider-b", Return("must not run"));
        var service = CreateService([primary, fallback]);

        var exception = await Assert.ThrowsAsync<ProviderInvocationException>(async () =>
            await CollectAsync(service.StreamAsync(
                Requirements, Request(), UsagePolicyMode.FreeOnly, CancellationToken.None)));

        Assert.True(exception.IsDeferrableRateLimit);
        Assert.Equal(TimeSpan.FromSeconds(75), exception.RetryAfter);
        Assert.Equal(0, fallback.InvocationCount);
    }

    [Fact]
    public async Task PartialOutputPreventsFallbackEvenWhenAdapterMisclassifiesLaterFailureAsPreDispatch()
    {
        var primary = new StubProvider("provider-a", ReturnThenThrow(
            "partial output",
            Failure("provider-a", ProviderDispatchState.NotDispatched, ProviderInvocationFailureKind.Transient)));
        var fallback = new StubProvider("provider-b", Return("duplicate result"));
        var service = CreateService([primary, fallback]);
        var chunks = new List<string>();

        await Assert.ThrowsAsync<ProviderInvocationException>(async () =>
        {
            await foreach (var chunk in service.StreamAsync(
                Requirements, Request(), UsagePolicyMode.FreeOnly, CancellationToken.None))
                chunks.Add(chunk);
        });

        Assert.Equal(["partial output"], chunks);
        Assert.Equal(0, fallback.InvocationCount);
    }

    [Fact]
    public async Task UnclassifiedFailureDoesNotTriggerFallback()
    {
        var primary = new StubProvider("provider-a", Throw(new InvalidOperationException("unknown outcome")));
        var fallback = new StubProvider("provider-b", Return("must not run"));
        var service = CreateService([primary, fallback]);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.StreamAsync(
                Requirements, Request(), UsagePolicyMode.FreeOnly, CancellationToken.None)));

        Assert.Equal(0, fallback.InvocationCount);
    }

    [Fact]
    public async Task GenericLocalTaskDoesNotPickUpConnectedCloudCandidatesFromSessionConsent()
    {
        var local = Candidate("provider-a", "model-a", CostClass.FreeVerified);
        var cloud = Candidate("provider-b", "model-b", CostClass.FreeVerified) with
        {
            Origin = ProviderCandidateOrigin.ConnectedAccount
        };
        var catalog = new FixedCatalog([local, cloud]);
        var router = new RecordingRouter();
        var service = new LocalTaskExecutionService(
            catalog,
            router,
            new ProviderInvocationCoordinator(new ProviderRegistry(), new InMemoryApprovalService()));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(service.StreamAsync(
                Requirements, Request(), UsagePolicyMode.FreeOnly, CancellationToken.None)));

        Assert.Equal(new[] { "provider-a" }, router.CandidateProviderIds);
    }

    [Fact]
    public async Task UnknownAndPaidCandidatesAreNeverIncludedInFreeOnlyFallbacks()
    {
        var free = new StubProvider("provider-free", Return("free"));
        var unknown = new StubProvider("provider-unknown", Return("unknown must not run"));
        var paid = new StubProvider("provider-paid", Return("paid must not run"));
        var catalog = new FixedCatalog([
            Candidate("provider-free", "model-free", CostClass.FreeVerified),
            Candidate("provider-unknown", "model-unknown", CostClass.Unknown),
            Candidate("provider-paid", "model-paid", CostClass.Paid)
        ]);
        var service = CreateService([free, unknown, paid], catalog);

        var chunks = await CollectAsync(service.StreamAsync(
            Requirements, Request(), UsagePolicyMode.FreeOnly, CancellationToken.None));

        Assert.Equal(["free"], chunks);
        Assert.Equal(0, unknown.InvocationCount);
        Assert.Equal(0, paid.InvocationCount);
    }

    private static LocalTaskExecutionService CreateService(
        IReadOnlyList<StubProvider> providers,
        FixedCatalog? catalog = null)
    {
        var registry = new ProviderRegistry();
        foreach (var provider in providers)
            registry.Register(provider);
        return new LocalTaskExecutionService(
            catalog ?? new FixedCatalog(providers.Select(provider =>
                Candidate(provider.ProviderId, $"model-{provider.ProviderId[^1]}", CostClass.FreeVerified)).ToArray()),
            new DefaultProviderRouter(),
            new ProviderInvocationCoordinator(registry, new InMemoryApprovalService()));
    }

    private static ProviderRequest Request() => new("model-a", "", "prompt", [], 64);

    private static ProviderCandidate Candidate(string providerId, string modelId, CostClass costClass)
    {
        if (costClass == CostClass.FreeVerified)
        {
            return new ProviderCandidate(
                new ModelDescriptor(providerId, modelId, modelId,
                    new ModelCapabilities(true, true, true, false, false, false, 8_000), costClass),
                ProviderHealth.Available, CredentialAvailable: true, UserEnabled: true,
                CapabilityFit: true, RemainingQuota: null, QuotaConfidence.Unknown)
            {
                Origin = ProviderCandidateOrigin.LocalEndpoint
            };
        }

        var now = DateTimeOffset.UtcNow;
        var entitlement = costClass == CostClass.Paid ? EntitlementState.Paid : EntitlementState.Unknown;
        var billing = costClass == CostClass.Paid ? BillingState.PayAsYouGo : BillingState.Unknown;
        var account = new ProviderAccount(Guid.NewGuid(), providerId, "Test account",
            ProviderAuthKind.ApiKey, ProviderConnectionState.Connected,
            entitlement, billing, "vault-ref-123", now.AddDays(-1), now, now.AddMinutes(-1));
        return new ProviderCandidate(
            new ModelDescriptor(providerId, modelId, modelId,
                new ModelCapabilities(true, true, true, false, false, false, 8_000), costClass),
            ProviderHealth.Available, CredentialAvailable: true, UserEnabled: true,
            CapabilityFit: true, RemainingQuota: null, QuotaConfidence.Unknown)
        {
            Origin = ProviderCandidateOrigin.ConnectedAccount,
            Account = account
        };
    }

    private static ProviderInvocationException Failure(
        string providerId,
        ProviderDispatchState dispatchState,
        ProviderInvocationFailureKind kind) =>
        new(providerId, dispatchState, kind, "test_failure", "A test provider failure occurred.");

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<string> stream)
    {
        var chunks = new List<string>();
        await foreach (var chunk in stream)
            chunks.Add(chunk);
        return chunks;
    }

    private static async IAsyncEnumerable<string> Return(
        string text, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return text;
    }

    private static async IAsyncEnumerable<string> Throw(
        Exception exception, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
        yield break;
    }

    private static async IAsyncEnumerable<string> ReturnThenThrow(
        string text,
        Exception exception,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return text;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
        yield break;
    }

    private sealed class FixedCatalog(IReadOnlyList<ProviderCandidate> candidates) : IProviderCandidateCatalog
    {
        public Func<ProviderCandidate, bool> DispatchAuthorization { get; set; } = _ => true;

        public Task<IReadOnlyList<ProviderCandidate>> GetCandidatesAsync(
            TaskRequirements requirements, CancellationToken cancellationToken) =>
            Task.FromResult(candidates);

        public bool IsCandidateDispatchAuthorized(ProviderCandidate candidate) =>
            DispatchAuthorization(candidate);
    }

    private sealed class RecordingRouter : IProviderRouter
    {
        public IReadOnlyList<string> CandidateProviderIds { get; private set; } = [];

        public RoutingPlan Plan(
            TaskRequirements requirements,
            IReadOnlyList<ProviderCandidate> candidates,
            UsagePolicyMode policy)
        {
            CandidateProviderIds = candidates.Select(candidate => candidate.Model.ProviderId).ToArray();
            return new RoutingPlan(policy, [], [], [], "Test routing plan.");
        }

        public RoutingDecision Select(
            TaskRequirements requirements,
            IReadOnlyList<ProviderCandidate> candidates,
            UsagePolicyMode policy) =>
            new(null, null, [], "No route selected by the test router.", false);
    }

    private sealed class StubProvider(
        string providerId,
        Func<ProviderRequest, CancellationToken, IAsyncEnumerable<string>> stream,
        ProviderHealth health = ProviderHealth.Available) : IAiProvider
    {
        public StubProvider(
            string providerId,
            IAsyncEnumerable<string> stream,
            ProviderHealth health = ProviderHealth.Available)
            : this(providerId, (_, _) => stream, health)
        {
        }

        public string ProviderId { get; } = providerId;
        public bool IsLocalEndpoint => true;
        public int InvocationCount { get; private set; }
        public string? LastModelId { get; private set; }
        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication => [];

        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDescriptor>>([]);

        public Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderStatus(health, DateTimeOffset.UtcNow, null));

        public IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request, CancellationToken cancellationToken)
        {
            InvocationCount++;
            LastModelId = request.ModelId;
            return stream(request, cancellationToken);
        }
    }
}
