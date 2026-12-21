using System.Collections.Concurrent;
using System.Globalization;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Infrastructure.Git;
using AIOrchestrator.Infrastructure.Execution;

namespace AIOrchestrator.Application.Accounts;

public interface IGitHubRepositoryCloneContext
{
    Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken);
    Task<string> GetValidatedAccessTokenForGitCloneAsync(CancellationToken cancellationToken);
}

public sealed record GitHubLocalWorkspaceInfo(
    long RepositoryId,
    string FullName,
    string RemoteUrl,
    string RepositoryDirectory,
    string BareRepositoryPath,
    string? DefaultBranch,
    string? HeadCommit);

public sealed record GitHubDisposableWorktreeInfo(
    string Id,
    string Path,
    string CommitSha,
    bool IsDetached,
    bool IsDirty,
    string RepositoryName = "",
    string SourceKind = "GitHub");

/// <summary>
/// Manages a local bare clone and isolated detached worktrees for the explicitly selected
/// GitHub repository. The Git repository metadata is the source of truth; no credentials
/// or source contents are copied into SQLite.
/// </summary>
public sealed partial class GitHubLocalWorkspaceService : IWorkspaceEditPreflight, IAgentWorktreeProvider
{
    private const int MaximumWorktrees = 64;
    private static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LocalCommandTimeout = TimeSpan.FromSeconds(30);
    private readonly IGitHubRepositoryCloneContext _repositoryContext;
    private readonly IGitCommandRunner _git;
    private readonly IWorkspaceEditFileSystem _workspaceEditFileSystem;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _workspaceEditApplyGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _workspaceRoot;
    private readonly StringComparison _pathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public GitHubLocalWorkspaceService(
        IGitHubRepositoryCloneContext repositoryContext,
        IGitCommandRunner git,
        string workspaceRoot,
        ILocalDotnetTestRunner? dotnetTestRunner = null,
        IWorkspaceEditFileSystem? workspaceEditFileSystem = null)
    {
        _repositoryContext = repositoryContext ?? throw new ArgumentNullException(nameof(repositoryContext));
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _dotnetTestRunner = dotnetTestRunner;
        _workspaceEditFileSystem = workspaceEditFileSystem ?? new PhysicalWorkspaceEditFileSystem();
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _workspaceRoot = Path.GetFullPath(workspaceRoot);
    }

