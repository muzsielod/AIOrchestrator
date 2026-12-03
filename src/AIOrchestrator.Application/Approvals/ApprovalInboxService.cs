using AIOrchestrator.Core.Approvals;

namespace AIOrchestrator.Application.Approvals;

/// <summary>
/// Application-facing approval inbox. The UI can display only persisted,
/// non-secret action metadata and submit explicit approve/reject decisions.
/// </summary>
public sealed class ApprovalInboxService
{
    private readonly IApprovalService _approvals;

    public ApprovalInboxService(IApprovalService approvals) =>
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));

    public Task<IReadOnlyList<ApprovalRecord>> GetPendingAsync(CancellationToken cancellationToken) =>
        _approvals.GetPendingAsync(cancellationToken);

    public Task<IReadOnlyList<ApprovalRecord>> GetApprovedWorkspaceEditsAsync(
        CancellationToken cancellationToken)
    {
        if (_approvals is not IApprovalQueryService query)
            throw new InvalidOperationException("The configured approval store cannot list approved workspace edits.");
        return query.GetApprovedAsync(ProposedActionKind.ModifyWorkspaceFiles, cancellationToken);
    }

    public Task<IReadOnlyList<ApprovalRecord>> GetTerminalWorkspaceEditsAsync(
        CancellationToken cancellationToken)
    {
        if (_approvals is not IApprovalQueryService query)
            throw new InvalidOperationException("The configured approval store cannot list terminal workspace edits.");
        return query.GetTerminalAsync(ProposedActionKind.ModifyWorkspaceFiles, cancellationToken);
    }

    public Task<ApprovalRecord> ApproveAsync(Guid actionId, CancellationToken cancellationToken) =>
        _approvals.DecideAsync(actionId, ApprovalState.Approved, cancellationToken);

    public Task<ApprovalRecord> RejectAsync(Guid actionId, CancellationToken cancellationToken) =>
        _approvals.DecideAsync(actionId, ApprovalState.Rejected, cancellationToken);
}
