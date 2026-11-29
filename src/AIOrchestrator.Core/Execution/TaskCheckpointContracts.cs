namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Stores sensitive suspended-task state outside the scheduling database.
/// Implementations must protect checkpoint contents at rest and return opaque,
/// non-secret references suitable for WaitingTask.CheckpointReferenceId.
/// </summary>
public interface ITaskCheckpointStore
{
    Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken);
    Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken);
    Task DeleteAsync(string referenceId, CancellationToken cancellationToken);
}
