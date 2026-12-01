using AIOrchestrator.Infrastructure.Git;

namespace AIOrchestrator.Application.Accounts;

public sealed record GitHubLocalPushProposal(
    string WorktreeId,
    long RepositoryId,
    string RepositoryFullName,
    string RemoteUrl,
    string BranchName,
    string CommitSha,
    string CommitSubject,
    string? ExpectedRemoteSha);

public sealed record GitHubLocalPushResult(
    string RepositoryFullName,
    string BranchName,
    string CommitSha,
    string? RemoteHeadAfterPush,
    bool RemoteHeadVerified);

public interface IGitHubLocalPushOperations
{
    Task<GitHubLocalPushProposal> PreparePushAsync(
        string worktreeId,
        string branchName,
        string accessToken,
        CancellationToken cancellationToken);

    Task<GitHubLocalPushResult> ExecuteApprovedPushAsync(
        GitHubLocalPushProposal proposal,
        string accessToken,
        CancellationToken cancellationToken);
}

/// <summary>
/// Pushes only an existing commit from an application-managed, clean, detached worktree.
/// The caller must consume an exact one-use approval before calling ExecuteApprovedPushAsync.
/// </summary>
public sealed partial class GitHubLocalWorkspaceService : IGitHubLocalPushOperations
{
    private static readonly TimeSpan RemotePushTimeout = TimeSpan.FromMinutes(5);

