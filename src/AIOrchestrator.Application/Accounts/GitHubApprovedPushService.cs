using System.Text.Json;
using AIOrchestrator.Core.Approvals;

namespace AIOrchestrator.Application.Accounts;

/// <summary>Creates exact one-use approvals for pushing existing local commits to GitHub branches.</summary>
public sealed class GitHubApprovedPushService
{
    private static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 8 };

    private readonly IGitHubPullRequestContext _context;
    private readonly IGitHubLocalPushOperations _workspaces;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _timeProvider;

    public GitHubApprovedPushService(
        IGitHubPullRequestContext context,
        IGitHubLocalPushOperations workspaces,
        IApprovalService approvals,
        TimeProvider? timeProvider = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _workspaces = workspaces ?? throw new ArgumentNullException(nameof(workspaces));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ApprovalRecord> RequestApprovalAsync(
        string worktreeId,
        string branchName,
        CancellationToken cancellationToken)
    {
        var selection = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Select a GitHub repository before proposing a push.");

        var accessToken = await _context.GetValidatedAccessTokenForRepositoryWriteAsync(cancellationToken)
            .ConfigureAwait(false);
        var currentSelection = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false);
        if (currentSelection is null ||
            currentSelection.RepositoryId != selection.RepositoryId ||
            !string.Equals(currentSelection.FullName, selection.FullName, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected repository changed during GitHub identity validation. No approval was created.");

        var proposal = await _workspaces.PreparePushAsync(
            worktreeId, branchName, accessToken, cancellationToken).ConfigureAwait(false);
        if (proposal.RepositoryId != selection.RepositoryId ||
            !string.Equals(proposal.RepositoryFullName, selection.FullName, StringComparison.Ordinal))
            throw new InvalidOperationException("The local workspace does not match the currently selected GitHub repository.");

        var expiresAt = _timeProvider.GetUtcNow().Add(ApprovalLifetime);
        var target = proposal.RepositoryFullName;
        var summary = JsonSerializer.Serialize(proposal, JsonOptions);
        var kind = ProposedActionKind.PushCommit;
        var action = new ProposedAction(Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expiresAt), expiresAt);
        return await _approvals.RequestApprovalAsync(action, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubLocalPushResult> ExecuteApprovedAsync(
        ApprovalRecord approval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.ActionKind != ProposedActionKind.PushCommit ||
            approval.State != ApprovalState.Approved ||
            approval.ActionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(approval.Target) ||
            string.IsNullOrWhiteSpace(approval.Summary))
            throw new InvalidOperationException("The approval record is not an approved local push action.");

        var action = new ProposedAction(approval.ActionId, ProposedActionKind.PushCommit,
            approval.Target, approval.Summary, approval.ActionHash, approval.ExpiresAt);
        if (!ActionFingerprint.IsValid(action))
            throw new InvalidDataException("The local push approval fingerprint is invalid.");

        GitHubLocalPushProposal? proposal;
        try { proposal = JsonSerializer.Deserialize<GitHubLocalPushProposal>(approval.Summary, JsonOptions); }
        catch (JsonException) { proposal = null; }
        if (proposal is null ||
            !string.Equals(proposal.RepositoryFullName, approval.Target, StringComparison.Ordinal))
            throw new InvalidDataException("The approved local push proposal could not be read or does not match its repository target.");

        // One-use authorization is consumed before token validation and before any remote write.
        if (!await _approvals.TryConsumeApprovedAsync(
                approval.ActionId, approval.ActionHash, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The push approval is expired, already consumed, rejected, or does not match this exact action.");

        var selection = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false);
        if (selection is null || selection.RepositoryId != proposal.RepositoryId ||
            !string.Equals(selection.FullName, proposal.RepositoryFullName, StringComparison.Ordinal))
            throw new InvalidOperationException("The one-use approval was consumed, but the selected repository changed or was cleared. Select the intended repository and request a new approval.");

        string accessToken;
        try
        {
            accessToken = await _context.GetValidatedAccessTokenForRepositoryWriteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The one-use push approval was consumed, but GitHub identity validation failed. No push was sent. Reconnect or validate the GitHub App account, then request a new approval.",
                exception);
        }

        var currentSelection = await _context.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false);
        if (currentSelection is null ||
            currentSelection.RepositoryId != proposal.RepositoryId ||
            !string.Equals(currentSelection.FullName, proposal.RepositoryFullName, StringComparison.Ordinal))
            throw new InvalidOperationException("The one-use approval was consumed, but the selected repository changed during token validation. No push was sent; request a new approval.");

        try
        {
            return await _workspaces.ExecuteApprovedPushAsync(proposal, accessToken, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The one-use push approval was consumed and the request was canceled. The remote operation may have completed; inspect the branch in GitHub before requesting another attempt.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The one-use push approval was consumed. No automatic retry was made. Check the local/remote branch state and the error details before requesting another attempt.",
                exception);
        }
    }

    public static string FormatApprovalSummary(ApprovalRecord record)
    {
        if (record.ActionKind != ProposedActionKind.PushCommit)
            return record.Summary ?? "No summary supplied.";
        try
        {
            var proposal = JsonSerializer.Deserialize<GitHubLocalPushProposal>(
                record.Summary ?? string.Empty, JsonOptions);
            if (proposal is null) return "Invalid local push proposal.";
            var remoteState = proposal.ExpectedRemoteSha is null
                ? "The remote branch does not exist yet; this creates it."
                : $"The current remote tip is {proposal.ExpectedRemoteSha}.";
            return $"Push commit {proposal.CommitSha} (“{proposal.CommitSubject}”) from worktree {proposal.WorktreeId} " +
                   $"to {proposal.RepositoryFullName}:{proposal.BranchName}. {remoteState}";
        }
        catch (JsonException) { return "Invalid local push proposal."; }
    }
}
