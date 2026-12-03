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
    [Fact]
    public async Task WorkspaceEditApprovalRemainsAvailableForExplicitApplyUntilConsumed()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryApprovalService(clock);
        var inbox = new ApprovalInboxService(store);
        var expires = clock.GetUtcNow().AddMinutes(10);
        const string target = "github:12345/octo/example;worktree=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;commit=0123456789abcdef0123456789abcdef01234567;checkpoint=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string summary = "Workspace edit proposal: Add a file.";
        var kind = ProposedActionKind.ModifyWorkspaceFiles;
        var action = new ProposedAction(
            Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expires), expires);
        await store.RequestApprovalAsync(action, CancellationToken.None);
        await inbox.ApproveAsync(action.Id, CancellationToken.None);

        var approved = Assert.Single(await inbox.GetApprovedWorkspaceEditsAsync(CancellationToken.None));
        Assert.Equal(action.Id, approved.ActionId);
        Assert.Equal(ApprovalState.Approved, approved.State);
        Assert.Empty(await inbox.GetPendingAsync(CancellationToken.None));

        Assert.True(await store.TryConsumeApprovedAsync(action.Id, action.ActionHash, CancellationToken.None));
        Assert.Empty(await inbox.GetApprovedWorkspaceEditsAsync(CancellationToken.None));
        var terminal = Assert.Single(await inbox.GetTerminalWorkspaceEditsAsync(CancellationToken.None));
        Assert.Equal(ApprovalState.Executed, terminal.State);
    }

    [Fact]
    public async Task ExpiredApprovedWorkspaceEditMovesToTerminalCleanupQueue()
    {
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryApprovalService(clock);
        var inbox = new ApprovalInboxService(store);
        var expires = clock.GetUtcNow().AddMinutes(1);
        const string target = "github:12345/octo/example;worktree=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;commit=0123456789abcdef0123456789abcdef01234567;checkpoint=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string summary = "Workspace edit proposal: Add a file.";
        var kind = ProposedActionKind.ModifyWorkspaceFiles;
        var action = new ProposedAction(
            Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expires), expires);
        await store.RequestApprovalAsync(action, CancellationToken.None);
        await inbox.ApproveAsync(action.Id, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Empty(await inbox.GetApprovedWorkspaceEditsAsync(CancellationToken.None));
        var expired = Assert.Single(await inbox.GetTerminalWorkspaceEditsAsync(CancellationToken.None));
        Assert.Equal(ApprovalState.Expired, expired.State);
    }

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

}
