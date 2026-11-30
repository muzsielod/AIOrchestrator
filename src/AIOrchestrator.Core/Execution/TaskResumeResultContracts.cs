namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Stores resumed task output encrypted at rest. The SQLite index must contain only
/// opaque protected-store references; result text or source content must never be stored there.
/// </summary>
public interface ITaskResumeResultStore
{
    Task SaveAsync(Guid taskId, string checkpointReferenceId, ReadOnlyMemory<byte> result, CancellationToken cancellationToken);
    Task<byte[]?> LoadAsync(Guid taskId, string checkpointReferenceId, CancellationToken cancellationToken);
}
