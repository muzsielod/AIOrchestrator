using AIOrchestrator.Core.Approvals;
using Xunit;

namespace AIOrchestrator.Core.Tests.Approvals;

public sealed class ApprovalServiceTests
{
    [Fact]
    public async Task RequestApproval_RejectsTamperedFingerprint()
    {
        var service = new InMemoryApprovalService();
        var action = CreateAction() with { Summary = "Tampered summary" };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestApprovalAsync(action, CancellationToken.None));
    }

    [Fact]
    public async Task Approval_IsBoundToExactActionAndCanOnlyBeDecidedOnce()
    {
        var service = new InMemoryApprovalService();
        var action = CreateAction();
        var pending = await service.RequestApprovalAsync(action, CancellationToken.None);

        Assert.Equal(ApprovalState.Pending, pending.State);
        Assert.False(await service.IsApprovedForExactActionAsync(
            action.Id, action.ActionHash, CancellationToken.None));

        var approved = await service.DecideAsync(
            action.Id, ApprovalState.Approved, CancellationToken.None);

        Assert.Equal(ApprovalState.Approved, approved.State);
        Assert.True(await service.IsApprovedForExactActionAsync(
            action.Id, action.ActionHash, CancellationToken.None));
        Assert.False(await service.IsApprovedForExactActionAsync(
            action.Id, new string('0', 64), CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DecideAsync(action.Id, ApprovalState.Rejected, CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredApprovalCannotBeApprovedOrUsed()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var service = new InMemoryApprovalService(clock);
        var action = CreateAction(clock.GetUtcNow().AddMinutes(1));
        await service.RequestApprovalAsync(action, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(2));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None));
        Assert.False(await service.IsApprovedForExactActionAsync(
            action.Id, action.ActionHash, CancellationToken.None));
    }

    [Fact]
    public async Task ApprovedActionCanBeConsumedOnlyOnce()
    {
        var service = new InMemoryApprovalService();
        var action = CreateAction();
        await service.RequestApprovalAsync(action, CancellationToken.None);
        await service.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);
        Assert.True(await service.TryConsumeApprovedAsync(action.Id, action.ActionHash, CancellationToken.None));
        Assert.False(await service.TryConsumeApprovedAsync(action.Id, action.ActionHash, CancellationToken.None));
        Assert.False(await service.IsApprovedForExactActionAsync(action.Id, action.ActionHash, CancellationToken.None));
    }

    private static ProposedAction CreateAction(DateTimeOffset? expiresAt = null)
    {
        var expiry = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5);
        const string target = "provider/model";
        const string summary = "Run one model completion";
        return new ProposedAction(Guid.NewGuid(), ProposedActionKind.PaidProviderCall,
            target, summary, ActionFingerprint.Create(
                ProposedActionKind.PaidProviderCall, target, summary, expiry), expiry);
    }

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }
}