    public async Task<GitHubLocalWorkspaceInfo?> GetSelectedWorkspaceAsync(
        CancellationToken cancellationToken)
    {
        var selection = await GetSelectionAsync(cancellationToken).ConfigureAwait(false);
        var paths = GetPaths(selection);
        EnsureRootExists();
        EnsureSafePath(paths.RepositoryDirectory);
        if (!Directory.Exists(paths.BareRepositoryPath))
        {
            if (File.Exists(paths.BareRepositoryPath))
                throw new InvalidDataException("The local repository path exists as a file; it will not be overwritten.");
            return null;
        }

        EnsureSafePath(paths.RepositoryDirectory);
        EnsureSafePath(paths.BareRepositoryPath);
        return await ReadWorkspaceAsync(selection, paths, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubLocalWorkspaceInfo> CloneSelectedRepositoryAsync(
        CancellationToken cancellationToken)
    {
        var selection = await GetSelectionAsync(cancellationToken).ConfigureAwait(false);
        var paths = GetPaths(selection);
        EnsureRootExists();
        EnsureSafePath(paths.RepositoryDirectory);

        if (Directory.Exists(paths.BareRepositoryPath))
        {
            EnsureSafePath(paths.RepositoryDirectory);
            EnsureSafePath(paths.BareRepositoryPath);
            return await ReadWorkspaceAsync(selection, paths, cancellationToken).ConfigureAwait(false);
        }
        if (File.Exists(paths.BareRepositoryPath))
            throw new InvalidDataException("The local repository path exists as a file; it will not be overwritten.");

        Directory.CreateDirectory(paths.RepositoryDirectory);
        EnsureSafePath(paths.RepositoryDirectory);

        if (Directory.EnumerateDirectories(paths.RepositoryDirectory, "repository.git.partial-*").Any())
            throw new InvalidOperationException(
                "An interrupted clone was found. Review and remove its partial directory manually before cloning again.");

        var accessToken = await _repositoryContext.GetValidatedAccessTokenForGitCloneAsync(cancellationToken)
            .ConfigureAwait(false);
        var stagingPath = Path.Combine(
            paths.RepositoryDirectory, "repository.git.partial-" + Guid.NewGuid().ToString("N"));
        EnsureContained(paths.RepositoryDirectory, stagingPath);

        var arguments = new List<string> { "clone", "--bare", "--no-tags", "--single-branch" };
        if (!string.IsNullOrWhiteSpace(selection.DefaultBranch))
        {
            arguments.Add("--branch");
            arguments.Add(selection.DefaultBranch);
        }
        arguments.Add("--");
        arguments.Add(paths.RemoteUrl);
        arguments.Add(stagingPath);

        try
        {
            var result = await _git.RunAsync(
                _workspaceRoot, arguments, accessToken, CloneTimeout, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "Git clone", accessToken);
            if (!Directory.Exists(stagingPath))
                throw new InvalidDataException("Git reported a successful clone but did not create the expected repository directory.");

            EnsureSafePath(stagingPath);
            var stagedPaths = paths with { BareRepositoryPath = stagingPath };
            _ = await ReadWorkspaceAsync(selection, stagedPaths, cancellationToken).ConfigureAwait(false);

            if (Directory.Exists(paths.BareRepositoryPath) || File.Exists(paths.BareRepositoryPath))
                throw new IOException("The local repository path was created by another process; the clone was not installed.");
            Directory.Move(stagingPath, paths.BareRepositoryPath);
            EnsureSafePath(paths.BareRepositoryPath);
            return await ReadWorkspaceAsync(selection, paths, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteStagingDirectory(stagingPath);
            throw;
        }
    }

    public async Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListDisposableWorktreesAsync(
        CancellationToken cancellationToken)
    {
        var workspace = await GetSelectedWorkspaceAsync(cancellationToken).ConfigureAwait(false);
        if (workspace is null) return [];

        var paths = GetPaths(await GetSelectionAsync(cancellationToken).ConfigureAwait(false));
        var result = await RunCheckedAsync(
            ["--git-dir", workspace.BareRepositoryPath, "worktree", "list", "--porcelain"],
            cancellationToken).ConfigureAwait(false);

        var worktrees = new List<GitHubDisposableWorktreeInfo>();
        foreach (var parsed in ParseWorktrees(result.StandardOutput))
        {
            if (parsed.IsBare) continue;
            var fullPath = Path.GetFullPath(parsed.Path);
            if (!IsWithin(paths.WorktreeRoot, fullPath)) continue;

            var id = Path.GetFileName(fullPath);
            if (!Guid.TryParseExact(id, "N", out _))
                continue;
            if (worktrees.Count >= MaximumWorktrees)
                throw new InvalidDataException($"More than {MaximumWorktrees} managed worktrees exist; remove old worktrees before creating more.");

            EnsureSafePath(fullPath);
            if (parsed.Head is null || !IsCommitId(parsed.Head))
                throw new InvalidDataException("A managed worktree returned an invalid HEAD commit identifier.");
            var isDirty = true;
            if (Directory.Exists(fullPath))
            {
                var status = await _git.RunAsync(
                    _workspaceRoot,
                    ["-C", fullPath, "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching"],
                    null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
                isDirty = status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StandardOutput);
            }

            worktrees.Add(new GitHubDisposableWorktreeInfo(
                id, fullPath, parsed.Head ?? string.Empty, parsed.IsDetached, isDirty,
                workspace.FullName, "GitHub"));
        }

        return worktrees.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }

    public async Task<IReadOnlyList<GitHubDisposableWorktreeInfo>> ListAgentWorktreesAsync(
        CancellationToken cancellationToken)
    {
        if (await _repositoryContext.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false) is null)
            return [];
        return await ListDisposableWorktreesAsync(cancellationToken).ConfigureAwait(false);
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
        var selection = await GetSelectionAsync(cancellationToken).ConfigureAwait(false);
        var paths = GetPaths(selection);
        var workspace = await GetSelectedWorkspaceAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Clone the selected repository locally before creating a worktree.");
        if (string.IsNullOrWhiteSpace(workspace.HeadCommit))
            throw new InvalidOperationException("The selected repository has no commit yet, so Git cannot create a worktree.");

        EnsureSafePath(paths.WorktreeRoot);
        Directory.CreateDirectory(paths.WorktreeRoot);
        EnsureSafePath(paths.WorktreeRoot);
        var existingWorktrees = await ListDisposableWorktreesAsync(cancellationToken).ConfigureAwait(false);
        if (existingWorktrees.Count >= MaximumWorktrees)
            throw new InvalidOperationException($"The application supports at most {MaximumWorktrees} disposable worktrees per repository.");

        var id = Guid.NewGuid().ToString("N");
        var worktreePath = Path.Combine(paths.WorktreeRoot, id);
        EnsureContained(paths.WorktreeRoot, worktreePath);
        if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
            throw new IOException("The generated worktree path already exists; no files were changed.");

        _ = await RunCheckedAsync(
            ["--git-dir", workspace.BareRepositoryPath, "worktree", "add", "--detach", worktreePath, workspace.HeadCommit],
            cancellationToken).ConfigureAwait(false);
        if (!Directory.Exists(worktreePath))
            throw new InvalidDataException("Git reported a successful worktree creation but did not create the expected directory.");
        EnsureSafePath(worktreePath);

        var status = await _git.RunAsync(
            _workspaceRoot,
            ["-C", worktreePath, "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching"],
            null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        return new GitHubDisposableWorktreeInfo(
            id, worktreePath, workspace.HeadCommit, IsDetached: true,
            IsDirty: status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StandardOutput),
            RepositoryName: workspace.FullName, SourceKind: "GitHub");
    }

    public async Task RemoveDisposableWorktreeAsync(
        string worktreeId,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(worktreeId, "N", out _))
            throw new ArgumentException("The worktree identifier is invalid.", nameof(worktreeId));

        var selection = await GetSelectionAsync(cancellationToken).ConfigureAwait(false);
        var paths = GetPaths(selection);
        var workspace = await GetSelectedWorkspaceAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The selected repository has no local clone.");

        var worktrees = await ListDisposableWorktreesAsync(cancellationToken).ConfigureAwait(false);
        var worktree = worktrees.FirstOrDefault(item =>
            string.Equals(item.Id, worktreeId, StringComparison.Ordinal));
        if (worktree is null)
            throw new InvalidOperationException("The requested worktree is not registered under the selected repository.");

        var expectedPath = Path.GetFullPath(Path.Combine(paths.WorktreeRoot, worktreeId));
        if (!string.Equals(expectedPath, Path.GetFullPath(worktree.Path), _pathComparison))
            throw new InvalidDataException("The registered worktree path does not match the application-managed path.");
        if (!worktree.IsDetached)
            throw new InvalidOperationException(
                "This worktree is attached to a branch and is not an application-created disposable worktree.");
        if (worktree.IsDirty)
            throw new InvalidOperationException(
                "This worktree contains modified, untracked, or ignored files. Review or move those files before removing it.");

        _ = await RunCheckedAsync(
            ["--git-dir", workspace.BareRepositoryPath, "worktree", "remove", expectedPath],
            cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(expectedPath))
            throw new InvalidDataException("Git reported successful removal but the worktree directory still exists.");
    }

    private async Task<GitHubRepositorySelection> GetSelectionAsync(CancellationToken cancellationToken)
    {
        var selection = await _repositoryContext.GetSelectedRepositoryAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Select a GitHub repository before using local workspaces.");
        ValidateSelection(selection);
        return selection;
    }

    private async Task<GitHubLocalWorkspaceInfo> ReadWorkspaceAsync(
        GitHubRepositorySelection selection, WorkspacePaths paths, CancellationToken cancellationToken)
    {
        var bare = await RunCheckedAsync(
            ["--git-dir", paths.BareRepositoryPath, "rev-parse", "--is-bare-repository"],
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(bare.StandardOutput.Trim(), "true", StringComparison.Ordinal))
            throw new InvalidDataException("The existing local repository is not a bare Git repository.");

        var remote = await RunCheckedAsync(
            ["--git-dir", paths.BareRepositoryPath, "remote", "get-url", "origin"],
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(remote.StandardOutput.Trim(), paths.RemoteUrl, StringComparison.Ordinal))
            throw new InvalidDataException("The existing local repository has a different origin URL and will not be reused.");

        var head = await _git.RunAsync(
            _workspaceRoot, ["--git-dir", paths.BareRepositoryPath, "rev-parse", "HEAD"],
            null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        var headCommit = head.ExitCode == 0 ? head.StandardOutput.Trim() : null;
        if (headCommit is not null && !IsCommitId(headCommit))
            throw new InvalidDataException("The local repository returned an invalid HEAD commit identifier.");

        return new GitHubLocalWorkspaceInfo(
            selection.RepositoryId, selection.FullName, paths.RemoteUrl,
            paths.RepositoryDirectory, paths.BareRepositoryPath, selection.DefaultBranch, headCommit);
    }

    private async Task<GitCommandResult> RunCheckedAsync(
        IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            _workspaceRoot, arguments, null, LocalCommandTimeout, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "Git", accessToken: null);
        return result;
    }

    private static void EnsureSuccess(GitCommandResult result, string operation, string? accessToken)
    {
        if (result.ExitCode == 0) return;
        var detail = result.StandardError.Trim();
        if (!string.IsNullOrEmpty(accessToken))
            detail = detail.Replace(accessToken, "[REDACTED]", StringComparison.Ordinal);
        if (detail.Length > 800) detail = detail[..800];
        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(detail)
                ? $"{operation} failed with Git exit code {result.ExitCode}."
                : $"{operation} failed with Git exit code {result.ExitCode}: {detail}");
    }

