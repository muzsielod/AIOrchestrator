using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using AIOrchestrator.Core.Security;
using Xunit;

namespace AIOrchestrator.Core.Tests.Execution;

public sealed class ProviderInvocationCoordinatorTests
{
    [Fact]
    public async Task LimitedFreeRoute_RefreshesQuotaImmediatelyBeforeDispatch()
    {
        var provider = new LimitedFreeStubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var now = DateTimeOffset.UtcNow;
        var account = new ProviderAccount(
            Guid.NewGuid(), provider.ProviderId, "Limited free account",
            ProviderAuthKind.ApiKey, ProviderConnectionState.Connected,
            EntitlementState.Free, BillingState.FreeAllowance,
            "limited-free-vault-ref", now.AddMinutes(-2), now, now.AddMinutes(-1));
        var candidate = new ProviderCandidate(
            new ModelDescriptor(provider.ProviderId, "free-model", "Limited free model",
                new ModelCapabilities(true, true, true, false, false, false, 8192),
                CostClass.FreeTierWithLimits),
            ProviderHealth.Available,
            CredentialAvailable: true,
            UserEnabled: true,
            CapabilityFit: true,
            RemainingQuota: 5,
            QuotaConfidence.Verified)
        {
            Origin = ProviderCandidateOrigin.ConnectedAccount,
            Account = account,
            QuotaEvidence = provider.Evidence(account, remaining: 5)
        };
        var accounts = new FakeAccountStore([account]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, new InMemoryApprovalService(), accounts, new FixedCredentialProbe(true));
        var route = new RoutingDecision(
            provider.ProviderId, "free-model", [], "verified free route", false);

        // A plan-time observation was positive, but the live quota is exhausted at dispatch.
        provider.RemainingQuota = 0;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(coordinator.StreamAsync(
                route, candidate, UsagePolicyMode.FreeOnly, Request("free-model"),
                null, CancellationToken.None)));

