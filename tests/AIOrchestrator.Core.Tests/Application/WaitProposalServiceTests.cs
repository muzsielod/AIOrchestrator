using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class WaitProposalServiceTests
{
    [Fact]
    public void BindingSuggestionUsesHostTaskAndCheckpointIdentity()
    {
        var taskId = Guid.NewGuid();
        var checkpoint = Guid.NewGuid().ToString("N");
        var suggestion = new LlmWaitSuggestion(TimeSpan.FromMinutes(2), "Wait for the rate limit to reset.");

        var proposal = WaitProposalService.BindSuggestion(
            suggestion, taskId, WaitReason.ProviderRateLimit, "ollama-local:daemon", checkpoint);

        Assert.Equal(taskId, proposal.TaskId);
        Assert.Equal(checkpoint, proposal.CheckpointReferenceId);
        Assert.Equal("ollama-local:daemon", proposal.DependencyId);
        Assert.Equal(TimeSpan.FromMinutes(2), proposal.SuggestedDelay);
    }

    [Fact]
    public async Task ScheduleIsCreatedOnlyWhenAcceptIsCalledAndUsesModelSuggestedDelay()
    {
        var store = new RecordingWaitingTaskStore();
        var service = new WaitProposalService(store);
        var now = DateTimeOffset.UtcNow;
        var proposal = Proposal(TimeSpan.FromMinutes(3));

        var retryAt = await service.AcceptAsync(proposal, CancellationToken.None);

        Assert.NotNull(store.Request);
        Assert.Equal(proposal.TaskId, store.Request!.TaskId);
        Assert.Equal(proposal.DependencyId, store.Request.DependencyId);
        Assert.Equal(proposal.CheckpointReferenceId, store.Request.CheckpointReferenceId);
        Assert.Equal(retryAt, store.Request.NextCheckAt);
        Assert.Equal(retryAt, store.Request.ExpectedAvailableAt);
        Assert.Equal(20, store.Request.MaximumAttempts);
        Assert.Equal("user_accepted_llm_wait", store.Request.DiagnosticCode);
        Assert.InRange(retryAt, now.AddMinutes(2).AddSeconds(59), now.AddMinutes(3).AddSeconds(2));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(604801)]
    public void DelayOutsideAllowedWindowIsRejected(long seconds)
    {
        var proposal = Proposal(TimeSpan.FromSeconds(seconds));
        Assert.Throws<ArgumentOutOfRangeException>(() => WaitProposalService.CalculateRetryAt(proposal));
    }

    [Fact]
    public void MissingCheckpointReferenceIsRejected()
    {
        var proposal = Proposal(TimeSpan.FromMinutes(1)) with { CheckpointReferenceId = "not-a-guid" };
        Assert.Throws<ArgumentException>(() => WaitProposalService.CalculateRetryAt(proposal));
    }

    [Fact]
    public void EmptyExplanationIsRejected()
    {
        var proposal = Proposal(TimeSpan.FromMinutes(1)) with { Explanation = " " };
        Assert.Throws<ArgumentException>(() => WaitProposalService.CalculateRetryAt(proposal));
    }

    private static WaitProposal Proposal(TimeSpan delay) => new(
        Guid.NewGuid(), WaitReason.ProviderRateLimit, "ollama-local:daemon", delay,
        Guid.NewGuid().ToString("N"), "The model suggests waiting for the dependency to recover.");

    private sealed class RecordingWaitingTaskStore : IWaitingTaskStore
    {
        public WaitScheduleRequest? Request { get; private set; }
        public Task ScheduleAsync(WaitScheduleRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<WaitingTask>> GetRecentAsync(int maximumCount, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WaitingTask>>(Array.Empty<WaitingTask>());
        public Task<IReadOnlyList<WaitingTask>> GetDueAsync(DateTimeOffset now, int maximumCount, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WaitingTask>>(Array.Empty<WaitingTask>());
        public Task<bool> TryAcquireResumeLeaseAsync(Guid waitId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task MarkReadyAsync(Guid waitId, DateTimeOffset nextCheckAt, string? diagnosticCode, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkResumingAsync(Guid waitId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CompleteAsync(Guid waitId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CancelAsync(Guid waitId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task FailAsync(Guid waitId, string diagnosticCode, bool needsAttention, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
