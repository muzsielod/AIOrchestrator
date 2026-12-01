using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Providers;
using AIOrchestrator.Core.Routing;
using Xunit;

namespace AIOrchestrator.Core.Tests.Execution;

public sealed class ProviderInvocationCoordinatorTests
{
    [Fact]
    public async Task PaidRoute_DoesNotInvokeProviderWithoutApproval()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var coordinator = new ProviderInvocationCoordinator(registry, new InMemoryApprovalService());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(coordinator.StreamAsync(
                PaidRoute(), Candidate(CostClass.Paid), UsagePolicyMode.AskBeforePaid, Request(), CreateAction(), CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task PaidRoute_InvokesOnlyAfterExactApproval()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var approvals = new InMemoryApprovalService();
        var coordinator = new ProviderInvocationCoordinator(registry, approvals);
        var action = CreateAction();

        await approvals.RequestApprovalAsync(action, CancellationToken.None);
        await approvals.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);

        var chunks = await CollectAsync(coordinator.StreamAsync(
            PaidRoute(), Candidate(CostClass.Paid), UsagePolicyMode.AskBeforePaid, Request(), action, CancellationToken.None));

        Assert.Equal(["hello"], chunks);
        Assert.True(provider.WasInvoked);
    }

    [Fact]
    public async Task PaidRoute_RejectsApprovalForDifferentTarget()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var coordinator = new ProviderInvocationCoordinator(registry, new InMemoryApprovalService());
        var wrongTarget = CreateAction() with { Target = "other/model" };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(coordinator.StreamAsync(
                PaidRoute(), Candidate(CostClass.Paid), UsagePolicyMode.AskBeforePaid, Request(), wrongTarget, CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task FreeOnlyPolicyBlocksPaidRouteEvenIfCallerClaimsNoApprovalNeeded()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var coordinator = new ProviderInvocationCoordinator(registry, new InMemoryApprovalService());
        var route = PaidRoute() with { RequiresPaidApproval = false };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await CollectAsync(coordinator.StreamAsync(route, Candidate(CostClass.Paid),
                UsagePolicyMode.FreeOnly, Request(), null, CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    [Fact]
    public async Task RouteAndRequestModelMustMatch()
    {
        var provider = new StubProvider();
        var registry = new ProviderRegistry();
        registry.Register(provider);
        var coordinator = new ProviderInvocationCoordinator(registry, new InMemoryApprovalService());
        var route = PaidRoute() with { RequiresPaidApproval = false };

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(coordinator.StreamAsync(
                route, Candidate(CostClass.Paid), UsagePolicyMode.AskBeforePaid, Request("different"), null, CancellationToken.None)));
        Assert.False(provider.WasInvoked);
    }

    private static RoutingDecision PaidRoute() =>
        new("provider", "model", [], "approval required", true);

    private static ProviderRequest Request(string model = "model") =>
        new(model, "system", "prompt", [], 100);

    private static ProviderCandidate Candidate(CostClass costClass)
    {
        var now = DateTimeOffset.UtcNow;
        var account = new ProviderAccount(Guid.NewGuid(), "provider", "Test account",
            ProviderAuthKind.ApiKey, ProviderConnectionState.Connected,
            EntitlementState.Paid, BillingState.PayAsYouGo,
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

    private sealed class StubProvider : IAiProvider
    {
        public bool WasInvoked { get; private set; }
        public string ProviderId => "provider";
        public IReadOnlyList<ProviderAuthOption> SupportedAuthentication => [];

        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDescriptor>>([]);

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
