using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class ProtectedCheckpointTaskResumerTests
{
    [Fact]
    public async Task RestoresDispatchesMarksCompleteDeletesAndClearsPayload()
    {
        var task = CreateWaitingTask();
        var payload = new byte[] { 1, 2, 3, 4 };
        var checkpoints = new FakeCheckpointStore(payload);
        var executions = new FakeExecutionStore(ResumeStartDisposition.Acquired);
        var executor = new RecordingExecutor();
        var resumer = new ProtectedCheckpointTaskResumer(checkpoints, executions, executor);

        await resumer.ResumeAsync(task, CancellationToken.None);

        Assert.Equal(task.TaskId, executor.TaskId);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, executor.Payload);
        Assert.True(executions.Completed);
        Assert.Equal(1, checkpoints.LoadCount);
        Assert.Equal(1, checkpoints.DeleteCount);
        Assert.All(checkpoints.LastLoaded!, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task CompletedExecutionOnlyRetriesCheckpointCleanup()
    {
        var task = CreateWaitingTask();
        var checkpoints = new FakeCheckpointStore([1, 2, 3]);
        var executions = new FakeExecutionStore(ResumeStartDisposition.AlreadyCompleted);
        var executor = new RecordingExecutor();
        var resumer = new ProtectedCheckpointTaskResumer(checkpoints, executions, executor);

        await resumer.ResumeAsync(task, CancellationToken.None);

        Assert.Equal(0, executor.CallCount);
        Assert.Equal(0, checkpoints.LoadCount);
        Assert.Equal(1, checkpoints.DeleteCount);
    }

    [Fact]
    public async Task IndeterminatePriorAttemptIsNotDispatchedAgain()
    {
        var task = CreateWaitingTask();
        var checkpoints = new FakeCheckpointStore([1]);
        var executions = new FakeExecutionStore(ResumeStartDisposition.Indeterminate);
        var executor = new RecordingExecutor();
        var resumer = new ProtectedCheckpointTaskResumer(checkpoints, executions, executor);

        await Assert.ThrowsAsync<ResumeRequiresAttentionException>(
            () => resumer.ResumeAsync(task, CancellationToken.None));

        Assert.Equal(0, checkpoints.LoadCount);
        Assert.Equal(0, executor.CallCount);
    }

    [Fact]
    public async Task MissingCheckpointRequiresAttentionAndDoesNotDispatch()
    {
        var task = CreateWaitingTask();
        var checkpoints = new FakeCheckpointStore(null);
        var executions = new FakeExecutionStore(ResumeStartDisposition.Acquired);
        var executor = new RecordingExecutor();
        var resumer = new ProtectedCheckpointTaskResumer(checkpoints, executions, executor);

        await Assert.ThrowsAsync<ResumeRequiresAttentionException>(
            () => resumer.ResumeAsync(task, CancellationToken.None));

        Assert.Equal(0, executor.CallCount);
        Assert.False(executions.Completed);
    }

    [Fact]
    public async Task ExecutorFailureLeavesClaimIndeterminateAndDoesNotDeleteCheckpoint()
    {
        var task = CreateWaitingTask();
        var checkpoints = new FakeCheckpointStore([9, 8, 7]);
        var executions = new FakeExecutionStore(ResumeStartDisposition.Acquired);
        var executor = new RecordingExecutor { Failure = new InvalidOperationException("not surfaced") };
        var resumer = new ProtectedCheckpointTaskResumer(checkpoints, executions, executor);

        await Assert.ThrowsAsync<ResumeRequiresAttentionException>(
            () => resumer.ResumeAsync(task, CancellationToken.None));

        Assert.False(executions.Completed);
        Assert.Equal(0, checkpoints.DeleteCount);
    }

    private static WaitingTask CreateWaitingTask() => new(
        Guid.NewGuid(), Guid.NewGuid(), WaitReason.ProviderUnavailable, "ollama-local:daemon",
        null, DateTimeOffset.UtcNow, 0, 3, WaitState.Resuming, Guid.NewGuid().ToString("N"),
        null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5));

    private sealed class FakeCheckpointStore(byte[]? payload) : ITaskCheckpointStore
    {
        public int LoadCount { get; private set; }
        public int DeleteCount { get; private set; }
        public byte[]? LastLoaded { get; private set; }

        public Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken)
        {
            LoadCount++;
            LastLoaded = payload?.ToArray();
            return Task.FromResult(LastLoaded);
        }

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            DeleteCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeExecutionStore(ResumeStartDisposition disposition) : ITaskResumeExecutionStore
    {
        public bool Completed { get; private set; }
        public Task<ResumeStartDisposition> TryStartAsync(
            Guid taskId, Guid waitId, string checkpointReferenceId, CancellationToken cancellationToken) =>
            Task.FromResult(disposition);

        public Task MarkCompletedAsync(Guid taskId, string checkpointReferenceId, CancellationToken cancellationToken)
        {
            Completed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingExecutor : ICheckpointTaskExecutor
    {
        public Guid TaskId { get; private set; }
        public byte[]? Payload { get; private set; }
        public int CallCount { get; private set; }
        public Exception? Failure { get; init; }

        public Task ExecuteAsync(Guid taskId, string checkpointReferenceId, ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
        {
            CallCount++;
            TaskId = taskId;
            Payload = checkpoint.ToArray();
            if (Failure is not null) throw Failure;
            return Task.CompletedTask;
        }
    }
}
