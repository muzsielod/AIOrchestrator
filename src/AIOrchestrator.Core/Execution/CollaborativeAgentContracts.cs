namespace AIOrchestrator.Core.Execution;

public enum CollaborativeAgentRole
{
    Planner,
    Implementer,
    Reviewer,
    Tester
}

/// <summary>
/// A proposed local file edit. This is data only: it is not an instruction to write to disk.
/// </summary>
public sealed record ProposedFileEdit(
    string RelativePath,
    string Operation,
    string? ExpectedSha256,
    string Content);

/// <summary>
/// Strict, bounded machine-readable output from the Implementer role.
/// No service in this milestone applies these edits.
/// </summary>
public sealed record ImplementationProposal(
    int SchemaVersion,
    string Summary,
    IReadOnlyList<ProposedFileEdit> Edits);

/// <summary>
/// One ephemeral result from a bounded local collaboration run. Content is not persisted
/// or operationally logged; callers own the in-memory session lifetime.
/// </summary>
/// <summary>Explains the local metadata-based model choice for one collaboration role.</summary>
public sealed record CollaborativeAgentModelAssignment(
    CollaborativeAgentRole Role,
    string ModelId,
    string Reason,
    long? ParameterCount = null,
    int? ContextWindowTokens = null,
    bool IsLoaded = false);

public sealed record CollaborativeAgentTurn(
    Guid SessionId,
    int Sequence,
    CollaborativeAgentRole Role,
    string ModelId,
    string Output,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    ImplementationProposal? Proposal = null,
    string? ModelSelectionReason = null);
