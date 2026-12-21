namespace AIOrchestrator.Core.Accounts;

public sealed record LocalGitRepositorySelection(
    string RepositoryRoot,
    DateTimeOffset SelectedAt);

public interface ILocalGitRepositorySelectionStore
{
    Task<LocalGitRepositorySelection?> GetAsync(CancellationToken cancellationToken);
    Task SaveAsync(LocalGitRepositorySelection selection, CancellationToken cancellationToken);
    Task ClearAsync(CancellationToken cancellationToken);
}
