namespace AIOrchestrator.Core.Execution;

public enum ResumeStartDisposition
{
    Acquired,
    AlreadyCompleted,
    Indeterminate
}

/// <summary>
/// Durable at-most-once guard for resumed task execution. A Started record is deliberately
/// treated as indeterminate after a crash: the provider may have completed work before the
/// process failed, so automatically retrying could duplicate a billable operation.
/// </summary>
public interface ITaskResumeExecutionStore
{
    Task<ResumeStartDisposition> TryStartAsync(
        Guid taskId, Guid waitId, string checkpointReferenceId, CancellationToken cancellationToken);

    Task MarkCompletedAsync(Guid taskId, string checkpointReferenceId, CancellationToken cancellationToken);
}
