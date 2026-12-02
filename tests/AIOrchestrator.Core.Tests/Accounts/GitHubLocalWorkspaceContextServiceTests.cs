using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Infrastructure.Execution;
using AIOrchestrator.Infrastructure.Git;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubLocalWorkspaceContextServiceTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public async Task ReadsOnlyExplicitUtf8FilesAndOmitsSensitiveFiles()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            Directory.CreateDirectory(Path.Combine(layout.WorktreePath, "src"));
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, "src", "Program.cs"), "selected content\n");
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, "Other.cs"), "not selected");
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, ".env"), "SECRET=do-not-read");
            var service = CreateService(root, layout);

            var result = await service.ReadSelectedWorktreeFilesAsync(
                layout.WorktreeId, ["src/Program.cs", ".env"], CancellationToken.None);

            var file = Assert.Single(result.Files);
            Assert.Equal("src/Program.cs", file.RelativePath);
            Assert.Equal("selected content\n", file.Content);
            Assert.Equal(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(file.Content))).ToLowerInvariant(),
                file.Sha256);
            Assert.Equal(64, file.Sha256.Length);
            Assert.Equal(Commit, result.CommitSha);
            Assert.Contains("selected content", result.PromptContext, StringComparison.Ordinal);
            Assert.DoesNotContain("not selected", result.PromptContext, StringComparison.Ordinal);
            Assert.DoesNotContain("do-not-read", result.PromptContext, StringComparison.Ordinal);
            Assert.Contains(result.SkippedFiles, item => item.Contains(".env", StringComparison.Ordinal));
            Assert.True(result.PromptContext.Length <= 4_000);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RejectsRootedAndTraversalPaths()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var service = CreateService(root, layout);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.ReadSelectedWorktreeFilesAsync(
                    layout.WorktreeId, ["../outside.txt"], CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.ReadSelectedWorktreeFilesAsync(
                    layout.WorktreeId, [Path.Combine(root, "outside.txt")], CancellationToken.None));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task OmitsBinaryAndOversizedFilesWithoutTruncatingThemIntoContext()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            await File.WriteAllBytesAsync(Path.Combine(layout.WorktreePath, "binary.bin"), [0, 1, 2, 0]);
            await File.WriteAllBytesAsync(Path.Combine(layout.WorktreePath, "large.txt"), new byte[9 * 1024]);
            var service = CreateService(root, layout);

            var result = await service.ReadSelectedWorktreeFilesAsync(
                layout.WorktreeId, ["binary.bin", "large.txt"], CancellationToken.None);

            Assert.Empty(result.Files);
            Assert.Empty(result.PromptContext);
            Assert.Equal(2, result.SkippedFiles.Count);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task EnforcesMaximumExplicitFileCount()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var service = CreateService(root, layout);
            var tooMany = Enumerable.Range(1, 9).Select(index => $"{index}.txt").ToArray();

            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.ReadSelectedWorktreeFilesAsync(layout.WorktreeId, tooMany, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.ReadSelectedWorktreeFilesAsync(layout.WorktreeId, [], CancellationToken.None));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task OmitsWholeFileWhenSerializedContextWouldExceedSharedContextBudget()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            await File.WriteAllTextAsync(
                Path.Combine(layout.WorktreePath, "large-context.txt"), new string('a', 4_100));
            var service = CreateService(root, layout);

            var result = await service.ReadSelectedWorktreeFilesAsync(
                layout.WorktreeId, ["large-context.txt"], CancellationToken.None);

            Assert.Empty(result.Files);
            Assert.Empty(result.PromptContext);
            Assert.Contains(result.SkippedFiles, item =>
                item.Contains("shared-context character limit", StringComparison.Ordinal));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static GitHubLocalWorkspaceService CreateService(string root, WorkspaceLayout layout) =>
        new(new StubCloneContext(Selection(layout.RepositoryId)), new StubGitCommandRunner(layout), root);

    private static GitHubRepositorySelection Selection(long repositoryId) =>
        new(7, repositoryId, "octo/example", "main", false, DateTimeOffset.UtcNow);

    private static WorkspaceLayout CreateWorktree(string root)
    {
        const long repositoryId = 9876;
        var repositoryDirectory = Path.Combine(root, repositoryId.ToString());
        var bareRepositoryPath = Path.Combine(repositoryDirectory, "repository.git");
        var worktreePath = Path.Combine(repositoryDirectory, "worktrees", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bareRepositoryPath);
        Directory.CreateDirectory(worktreePath);
        File.WriteAllText(Path.Combine(bareRepositoryPath, ".fake-bare"), "true");
        return new WorkspaceLayout(repositoryId, bareRepositoryPath, worktreePath, Path.GetFileName(worktreePath));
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
        long RepositoryId, string BareRepositoryPath, string WorktreePath, string WorktreeId);

    private sealed class StubCloneContext(GitHubRepositorySelection selection) : IGitHubRepositoryCloneContext
    {
        public Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GitHubRepositorySelection?>(selection);

        public Task<string> GetValidatedAccessTokenForGitCloneAsync(CancellationToken cancellationToken) =>
            Task.FromResult("ghu_test_token_123456");
    }

    private sealed class StubGitCommandRunner(WorkspaceLayout layout) : IGitCommandRunner
    {
        public Task<GitCommandResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            string? accessToken,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = arguments.ToArray();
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
                    var output = "worktree " + barePath + "\nbare\n\n" +
                        "worktree " + layout.WorktreePath + "\nHEAD " + Commit + "\ndetached\n\n";
                    return Result(output);
                }
            }

            if (args.Length >= 3 && args[0] == "-C" && args[2] == "status")
                return Result(string.Empty);

            throw new InvalidOperationException("Unexpected Git command: " + string.Join(" ", args));
        }

        private static Task<GitCommandResult> Result(string stdout) =>
            Task.FromResult(new GitCommandResult(0, stdout, string.Empty));
    }
}
