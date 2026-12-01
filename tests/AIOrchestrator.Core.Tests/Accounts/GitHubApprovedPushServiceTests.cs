using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubApprovedPushServiceTests
{
    private static readonly GitHubLocalPushProposal Proposal = new(
        "0123456789abcdef0123456789abcdef",
        456,
        "example-org/project",
        "https://github.com/example-org/project.git",
        "feature/approved",
        "abcdef0123456789abcdef0123456789abcdef01",
        "Add approved feature",
        "1111111111111111111111111111111111111111");

    [Fact]
    public async Task PushApprovalBindsCommitRemoteTipAndCanExecuteOnlyOnce()
    {
        var context = new FakeContext();
        var operations = new FakeOperations(Proposal);
        var approvals = new InMemoryApprovalService();
        var service = new GitHubApprovedPushService(context, operations, approvals);

        var pending = await service.RequestApprovalAsync(
            Proposal.WorktreeId, Proposal.BranchName, CancellationToken.None);

        Assert.Equal(ApprovalState.Pending, pending.State);
        Assert.Equal(ProposedActionKind.PushCommit, pending.ActionKind);
        Assert.Equal(Proposal.RepositoryFullName, pending.Target);
        var summary = GitHubApprovedPushService.FormatApprovalSummary(pending);
        Assert.Contains(Proposal.CommitSha, summary);
        Assert.Contains(Proposal.BranchName, summary);
        Assert.Contains(Proposal.ExpectedRemoteSha!, summary);
        Assert.Equal(1, operations.PrepareCount);
        Assert.Equal(0, operations.ExecuteCount);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(pending, CancellationToken.None));
        Assert.Equal(0, operations.ExecuteCount);

        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        var result = await service.ExecuteApprovedAsync(approved, CancellationToken.None);

        Assert.True(result.RemoteHeadVerified);
        Assert.Equal(1, operations.ExecuteCount);
        Assert.Equal(2, context.TokenValidationCount);
        Assert.False(await approvals.IsApprovedForExactActionAsync(
            pending.ActionId, pending.ActionHash, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(1, operations.ExecuteCount);
    }

    [Fact]
    public async Task RepositoryChangeAfterApprovalBlocksPushAndConsumesApproval()
    {
        var context = new FakeContext();
        var operations = new FakeOperations(Proposal);
        var approvals = new InMemoryApprovalService();
        var service = new GitHubApprovedPushService(context, operations, approvals);
        var pending = await service.RequestApprovalAsync(
            Proposal.WorktreeId, Proposal.BranchName, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        context.Selection = context.Selection! with { FullName = "example-org/other" };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));

        Assert.Equal(0, operations.ExecuteCount);
        Assert.Equal(1, context.TokenValidationCount);
        Assert.False(await approvals.IsApprovedForExactActionAsync(
            pending.ActionId, pending.ActionHash, CancellationToken.None));
    }

    [Fact]
    public async Task TokenValidationFailureConsumesTheOneUseApprovalBeforePush()
    {
        var context = new FakeContext { FailTokenValidationOnCall = 2 };
        var operations = new FakeOperations(Proposal);
        var approvals = new InMemoryApprovalService();
        var service = new GitHubApprovedPushService(context, operations, approvals);
        var pending = await service.RequestApprovalAsync(
            Proposal.WorktreeId, Proposal.BranchName, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));

        Assert.Equal(0, operations.ExecuteCount);
        Assert.False(await approvals.IsApprovedForExactActionAsync(
            pending.ActionId, pending.ActionHash, CancellationToken.None));
    }

    [Fact]
    public async Task TamperedPushProposalIsRejectedBeforeRemoteExecution()
    {
        var context = new FakeContext();
        var operations = new FakeOperations(Proposal);
        var approvals = new InMemoryApprovalService();
        var service = new GitHubApprovedPushService(context, operations, approvals);
        var pending = await service.RequestApprovalAsync(
            Proposal.WorktreeId, Proposal.BranchName, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        var tampered = approved with
        {
            Summary = System.Text.Json.JsonSerializer.Serialize(Proposal with { BranchName = "main" })
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ExecuteApprovedAsync(tampered, CancellationToken.None));
        Assert.Equal(0, operations.ExecuteCount);
    }

    [Fact]
    public async Task RemotePreconditionFailureDoesNotReuseConsumedApproval()
    {
        var context = new FakeContext();
        var operations = new FakeOperations(Proposal) { FailExecute = true };
        var approvals = new InMemoryApprovalService();
        var service = new GitHubApprovedPushService(context, operations, approvals);
        var pending = await service.RequestApprovalAsync(
            Proposal.WorktreeId, Proposal.BranchName, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.False(await approvals.IsApprovedForExactActionAsync(
            pending.ActionId, pending.ActionHash, CancellationToken.None));
        Assert.Equal(1, operations.ExecuteCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(1, operations.ExecuteCount);
    }

    private sealed class FakeContext : IGitHubPullRequestContext
    {
        public GitHubRepositorySelection? Selection { get; set; } =
            new(123, 456, "example-org/project", "main", false, DateTimeOffset.UtcNow);
        public int TokenValidationCount { get; private set; }
        public int FailTokenValidationOnCall { get; init; } = int.MaxValue;

        public Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Selection);

        public Task<string> GetValidatedAccessTokenForRepositoryWriteAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TokenValidationCount++;
            if (TokenValidationCount == FailTokenValidationOnCall) throw new HttpRequestException("Temporary identity validation failure.");
            return Task.FromResult("valid-token");
        }
    }

    private sealed class FakeOperations(GitHubLocalPushProposal proposal) : IGitHubLocalPushOperations
    {
        public int PrepareCount { get; private set; }
        public int ExecuteCount { get; private set; }
        public bool FailExecute { get; init; }

        public Task<GitHubLocalPushProposal> PreparePushAsync(
            string worktreeId, string branchName, string accessToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrepareCount++;
            Assert.Equal(proposal.WorktreeId, worktreeId);
            Assert.Equal(proposal.BranchName, branchName);
            Assert.Equal("valid-token", accessToken);
            return Task.FromResult(proposal);
        }

        public Task<GitHubLocalPushResult> ExecuteApprovedPushAsync(
            GitHubLocalPushProposal approved, string accessToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExecuteCount++;
            Assert.Equal(proposal, approved);
            Assert.Equal("valid-token", accessToken);
            if (FailExecute)
                throw new InvalidOperationException("The remote branch changed after approval.");
            return Task.FromResult(new GitHubLocalPushResult(
                proposal.RepositoryFullName, proposal.BranchName, proposal.CommitSha,
                proposal.CommitSha, RemoteHeadVerified: true));
        }
    }
}
