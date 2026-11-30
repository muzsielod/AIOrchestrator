using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class WaitResumeAttentionTests
{
    [Fact]
    public async Task IndeterminateResumeIsMovedToNeedsAttentionWithoutRetry()
    {
        var waiting = new WaitingTask(Guid.NewGuid(), Guid.NewGuid(), WaitReason.ProviderUnavailable,
            "ollama-local:daemon", null, DateTimeOffset.UtcNow, 0, 3, WaitState.Waiting,
            Guid.NewGuid().ToString("N"), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var store = new RecordingWaitingTaskStore(waiting);
        var coordinator = new WaitResumeCoordinator(store, new AvailableProbe(),
            new IndeterminateResumer());

        Assert.Equal(1, await coordinator.ProcessDueAsync(DateTimeOffset.UtcNow, 1, CancellationToken.None));

        Assert.Equal(WaitState.NeedsAttention, store.FailedState);
        Assert.True(store.NeedsAttention);
        Assert.Equal("resume_outcome_indeterminate", store.DiagnosticCode);
        Assert.Equal(0, store.MarkReadyCount);
    }

    private sealed class AvailableProbe : IWaitDependencyProbe
    {
        public Task<DependencyProbeResult> CheckAsync(WaitingTask waitingTask, CancellationToken cancellationToken) =>
            Task.FromResult(new DependencyProbeResult(DependencyAvailability.Available, null, null));
    }

    private sealed class IndeterminateResumer : IWaitingTaskResumer
    {
        public Task ResumeAsync(WaitingTask waitingTask, CancellationToken cancellationToken) =>
            throw new ResumeRequiresAttentionException("sensitive exception details are not persisted");
    }

    private sealed class RecordingWaitingTaskStore(WaitingTask item) : IWaitingTaskStore
    {
        public WaitState? FailedState { get; private set; }
        public bool NeedsAttention { get; private set; }
        public string? DiagnosticCode { get; private set; }
        public int MarkReadyCount { get; private set; }

        public Task ScheduleAsync(WaitScheduleRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<WaitingTask>> GetRecentAsync(int maximumCount, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<WaitingTask>>([item]);
        public Task<IReadOnlyList<WaitingTask>> GetDueAsync(DateTimeOffset now, int maximumCount, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WaitingTask>>([item]);
        public Task<bool> TryAcquireResumeLeaseAsync(Guid waitId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            Task.FromResult(true);
        public Task MarkReadyAsync(Guid waitId, DateTimeOffset nextCheckAt, string? diagnosticCode, CancellationToken cancellationToken)
        {
            MarkReadyCount++;
            return Task.CompletedTask;
        }
        public Task MarkResumingAsync(Guid waitId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CompleteAsync(Guid waitId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CancelAsync(Guid waitId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task FailAsync(Guid waitId, string diagnosticCode, bool needsAttention, CancellationToken cancellationToken)
        {
            FailedState = needsAttention ? WaitState.NeedsAttention : WaitState.Failed;
            NeedsAttention = needsAttention;
            DiagnosticCode = diagnosticCode;
            return Task.CompletedTask;
        }
    }
}