    private WorkspacePaths GetPaths(GitHubRepositorySelection selection)
    {
        var repositoryDirectory = Path.Combine(
            _workspaceRoot, selection.RepositoryId.ToString(CultureInfo.InvariantCulture));
        var barePath = Path.Combine(repositoryDirectory, "repository.git");
        var worktreeRoot = Path.Combine(repositoryDirectory, "worktrees");
        EnsureContained(_workspaceRoot, repositoryDirectory);
        EnsureContained(_workspaceRoot, barePath);
        EnsureContained(_workspaceRoot, worktreeRoot);
        return new WorkspacePaths(repositoryDirectory, barePath, worktreeRoot, BuildRemoteUrl(selection.FullName));
    }

    private void EnsureRootExists()
    {
        Directory.CreateDirectory(_workspaceRoot);
        EnsureSafePath(_workspaceRoot);
    }

    private void EnsureSafePath(string path)
    {
        EnsureContained(_workspaceRoot, path);
        var current = Path.GetFullPath(path);
        while (IsWithin(_workspaceRoot, current))
        {
            if (Directory.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A managed Git workspace path is a symbolic link or reparse point; refusing to use it.");
            if (string.Equals(current, _workspaceRoot, _pathComparison)) break;
            current = Path.GetDirectoryName(current)
                ?? throw new InvalidDataException("A managed Git workspace path has no parent directory.");
        }
    }

    private bool IsWithin(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = Path.GetRelativePath(rootFull, pathFull);
        return relative == "." ||
            (!Path.IsPathRooted(relative) &&
             relative != ".." &&
             !relative.StartsWith(".." + Path.DirectorySeparatorChar, _pathComparison) &&
             !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, _pathComparison));
    }

