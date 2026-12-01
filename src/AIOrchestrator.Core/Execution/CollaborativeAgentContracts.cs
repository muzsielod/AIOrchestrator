namespace AIOrchestrator.Core.Execution;

public enum CollaborativeAgentRole
{
    Planner,
    Implementer,
    Reviewer,
    Tester
}

/// <summary>
/// One ephemeral result from a bounded local collaboration run. Content is not persisted
/// or operationally logged; callers own the in-memory session lifetime.
/// </summary>
public sealed record CollaborativeAgentTurn(
    Guid SessionId,
    int Sequence,
    CollaborativeAgentRole Role,
    string ModelId,
    string Output,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt);
