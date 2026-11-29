using AIOrchestrator.Core.Diagnostics;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Supervises bounded wait-queue processing while the desktop host is alive.
/// It performs one tick immediately, then waits between ticks. A failed tick is
/// recorded using the closed operational-log schema and does not kill the worker.
/// </summary>
public sealed class WaitResumeBackgroundWorker : IAsyncDisposable
{
    private readonly Func<DateTimeOffset, int, CancellationToken, Task<int>> _processDueAsync;
    private readonly IOperationalLogger _logger;
    private readonly TimeSpan _interval;
    private readonly int _maximumCount;
    private readonly object _gate = new();
    private CancellationTokenSource? _stopSource;
    private Task? _runTask;
    private bool _stopping;
    private bool _disposed;

    public WaitResumeBackgroundWorker(
        Func<DateTimeOffset, int, CancellationToken, Task<int>> processDueAsync,
        IOperationalLogger logger,
        TimeSpan? interval = null,
        int maximumCount = 20)
    {
        _processDueAsync = processDueAsync ?? throw new ArgumentNullException(nameof(processDueAsync));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _interval = interval ?? TimeSpan.FromSeconds(30);
        if (_interval < TimeSpan.FromSeconds(1) || _interval > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(interval), "Worker interval must be between one second and one hour.");
        if (maximumCount is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(maximumCount));
        _maximumCount = maximumCount;
    }

    public bool IsRunning
    {
        get { lock (_gate) return _runTask is { IsCompleted: false } && !_stopping; }
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping) throw new InvalidOperationException("The wait-resume worker is stopping.");
            if (_runTask is not null) return;

            _stopSource = new CancellationTokenSource();
            _runTask = RunAsync(_stopSource.Token);
        }
    }

    public async Task StopAsync()
    {
        Task? runTask;
        CancellationTokenSource? stopSource;
        lock (_gate)
        {
            runTask = _runTask;
            stopSource = _stopSource;
            if (runTask is null) return;
            _stopping = true;
            stopSource!.Cancel();
        }

        try
        {
            await runTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_runTask, runTask))
                {
                    _runTask = null;
                    _stopSource = null;
                    _stopping = false;
                    stopSource!.Dispose();
                }
            }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_interval);
            await TickAsync(cancellationToken).ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await TickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected shutdown path.
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _processDueAsync(DateTimeOffset.UtcNow, _maximumCount, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            try
            {
                await _logger.WriteAsync(new OperationalLogEvent(
                    Guid.NewGuid(),
                    OperationalEventCode.WaitResumeTickFailed,
                    OperationalOutcome.Failed,
                    FailureCode: OperationalFailureCode.UnexpectedFailure),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Diagnostics must never terminate the scheduler or affect task policy.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await StopAsync().ConfigureAwait(false);
    }
}
