namespace AIOrchestrator.Core.Accounts;

public sealed record GitHubRepositorySelection(
    long InstallationId,
    long RepositoryId,
    string FullName,
    string? DefaultBranch,
    bool IsPrivate,
    DateTimeOffset SelectedAt);

public interface IGitHubRepositorySelectionStore
{
    Task<GitHubRepositorySelection?> GetAsync(CancellationToken cancellationToken);
    Task SaveAsync(GitHubRepositorySelection selection, CancellationToken cancellationToken);
    Task ClearAsync(CancellationToken cancellationToken);
}
