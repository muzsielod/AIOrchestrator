using System.Text;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.Git;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubLocalWorkspaceServiceTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string AccessToken = "ghu_test_token_123456";

    [Fact]
    public async Task CloneUsesValidatedTokenOutsideArgumentsAndCreatesBareRepository()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);

            var workspace = await service.CloneSelectedRepositoryAsync(CancellationToken.None);

            Assert.True(Directory.Exists(workspace.BareRepositoryPath));
            Assert.Equal("https://github.com/octo/example.git", workspace.RemoteUrl);
            Assert.Equal(Commit, workspace.HeadCommit);
            Assert.Equal(1, context.TokenRequestCount);

            var clone = Assert.Single(git.Calls.Where(call => call.Arguments.FirstOrDefault() == "clone"));
            Assert.Equal(AccessToken, clone.AccessToken);
            Assert.False(string.Join(" ", clone.Arguments).Contains(AccessToken, StringComparison.Ordinal));
            Assert.False(string.Join(" ", clone.Arguments).Contains("x-access-token", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("--bare", clone.Arguments);
            Assert.Contains("--single-branch", clone.Arguments);
            Assert.Contains("--branch", clone.Arguments);
            Assert.Equal("main", clone.Arguments[Array.IndexOf(clone.Arguments, "--branch") + 1]);

            var revalidatedWorkspace = await service.GetSelectedWorkspaceAsync(CancellationToken.None);
            Assert.NotNull(revalidatedWorkspace);
            Assert.Equal(workspace.BareRepositoryPath, revalidatedWorkspace.BareRepositoryPath);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task ExistingUnknownDirectoryIsNeverOverwrittenOrClonedInto()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);
            var unknownPath = Path.Combine(root, "42", "repository.git");
            Directory.CreateDirectory(unknownPath);
            var sentinel = Path.Combine(unknownPath, "keep.txt");
            await File.WriteAllTextAsync(sentinel, "do not overwrite");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.CloneSelectedRepositoryAsync(CancellationToken.None));

            Assert.Equal("do not overwrite", await File.ReadAllTextAsync(sentinel));
            Assert.Equal(0, context.TokenRequestCount);
            Assert.DoesNotContain(git.Calls, call => call.Arguments.FirstOrDefault() == "clone");
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task CreatesUniqueDetachedWorktreesInsideManagedRoot()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);
            var workspace = await service.CloneSelectedRepositoryAsync(CancellationToken.None);

            var first = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            var second = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            var listed = await service.ListDisposableWorktreesAsync(CancellationToken.None);

            Assert.NotEqual(first.Id, second.Id);
            Assert.True(first.IsDetached);
            Assert.True(second.IsDetached);
            Assert.Equal(Commit, first.CommitSha);
            Assert.Equal(Commit, second.CommitSha);
            Assert.True(Directory.Exists(first.Path));
            Assert.True(Directory.Exists(second.Path));
            var expectedPrefix = workspace.RepositoryDirectory + Path.DirectorySeparatorChar;
            Assert.True(first.Path.StartsWith(expectedPrefix,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            Assert.Equal(2, listed.Count);
            Assert.All(listed, worktree => Assert.False(worktree.IsDirty));

            var addCalls = git.Calls.Where(call => call.Arguments.Contains("add")).ToArray();
            Assert.Equal(2, addCalls.Length);
            Assert.All(addCalls, call => Assert.Contains("--detach", call.Arguments));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RefusesToRemoveWorktreeContainingChangesOrIgnoredFiles()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);
            await service.CloneSelectedRepositoryAsync(CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            git.MarkDirty(worktree.Path);

            var listed = Assert.Single(await service.ListDisposableWorktreesAsync(CancellationToken.None));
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
    public async Task RemovesOnlyCleanRegisteredWorktreeWithoutForce()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);
            var workspace = await service.CloneSelectedRepositoryAsync(CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);

            await service.RemoveDisposableWorktreeAsync(worktree.Id, CancellationToken.None);

            Assert.False(Directory.Exists(worktree.Path));
            Assert.True(Directory.Exists(workspace.BareRepositoryPath));
            var remove = Assert.Single(git.Calls.Where(call =>
                call.Arguments.Contains("remove") && call.Arguments.Contains(worktree.Path)));
            Assert.DoesNotContain("--force", remove.Arguments);
            Assert.Empty(await service.ListDisposableWorktreesAsync(CancellationToken.None));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData("../other/repo")]
    [InlineData("octo/../repo")]
    [InlineData("octo/repo/extra")]
    [InlineData("-option/repo")]
    public async Task RejectsUnsafeRepositoryNamesBeforeCreatingWorkspace(string fullName)
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection(fullName));
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.CloneSelectedRepositoryAsync(CancellationToken.None));

            Assert.Empty(git.Calls);
            Assert.Equal(0, context.TokenRequestCount);
            Assert.False(Directory.Exists(Path.Combine(root, "42")));
        }
        finally
        {
            DeleteRoot(root);
        }
    }


    [Fact]
    public async Task PushRequiresCleanManagedWorktreeAndUsesOneNonForceBranchRef()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);
            await service.CloneSelectedRepositoryAsync(CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            var proposal = await service.PreparePushAsync(worktree.Id, "feature/publish", AccessToken, CancellationToken.None);
            Assert.Equal(Commit, proposal.CommitSha);
            Assert.Equal("Add test commit", proposal.CommitSubject);
            Assert.Equal(StubGitCommandRunner.InitialRemoteHead, proposal.ExpectedRemoteSha);

            var result = await service.ExecuteApprovedPushAsync(proposal, AccessToken, CancellationToken.None);
            Assert.True(result.RemoteHeadVerified);
            Assert.Equal(Commit, result.RemoteHeadAfterPush);
            var push = Assert.Single(git.Calls.Where(call => call.Arguments.Contains("push")));
            Assert.Equal(new[] { "-C", worktree.Path, "-c", "remote.origin.mirror=false", "-c", "push.followTags=false", "-c", "push.recurseSubmodules=no", "push", "--porcelain", "--no-verify", "--", "origin", "HEAD:refs/heads/feature/publish" }, push.Arguments);
            Assert.Equal(AccessToken, push.AccessToken);
            Assert.DoesNotContain(AccessToken, string.Join(" ", push.Arguments), StringComparison.Ordinal);
            Assert.DoesNotContain("--force", push.Arguments);
            Assert.DoesNotContain("--all", push.Arguments);
            Assert.DoesNotContain("--tags", push.Arguments);
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task PushRefusesDirtyWorktreeAndInvalidBranchNames()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);
            await service.CloneSelectedRepositoryAsync(CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            git.MarkDirty(worktree.Path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreparePushAsync(worktree.Id, "feature/publish", AccessToken, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => service.PreparePushAsync(worktree.Id, "../main", AccessToken, CancellationToken.None));
            Assert.DoesNotContain(git.Calls, call => call.Arguments.Contains("push"));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task PushRevalidatesRemoteTipAndDoesNotPushWhenItChangedAfterApproval()
    {
        var root = CreateRoot();
        try
        {
            var context = new StubCloneContext(Selection());
            var git = new StubGitCommandRunner();
            var service = new GitHubLocalWorkspaceService(context, git, root);
            await service.CloneSelectedRepositoryAsync(CancellationToken.None);
            var worktree = await service.CreateDisposableWorktreeAsync(CancellationToken.None);
            var proposal = await service.PreparePushAsync(worktree.Id, "feature/publish", AccessToken, CancellationToken.None);
            git.RemoteHeadSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteApprovedPushAsync(proposal, AccessToken, CancellationToken.None));
            Assert.DoesNotContain(git.Calls, call => call.Arguments.Contains("push"));
        }
        finally { DeleteRoot(root); }
    }

    private static GitHubRepositorySelection Selection(string fullName = "octo/example") =>
        new(7, 42, fullName, "main", false, DateTimeOffset.UtcNow);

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

    private sealed class StubCloneContext(GitHubRepositorySelection selection) : IGitHubRepositoryCloneContext
    {
        public int TokenRequestCount { get; private set; }

        public Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<GitHubRepositorySelection?>(selection);
        }

        public Task<string> GetValidatedAccessTokenForGitCloneAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TokenRequestCount++;
            return Task.FromResult(AccessToken);
        }
    }

    private sealed class StubGitCommandRunner : IGitCommandRunner
    {
        private readonly HashSet<string> _dirtyWorktrees = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        public const string InitialRemoteHead = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        public string RemoteHeadSha { get; set; } = InitialRemoteHead;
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
            var args = arguments.ToArray();
            Calls.Add(new GitInvocation(args, accessToken));

            if (args.Length > 0 && args[0] == "clone")
            {
                var stagingPath = args[^1];
                Directory.CreateDirectory(stagingPath);
                File.WriteAllText(Path.Combine(stagingPath, ".fake-bare-repository"), "git");
                return Success();
            }

            if (args.Length >= 4 && args[0] == "--git-dir")
            {
                var barePath = args[1];
                var command = args[2..];
                var isFakeBare = File.Exists(Path.Combine(barePath, ".fake-bare-repository"));

                if (command.SequenceEqual(new[] { "rev-parse", "--is-bare-repository" }))
                    return Result(isFakeBare ? "true\n" : "false\n", isFakeBare ? 0 : 1);

                if (command.SequenceEqual(new[] { "remote", "get-url", "origin" }))
                    return isFakeBare
                        ? Result("https://github.com/octo/example.git\n")
                        : Result("fatal: not a git repository\n", 128);

                if (command.SequenceEqual(new[] { "rev-parse", "HEAD" }))
                    return isFakeBare
                        ? Result(Commit + "\n")
                        : Result("fatal: not a git repository\n", 128);

                if (command.SequenceEqual(new[] { "worktree", "list", "--porcelain" }))
                {
                    if (!isFakeBare)
                        return Result("fatal: not a git repository\n", 128);
                    var output = new StringBuilder();
                    output.Append("worktree ").Append(barePath).Append("\nbare\n\n");
                    foreach (var worktree in Calls
                        .Where(call => call.Arguments.Length >= 7 &&
                            call.Arguments[0] == "--git-dir" &&
                            call.Arguments[1] == barePath &&
                            call.Arguments[2] == "worktree" &&
                            call.Arguments[3] == "add")
                        .Select(call => call.Arguments[5])
                        .Where(Directory.Exists)
                        .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                    {
                        output.Append("worktree ").Append(worktree)
                            .Append("\nHEAD ").Append(Commit)
                            .Append("\ndetached\n\n");
                    }
                    return Result(output.ToString());
                }

                if (command.Length >= 5 && command[0] == "worktree" && command[1] == "add")
                {
                    var path = command[3];
                    Directory.CreateDirectory(path);
                    return Success();
                }

                if (command.Length >= 3 && command[0] == "worktree" && command[1] == "remove")
                {
                    var path = command[2];
                    if (Directory.Exists(path))
                        Directory.Delete(path, recursive: true);
                    return Success();
                }
            }

            if (args.Length >= 3 && args[0] == "-C")
            {
                var path = Path.GetFullPath(args[1]);
                var command = args[2..];
                if (command.SequenceEqual(new[] { "status", "--porcelain=v1", "--untracked-files=all", "--ignored=matching" }))
                    return _dirtyWorktrees.Contains(path) ? Result("!! ignored-or-modified\n") : Result(string.Empty);
                if (command.SequenceEqual(new[] { "remote", "get-url", "origin" }) ||
                    command.SequenceEqual(new[] { "remote", "get-url", "--push", "origin" }))
                    return Result("https://github.com/octo/example.git\n");
                if (command.SequenceEqual(new[] { "rev-parse", "--verify", "HEAD^{commit}" }))
                    return Result(Commit + "\n");
                if (command.SequenceEqual(new[] { "show", "-s", "--format=%s", "HEAD" }))
                    return Result("Add test commit\n");
                if (command.SequenceEqual(new[] { "ls-remote", "--heads", "origin", "refs/heads/feature/publish" }))
                    return Result(RemoteHeadSha + "\trefs/heads/feature/publish\n");
                if (command.Length == 12 && command[0] == "-c" &&
                    command[1] == "remote.origin.mirror=false" && command[2] == "-c" &&
                    command[3] == "push.followTags=false" && command[4] == "-c" &&
                    command[5] == "push.recurseSubmodules=no" && command[6] == "push" &&
                    command[7] == "--porcelain" && command[8] == "--no-verify" &&
                    command[9] == "--" && command[10] == "origin" &&
                    command[11] == "HEAD:refs/heads/feature/publish")
                {
                    RemoteHeadSha = Commit;
                    return Success();
                }
            }

            throw new InvalidOperationException("Unexpected Git command: " + string.Join(" ", args));
        }

        private static Task<GitCommandResult> Success() => Task.FromResult(new GitCommandResult(0, string.Empty, string.Empty));

        private static Task<GitCommandResult> Result(string stdout, int exitCode = 0) =>
            Task.FromResult(new GitCommandResult(exitCode, stdout, string.Empty));
    }

    private sealed record GitInvocation(string[] Arguments, string? AccessToken);
}
