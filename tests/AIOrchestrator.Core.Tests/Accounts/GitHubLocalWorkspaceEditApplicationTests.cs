using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Core.Accounts;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Git;
using Xunit;

namespace AIOrchestrator.Core.Tests.Accounts;

public sealed class GitHubLocalWorkspaceEditApplicationTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const long RepositoryId = 9876;
    private const string Original = "original source\n";
    private const string Replacement = "approved replacement\n";
    private const string NewContent = "approved new file\n";
    private const string ConcurrentNewContent = "concurrent user file\n";

    [Fact]
    public async Task AppliesExactConsumedPlanAndDoesNotRunGitWritesOrTests()
    {
        var fixture = await CreateFixtureAsync();
        try
        {
            var result = await fixture.Application.ApplyConsumedAsync(fixture.Plan, CancellationToken.None);

            Assert.Equal(new[] { "src/Existing.cs", "src/New.cs" }, result.AppliedPaths);
            Assert.Empty(result.CleanupWarnings);
            Assert.Null(result.RecoveryDirectory);
            Assert.Equal(Replacement, await File.ReadAllTextAsync(fixture.ExistingPath));
            Assert.Equal(NewContent, await File.ReadAllTextAsync(fixture.NewPath));
            Assert.DoesNotContain(fixture.Git.Calls, call =>
                call.Arguments.Any(argument =>
                    argument is "add" or "commit" or "push" or "test" or "restore" or "reset"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Application.ApplyConsumedAsync(fixture.Plan, CancellationToken.None));
        }
        finally
        {
            DeleteRoot(fixture.Root);
        }
    }

    [Fact]
    public async Task RejectsChangedReplacementBeforeAnyWorkspaceWrite()
    {
        var fixture = await CreateFixtureAsync();
        try
        {
            const string externalChange = "user changed this after approval\n";
            await File.WriteAllTextAsync(fixture.ExistingPath, externalChange, new UTF8Encoding(false));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Application.ApplyConsumedAsync(fixture.Plan, CancellationToken.None));

            Assert.Equal(externalChange, await File.ReadAllTextAsync(fixture.ExistingPath));
            Assert.False(File.Exists(fixture.NewPath));
        }
        finally
        {
            DeleteRoot(fixture.Root);
        }
    }

    [Fact]
    public async Task PreservesConcurrentCreateWhenLaterCreateFailsAndRollsBackEarlierReplacement()
    {
        var fileSystem = new FailCreateMoveFileSystem();
        var fixture = await CreateFixtureAsync(fileSystem);
        try
        {
            var exception = await Assert.ThrowsAsync<WorkspaceEditApplicationException>(() =>
                fixture.Application.ApplyConsumedAsync(fixture.Plan, CancellationToken.None));

            Assert.True(exception.RollbackCompleted);
            Assert.Contains("src/Existing.cs", exception.ChangedPaths);
            Assert.Empty(exception.RollbackFailures);
            Assert.Empty(exception.CleanupWarnings);
            Assert.Null(exception.RecoveryDirectory);
            Assert.Equal(Original, await File.ReadAllTextAsync(fixture.ExistingPath));
            Assert.Equal(ConcurrentNewContent, await File.ReadAllTextAsync(fixture.NewPath));
        }
        finally
        {
            DeleteRoot(fixture.Root);
        }
    }

    [Fact]
    public async Task RejectsCreateTargetThatAppearsAfterApproval()
    {
        var fixture = await CreateFixtureAsync();
        try
        {
            await File.WriteAllTextAsync(fixture.NewPath, ConcurrentNewContent, new UTF8Encoding(false));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Application.ApplyConsumedAsync(fixture.Plan, CancellationToken.None));

            Assert.Equal(Original, await File.ReadAllTextAsync(fixture.ExistingPath));
            Assert.Equal(ConcurrentNewContent, await File.ReadAllTextAsync(fixture.NewPath));
        }
        finally
        {
            DeleteRoot(fixture.Root);
        }
    }

    private static async Task<Fixture> CreateFixtureAsync(IWorkspaceEditFileSystem? fileSystem = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"));
        var repositoryDirectory = Path.Combine(root, RepositoryId.ToString());
        var bareRepository = Path.Combine(repositoryDirectory, "repository.git");
        var worktreeId = Guid.NewGuid().ToString("N");
        var worktreePath = Path.Combine(repositoryDirectory, "worktrees", worktreeId);
        Directory.CreateDirectory(bareRepository);
        Directory.CreateDirectory(Path.Combine(worktreePath, "src"));
        File.WriteAllText(Path.Combine(bareRepository, ".fake-bare"), "true");
        var existingPath = Path.Combine(worktreePath, "src", "Existing.cs");
        var newPath = Path.Combine(worktreePath, "src", "New.cs");
        await File.WriteAllTextAsync(existingPath, Original, new UTF8Encoding(false));

        var layout = new WorkspaceLayout(bareRepository, worktreePath, worktreeId);
        var git = new StubGitCommandRunner(layout);
        var workspace = new GitHubLocalWorkspaceService(
            new StubCloneContext(), git, root, workspaceEditFileSystem: fileSystem);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        var approvals = new InMemoryApprovalService(clock);
        var checkpointReference = Guid.NewGuid().ToString("N");
        var checkpointStore = new MemoryCheckpointStore(
            checkpointReference, CreateCheckpoint(worktreeId));
        var oldHash = Hash(Original);
        var replacementHash = Hash(Replacement);
        var newHash = Hash(NewContent);
        var summary =
            $"Workspace edit proposal: Apply the sample edits. Exact changes: " +
            $"REPLACE src/Existing.cs; before={oldHash}; after={replacementHash} | " +
            $"CREATE src/New.cs; before=ABSENT; after={newHash}";
        var target = $"github:{RepositoryId}/octo/example;worktree={worktreeId};commit={Commit};checkpoint={checkpointReference}";
        var action = new ProposedAction(
            Guid.NewGuid(), ProposedActionKind.ModifyWorkspaceFiles, target, summary,
            string.Empty, clock.GetUtcNow().AddMinutes(10));
        action = action with
        {
            ActionHash = ActionFingerprint.Create(
                action.Kind, action.Target, action.Summary, action.ExpiresAt)
        };
        var requested = await approvals.RequestApprovalAsync(action, CancellationToken.None);
        var approved = await approvals.DecideAsync(
            requested.ActionId, ApprovalState.Approved, CancellationToken.None);
        var consumer = new WorkspaceEditApprovalConsumptionService(
            workspace, checkpointStore, approvals, clock);
        var plan = await consumer.ConsumeApprovedAsync(approved, CancellationToken.None);

        return new Fixture(root, existingPath, newPath, git,
            new WorkspaceEditApplicationService(workspace), plan);
    }

    private static byte[] CreateCheckpoint(string worktreeId)
    {
        var oldHash = Hash(Original);
        var replacementHash = Hash(Replacement);
        var newHash = Hash(NewContent);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            repositoryId = RepositoryId,
            repositoryFullName = "octo/example",
            worktreeId,
            commitSha = Commit,
            summary = "Apply the sample edits",
            edits = new object[]
            {
                new
                {
                    relativePath = "src/Existing.cs",
                    operation = "replace",
                    expectedSha256 = oldHash,
                    proposedSha256 = replacementHash,
                    content = Replacement,
                    targetExists = true,
                    currentSha256 = oldHash,
                    currentContent = Original
                },
                new
                {
                    relativePath = "src/New.cs",
                    operation = "create",
                    expectedSha256 = (string?)null,
                    proposedSha256 = newHash,
                    content = NewContent,
                    targetExists = false,
                    currentSha256 = (string?)null,
                    currentContent = (string?)null
                }
            }
        });
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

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

    private sealed record Fixture(
        string Root,
        string ExistingPath,
        string NewPath,
        StubGitCommandRunner Git,
        WorkspaceEditApplicationService Application,
        ConsumedWorkspaceEditPlan Plan);

    private sealed record WorkspaceLayout(
        string BareRepositoryPath, string WorktreePath, string WorktreeId);

    private sealed class StubCloneContext : IGitHubRepositoryCloneContext
    {
        public Task<GitHubRepositorySelection?> GetSelectedRepositoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GitHubRepositorySelection?>(
                new GitHubRepositorySelection(7, RepositoryId, "octo/example", "main", false, DateTimeOffset.UtcNow));

        public Task<string> GetValidatedAccessTokenForGitCloneAsync(CancellationToken cancellationToken) =>
            Task.FromResult("ghu_test_token_123456");
    }

    private sealed class StubGitCommandRunner(WorkspaceLayout layout) : IGitCommandRunner
    {
        public List<GitInvocation> Calls { get; } = [];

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
                    return Result(
                        "worktree " + barePath + "\nbare\n\n" +
                        "worktree " + layout.WorktreePath + "\nHEAD " + Commit + "\ndetached\n\n");
            }

            if (args.Length >= 3 && args[0] == "-C" && args[2] == "status")
                return Result(string.Empty);

            throw new InvalidOperationException("Unexpected Git command: " + string.Join(" ", args));
        }

        private static Task<GitCommandResult> Result(string output) =>
            Task.FromResult(new GitCommandResult(0, output, string.Empty));
    }

    private sealed record GitInvocation(string[] Arguments, string? AccessToken);

    private sealed class MemoryCheckpointStore(string reference, byte[] checkpoint) : ITaskCheckpointStore
    {
        public Task<string> SaveAsync(ReadOnlyMemory<byte> value, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(referenceId == reference ? checkpoint.ToArray() : null);

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FailCreateMoveFileSystem : IWorkspaceEditFileSystem
    {
        private readonly PhysicalWorkspaceEditFileSystem _inner = new();

        public byte[]? ReadBoundedFile(string path, int maximumBytes) =>
            _inner.ReadBoundedFile(path, maximumBytes);

        public Task WriteDurableFileAsync(
            string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            _inner.WriteDurableFileAsync(path, content, cancellationToken);

        public void MoveFile(string source, string destination, bool overwrite)
        {
            if (string.Equals(Path.GetFileName(destination), "New.cs", StringComparison.Ordinal))
            {
                File.WriteAllText(destination, ConcurrentNewContent, new UTF8Encoding(false));
                throw new IOException("Injected concurrent create for rollback verification.");
            }
            _inner.MoveFile(source, destination, overwrite);
        }

        public void ReplaceFile(string source, string destination, string backup) =>
            _inner.ReplaceFile(source, destination, backup);

        public void DeleteFile(string path) => _inner.DeleteFile(path);
    }
}
