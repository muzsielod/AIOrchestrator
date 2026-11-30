using System.Security.Cryptography;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Execution;

/// <summary>
/// Restores a protected checkpoint and dispatches it through an injected task executor.
/// The executor adapter must re-enter the normal routing and last-mile invocation pipeline;
/// it must never invoke a provider directly or treat a checkpoint as authorization.
/// </summary>
public sealed class ProtectedCheckpointTaskResumer : IWaitingTaskResumer
{
    private readonly ITaskCheckpointStore _checkpoints;
    private readonly ITaskResumeExecutionStore _executions;
    private readonly ICheckpointTaskExecutor _executor;

    public ProtectedCheckpointTaskResumer(
        ITaskCheckpointStore checkpoints,
        ITaskResumeExecutionStore executions,
        ICheckpointTaskExecutor executor)
    {
        _checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
        _executions = executions ?? throw new ArgumentNullException(nameof(executions));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public async Task ResumeAsync(WaitingTask waitingTask, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waitingTask);
        if (waitingTask.TaskId == Guid.Empty || waitingTask.WaitId == Guid.Empty)
            throw new ResumeRequiresAttentionException("The waiting task identity is invalid.");
        if (string.IsNullOrWhiteSpace(waitingTask.CheckpointReferenceId))
            throw new ResumeRequiresAttentionException("The protected task checkpoint reference is missing.");

        var disposition = await _executions.TryStartAsync(
            waitingTask.TaskId, waitingTask.WaitId, waitingTask.CheckpointReferenceId, cancellationToken)
            .ConfigureAwait(false);

        if (disposition == ResumeStartDisposition.AlreadyCompleted)
        {
            // Handles a crash after the durable completion marker but before checkpoint deletion.
            await _checkpoints.DeleteAsync(waitingTask.CheckpointReferenceId, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (disposition == ResumeStartDisposition.Indeterminate)
            throw new ResumeRequiresAttentionException(
                "A previous resume attempt started but did not reach a durable completion marker. Automatic retry is blocked to prevent duplicate provider work.");

        byte[]? payload = null;
        try
        {
            payload = await _checkpoints.LoadAsync(waitingTask.CheckpointReferenceId, cancellationToken)
                .ConfigureAwait(false);
            if (payload is null || payload.Length == 0)
                throw new ResumeRequiresAttentionException("The protected task checkpoint is missing or empty.");

            await _executor.ExecuteAsync(waitingTask.TaskId, waitingTask.CheckpointReferenceId, payload, cancellationToken).ConfigureAwait(false);
            await _executions.MarkCompletedAsync(waitingTask.TaskId, waitingTask.CheckpointReferenceId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Keep the durable Started marker. The outcome may be ambiguous; the next attempt
            // will move the wait to NeedsAttention rather than repeating external work.
            throw;
        }
        catch (ResumeRequiresAttentionException)
        {
            throw;
        }
        catch (Exception)
        {
            // Once execution dispatch has begun, its external side effects cannot be assumed absent.
            throw new ResumeRequiresAttentionException(
                "Task resume did not reach a durable completion marker. Automatic retry is blocked.");
        }
        finally
        {
            if (payload is not null)
                CryptographicOperations.ZeroMemory(payload);
        }

        // If deletion fails, a later idempotent call sees AlreadyCompleted and retries cleanup.
        await _checkpoints.DeleteAsync(waitingTask.CheckpointReferenceId, cancellationToken).ConfigureAwait(false);
    }
}

public interface ICheckpointTaskExecutor
{
    /// <summary>
    /// Execute the restored task through the normal application routing and last-mile
    /// provider invocation gates. Implementations must not call provider adapters directly.
    /// </summary>
    Task ExecuteAsync(Guid taskId, string checkpointReferenceId, ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken);
}

public sealed class ResumeRequiresAttentionException : Exception
{
    public ResumeRequiresAttentionException(string message) : base(message) { }
}
