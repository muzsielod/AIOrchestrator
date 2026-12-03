using System.Security.Cryptography;
using System.Text;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Execution;
using AIOrchestrator.Infrastructure.Git;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubLocalWorkspaceEditValidationTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public async Task ValidatesExactReplaceAndCreatePreconditionsWithoutWriting()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var original = "original source\n";
            var target = Path.Combine(layout.WorktreePath, "Program.cs");
            await File.WriteAllTextAsync(target, original, new UTF8Encoding(false));
            var hash = Hash(Encoding.UTF8.GetBytes(original));
            var service = CreateService(root, layout);

            var result = await service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
            [
                new ProposedFileEdit("Program.cs", "replace", hash, "replacement source\n"),
                new ProposedFileEdit("NewFile.cs", "create", null, "new source\n")
            ], CancellationToken.None);

            Assert.Equal(layout.RepositoryId, result.RepositoryId);
            Assert.Equal("octo/example", result.RepositoryFullName);
            Assert.Equal(layout.WorktreeId, result.WorktreeId);
            Assert.Equal(Commit, result.CommitSha);
            Assert.Equal(2, result.Edits.Count);
            Assert.Equal(hash, result.Edits[0].CurrentSha256);
            Assert.Equal(original, result.Edits[0].CurrentContent);
            Assert.Null(result.Edits[1].CurrentContent);
            Assert.True(result.Edits[0].TargetExists);
            Assert.False(result.Edits[1].TargetExists);
            Assert.Equal(original, await File.ReadAllTextAsync(target));
            Assert.False(File.Exists(Path.Combine(layout.WorktreePath, "NewFile.cs")));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task RejectsChangedReplacementHash()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, "Program.cs"), "changed");
            var service = CreateService(root, layout);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                    [new ProposedFileEdit("Program.cs", "replace", new string('0', 64), "new")],
                    CancellationToken.None));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task RejectsDirtyWorktreeAndChangedHead()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root, dirty: true);
            var dirtyService = CreateService(root, layout);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                dirtyService.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                    [new ProposedFileEdit("NewFile.cs", "create", null, "new")], CancellationToken.None));

            var cleanLayout = layout with { IsDirty = false };
            var cleanService = CreateService(root, cleanLayout);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                cleanService.ValidateProposedEditsAsync(layout.WorktreeId,
                    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    [new ProposedFileEdit("NewFile.cs", "create", null, "new")], CancellationToken.None));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task RejectsExistingCreateTargetAndSensitivePaths()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            await File.WriteAllTextAsync(Path.Combine(layout.WorktreePath, "already.txt"), "present");
            var service = CreateService(root, layout);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                    [new ProposedFileEdit("already.txt", "create", null, "new")], CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                    [new ProposedFileEdit(".env", "create", null, "SECRET=x")], CancellationToken.None));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task RejectsDuplicatePathsAndInvalidOperations()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var service = CreateService(root, layout);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                [
                    new ProposedFileEdit("NewFile.cs", "create", null, "one"),
                    new ProposedFileEdit("newfile.cs", "create", null, "two")
                ], CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                    [new ProposedFileEdit("NewFile.cs", "delete", null, "new")], CancellationToken.None));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task RejectsTraversalAndMissingParentDirectories()
    {
        var root = CreateRoot();
        try
        {
            var layout = CreateWorktree(root);
            var service = CreateService(root, layout);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                    [new ProposedFileEdit("../outside.txt", "create", null, "new")], CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.ValidateProposedEditsAsync(layout.WorktreeId, Commit,
                    [new ProposedFileEdit("missing/NewFile.cs", "create", null, "new")], CancellationToken.None));
        }
        finally { DeleteRoot(root); }
    }

    private static GitHubLocalWorkspaceService CreateService(string root, WorkspaceLayout layout) =>
        new(new StubCloneContext(Selection(layout.RepositoryId)),
            new StubGitCommandRunner(layout), root);

    private static GitHubRepositorySelection Selection(long repositoryId) =>
        new(7, repositoryId, "octo/example", "main", false, DateTimeOffset.UtcNow);

    private static WorkspaceLayout CreateWorktree(string root, bool dirty = false)
    {
        const long repositoryId = 9876;
        var repositoryDirectory = Path.Combine(root, repositoryId.ToString());
        var bareRepositoryPath = Path.Combine(repositoryDirectory, "repository.git");
        var worktreePath = Path.Combine(repositoryDirectory, "worktrees", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bareRepositoryPath);
        Directory.CreateDirectory(worktreePath);
        File.WriteAllText(Path.Combine(bareRepositoryPath, ".fake-bare"), "true");
        return new WorkspaceLayout(repositoryId, bareRepositoryPath, worktreePath,
            Path.GetFileName(worktreePath), dirty);
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record WorkspaceLayout(
        long RepositoryId, string BareRepositoryPath, string WorktreePath, string WorktreeId, bool IsDirty = false);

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
                return Result(layout.IsDirty ? " M Program.cs\n" : string.Empty);

            throw new InvalidOperationException("Unexpected Git command: " + string.Join(" ", args));
        }

        private static Task<GitCommandResult> Result(string stdout) =>
            Task.FromResult(new GitCommandResult(0, stdout, string.Empty));
    }
}
