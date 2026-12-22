using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.Git;

namespace AIOrchestrator.Application.Accounts;

/// <summary>Validated description of the user's selected local Git repository.</summary>
public sealed record LocalGitRepositoryInfo(
    string RepositoryRoot,
    string RepositoryName,
    string HeadCommit,
    bool IsDirty);

/// <summary>
/// Creates disposable detached worktrees from an existing local Git repository.
/// The user's selected checkout is never used as the agent's writable directory.
/// </summary>
public sealed class LocalGitWorkspaceService : IAgentWorktreeProvider
{
    private const int MaximumWorktrees = 64;
    private static readonly TimeSpan LocalCommandTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan WorktreeCommandTimeout = TimeSpan.FromMinutes(5);

    private readonly ILocalGitRepositorySelectionStore _selectionStore;
    private readonly IGitCommandRunner _git;
    private readonly string _workspaceRoot;
    private readonly StringComparison _pathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LocalGitWorkspaceService(
        ILocalGitRepositorySelectionStore selectionStore,
        IGitCommandRunner git,
        string workspaceRoot)
    {
        _selectionStore = selectionStore ?? throw new ArgumentNullException(nameof(selectionStore));
        _git = git ?? throw new ArgumentNullException(nameof(git));
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _workspaceRoot = Path.GetFullPath(workspaceRoot);
        Directory.CreateDirectory(_workspaceRoot);
        EnsureManagedDirectory(_workspaceRoot);
    }

    public async Task<LocalGitRepositoryInfo?> GetSelectedRepositoryAsync(
        CancellationToken cancellationToken)
    {
        var selection = await _selectionStore.GetAsync(cancellationToken).ConfigureAwait(false);
        if (selection is null) return null;
        return await InspectRepositoryAsync(selection.RepositoryRoot, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LocalGitRepositoryInfo> SetSelectedRepositoryAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Path.IsPathFullyQualified(repositoryPath))
            throw new ArgumentException("Choose an existing absolute local Git repository path.", nameof(repositoryPath));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var inspected = await InspectRepositoryAsync(repositoryPath, cancellationToken).ConfigureAwait(false);
            var current = await _selectionStore.GetAsync(cancellationToken).ConfigureAwait(false);
            if (current is not null &&
                !string.Equals(Path.GetFullPath(current.RepositoryRoot), inspected.RepositoryRoot, _pathComparison) &&
                HasManagedWorktreeDirectories(current.RepositoryRoot))
            {
                throw new InvalidOperationException(
                    "The currently selected local repository still has application-managed worktrees. Remove those worktrees before switching to another local repository.");
            }

            await _selectionStore.SaveAsync(
                new LocalGitRepositorySelection(inspected.RepositoryRoot, DateTimeOffset.UtcNow),
                cancellationToken).ConfigureAwait(false);
            return inspected;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearSelectedRepositoryAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var selection = await _selectionStore.GetAsync(cancellationToken).ConfigureAwait(false);
            if (selection is not null && HasManagedWorktreeDirectories(selection.RepositoryRoot))
                throw new InvalidOperationException(
                    "The selected local repository still has application-managed worktrees. Remove them before clearing this repository selection.");
            await _selectionStore.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListAgentWorktreesAsync(
        CancellationToken cancellationToken)
    {
        var selection = await _selectionStore.GetAsync(cancellationToken).ConfigureAwait(false);
        if (selection is null) return [];

        var repository = await InspectRepositoryAsync(selection.RepositoryRoot, cancellationToken).ConfigureAwait(false);
        var worktreeRoot = GetWorktreeRoot(repository.RepositoryRoot);
        EnsureManagedDirectory(worktreeRoot);
        if (!Directory.Exists(worktreeRoot)) return [];

        var result = await RunGitAsync(repository.RepositoryRoot,
            ["worktree", "list", "--porcelain"], LocalCommandTimeout, cancellationToken).ConfigureAwait(false);

        var results = new List<GitHubDisposableWorktreeInfo>();
        foreach (var parsed in ParseWorktrees(result.StandardOutput))
        {
            if (parsed.IsBare) continue;
            var fullPath = Path.GetFullPath(parsed.Path);
            if (!IsWithin(worktreeRoot, fullPath)) continue;

            var id = Path.GetFileName(fullPath);
            if (!Guid.TryParseExact(id, "N", out _))
                continue;
            EnsureManagedDirectory(fullPath);
            if (parsed.Head is null || !IsCommitId(parsed.Head))
                throw new InvalidDataException("A local Git worktree returned an invalid HEAD commit identifier.");

            var status = await _git.RunAsync(
                _workspaceRoot,
                ["-C", fullPath, "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching"],
                null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);

            results.Add(new GitHubDisposableWorktreeInfo(
                id,
                fullPath,
                parsed.Head,
                parsed.IsDetached,
                status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StandardOutput),
                repository.RepositoryName,
                "Local Git"));
            if (results.Count > MaximumWorktrees)
                throw new InvalidDataException($"More than {MaximumWorktrees} managed local worktrees exist; remove old worktrees first.");
        }

        return results.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }

    public async Task<GitHubDisposableWorktreeInfo?> FindAgentWorktreeAsync(
        string worktreeId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(worktreeId)) return null;
        var worktrees = await ListAgentWorktreesAsync(cancellationToken).ConfigureAwait(false);
        return worktrees.FirstOrDefault(item =>
            string.Equals(item.Id, worktreeId, StringComparison.Ordinal));
    }

    public async Task<GitHubDisposableWorktreeInfo> CreateDisposableWorktreeAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var repository = await GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Choose a local Git repository in Settings first.");
            if (!IsCommitId(repository.HeadCommit))
                throw new InvalidOperationException("The selected local Git repository has no valid HEAD commit.");

            var worktreeRoot = GetWorktreeRoot(repository.RepositoryRoot);
            EnsureManagedDirectory(worktreeRoot);
            Directory.CreateDirectory(worktreeRoot);
            EnsureManagedDirectory(worktreeRoot);

            var current = await ListAgentWorktreesAsync(cancellationToken).ConfigureAwait(false);
            if (current.Count >= MaximumWorktrees)
                throw new InvalidOperationException($"The application supports at most {MaximumWorktrees} detached worktrees per local repository.");

            var id = Guid.NewGuid().ToString("N");
            var worktreePath = Path.Combine(worktreeRoot, id);
            EnsureContained(worktreeRoot, worktreePath);
            if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
                throw new IOException("The generated local worktree path already exists.");

            var add = await RunGitAsync(repository.RepositoryRoot,
                ["worktree", "add", "--detach", worktreePath, repository.HeadCommit],
                WorktreeCommandTimeout, cancellationToken).ConfigureAwait(false);
            if (!Directory.Exists(worktreePath))
                throw new InvalidDataException("Git reported a successful local worktree creation but the directory is missing.");
            EnsureManagedDirectory(worktreePath);

            var top = await RunGitAsync(worktreePath, ["rev-parse", "--show-toplevel"],
                LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(Path.GetFullPath(top.StandardOutput.Trim()), Path.GetFullPath(worktreePath), _pathComparison))
                throw new InvalidDataException("The new local worktree root did not match the application-managed path.");

            var status = await _git.RunAsync(
                _workspaceRoot,
                ["-C", worktreePath, "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching"],
                null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);

            return new GitHubDisposableWorktreeInfo(
                id, worktreePath, repository.HeadCommit, IsDetached: true,
                IsDirty: status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StandardOutput),
                RepositoryName: repository.RepositoryName, SourceKind: "Local Git");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveDisposableWorktreeAsync(
        string worktreeId,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(worktreeId, "N", out _))
            throw new ArgumentException("The local worktree identifier is invalid.", nameof(worktreeId));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var repository = await GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Choose the local Git repository first.");
            var worktrees = await ListAgentWorktreesAsync(cancellationToken).ConfigureAwait(false);
            var worktree = worktrees.FirstOrDefault(item =>
                string.Equals(item.Id, worktreeId, StringComparison.Ordinal));
            if (worktree is null)
                throw new InvalidOperationException("The requested worktree is not registered under the selected local repository.");
            if (!worktree.IsDetached)
                throw new InvalidOperationException("Only application-created detached worktrees may be removed.");
            if (worktree.IsDirty)
                throw new InvalidOperationException("This worktree contains modified, untracked, or ignored files. Review or move those files before removing it.");

            var expectedRoot = GetWorktreeRoot(repository.RepositoryRoot);
            var expectedPath = Path.GetFullPath(Path.Combine(expectedRoot, worktreeId));
            EnsureContained(expectedRoot, expectedPath);
            if (!string.Equals(expectedPath, Path.GetFullPath(worktree.Path), _pathComparison))
                throw new InvalidDataException("The local worktree path does not match the application-managed path.");

            _ = await RunGitAsync(repository.RepositoryRoot,
                ["worktree", "remove", expectedPath], WorktreeCommandTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (Directory.Exists(expectedPath))
                throw new InvalidDataException("Git reported successful local worktree removal but its directory still exists.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LocalGitRepositoryInfo> InspectRepositoryAsync(
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var requestedRoot = Path.GetFullPath(repositoryPath);
        if (!Directory.Exists(requestedRoot))
            throw new DirectoryNotFoundException("The selected local Git repository directory no longer exists.");
        var attributes = File.GetAttributes(requestedRoot);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The selected local Git repository root is a symbolic link or reparse point.");

        var top = await RunGitAsync(requestedRoot,
            ["rev-parse", "--show-toplevel"], LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        var root = Path.GetFullPath(top.StandardOutput.Trim());
        if (!Directory.Exists(root) ||
            !string.Equals(root, requestedRoot, _pathComparison))
            throw new InvalidDataException("Select the Git repository root itself, not a subdirectory.");

        var inside = await RunGitAsync(root,
            ["rev-parse", "--is-inside-work-tree"], LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(inside.StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The selected folder is not a non-bare Git working tree.");

        var head = await RunGitAsync(root,
            ["rev-parse", "HEAD"], LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        var commit = head.StandardOutput.Trim();
        if (!IsCommitId(commit))
            throw new InvalidDataException("The selected local Git repository returned an invalid or missing HEAD commit.");

        var status = await _git.RunAsync(
            _workspaceRoot,
            ["-C", root, "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching"],
            null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);

        var repositoryName = Path.GetFileName(root.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(repositoryName))
            repositoryName = root;

        return new LocalGitRepositoryInfo(
            root, repositoryName, commit,
            status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StandardOutput));
    }

    private async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            workingDirectory, arguments, null, timeout, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = result.StandardError.Trim();
            if (detail.Length > 800) detail = detail[..800];
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(detail)
                    ? $"Git failed with exit code {result.ExitCode}."
                    : $"Git failed with exit code {result.ExitCode}: {detail}");
        }
        return result;
    }

    private string GetWorktreeRoot(string repositoryRoot)
    {
        var identity = OperatingSystem.IsWindows()
            ? repositoryRoot.ToUpperInvariant()
            : repositoryRoot;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
        var root = Path.Combine(_workspaceRoot, key, "worktrees");
        EnsureContained(_workspaceRoot, root);
        return root;
    }

    private bool HasManagedWorktreeDirectories(string repositoryRoot)
    {
        var root = GetWorktreeRoot(repositoryRoot);
        if (!Directory.Exists(root)) return false;
        EnsureManagedDirectory(root);
        return Directory.EnumerateDirectories(root).Any();
    }

    private void EnsureManagedDirectory(string path)
    {
        EnsureContained(_workspaceRoot, path);
        var current = Path.GetFullPath(path);
        while (IsWithin(_workspaceRoot, current))
        {
            if (Directory.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("An application-managed Local Git directory is a symbolic link or reparse point.");
            if (string.Equals(current, _workspaceRoot, _pathComparison)) break;
            current = Path.GetDirectoryName(current)
                ?? throw new InvalidDataException("An application-managed Local Git directory has no parent.");
        }
    }

    private bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative == "." || (!Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, _pathComparison) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, _pathComparison));
    }

    private static void EnsureContained(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("The Local Git worktree path escaped the application-managed directory.");
    }

    private static IReadOnlyList<ParsedWorktree> ParseWorktrees(string text)
    {
        var parsed = new List<ParsedWorktree>();
        string? path = null;
        string? head = null;
        var detached = false;
        var bare = false;
        void Flush()
        {
            if (path is not null)
                parsed.Add(new ParsedWorktree(path, head, detached, bare));
            path = null;
            head = null;
            detached = false;
            bare = false;
        }

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                Flush();
                path = line["worktree ".Length..];
            }
            else if (line.StartsWith("HEAD ", StringComparison.Ordinal))
                head = line["HEAD ".Length..];
            else if (line.Equals("detached", StringComparison.Ordinal))
                detached = true;
            else if (line.Equals("bare", StringComparison.Ordinal))
                bare = true;
        }
        Flush();
        return parsed;
    }

    private static bool IsCommitId(string value) =>
        value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

    private sealed record ParsedWorktree(string Path, string? Head, bool IsDetached, bool IsBare);
}
