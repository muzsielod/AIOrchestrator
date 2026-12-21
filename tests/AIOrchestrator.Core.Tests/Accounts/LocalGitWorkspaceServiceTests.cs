using System.Text;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.Git;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class LocalGitWorkspaceServiceTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public async Task CreatesDetachedWorktreeOutsideOriginalCheckout()
    {
        var root = CreateRoot();
        try
        {
            var repositoryRoot = Path.Combine(root, "OriginalRepository");
            Directory.CreateDirectory(repositoryRoot);
            var sentinel = Path.Combine(repositoryRoot, "keep.txt");
            await File.WriteAllTextAsync(sentinel, "original checkout remains untouched");

            var selection = new StubLocalSelectionStore();
            var git = new StubGitCommandRunner(repositoryRoot);
            var service = new LocalGitWorkspaceService(selection, git, Path.Combine(root, "LocalGit"));

            var selected = await service.SetSelectedRepositoryAsync(repositoryRoot, CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            var listed = await service.ListAgentWorktreesAsync(CancellationToken.None);

            Assert.Equal(Path.GetFullPath(repositoryRoot), selected.RepositoryRoot);
            Assert.Equal(Commit, selected.HeadCommit);
            Assert.True(worktree.IsDetached);
            Assert.False(worktree.IsDirty);
            Assert.Equal("Local Git", worktree.SourceKind);
            Assert.Equal("OriginalRepository", worktree.RepositoryName);
            Assert.NotEqual(Path.GetFullPath(repositoryRoot), Path.GetFullPath(worktree.Path));
            Assert.True(worktree.Path.Contains(Path.Combine("LocalGit"), StringComparison.OrdinalIgnoreCase));
            Assert.Equal("original checkout remains untouched", await File.ReadAllTextAsync(sentinel));
            Assert.Single(listed);
            Assert.Equal(worktree.Id, listed[0].Id);
            Assert.Contains(git.Calls, call =>
                call.Arguments.SequenceEqual(new[]
                {
                    "worktree", "add", "--detach", worktree.Path, Commit
                }));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RefusesToRemoveModifiedLocalWorktree()
    {
        var root = CreateRoot();
        try
        {
            var repositoryRoot = CreateRepositoryRoot(root);
            var git = new StubGitCommandRunner(repositoryRoot);
            var service = new LocalGitWorkspaceService(
                new StubLocalSelectionStore(), git, Path.Combine(root, "LocalGit"));
            await service.SetSelectedRepositoryAsync(repositoryRoot, CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            git.MarkDirty(worktree.Path);

            var listed = Assert.Single(await service.ListAgentWorktreesAsync(CancellationToken.None));
            Assert.True(listed.IsDirty);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RemoveDisposableWorktreeAsync(worktree.Id, CancellationToken.None));
            Assert.True(Directory.Exists(worktree.Path));
            Assert.DoesNotContain(git.Calls, call =>
                call.Arguments.Contains("remove") && call.Arguments.Contains(worktree.Path));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RemovesOnlyCleanRegisteredLocalWorktree()
    {
        var root = CreateRoot();
        try
        {
            var repositoryRoot = CreateRepositoryRoot(root);
            var git = new StubGitCommandRunner(repositoryRoot);
            var service = new LocalGitWorkspaceService(
                new StubLocalSelectionStore(), git, Path.Combine(root, "LocalGit"));
            await service.SetSelectedRepositoryAsync(repositoryRoot, CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);

            await service.RemoveDisposableWorktreeAsync(worktree.Id, CancellationToken.None);

            Assert.False(Directory.Exists(worktree.Path));
            Assert.Empty(await service.ListAgentWorktreesAsync(CancellationToken.None));
            Assert.Contains(git.Calls, call =>
                call.Arguments.SequenceEqual(new[] { "worktree", "remove", worktree.Path }));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task CannotSwitchOrClearRepositoryWhileManagedWorktreesExist()
    {
        var root = CreateRoot();
        try
        {
            var firstRoot = CreateRepositoryRoot(root, "First");
            var secondRoot = CreateRepositoryRoot(root, "Second");
            var git = new StubGitCommandRunner(firstRoot, secondRoot);
            var selection = new StubLocalSelectionStore();
            var service = new LocalGitWorkspaceService(selection, git, Path.Combine(root, "LocalGit"));
            await service.SetSelectedRepositoryAsync(firstRoot, CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.SetSelectedRepositoryAsync(secondRoot, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ClearSelectedRepositoryAsync(CancellationToken.None));

            await service.RemoveDisposableWorktreeAsync(worktree.Id, CancellationToken.None);
            var switched = await service.SetSelectedRepositoryAsync(secondRoot, CancellationToken.None);
            Assert.Equal(Path.GetFullPath(secondRoot), switched.RepositoryRoot);
            Assert.Equal(Path.GetFullPath(secondRoot),
                (await selection.GetAsync(CancellationToken.None))!.RepositoryRoot);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RejectsSubdirectoryInsteadOfRepositoryRoot()
    {
        var root = CreateRoot();
        try
        {
            var repositoryRoot = CreateRepositoryRoot(root);
            var subdirectory = Path.Combine(repositoryRoot, "src");
            Directory.CreateDirectory(subdirectory);
            var git = new StubGitCommandRunner(repositoryRoot);
            var service = new LocalGitWorkspaceService(
                new StubLocalSelectionStore(), git, Path.Combine(root, "LocalGit"));

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.SetSelectedRepositoryAsync(subdirectory, CancellationToken.None));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static string CreateRepositoryRoot(string parent, string name = "Repository")
    {
        var path = Path.Combine(parent, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class StubLocalSelectionStore : ILocalGitRepositorySelectionStore
    {
        public LocalGitRepositorySelection? Selection { get; private set; }

        public Task<LocalGitRepositorySelection?> GetAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Selection);
        }

        public Task SaveAsync(LocalGitRepositorySelection selection, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Selection = selection;
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Selection = null;
            return Task.CompletedTask;
        }
    }

    private sealed class StubGitCommandRunner : IGitCommandRunner
    {
        private readonly HashSet<string> _repositories;
        private readonly HashSet<string> _worktrees = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly HashSet<string> _dirtyWorktrees = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        public StubGitCommandRunner(params string[] repositories)
        {
            _repositories = repositories.Select(Path.GetFullPath).ToHashSet(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }

        public List<GitInvocation> Calls { get; } = [];

        public void MarkDirty(string path) => _dirtyWorktrees.Add(Path.GetFullPath(path));

        public Task<GitCommandResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            string? accessToken,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cwd = Path.GetFullPath(workingDirectory);
            var args = arguments.ToArray();
            Calls.Add(new GitInvocation(cwd, args, accessToken));

            var repositoryRoot = _repositories.FirstOrDefault(repository =>
                string.Equals(repository, cwd, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                cwd.StartsWith(repository.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (repositoryRoot is not null)
            {
                if (args.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }))
                    return Result(repositoryRoot + Environment.NewLine);
                if (!string.Equals(repositoryRoot, cwd, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("Unexpected Git command from repository subdirectory: " + string.Join(" ", args));
                if (args.SequenceEqual(new[] { "rev-parse", "--is-inside-work-tree" }))
                    return Result("true" + Environment.NewLine);
                if (args.SequenceEqual(new[] { "rev-parse", "HEAD" }))
                    return Result(Commit + Environment.NewLine);
                if (args.SequenceEqual(new[] { "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching" }))
                    return Result(string.Empty);
                if (args.SequenceEqual(new[] { "worktree", "list", "--porcelain" }))
                {
                    var output = new StringBuilder()
                        .Append("worktree ").Append(cwd)
                        .Append(Environment.NewLine)
                        .Append("HEAD ").Append(Commit)
                        .Append(Environment.NewLine);
                    foreach (var worktree in _worktrees.Where(Directory.Exists))
                    {
                        output.Append(Environment.NewLine)
                            .Append("worktree ").Append(worktree)
                            .Append(Environment.NewLine)
                            .Append("HEAD ").Append(Commit)
                            .Append(Environment.NewLine)
                            .Append("detached").Append(Environment.NewLine);
                    }
                    return Result(output.ToString());
                }
                if (args.Length == 5 && args[0] == "worktree" &&
                    args[1] == "add" && args[2] == "--detach" && args[4] == Commit)
                {
                    var path = Path.GetFullPath(args[3]);
                    Directory.CreateDirectory(path);
                    _worktrees.Add(path);
                    return Success();
                }
                if (args.Length == 3 && args[0] == "worktree" &&
                    args[1] == "remove" && _worktrees.Contains(Path.GetFullPath(args[2])))
                {
                    var path = Path.GetFullPath(args[2]);
                    if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                    _worktrees.Remove(path);
                    _dirtyWorktrees.Remove(path);
                    return Success();
                }
            }

            if (_worktrees.Contains(cwd) &&
                args.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }))
                return Result(cwd + Environment.NewLine);

            if (args.Length >= 3 && args[0] == "-C")
            {
                var path = Path.GetFullPath(args[1]);
                var command = args[2..];
                if (command.SequenceEqual(new[] { "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching" }))
                    return _dirtyWorktrees.Contains(path) ? Result("!! modified-or-ignored" + Environment.NewLine) : Result(string.Empty);
                if (command.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }))
                    return Result(path + Environment.NewLine);
            }

            throw new InvalidOperationException("Unexpected Git command: " + string.Join(" ", args));
        }

        private static Task<GitCommandResult> Success() =>
            Task.FromResult(new GitCommandResult(0, string.Empty, string.Empty));

        private static Task<GitCommandResult> Result(string stdout, int exitCode = 0) =>
            Task.FromResult(new GitCommandResult(exitCode, stdout, string.Empty));

        public sealed record GitInvocation(string WorkingDirectory, string[] Arguments, string? AccessToken);
    }
}
