namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Persists one local agent conversation snapshot. Implementations must protect
/// serialized conversation and run-state bytes at rest; database metadata must not
/// contain prompts, source files, tool arguments, or provider credentials.
/// </summary>
public interface IAgentConversationStateStore
{
    Task<byte[]?> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(ReadOnlyMemory<byte> serializedState, CancellationToken cancellationToken);
}
