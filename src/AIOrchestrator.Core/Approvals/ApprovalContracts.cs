namespace AIOrchestrator.Core.Approvals;

public enum ProposedActionKind
{
    ModifyWorkspaceFiles,
    ExecuteCommand,
    PaidProviderCall,
    PushCommit,
    CreatePullRequest,
    DispatchWorkflow,
    MergePullRequest,
    Deploy
}

public enum ApprovalState
{
    Pending,
    Approved,
    Rejected,
    Expired,
    Executed
}

public sealed record ProposedAction(
    Guid Id,
    ProposedActionKind Kind,
    string Target,
    string Summary,
    string ActionHash,
    DateTimeOffset ExpiresAt);

public sealed record ApprovalRecord(
    Guid ActionId,
    string ActionHash,
    ApprovalState State,
    DateTimeOffset? DecidedAt,
    DateTimeOffset ExpiresAt)
{
    // Auditable action description only; never persist request bodies or credentials.
    public ProposedActionKind? ActionKind { get; init; }
    public string? Target { get; init; }
    public string? Summary { get; init; }
    public DateTimeOffset? RequestedAt { get; init; }
}

/// <summary>
/// Optional query surface for approval records that have been decided but not yet
/// consumed, plus terminal records whose protected payloads can be cleaned up.
/// </summary>
public interface IApprovalQueryService
{
    Task<IReadOnlyList<ApprovalRecord>> GetApprovedAsync(
        ProposedActionKind actionKind, CancellationToken cancellationToken);

    Task<IReadOnlyList<ApprovalRecord>> GetTerminalAsync(
        ProposedActionKind actionKind, CancellationToken cancellationToken);
}

public interface IApprovalService
{
    Task<ApprovalRecord> RequestApprovalAsync(
        ProposedAction action,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ApprovalRecord>> GetPendingAsync(CancellationToken cancellationToken);

    Task<bool> IsApprovedForExactActionAsync(
        Guid actionId,
        string actionHash,
        CancellationToken cancellationToken);

    Task<bool> TryConsumeApprovedAsync(
        Guid actionId,
        string actionHash,
        CancellationToken cancellationToken);

    Task<ApprovalRecord> DecideAsync(
        Guid actionId,
        ApprovalState decision,
        CancellationToken cancellationToken);
}