    private static void EnsureContained(string root, string path)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathFull = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = Path.GetRelativePath(rootFull, pathFull);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("The Git workspace path escaped the application-managed directory.");
    }

    private static string BuildRemoteUrl(string fullName)
    {
        var parts = fullName.Split('/');
        if (parts.Length != 2 || !IsSafeGitHubSegment(parts[0]) || !IsSafeGitHubSegment(parts[1]))
            throw new InvalidDataException("The selected GitHub repository name is invalid.");
        return $"https://github.com/{parts[0]}/{parts[1]}.git";
    }

    private static bool IsSafeGitHubSegment(string value) =>
        value.Length is > 0 and <= 100 &&
        value != "." && value != ".." &&
        !value.StartsWith("-", StringComparison.Ordinal) &&
        value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static void ValidateSelection(GitHubRepositorySelection selection)
    {
        if (selection.InstallationId <= 0 || selection.RepositoryId <= 0)
            throw new InvalidDataException("The selected GitHub repository metadata is invalid.");
        _ = BuildRemoteUrl(selection.FullName);
        if (selection.DefaultBranch is { Length: > 255 } ||
            selection.DefaultBranch?.Any(char.IsControl) == true ||
            selection.DefaultBranch?.StartsWith("-", StringComparison.Ordinal) == true)
            throw new InvalidDataException("The selected repository's default branch name is invalid.");
    }

    private static bool IsCommitId(string value) =>
        value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

    private static IReadOnlyList<ParsedWorktree> ParseWorktrees(string output)
    {
        var results = new List<ParsedWorktree>();
        string? path = null;
        string? head = null;
        var detached = false;
        var bare = false;

        void Add()
        {
            if (!string.IsNullOrWhiteSpace(path))
                results.Add(new ParsedWorktree(path, head, detached, bare));
            path = null;
            head = null;
            detached = false;
            bare = false;
        }

        foreach (var rawLine in output.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            if (rawLine.Length == 0)
            {
                Add();
                continue;
            }
            if (rawLine.StartsWith("worktree ", StringComparison.Ordinal))
                path = rawLine["worktree ".Length..];
            else if (rawLine.StartsWith("HEAD ", StringComparison.Ordinal))
                head = rawLine["HEAD ".Length..];
            else if (rawLine == "detached")
                detached = true;
            else if (rawLine == "bare")
                bare = true;
        }
        Add();
        return results;
    }

    private static void TryDeleteStagingDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record WorkspacePaths(
        string RepositoryDirectory, string BareRepositoryPath, string WorktreeRoot, string RemoteUrl);

    private sealed record ParsedWorktree(string Path, string? Head, bool IsDetached, bool IsBare);
}
