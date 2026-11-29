using AIOrchestrator.Application.Execution;
using AIOrchestrator.Core.Diagnostics;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class WaitResumeBackgroundWorkerTests
{
    [Fact]
    public async Task StartsImmediatelyAndStopWaitsForCurrentTickToFinish()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger();
        var worker = new WaitResumeBackgroundWorker(async (_, maximumCount, cancellationToken) =>
        {
            Assert.Equal(7, maximumCount);
            started.TrySetResult(true);
            await release.Task.WaitAsync(cancellationToken);
            return 0;
        }, logger, TimeSpan.FromHours(1), maximumCount: 7);

        worker.Start();
        worker.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(worker.IsRunning);

        var stop = worker.StopAsync();
        release.TrySetResult(true);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(worker.IsRunning);
        Assert.Equal(0, logger.Events.Count);
    }

    [Fact]
    public async Task FailedTickIsRedactedAndWorkerRemainsRunning()
    {
        var calls = 0;
        var logger = new RecordingLogger();
        var secondTick = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new WaitResumeBackgroundWorker((_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("sensitive task details must not be logged");
            secondTick.TrySetResult(true);
            return Task.FromResult(0);
        }, logger, TimeSpan.FromSeconds(1));

        worker.Start();
        await secondTick.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(worker.IsRunning);
        var entry = Assert.Single(logger.Events);
        Assert.Equal(OperationalEventCode.WaitResumeTickFailed, entry.EventCode);
        Assert.Equal(OperationalFailureCode.UnexpectedFailure, entry.FailureCode);
        await worker.DisposeAsync();
        Assert.False(worker.IsRunning);
    }

    [Fact]
    public async Task DisposeStopsWorkerAndPreventsRestart()
    {
        var invoked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new WaitResumeBackgroundWorker((_, _, _) =>
        {
            invoked.TrySetResult(true);
            return Task.FromResult(0);
        }, new RecordingLogger(), TimeSpan.FromHours(1));

        worker.Start();
        await invoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.DisposeAsync();

        Assert.False(worker.IsRunning);
        Assert.Throws<ObjectDisposedException>(() => worker.Start());
    }

    private sealed class RecordingLogger : IOperationalLogger
    {
        public List<OperationalLogEvent> Events { get; } = [];

        public Task WriteAsync(OperationalLogEvent entry, CancellationToken cancellationToken = default)
        {
            lock (Events) Events.Add(entry);
            return Task.CompletedTask;
        }
    }
}