    public async Task<GitHubLocalPushProposal> PreparePushAsync(
        string worktreeId,
        string branchName,
        string accessToken,
        CancellationToken cancellationToken)
    {
        ValidatePushBranchName(branchName);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new ArgumentException("A validated GitHub access token is required.", nameof(accessToken));

        var selection = await GetSelectionAsync(cancellationToken).ConfigureAwait(false);
        var workspace = await GetSelectedWorkspaceAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Clone the selected repository locally before preparing a push.");
        var worktree = await GetManagedDetachedWorktreeAsync(worktreeId, cancellationToken)
            .ConfigureAwait(false);
        if (worktree.IsDirty)
            throw new InvalidOperationException(
                "The selected worktree has modified, untracked, or ignored files. Commit the intended changes and leave the worktree clean before requesting push approval.");

        await EnsureCanonicalPushRemoteAsync(worktree.Path, workspace.RemoteUrl, cancellationToken)
            .ConfigureAwait(false);

        var head = await RunWorktreeGitAsync(
            worktree.Path, ["rev-parse", "--verify", "HEAD^{commit}"], null, cancellationToken)
            .ConfigureAwait(false);
        var commitSha = head.StandardOutput.Trim();
        if (!IsCommitId(commitSha) || !string.Equals(commitSha, worktree.CommitSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The selected worktree HEAD changed or is not a valid commit. Refresh the worktree list and request a new approval.");

        var subjectResult = await RunWorktreeGitAsync(
            worktree.Path, ["show", "-s", "--format=%s", "HEAD"], null, cancellationToken)
            .ConfigureAwait(false);
        var commitSubject = subjectResult.StandardOutput.TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(commitSubject) || commitSubject.Length > 256 ||
            commitSubject.Any(char.IsControl))
            throw new InvalidDataException("The local commit subject is empty, oversized, or contains unsupported control characters.");

        var remoteHead = await ReadRemoteBranchHeadAsync(
            worktree.Path, branchName, accessToken, cancellationToken).ConfigureAwait(false);
        if (string.Equals(remoteHead, commitSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected commit is already the remote branch tip; there is nothing to push.");

        return new GitHubLocalPushProposal(
            worktree.Id,
            selection.RepositoryId,
            selection.FullName,
            workspace.RemoteUrl,
            branchName,
            commitSha.ToLowerInvariant(),
            commitSubject,
            remoteHead?.ToLowerInvariant());
    }

    public async Task<GitHubLocalPushResult> ExecuteApprovedPushAsync(
        GitHubLocalPushProposal proposal,
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ValidatePushProposal(proposal);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new ArgumentException("A validated GitHub access token is required.", nameof(accessToken));

        // Re-run the exact preflight immediately before the write. Any changed local
        // commit, worktree state, remote URL, or remote branch tip invalidates approval.
        var current = await PreparePushAsync(
            proposal.WorktreeId, proposal.BranchName, accessToken, cancellationToken).ConfigureAwait(false);
        if (current != proposal)
            throw new InvalidOperationException(
                "The local commit, worktree, repository, remote URL, or remote branch changed after approval. No push was sent; request a new approval.");

        var worktrees = await ListDisposableWorktreesAsync(cancellationToken).ConfigureAwait(false);
        var worktree = worktrees.FirstOrDefault(item =>
            string.Equals(item.Id, proposal.WorktreeId, StringComparison.Ordinal));
        if (worktree is null || !worktree.IsDetached || worktree.IsDirty ||
            !string.Equals(worktree.CommitSha, proposal.CommitSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The approved worktree is no longer clean and unchanged. No push was sent.");

        // Fixed command, one origin, one full ref update. There is deliberately no
        // --force, --force-with-lease, --all, --mirror, --tags, delete, or user command.
        var push = await _git.RunAsync(
            _workspaceRoot,
            ["-C", worktree.Path,
             "-c", "remote.origin.mirror=false",
             "-c", "push.followTags=false",
             "-c", "push.recurseSubmodules=no",
             "push", "--porcelain", "--no-verify", "--",
             "origin", $"HEAD:refs/heads/{proposal.BranchName}"],
            accessToken, RemotePushTimeout, cancellationToken).ConfigureAwait(false);
        if (push.ExitCode != 0)
        {
            var detail = push.StandardError.Trim();
            if (string.IsNullOrWhiteSpace(detail)) detail = push.StandardOutput.Trim();
            if (detail.Length > 800) detail = detail[..800];
            throw new InvalidOperationException(
                "GitHub did not confirm the push. The one-use approval is consumed. The request may have reached GitHub; inspect the remote branch before requesting another attempt." +
                (string.IsNullOrWhiteSpace(detail) ? string.Empty : Environment.NewLine + detail));
        }

        string? remoteHeadAfterPush = null;
        try
        {
            remoteHeadAfterPush = await ReadRemoteBranchHeadAsync(
                worktree.Path, proposal.BranchName, accessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException or InvalidOperationException)
        {
            // A successful git push exit code is authoritative for the write attempt.
            // Keep the result, but do not claim that a follow-up read verified the tip.
        }

        return new GitHubLocalPushResult(
            proposal.RepositoryFullName,
            proposal.BranchName,
            proposal.CommitSha,
            remoteHeadAfterPush,
            string.Equals(remoteHeadAfterPush, proposal.CommitSha, StringComparison.OrdinalIgnoreCase));
    }

    private async Task EnsureCanonicalPushRemoteAsync(
        string worktreePath,
        string expectedRemoteUrl,
        CancellationToken cancellationToken)
    {
        var fetchUrl = await RunWorktreeGitAsync(
            worktreePath, ["remote", "get-url", "origin"], null, cancellationToken).ConfigureAwait(false);
        var pushUrl = await RunWorktreeGitAsync(
            worktreePath, ["remote", "get-url", "--push", "origin"], null, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(fetchUrl.StandardOutput.Trim(), expectedRemoteUrl, StringComparison.Ordinal) ||
            !string.Equals(pushUrl.StandardOutput.Trim(), expectedRemoteUrl, StringComparison.Ordinal))
            throw new InvalidDataException(
                "The worktree origin fetch/push URL does not match the selected canonical GitHub repository. No push is permitted.");
    }

    private async Task<string?> ReadRemoteBranchHeadAsync(
        string worktreePath,
        string branchName,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var result = await RunWorktreeGitAsync(
            worktreePath,
            ["ls-remote", "--heads", "origin", $"refs/heads/{branchName}"],
            accessToken,
            cancellationToken).ConfigureAwait(false);
        var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        if (lines.Length != 1)
            throw new InvalidDataException("GitHub returned an unexpected number of matching branch refs.");

        var parts = lines[0].TrimEnd('\r').Split('\t');
        if (parts.Length != 2 || !IsCommitId(parts[0]) ||
            !string.Equals(parts[1], $"refs/heads/{branchName}", StringComparison.Ordinal))
            throw new InvalidDataException("GitHub returned an invalid remote branch reference.");
        return parts[0].ToLowerInvariant();
    }

    private async Task<GitCommandResult> RunWorktreeGitAsync(
        string worktreePath,
        IReadOnlyList<string> arguments,
        string? accessToken,
        CancellationToken cancellationToken)
    {
        var fullArguments = new List<string> { "-C", worktreePath };
        fullArguments.AddRange(arguments);
        var result = await _git.RunAsync(
            _workspaceRoot, fullArguments, accessToken, LocalCommandTimeout, cancellationToken)
            .ConfigureAwait(false);
        EnsureSuccess(result, "Git " + arguments[0], accessToken);
        return result;
    }

    private static void ValidatePushProposal(GitHubLocalPushProposal proposal)
    {
        if (string.IsNullOrWhiteSpace(proposal.WorktreeId) ||
            !Guid.TryParseExact(proposal.WorktreeId, "N", out _) ||
            proposal.RepositoryId <= 0 ||
            string.IsNullOrWhiteSpace(proposal.RepositoryFullName) ||
            string.IsNullOrWhiteSpace(proposal.RemoteUrl) ||
            !IsCommitId(proposal.CommitSha) ||
            string.IsNullOrWhiteSpace(proposal.CommitSubject) ||
            proposal.CommitSubject.Length > 256 ||
            proposal.CommitSubject.Any(char.IsControl))
            throw new InvalidDataException("The approved local push proposal is invalid.");
        ValidatePushBranchName(proposal.BranchName);
        if (proposal.ExpectedRemoteSha is not null && !IsCommitId(proposal.ExpectedRemoteSha))
            throw new InvalidDataException("The approved remote branch SHA is invalid.");
    }

    private static void ValidatePushBranchName(string? branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) || branchName.Length > 255 ||
            branchName.StartsWith("-", StringComparison.Ordinal) ||
            branchName.EndsWith("/", StringComparison.Ordinal) ||
            branchName.EndsWith(".", StringComparison.Ordinal) ||
            branchName.Contains("..", StringComparison.Ordinal) ||
            branchName.Contains("//", StringComparison.Ordinal) ||
            branchName.Contains("@{", StringComparison.Ordinal) ||
            branchName.Split('/').Any(part => string.IsNullOrEmpty(part) ||
                part.StartsWith(".", StringComparison.Ordinal) ||
                part.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) ||
            branchName.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/')))
            throw new ArgumentException("Remote branch name is invalid or contains unsupported characters.", nameof(branchName));
    }
}
