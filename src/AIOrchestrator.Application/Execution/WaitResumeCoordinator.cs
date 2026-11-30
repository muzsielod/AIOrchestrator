using AIOrchestrator.Core.Execution;
using AIOrchestrator.Core.Diagnostics;

namespace AIOrchestrator.Application.Execution;

public enum DependencyAvailability
{
    Available,
    TemporarilyUnavailable,
    PermanentlyUnavailable,
    RequiresUserAction
}

public sealed record DependencyProbeResult(
    DependencyAvailability Availability,
    DateTimeOffset? ExpectedAvailableAt,
    string? DiagnosticCode);

public interface IWaitDependencyProbe
{
    Task<DependencyProbeResult> CheckAsync(WaitingTask waitingTask, CancellationToken cancellationToken);
}

public interface IWaitingTaskResumer
{
    /// <summary>Resume from the protected checkpoint reference. Dispatch must be at-most-once for each TaskId/checkpoint generation; a later checkpoint may represent a subsequent suspension.</summary>
    Task ResumeAsync(WaitingTask waitingTask, CancellationToken cancellationToken);
}

/// <summary>
/// One bounded scheduler tick. The desktop app should invoke this from its supervised
/// background worker at startup and periodically while running. The SQLite lease makes
/// duplicate workers and process restarts safe.
/// </summary>
public sealed class WaitResumeCoordinator
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromHours(6);
    private readonly IWaitingTaskStore _store;
    private readonly IWaitDependencyProbe _probe;
    private readonly IWaitingTaskResumer _resumer;

    public WaitResumeCoordinator(IWaitingTaskStore store, IWaitDependencyProbe probe, IWaitingTaskResumer resumer)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _resumer = resumer ?? throw new ArgumentNullException(nameof(resumer));
    }

    public async Task<int> ProcessDueAsync(DateTimeOffset now, int maximumCount, CancellationToken cancellationToken)
    {
        if (maximumCount is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(maximumCount));
        var due = await _store.GetDueAsync(now, maximumCount, cancellationToken).ConfigureAwait(false);
        var processed = 0;

        foreach (var item in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _store.TryAcquireResumeLeaseAsync(item.WaitId, now, LeaseDuration, cancellationToken).ConfigureAwait(false))
                continue;

            processed++;
            try
            {
                var probe = await _probe.CheckAsync(item, cancellationToken).ConfigureAwait(false);
                switch (probe.Availability)
                {
                    case DependencyAvailability.Available:
                        await _resumer.ResumeAsync(item, cancellationToken).ConfigureAwait(false);
                        await _store.CompleteAsync(item.WaitId, cancellationToken).ConfigureAwait(false);
                        break;

                    case DependencyAvailability.TemporarilyUnavailable:
                        if (item.AttemptCount + 1 >= item.MaximumAttempts)
                        {
                            await _store.FailAsync(item.WaitId, probe.DiagnosticCode ?? "retry_limit_reached",
                                needsAttention: true, cancellationToken).ConfigureAwait(false);
                            break;
                        }
                        var next = probe.ExpectedAvailableAt ?? now + Backoff(item.AttemptCount + 1);
                        if (next <= now) next = now + Backoff(item.AttemptCount + 1);
                        await _store.MarkReadyAsync(item.WaitId, next, probe.DiagnosticCode, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case DependencyAvailability.RequiresUserAction:
                        await _store.FailAsync(item.WaitId, probe.DiagnosticCode ?? "user_action_required",
                            needsAttention: true, cancellationToken).ConfigureAwait(false);
                        break;

                    case DependencyAvailability.PermanentlyUnavailable:
                        await _store.FailAsync(item.WaitId, probe.DiagnosticCode ?? "dependency_unavailable",
                            needsAttention: false, cancellationToken).ConfigureAwait(false);
                        break;

                    default:
                        await _store.FailAsync(item.WaitId, "unknown_dependency_probe_result",
                            needsAttention: true, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
            catch (ResumeRequiresAttentionException)
            {
                await _store.FailAsync(item.WaitId, "resume_outcome_indeterminate",
                    needsAttention: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Leave the lease to expire. Another process can safely reclaim it.
                throw;
            }
            catch (Exception)
            {
                if (item.AttemptCount + 1 >= item.MaximumAttempts)
                {
                    await _store.FailAsync(item.WaitId, "resume_attempt_failed",
                        needsAttention: true, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await _store.MarkReadyAsync(item.WaitId, now + Backoff(item.AttemptCount + 1),
                        "dependency_probe_or_resume_failed", CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        return processed;
    }

    private static TimeSpan Backoff(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 10);
        var seconds = Math.Min(MaximumBackoff.TotalSeconds, 15 * Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(seconds);
    }
}