        Assert.Equal(1, provider.QuotaProbeCount);
        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task PaidRoute_DoesNotInvokeProviderWithoutApproval()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, new InMemoryApprovalService(), accounts, new FixedCredentialProbe(true));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(coordinator.StreamAsync(
                PaidRoute(), candidate, UsagePolicyMode.AskBeforePaid, Request(), CreateAction(), CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task CloudAdapterCannotUseCallerSuppliedLocalOriginToBypassAccountChecks()
    {
        var provider = new StubProvider(CostClass.FreeVerified);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var coordinator = new ProviderInvocationCoordinator(registry, new InMemoryApprovalService());
        var candidate = Candidate(
            CostClass.FreeVerified, EntitlementState.Free, BillingState.NoBillingMethod) with
        {
            Origin = ProviderCandidateOrigin.LocalEndpoint,
            Account = null
        };
        var route = new RoutingDecision("provider", "model", [], "claimed local route", false);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(coordinator.StreamAsync(
                route, candidate, UsagePolicyMode.FreeOnly, Request(), null, CancellationToken.None)));

        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task PaidRoute_InvokesOnlyAfterExactApprovalAndLiveCredentialCheck()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var approvals = new InMemoryApprovalService();
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var credentialProbe = new FixedCredentialProbe(true);
        var coordinator = new ProviderInvocationCoordinator(registry, approvals, accounts, credentialProbe);
        var action = CreateAction();

        await approvals.RequestApprovalAsync(action, CancellationToken.None);
        await approvals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);

        var chunks = await CollectAsync(coordinator.StreamAsync(
            PaidRoute(), candidate, UsagePolicyMode.AskBeforePaid, Request(), action, CancellationToken.None));

        Assert.Equal(["hello"], chunks);
        Assert.True(provider.WasInvoked);
        Assert.Equal(1, credentialProbe.ProbeCount);
    }

    [Fact]
    public async Task DisconnectedAccountAfterPlanningPreventsProviderInvocation()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var approvals = new InMemoryApprovalService();
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, approvals, accounts, new FixedCredentialProbe(true));
        var action = CreateAction();
        await approvals.RequestApprovalAsync(action, CancellationToken.None);
        await approvals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);
        await accounts.DeleteAsync(candidate.Account!.AccountId, CancellationToken.None);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(coordinator.StreamAsync(
                PaidRoute(), candidate, UsagePolicyMode.AskBeforePaid, Request(), action, CancellationToken.None)));

        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task RemovedCredentialAfterPlanningPreventsProviderInvocation()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var approvals = new InMemoryApprovalService();
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, approvals, accounts, new FixedCredentialProbe(false));
        var action = CreateAction();
        await approvals.RequestApprovalAsync(action, CancellationToken.None);
        await approvals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(coordinator.StreamAsync(
                PaidRoute(), candidate, UsagePolicyMode.AskBeforePaid, Request(), action, CancellationToken.None)));

        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task ReplacedCredentialReferenceAfterPlanningPreventsProviderInvocation()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var approvals = new InMemoryApprovalService();
        var candidate = Candidate(CostClass.Paid);
        var liveAccount = candidate.Account! with { SecretReferenceId = "replacement-vault-ref" };
        var accounts = new FakeAccountStore([liveAccount]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, approvals, accounts, new FixedCredentialProbe(true));
        var action = CreateAction();
        await approvals.RequestApprovalAsync(action, CancellationToken.None);
        await approvals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(coordinator.StreamAsync(
                PaidRoute(), candidate, UsagePolicyMode.AskBeforePaid, Request(), action, CancellationToken.None)));

        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task UndocumentedAuthenticationMethodPreventsProviderInvocation()
    {
        var provider = new StubProvider(CostClass.Paid, authenticationDocumented: false);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var action = CreateAction();
        var approvals = new InMemoryApprovalService();
        await approvals.RequestApprovalAsync(action, CancellationToken.None);
        await approvals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);
        var approvedCoordinator = new ProviderInvocationCoordinator(
            registry, approvals, accounts, new FixedCredentialProbe(true));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(approvedCoordinator.StreamAsync(
                PaidRoute(), candidate, UsagePolicyMode.AskBeforePaid, Request(), action, CancellationToken.None)));

        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task ReclassifiedCloudModelCannotUseStaleFreeVerifiedRoutingPlan()
    {
        var provider = new StubProvider(CostClass.Paid);
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var candidate = Candidate(
            CostClass.FreeVerified, EntitlementState.Free, BillingState.NoBillingMethod);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, new InMemoryApprovalService(), accounts, new FixedCredentialProbe(true));
        var freeRoute = new RoutingDecision("provider", "model", [], "previously free", false);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(coordinator.StreamAsync(
                freeRoute, candidate, UsagePolicyMode.FreeOnly, Request(), null, CancellationToken.None)));

        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task ModelRemovedFromCurrentCatalogCannotUseStaleRoutingPlan()
    {
        var provider = new StubProvider(CostClass.FreeVerified) { ModelAvailable = false };
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var candidate = Candidate(
            CostClass.FreeVerified, EntitlementState.Free, BillingState.NoBillingMethod);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, new InMemoryApprovalService(), accounts, new FixedCredentialProbe(true));
        var freeRoute = new RoutingDecision("provider", "model", [], "previously free", false);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CollectAsync(coordinator.StreamAsync(
                freeRoute, candidate, UsagePolicyMode.FreeOnly, Request(), null, CancellationToken.None)));

        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task PaidRoute_RejectsApprovalForDifferentTarget()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, new InMemoryApprovalService(), accounts, new FixedCredentialProbe(true));
        var wrongTarget = CreateAction() with { Target = "other/model" };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(coordinator.StreamAsync(
                PaidRoute(), candidate, UsagePolicyMode.AskBeforePaid, Request(), wrongTarget, CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task FreeOnlyPolicyBlocksPaidRouteEvenIfCallerClaimsNoApprovalNeeded()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, new InMemoryApprovalService(), accounts, new FixedCredentialProbe(true));
        var route = PaidRoute() with { RequiresPaidApproval = false };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(coordinator.StreamAsync(route, candidate,
                UsagePolicyMode.FreeOnly, Request(), null, CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task RouteAndRequestModelMustMatch()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var candidate = Candidate(CostClass.Paid);
        var accounts = new FakeAccountStore([candidate.Account!]);
        var coordinator = new ProviderInvocationCoordinator(
            registry, new InMemoryApprovalService(), accounts, new FixedCredentialProbe(true));
        var route = PaidRoute() with { RequiresPaidApproval = false };

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(coordinator.StreamAsync(
                route, candidate, UsagePolicyMode.AskBeforePaid, Request("different"), null, CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    private static RoutingDecision PaidRoute() =>
        new("provider", "model", [], "approval required", true);

    private static ProviderRequest Request(string model = "model") =>
        new(model, "system", "prompt", [], 100);

    private static ProviderCandidate Candidate(
        CostClass costClass,
        EntitlementState entitlement = EntitlementState.Paid,
        BillingState billing = BillingState.PayAsYouGo)
    {
        var now = DateTimeOffset.UtcNow;
        var account = new ProviderAccount(Guid.NewGuid(), "provider", "Test account",
            ProviderAuthKind.ApiKey, ProviderConnectionState.Connected,
            entitlement, billing,
            "vault-ref-123", now.AddDays(-1), now, now.AddMinutes(-1));
        return new ProviderCandidate(
            new ModelDescriptor("provider", "model", "Test model",
                new ModelCapabilities(true, true, true, true, true, true, 10_000), costClass),
            ProviderHealth.Available, true, true, true, null, QuotaConfidence.Unknown)
        {
            Origin = ProviderCandidateOrigin.ConnectedAccount,
            Account = account
        };
    }

    private static ProposedAction CreateAction()
    {
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5);
        const string target = "provider/model";
        const string summary = "Invoke provider/model";
        return new ProposedAction(Guid.NewGuid(), ProposedActionKind.PaidProviderCall,
            target, summary, ActionFingerprint.Create(
                ProposedActionKind.PaidProviderCall, target, summary, expiry), expiry);
    }

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<string> stream)
    {
        var result = new List<string>();
        await foreach (var chunk in stream) result.Add(chunk);
        return result;
    }

    private sealed class FakeAccountStore(IEnumerable<ProviderAccount> initial) : IProviderAccountStore
    {
        private readonly Dictionary<Guid, ProviderAccount> _accounts = initial.ToDictionary(x => x.AccountId);

        public Task<IReadOnlyList<ProviderAccount>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderAccount>>(_accounts.Values.ToArray());

        public Task<ProviderAccount?> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(_accounts.GetValueOrDefault(accountId));

        public Task SaveAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            _accounts[account.AccountId] = account;
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult(_accounts.Remove(accountId));
    }

    private sealed class FixedCredentialProbe(bool available) : IProviderCredentialAvailabilityProbe
    {
        public int ProbeCount { get; private set; }

        public Task<bool> IsAvailableAsync(ProviderAccount account, CancellationToken cancellationToken)
        {
            ProbeCount++;
            return Task.FromResult(available);
        }
    }

    private sealed class LimitedFreeStubProvider : IAiProvider, IProviderQuotaEvidenceSource
    {
        public int RemainingQuota { get; set; } = 5;
        public int QuotaProbeCount { get; private set; }
        public bool WasInvoked { get; private set; }
        public string ProviderId => "limited-free-provider";
        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication =>
        [
            new ProviderAuthOption(
                ProviderAuthKind.ApiKey, "Limited free API key", true,
                "https://provider.test/docs/authentication")
        ];

        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<ModelDescriptor> models =
            [
                new ModelDescriptor(ProviderId, "free-model", "Limited free model",
                    new ModelCapabilities(true, true, true, false, false, false, 8192),
                    CostClass.FreeTierWithLimits)
            ];
            return Task.FromResult(models);
        }

        public Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderStatus(
                ProviderHealth.Available, DateTimeOffset.UtcNow, null));

        public Task<ProviderQuotaEvidence?> GetQuotaEvidenceAsync(
            ProviderAccount account, string modelId, CancellationToken cancellationToken)
        {
            QuotaProbeCount++;
            return Task.FromResult<ProviderQuotaEvidence?>(
                Evidence(account, RemainingQuota) is var evidence && evidence.ModelId == modelId
                    ? evidence
                    : null);
        }

        public ProviderQuotaEvidence Evidence(ProviderAccount account, int remaining) =>
            new(account.AccountId, ProviderId, "free-model", remaining,
                QuotaConfidence.Verified, DateTimeOffset.UtcNow, null,
                "https://provider.test/docs/quota", true);

        public async IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            WasInvoked = true;
            await Task.Yield();
            yield return "should-not-run";
        }
    }

    private sealed class StubProvider(
        CostClass costClass = CostClass.Paid,
        bool authenticationDocumented = true) : IAiProvider
    {
        public bool WasInvoked { get; private set; }
        public bool ModelAvailable { get; set; } = true;
        public string ProviderId => "provider";
        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication =>
        [
            new ProviderAuthOption(
                ProviderAuthKind.ApiKey,
                "Test API key",
                authenticationDocumented,
                authenticationDocumented ? "https://provider.test/docs/authentication" : null)
        ];

        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<ModelDescriptor> models = ModelAvailable
                ?
                [
                    new ModelDescriptor("provider", "model", "Test model",
                        new ModelCapabilities(true, true, true, true, true, true, 10_000), costClass)
                ]
                : [];
            return Task.FromResult(models);
        }

        public Task<ProviderStatus> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderStatus(ProviderHealth.Available, DateTimeOffset.UtcNow, null));

        public async IAsyncEnumerable<string> StreamAsync(
            ProviderRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            WasInvoked = true;
            await Task.Yield();
            yield return "hello";
        }
    }
}
