using System.Net;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Infrastructure.GitHub;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubApprovedPullRequestServiceTests
{
    [Fact]
    public async Task PullRequestIsNotSentUntilExactApprovalAndCanBeExecutedOnlyOnce()
    {
        var context = new FakeContext();
        var approvals = new InMemoryApprovalService();
        var writes = 0;
        using var client = new GitHubAppRepositoryClient(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Interlocked.Increment(ref writes);
            return Json(HttpStatusCode.Created, """
                {
                  "number": 19,
                  "html_url": "https://github.com/example-org/project/pull/19",
                  "title": "Add feature",
                  "head": { "ref": "feature/approved" },
                  "base": { "ref": "main" }
                }
                """);
        }));
        var service = new GitHubApprovedPullRequestService(context, client, approvals);

        var pending = await service.RequestApprovalAsync("Add feature", "feature/approved", "", CancellationToken.None);
        Assert.Equal(ApprovalState.Pending, pending.State);
        Assert.Equal("example-org/project", pending.Target);
        Assert.Contains("main", GitHubApprovedPullRequestService.FormatApprovalSummary(pending));
        Assert.Equal(0, writes);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteApprovedAsync(pending, CancellationToken.None));
        Assert.Equal(0, writes);

        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        var created = await service.ExecuteApprovedAsync(approved, CancellationToken.None);

        Assert.Equal(19, created.Number);
        Assert.Equal(1, writes);
        Assert.Equal(1, context.TokenValidationCount);
        Assert.False(await approvals.IsApprovedForExactActionAsync(pending.ActionId, pending.ActionHash, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task ChangedRepositoryAfterApprovalBlocksRemoteWrite()
    {
        var context = new FakeContext();
        var approvals = new InMemoryApprovalService();
        var writes = 0;
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ =>
        {
            writes++;
            return Json(HttpStatusCode.Created, "{}");
        }));
        var service = new GitHubApprovedPullRequestService(context, client, approvals);
        var pending = await service.RequestApprovalAsync("Add feature", "feature/approved", "main", CancellationToken.None);
        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        context.Selection = context.Selection! with { FullName = "example-org/other" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Equal(0, writes);
        Assert.Equal(0, context.TokenValidationCount);
        Assert.False(await approvals.IsApprovedForExactActionAsync(pending.ActionId, pending.ActionHash, CancellationToken.None));
    }

    [Fact]
    public async Task TamperedApprovedDescriptorIsRejectedBeforeTokenValidation()
    {
        var context = new FakeContext();
        var approvals = new InMemoryApprovalService();
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => throw new InvalidOperationException()));
        var service = new GitHubApprovedPullRequestService(context, client, approvals);
        var pending = await service.RequestApprovalAsync("Add feature", "feature/approved", "main", CancellationToken.None);
        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);
        var tampered = approved with
        {
            Summary = JsonSerializer.Serialize(new GitHubPullRequestProposal("feature/other", "main", "Tampered"))
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExecuteApprovedAsync(tampered, CancellationToken.None));
        Assert.Equal(0, context.TokenValidationCount);
    }

    [Fact]
    public async Task CredentialValidationFailureStillConsumesTheOneUseApproval()
    {
        var context = new FakeContext { FailTokenValidation = true };
        var approvals = new InMemoryApprovalService();
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => throw new InvalidOperationException()));
        var service = new GitHubApprovedPullRequestService(context, client, approvals);
        var pending = await service.RequestApprovalAsync("Add feature", "feature/approved", "main", CancellationToken.None);
        var approved = await approvals.DecideAsync(pending.ActionId, ApprovalState.Approved, CancellationToken.None);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteApprovedAsync(approved, CancellationToken.None));
        Assert.Contains("one-use approval was consumed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await approvals.IsApprovedForExactActionAsync(pending.ActionId, pending.ActionHash, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidProposalIsNotPersisted()
    {
        var context = new FakeContext();
        var approvals = new InMemoryApprovalService();
        using var client = new GitHubAppRepositoryClient(new StubHandler(_ => throw new InvalidOperationException()));
        var service = new GitHubApprovedPullRequestService(context, client, approvals);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RequestApprovalAsync("Invalid", "../bad", "main", CancellationToken.None));
        Assert.Empty(await approvals.GetPendingAsync(CancellationToken.None));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FakeContext : IGitHubPullRequestContext
    {
        public GitHubRepositorySelection? Selection { get; set; } =
            new(123, 456, "example-org/project", "main", false, DateTimeOffset.UtcNow);
        public int TokenValidationCount { get; private set; }
        public bool FailTokenValidation { get; init; }

        public Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Selection);

        public Task<string> GetValidatedAccessTokenForRepositoryWriteAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TokenValidationCount++;
            if (FailTokenValidation) throw new HttpRequestException("Temporary identity validation failure.");
            return Task.FromResult("valid-token");
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
