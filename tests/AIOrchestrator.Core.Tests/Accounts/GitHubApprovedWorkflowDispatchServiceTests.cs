using System.Net;
using System.Text;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Infrastructure.GitHub;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubApprovedWorkflowDispatchServiceTests
{
    [Fact]
    public async Task DispatchRequiresExactApprovalAndCanExecuteOnlyOnce()
    {
        var context = new FakeContext();
        var approvals = new InMemoryApprovalService();
        var writes = 0;
        using var client = new GitHubAppRepositoryClient(new StubHandler(request =>
        {
            Interlocked.Increment(ref writes);
            Assert.Equal(HttpMethod.Post, request.Method);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        var service = new GitHubApprovedWorkflowDispatchService(context, client, approvals);

        var pending = await service.RequestApprovalAsync(".github/workflows/ci.yml", "feature/run", CancellationToken.None);
        Assert.Equal(ApprovalState.Pending, pending.State);
        Assert.Equal(ProposedActionKind.DispatchWorkflow, pending.ActionKind);
        Assert.Contains("ci.yml", GitHubApprovedWorkflowDispatchService.FormatApprovalSummary(pending));
        Assert.Equal(0, writes);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(pending, CancellationToken.None));
        Assert.Equal(0, writes);

        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        await service.ExecuteApprovedAsync(approved, CancellationToken.None);
        Assert.Equal(1, writes);
        Assert.Equal(1, context.TokenValidationCount);
        Assert.False(await approvals.IsApprovedForExactActionAsync(pending.ActionId, pending.ActionHash, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task ChangedRepositoryAfterApprovalBlocksDispatch()
    {
        var context = new FakeContext();
        var approvals = new InMemoryApprovalService();
        var writes = 0;
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ =>
        {
            writes++;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        var service = new GitHubApprovedWorkflowDispatchService(context, client, approvals);
        var pending = await service.RequestApprovalAsync(".github/workflows/ci.yml", "main", CancellationToken.None);
        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        context.Selection = context.Selection! with { FullName = "example-org/other" };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(0, writes);
        Assert.Equal(0, context.TokenValidationCount);
    }

    [Fact]
    public async Task InvalidProposalIsNotPersisted()
    {
        var context = new FakeContext();
        var approvals = new InMemoryApprovalService();
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => throw new InvalidOperationException()));
        var service = new GitHubApprovedWorkflowDispatchService(context, client, approvals);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestApprovalAsync("../workflow.yml", "main", CancellationToken.None));
        Assert.Empty(await approvals.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task TokenValidationFailureConsumesApprovalWithoutDispatch()
    {
        var context = new FakeContext { FailTokenValidationOnCall = 2 };
        var approvals = new InMemoryApprovalService();
        var writes = 0;
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ =>
        {
            writes++;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        var service = new GitHubApprovedWorkflowDispatchService(context, client, approvals);
        var pending = await service.RequestApprovalAsync(".github/workflows/ci.yml", "main", CancellationToken.None);
        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(0, writes);
        Assert.False(await approvals.IsApprovedForExactActionAsync(pending.ActionId, pending.ActionHash, CancellationToken.None));
    }

    private sealed class FakeContext : IGitHubWorkflowDispatchContext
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
            if (TokenValidationCount == FailTokenValidationOnCall)
                throw new HttpRequestException("Temporary identity validation failure.");
            return Task.FromResult("valid-token");
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
