using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Core.Approvals;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class ApprovalInboxServiceTests
{
    [Fact]
    public async Task InboxListsAndRecordsExplicitApprovalDecision()
    {
        var store = new InMemoryApprovalService();
        var inbox = new ApprovalInboxService(store);
        var expires = DateTimeOffset.UtcNow.AddMinutes(2);
        const string target = "provider/model";
        const string summary = "Run a paid model request";
        var kind = ProposedActionKind.PaidProviderCall;
        var action = new ProposedAction(
            Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expires), expires);
        await store.RequestApprovalAsync(action, CancellationToken.None);

        var pending = await inbox.GetPendingAsync(CancellationToken.None);
        var request = Assert.Single(pending);
        Assert.Equal(target, request.Target);
        Assert.Equal(summary, request.Summary);

        var decision = await inbox.ApproveAsync(action.Id, CancellationToken.None);
        Assert.Equal(ApprovalState.Approved, decision.State);
        Assert.Empty(await inbox.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RejectedApprovalCannotBeReapproved()
    {
        var store = new InMemoryApprovalService();
        var inbox = new ApprovalInboxService(store);
        var expires = DateTimeOffset.UtcNow.AddMinutes(2);
        const string target = "provider/model";
        const string summary = "Run a paid model request";
        var kind = ProposedActionKind.PaidProviderCall;
        var action = new ProposedAction(
            Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expires), expires);
        await store.RequestApprovalAsync(action, CancellationToken.None);

        var decision = await inbox.RejectAsync(action.Id, CancellationToken.None);

        Assert.Equal(ApprovalState.Rejected, decision.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inbox.ApproveAsync(action.Id, CancellationToken.None));
    }

}
