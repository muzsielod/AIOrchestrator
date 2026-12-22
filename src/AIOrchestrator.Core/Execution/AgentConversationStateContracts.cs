namespace AIOrchestrator.Core.Execution;

/// <summary>
/// Stable identifier used to migrate the original single persistent conversation
/// into the new multi-conversation store without losing its history or checkpoint.
/// </summary>
public static class AgentConversationIds
{
    public static readonly Guid LegacyConversationId =
        Guid.ParseExact("00000000000000000000000000000001", "N");
}

/// <summary>
/// Non-sensitive conversation metadata. The transcript and active run checkpoint
/// remain in the DPAPI-protected store; SQLite contains only this metadata and an
/// opaque checkpoint reference.
/// </summary>
public sealed record AgentConversationMetadata(
    Guid ConversationId,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool HasActiveRun);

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

/// <summary>
/// Multi-conversation extension used by the desktop workspace. The no-ID methods
/// above remain as compatibility adapters for the original single-conversation
/// API and map to AgentConversationIds.LegacyConversationId.
/// </summary>
public interface IAgentConversationCollectionStore : IAgentConversationStateStore
{
    Task<byte[]?> LoadAsync(Guid conversationId, CancellationToken cancellationToken);

    Task SaveAsync(
        Guid conversationId,
        string title,
        bool hasActiveRun,
        ReadOnlyMemory<byte> serializedState,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AgentConversationMetadata>> ListAsync(CancellationToken cancellationToken);

    Task RenameAsync(Guid conversationId, string title, CancellationToken cancellationToken);

    Task DeleteAsync(Guid conversationId, CancellationToken cancellationToken);
}
