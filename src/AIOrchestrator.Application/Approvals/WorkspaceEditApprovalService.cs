using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;

namespace AIOrchestrator.Application.Approvals;

/// <summary>
/// Read-only workspace validation required before a proposal can be staged for approval.
/// </summary>
public interface IWorkspaceEditPreflight
{
    Task<GitHubWorktreeEditValidation> ValidateProposedEditsAsync(
        string worktreeId,
        string expectedCommitSha,
        IReadOnlyList<ProposedFileEdit> edits,
        CancellationToken cancellationToken);
}

/// <summary>
/// Stages exact implementation proposal contents in the protected checkpoint store and
/// creates a metadata-only approval request. It never writes to the Git worktree.
/// </summary>
public sealed class WorkspaceEditApprovalService
{
    private const int MaximumSummaryLength = 12_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IWorkspaceEditPreflight _preflight;
    private readonly ITaskCheckpointStore _checkpoints;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _clock;

    public WorkspaceEditApprovalService(
        IWorkspaceEditPreflight preflight,
        ITaskCheckpointStore checkpoints,
        IApprovalService approvals,
        TimeProvider? clock = null)
    {
        _preflight = preflight ?? throw new ArgumentNullException(nameof(preflight));
        _checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<ApprovalRecord> RequestAsync(
        string worktreeId,
        string expectedCommitSha,
        ImplementationProposal proposal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.SchemaVersion != 1 ||
            string.IsNullOrWhiteSpace(proposal.Summary) ||
            proposal.Summary.Length > 500 ||
            proposal.Summary.Any(char.IsControl) ||
            proposal.Edits is null || proposal.Edits.Count is < 1 or > 18)
            throw new ArgumentException("The implementation proposal is invalid or exceeds the supported bounds.", nameof(proposal));

        var validation = await _preflight.ValidateProposedEditsAsync(
            worktreeId, expectedCommitSha, proposal.Edits, cancellationToken).ConfigureAwait(false);
        if (validation.Edits.Count != proposal.Edits.Count ||
            !string.Equals(validation.WorktreeId, worktreeId, StringComparison.Ordinal) ||
            !string.Equals(validation.CommitSha, expectedCommitSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Workspace validation did not match the requested proposal.");

        var stagedEdits = new List<StagedWorkspaceEdit>(proposal.Edits.Count);
        for (var index = 0; index < proposal.Edits.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edit = proposal.Edits[index];
            var precondition = validation.Edits[index];
            if (!string.Equals(edit.RelativePath.Replace('\\', '/'), precondition.RelativePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(edit.Operation, precondition.Operation, StringComparison.Ordinal) ||
                !string.Equals(edit.ExpectedSha256, precondition.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Workspace validation did not describe the exact proposed edits.");

            var contentBytes = Encoding.UTF8.GetBytes(edit.Content);
            byte[]? currentContentBytes = null;
            try
            {
                if (edit.Operation == "replace")
                {
                    if (!precondition.TargetExists || precondition.CurrentContent is null ||
                        precondition.CurrentSha256 is null || precondition.CurrentLength is null)
                        throw new InvalidDataException("A replacement preview must include the exact original UTF-8 snapshot.");
                    currentContentBytes = new UTF8Encoding(false, true).GetBytes(precondition.CurrentContent);
                    var currentHash = Convert.ToHexString(SHA256.HashData(currentContentBytes)).ToLowerInvariant();
                    if (currentContentBytes.Length > 8 * 1024 ||
                        currentContentBytes.LongLength != precondition.CurrentLength ||
                        !FixedHashEquals(precondition.CurrentSha256, currentHash) ||
                        !FixedHashEquals(edit.ExpectedSha256!, currentHash))
                        throw new InvalidDataException("The original file snapshot does not match its validated SHA-256 precondition.");
                }
                else if (precondition.TargetExists || precondition.CurrentSha256 is not null ||
                    precondition.CurrentLength is not null || precondition.CurrentContent is not null)
                {
                    throw new InvalidDataException("A create proposal cannot include an original-file snapshot.");
                }

                stagedEdits.Add(new StagedWorkspaceEdit(
                    precondition.RelativePath,
                    edit.Operation,
                    precondition.ExpectedSha256,
                    Convert.ToHexString(SHA256.HashData(contentBytes)).ToLowerInvariant(),
                    edit.Content,
                    precondition.TargetExists,
                    precondition.CurrentSha256,
                    precondition.CurrentContent));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(contentBytes);
                if (currentContentBytes is not null)
                    CryptographicOperations.ZeroMemory(currentContentBytes);
            }
        }

        var summary = BuildApprovalSummary(proposal.Summary, stagedEdits);
        var checkpoint = new WorkspaceEditCheckpoint(
            SchemaVersion: 2,
            RepositoryId: validation.RepositoryId,
            RepositoryFullName: validation.RepositoryFullName,
            WorktreeId: validation.WorktreeId,
            CommitSha: validation.CommitSha,
            Summary: proposal.Summary,
            Edits: stagedEdits);

        var checkpointBytes = JsonSerializer.SerializeToUtf8Bytes(checkpoint, JsonOptions);
        string checkpointReference;
        try
        {
            checkpointReference = await _checkpoints.SaveAsync(checkpointBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(checkpointBytes);
        }

        if (checkpointReference.Length != 32 ||
            !Guid.TryParseExact(checkpointReference, "N", out _))
        {
            try { await _checkpoints.DeleteAsync(checkpointReference, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Do not hide the invalid reference; no approval was created. */ }
            throw new InvalidDataException("The protected checkpoint store returned an invalid reference.");
        }

        var target = $"github:{validation.RepositoryId}/{validation.RepositoryFullName};worktree={validation.WorktreeId};commit={validation.CommitSha};checkpoint={checkpointReference}";
        var expiresAt = _clock.GetUtcNow().AddMinutes(10);
        var action = new ProposedAction(
            Guid.NewGuid(), ProposedActionKind.ModifyWorkspaceFiles,
            target, summary, string.Empty, expiresAt);
        action = action with
        {
            ActionHash = ActionFingerprint.Create(action.Kind, action.Target, action.Summary, action.ExpiresAt)
        };

        try
        {
            return await _approvals.RequestApprovalAsync(action, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { await _checkpoints.DeleteAsync(checkpointReference, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Best-effort cleanup; the original approval failure is authoritative. */ }
            throw;
        }
    }

    /// <summary>
    /// Removes the DPAPI-protected proposal payload after its approval is rejected,
    /// expired, or consumed. The action fingerprint and structured target are revalidated
    /// before the opaque checkpoint reference is used.
    /// </summary>
    public async Task CleanupTerminalCheckpointAsync(
        ApprovalRecord approval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.ActionKind != ProposedActionKind.ModifyWorkspaceFiles ||
            approval.State is not (ApprovalState.Rejected or ApprovalState.Expired or ApprovalState.Executed) ||
            string.IsNullOrWhiteSpace(approval.Target) ||
            string.IsNullOrWhiteSpace(approval.Summary) ||
            string.IsNullOrWhiteSpace(approval.ActionHash))
            return;

        var action = new ProposedAction(
            approval.ActionId, ProposedActionKind.ModifyWorkspaceFiles,
            approval.Target, approval.Summary, approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action))
            throw new InvalidDataException("A terminal workspace approval has an invalid action fingerprint.");

        var target = WorkspaceEditApprovalConsumptionService.ParseTarget(approval.Target);
        await _checkpoints.DeleteAsync(target.CheckpointReference, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool FixedHashEquals(string expected, string actual)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expected), Convert.FromHexString(actual));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string BuildApprovalSummary(string proposalSummary, IReadOnlyList<StagedWorkspaceEdit> edits)
    {
        var lines = edits.Select(edit =>
            $"{edit.Operation.ToUpperInvariant()} {edit.RelativePath}; before={(edit.CurrentSha256 ?? "ABSENT")}; after={edit.ProposedSha256}");
        var summary = $"Workspace edit proposal: {proposalSummary}. Exact changes: {string.Join(" | ", lines)}";
        if (summary.Length > MaximumSummaryLength)
            throw new InvalidDataException("The approval metadata exceeds the supported size.");
        return summary;
    }

    private sealed record WorkspaceEditCheckpoint(
        int SchemaVersion,
        long RepositoryId,
        string RepositoryFullName,
        string WorktreeId,
        string CommitSha,
        string Summary,
        IReadOnlyList<StagedWorkspaceEdit> Edits);

    private sealed record StagedWorkspaceEdit(
        string RelativePath,
        string Operation,
        string? ExpectedSha256,
        string ProposedSha256,
        string Content,
        bool TargetExists,
        string? CurrentSha256,
        string? CurrentContent);
}
