using System.Text;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.Execution;
using AIOrchestrator.Infrastructure.Git;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubLocalWorkspaceReviewServiceTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public async Task DiffPreviewIncludesTrackedAndUntrackedUtf8AndOmitsBinaryOrOversizedFiles()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, "notes.txt"), "added\n");
            await File.WriteAllBytesAsync(Path.Combine(layout.WorktreePath, "binary.dat"), [0, 1, 2, 0]);
            await File.WriteAllBytesAsync(Path.Combine(layout.WorktreePath, "large.txt"), new byte[70 * 1024]);

            var git = new StubGitCommandRunner(layout, "notes.txt\0binary.dat\0large.txt\0");
            var service = CreateService(root, layout, git, new StubDotnetTestRunner());

            var preview = await service.PreviewWorktreeDiffAsync(layout.WorktreeId, CancellationToken.None);

            Assert.Equal(layout.WorktreeId, preview.WorktreeId);
            Assert.Equal(2, preview.ChangedFileCount);
            Assert.Equal(2, preview.AddedLines);
            Assert.Equal(1, preview.DeletedLines);
            Assert.Contains("README.md", preview.PatchText, StringComparison.Ordinal);
            Assert.Contains("+tracked change", preview.PatchText, StringComparison.Ordinal);
            Assert.Contains("notes.txt", preview.PatchText, StringComparison.Ordinal);
            Assert.Contains("+added", preview.PatchText, StringComparison.Ordinal);
            Assert.DoesNotContain("binary.dat", preview.PatchText, StringComparison.Ordinal);
            Assert.DoesNotContain("large.txt", preview.PatchText, StringComparison.Ordinal);
            Assert.Equal(2, preview.SkippedFiles.Count);
            Assert.False(preview.IsTruncated);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task DiffPreviewRejectsPathTraversalFromGitUntrackedListing()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var outside = Path.Combine(root, "outside.txt");
            await File.WriteAllTextAsync(outside, "do not preview outside workspace");
            var git = new StubGitCommandRunner(layout, "../outside.txt\0");
            var service = CreateService(root, layout, git, new StubDotnetTestRunner());

            var preview = await service.PreviewWorktreeDiffAsync(layout.WorktreeId, CancellationToken.None);

            Assert.DoesNotContain("do not preview outside workspace", preview.PatchText, StringComparison.Ordinal);
            Assert.Contains("../outside.txt", preview.SkippedFiles);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task TestRunUsesOnlyRegisteredDetachedWorktreeAndFixedSolution()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, "AIOrchestrator.sln"), string.Empty);
            var git = new StubGitCommandRunner(layout, string.Empty);
            var dotnet = new StubDotnetTestRunner();
            var service = CreateService(root, layout, git, dotnet);

            var result = await service.RunWorktreeTestsAsync(layout.WorktreeId, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(layout.WorktreePath, dotnet.LastWorkingDirectory);
            Assert.Equal(TimeSpan.FromMinutes(15), dotnet.LastTimeout);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task TestRunIsBlockedForBranchAttachedWorktree()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root, detached: false);
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, "AIOrchestrator.sln"), string.Empty);
            var git = new StubGitCommandRunner(layout, string.Empty);
            var dotnet = new StubDotnetTestRunner();
            var service = CreateService(root, layout, git, dotnet);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RunWorktreeTestsAsync(layout.WorktreeId, CancellationToken.None));

            Assert.Null(dotnet.LastWorkingDirectory);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task TestRunRequiresExpectedSolutionFile()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var git = new StubGitCommandRunner(layout, string.Empty);
            var dotnet = new StubDotnetTestRunner();
            var service = CreateService(root, layout, git, dotnet);

            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                service.RunWorktreeTestsAsync(layout.WorktreeId, CancellationToken.None));

            Assert.Null(dotnet.LastWorkingDirectory);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task InvalidWorktreeIdentifierIsRejectedBeforeGitOrDotnetRuns()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var git = new StubGitCommandRunner(layout, string.Empty);
            var dotnet = new StubDotnetTestRunner();
            var service = CreateService(root, layout, git, dotnet);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.PreviewWorktreeDiffAsync("../escape", CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.RunWorktreeTestsAsync("../escape", CancellationToken.None));

            Assert.Empty(git.Calls);
            Assert.Null(dotnet.LastWorkingDirectory);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static GitHubLocalWorkspaceService CreateService(
        string root,
        WorkspaceLayout layout,
        IGitCommandRunner git,
        ILocalDotnetTestRunner dotnet) =>
        new(new StubCloneContext(Selection(layout.RepositoryId)), git, root, dotnet);

    private static GitHubRepositorySelection Selection(long repositoryId) =>
        new(7, repositoryId, "octo/example", "main", false, DateTimeOffset.UtcNow);

    private static WorkspaceLayout CreateWorktree(string root, bool detached = true)
    {
        const long repositoryId = 9876;
        var repositoryDirectory = Path.Combine(root, repositoryId.ToString());
        var bareRepositoryPath = Path.Combine(repositoryDirectory, "repository.git");
        var worktreePath = Path.Combine(repositoryDirectory, "worktrees", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bareRepositoryPath);
        Directory.CreateDirectory(worktreePath);
        File.WriteAllText(Path.Combine(bareRepositoryPath, ".fake-bare"), "true");
        return new WorkspaceLayout(
            repositoryId, bareRepositoryPath, worktreePath, Path.GetFileName(worktreePath), detached);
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
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record WorkspaceLayout(
        long RepositoryId, string BareRepositoryPath, string WorktreePath, string WorktreeId, bool Detached);

    private sealed class StubCloneContext(GitHubRepositorySelection selection) : IGitHubRepositoryCloneContext
    {
        public Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GitHubRepositorySelection?>(selection);

        public Task<string> GetValidatedAccessTokenForGitCloneAsync(CancellationToken cancellationToken) =>
            Task.FromResult("ghu_test_token_123456");
    }

    private sealed class StubDotnetTestRunner : ILocalDotnetTestRunner
    {
        public string? LastWorkingDirectory { get; private set; }
        public TimeSpan? LastTimeout { get; private set; }

        public Task<DotnetTestRunResult> RunAsync(
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastWorkingDirectory = workingDirectory;
            LastTimeout = timeout;
            return Task.FromResult(new DotnetTestRunResult(
                0, false, "Passed! - Failed: 0, Passed: 168", false, TimeSpan.FromSeconds(5)));
        }
    }

    private sealed class StubGitCommandRunner(WorkspaceLayout layout, string untrackedFiles) : IGitCommandRunner
    {
        public List<string[]> Calls { get; } = [];

        public Task<GitCommandResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            string? accessToken,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = arguments.ToArray();
            Calls.Add(args);

            if (args.Length >= 4 && args[0] == "--git-dir")
            {
                var barePath = args[1];
                var command = args[2..];
                if (command.SequenceEqual(new[] { "rev-parse", "--is-bare-repository" }))
                    return Result("true\n");
                if (command.SequenceEqual(new[] { "remote", "get-url", "origin" }))
                    return Result("https://github.com/octo/example.git\n");
                if (command.SequenceEqual(new[] { "rev-parse", "HEAD" }))
                    return Result(Commit + "\n");
                if (command.SequenceEqual(new[] { "worktree", "list", "--porcelain" }))
                {
                    var output = new StringBuilder();
                    output.Append("worktree ").Append(barePath).Append("\nbare\n\n");
                    output.Append("worktree ").Append(layout.WorktreePath).Append("\nHEAD ")
                        .Append(Commit).Append('\n');
                    if (layout.Detached) output.Append("detached\n");
                    else output.Append("branch refs/heads/attached\n");
                    output.Append('\n');
                    return Result(output.ToString());
                }
            }

            if (args.Length >= 3 && args[0] == "-C" && args[2] == "status")
                return Result(string.Empty);

            if (args.Length >= 3 && args[0] == "-C" && args[2] == "diff")
                return Result(
                    "diff --git a/README.md b/README.md\n" +
                    "--- a/README.md\n+++ b/README.md\n" +
                    "@@ -1 +1 @@\n-tracked old\n+tracked change\n");

            if (args.Length >= 3 && args[0] == "-C" && args[2] == "ls-files")
                return Result(untrackedFiles);

            throw new InvalidOperationException("Unexpected Git command: " + string.Join(" ", args));
        }

        private static Task<GitCommandResult> Result(string stdout) =>
            Task.FromResult(new GitCommandResult(0, stdout, string.Empty));
    }
}
