namespace AIOrchestrator.Application.Accounts;

/// <summary>
/// A source of application-managed detached worktrees. GitHub and local Git are separate
/// providers, but the coding agent consumes the same bounded worktree descriptor.
/// </summary>
public interface IAgentWorktreeProvider
{
    Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListAgentWorktreesAsync(
        CancellationToken cancellationToken);

    Task<GitHubDisposableWorktreeInfo?> FindAgentWorktreeAsync(
        string worktreeId,
        CancellationToken cancellationToken);
}

/// <summary>
/// Unified registry used by the local coding agent. IDs must be unique across sources;
/// ambiguity fails closed rather than selecting an arbitrary filesystem root.
/// </summary>
public interface IAgentWorktreeCatalog
{
    Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListDisposableWorktreesAsync(
        CancellationToken cancellationToken);

    Task<GitHubDisposableWorktreeInfo?> FindDisposableWorktreeAsync(
        string worktreeId,
        CancellationToken cancellationToken);
}

public sealed class CompositeAgentWorktreeCatalog : IAgentWorktreeCatalog
{
    private readonly IReadOnlyList<IAgentWorktreeProvider> _providers;

    public CompositeAgentWorktreeCatalog(params IAgentWorktreeProvider[] providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        if (providers.Length == 0 || providers.Any(provider => provider is null))
            throw new ArgumentException("At least one valid worktree provider is required.", nameof(providers));
        _providers = providers.ToArray();
    }

    public async Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListDisposableWorktreesAsync(
        CancellationToken cancellationToken)
    {
        var lists = await Task.WhenAll(_providers.Select(provider =>
            provider.ListAgentWorktreesAsync(cancellationToken))).ConfigureAwait(false);
        var worktrees = lists.SelectMany(items => items)
            .Where(item => item.IsDetached)
            .ToArray();

        var duplicate = worktrees.GroupBy(item => item.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidDataException(
                "Multiple Git providers returned the same worktree identifier. The agent will not choose an ambiguous path.");

        return worktrees.OrderBy(item => item.SourceKind, StringComparer.Ordinal)
            .ThenBy(item => item.RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<GitHubDisposableWorktreeInfo?> FindDisposableWorktreeAsync(
        string worktreeId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(worktreeId)) return null;
        var matches = await Task.WhenAll(_providers.Select(provider =>
            provider.FindAgentWorktreeAsync(worktreeId, cancellationToken))).ConfigureAwait(false);
        var found = matches.Where(item => item is not null).Cast<GitHubDisposableWorktreeInfo>().ToArray();
        if (found.Length > 1)
            throw new InvalidDataException("A worktree identifier is ambiguous across Git providers.");
        return found.SingleOrDefault();
    }
}
