namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// Read-only registry of detached worktrees the local coding agent may use.
/// Every returned path must be inside an application-managed worktree root.
/// </summary>
public interface IAgentWorktreeCatalog
{
    Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListDisposableWorktreesAsync(
        CancellationToken cancellationToken);

    Task<GitHubDisposableWorktreeInfo?> FindDisposableWorktreeAsync(
        string worktreeId,
        CancellationToken cancellationToken);
}
