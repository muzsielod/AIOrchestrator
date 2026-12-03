using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class WorkspaceEditApprovalConsumptionServiceTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Worktree = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Checkpoint = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task RevalidatesAndConsumesExactApprovalOnce()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        const string content = "new source\n";
        var proposedHash = Hash(content);
        var summary = $"Workspace edit proposal: Add a file. Exact changes: CREATE src/New.cs; before=ABSENT; after={proposedHash}";
        var target = $"github:12345/octo/example;worktree={Worktree};commit={Commit};checkpoint={Checkpoint}";
        var approvals = new InMemoryApprovalService(clock);
        var action = new ProposedAction(Guid.NewGuid(), ProposedActionKind.ModifyWorkspaceFiles,
            target, summary, string.Empty, clock.GetUtcNow().AddMinutes(10));
        action = action with { ActionHash = ActionFingerprint.Create(action.Kind, action.Target, action.Summary, action.ExpiresAt) };
        var requested = await approvals.RequestApprovalAsync(action, CancellationToken.None);
        var approved = await approvals.DecideAsync(requested.ActionId, ApprovalState.Approved, CancellationToken.None);
        var store = new MemoryCheckpointStore(Checkpoint, CreateCheckpoint(content, proposedHash));
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", Worktree, Commit,
            [new GitHubWorktreeEditPrecondition("src/New.cs", "create", null, false, null, null)]));
        var service = new WorkspaceEditApprovalConsumptionService(preflight, store, approvals, clock);

        var plan = await service.ConsumeApprovedAsync(approved, CancellationToken.None);

        Assert.Equal(12345, plan.RepositoryId);
        Assert.Equal("octo/example", plan.RepositoryFullName);
        Assert.Equal(content, plan.Edits.Single().Content);
        Assert.True(preflight.Called);
        Assert.False(await approvals.IsApprovedForExactActionAsync(approved.ActionId, approved.ActionHash, CancellationToken.None));
        Assert.False(await approvals.TryConsumeApprovedAsync(approved.ActionId, approved.ActionHash, CancellationToken.None));
        Assert.Equal(1, store.LoadCount);
    }

    [Fact]
    public async Task GetPreviewShowsExactProtectedSnapshotWithoutConsumingApprovedAction()
    {
        var (approved, approvals, store, clock, _) = await CreateApprovedFixture();
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", Worktree, Commit,
            [new GitHubWorktreeEditPrecondition("src/New.cs", "create", null, false, null, null)]));
        var service = new WorkspaceEditApprovalConsumptionService(preflight, store, approvals, clock);

        var preview = await service.GetPreviewAsync(approved, CancellationToken.None);

        Assert.Single(preview.Edits);
        Assert.Null(preview.Edits[0].OriginalContent);
        Assert.Equal("new source\n", preview.Edits[0].ProposedContent);
        Assert.Equal("octo/example", preview.RepositoryFullName);
        Assert.True(await approvals.IsApprovedForExactActionAsync(
            approved.ActionId, approved.ActionHash, CancellationToken.None));
        Assert.False(preflight.Called);
    }

    [Fact]
    public async Task RejectsTamperedReplacementOriginalSnapshotBeforeConsumingApproval()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        const string original = "the original text\n";
        const string replacement = "the proposed text\n";
        var originalHash = Hash(original);
        var proposedHash = Hash(replacement);
        var summary = $"Workspace edit proposal: Replace source. Exact changes: REPLACE src/Existing.cs; before={originalHash}; after={proposedHash}";
        var target = $"github:12345/octo/example;worktree={Worktree};commit={Commit};checkpoint={Checkpoint}";
        var approvals = new InMemoryApprovalService(clock);
        var action = new ProposedAction(Guid.NewGuid(), ProposedActionKind.ModifyWorkspaceFiles,
            target, summary, string.Empty, clock.GetUtcNow().AddMinutes(10));
        action = action with { ActionHash = ActionFingerprint.Create(action.Kind, action.Target, action.Summary, action.ExpiresAt) };
        var requested = await approvals.RequestApprovalAsync(action, CancellationToken.None);
        var approved = await approvals.DecideAsync(requested.ActionId, ApprovalState.Approved, CancellationToken.None);
        var checkpoint = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            repositoryId = 12345,
            repositoryFullName = "octo/example",
            worktreeId = Worktree,
            commitSha = Commit,
            summary = "Replace source",
            edits = new[]
            {
                new
                {
                    relativePath = "src/Existing.cs",
                    operation = "replace",
                    expectedSha256 = originalHash,
                    proposedSha256 = proposedHash,
                    content = replacement,
                    targetExists = true,
                    currentSha256 = originalHash,
                    currentContent = "tampered original"
                }
            }
        });
        var store = new MemoryCheckpointStore(Checkpoint, checkpoint);
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", Worktree, Commit,
            [new GitHubWorktreeEditPrecondition(
                "src/Existing.cs", "replace", originalHash, true, originalHash, Encoding.UTF8.GetByteCount(original), original)]));
        var service = new WorkspaceEditApprovalConsumptionService(preflight, store, approvals, clock);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.GetPreviewAsync(approved, CancellationToken.None));

        Assert.True(await approvals.IsApprovedForExactActionAsync(
            approved.ActionId, approved.ActionHash, CancellationToken.None));
        Assert.False(preflight.Called);
    }

    [Fact]
    public async Task RejectsCheckpointWithUnexpectedOriginalSnapshotForCreateEdit()
    {
        var (approved, approvals, store, clock, _) = await CreateApprovedFixture();
        var tampered = CreateCheckpoint("new source\n", Hash("new source\n"));
        using (var document = JsonDocument.Parse(tampered))
        {
            var root = document.RootElement;
            var checkpoint = new
            {
                schemaVersion = root.GetProperty("schemaVersion").GetInt32(),
                repositoryId = root.GetProperty("repositoryId").GetInt64(),
                repositoryFullName = root.GetProperty("repositoryFullName").GetString(),
                worktreeId = root.GetProperty("worktreeId").GetString(),
                commitSha = root.GetProperty("commitSha").GetString(),
                summary = root.GetProperty("summary").GetString(),
                edits = new[]
                {
                    new
                    {
                        relativePath = "src/New.cs", operation = "create", expectedSha256 = (string?)null,
                        proposedSha256 = Hash("new source\n"), content = "new source\n",
                        targetExists = false, currentSha256 = (string?)null, currentContent = "unexpected"
                    }
                }
            };
            store.Bytes = JsonSerializer.SerializeToUtf8Bytes(checkpoint);
        }

        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", Worktree, Commit,
            [new GitHubWorktreeEditPrecondition("src/New.cs", "create", null, false, null, null)]));
        var service = new WorkspaceEditApprovalConsumptionService(preflight, store, approvals, clock);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.GetPreviewAsync(approved, CancellationToken.None));
        Assert.True(await approvals.IsApprovedForExactActionAsync(
            approved.ActionId, approved.ActionHash, CancellationToken.None));
    }

    [Fact]
    public async Task DoesNotConsumeApprovalWhenWorkspacePreflightNoLongerMatches()
    {
        var (approved, approvals, store, clock, hash) = await CreateApprovedFixture();
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", Worktree, Commit,
            [new GitHubWorktreeEditPrecondition("src/New.cs", "create", null, true, hash, 9)]));
        var service = new WorkspaceEditApprovalConsumptionService(preflight, store, approvals, clock);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConsumeApprovedAsync(approved, CancellationToken.None));

        Assert.True(await approvals.IsApprovedForExactActionAsync(approved.ActionId, approved.ActionHash, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsTamperedCheckpointBeforeConsumingApproval()
    {
        var (approved, approvals, store, clock, _) = await CreateApprovedFixture();
        store.Bytes = CreateCheckpoint("tampered\n", Hash("different\n"));
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", Worktree, Commit,
            [new GitHubWorktreeEditPrecondition("src/New.cs", "create", null, false, null, null)]));
        var service = new WorkspaceEditApprovalConsumptionService(preflight, store, approvals, clock);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ConsumeApprovedAsync(approved, CancellationToken.None));

        Assert.False(preflight.Called);
        Assert.True(await approvals.IsApprovedForExactActionAsync(approved.ActionId, approved.ActionHash, CancellationToken.None));
    }

    private static async Task<(ApprovalRecord Approval, InMemoryApprovalService Approvals,
        MemoryCheckpointStore Store, FixedClock Clock, string Hash)> CreateApprovedFixture()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        const string content = "new source\n";
        var hash = Hash(content);
        var summary = $"Workspace edit proposal: Add a file. Exact changes: CREATE src/New.cs; before=ABSENT; after={hash}";
        var target = $"github:12345/octo/example;worktree={Worktree};commit={Commit};checkpoint={Checkpoint}";
        var approvals = new InMemoryApprovalService(clock);
        var action = new ProposedAction(Guid.NewGuid(), ProposedActionKind.ModifyWorkspaceFiles,
            target, summary, string.Empty, clock.GetUtcNow().AddMinutes(10));
        action = action with { ActionHash = ActionFingerprint.Create(action.Kind, action.Target, action.Summary, action.ExpiresAt) };
        var requested = await approvals.RequestApprovalAsync(action, CancellationToken.None);
        var approved = await approvals.DecideAsync(requested.ActionId, ApprovalState.Approved, CancellationToken.None);
        return (approved, approvals, new MemoryCheckpointStore(Checkpoint, CreateCheckpoint(content, hash)), clock, hash);
    }

    private static byte[] CreateCheckpoint(string content, string proposedHash) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            repositoryId = 12345,
            repositoryFullName = "octo/example",
            worktreeId = Worktree,
            commitSha = Commit,
            summary = "Add a file",
            edits = new[]
            {
                new
                {
                    relativePath = "src/New.cs", operation = "create", expectedSha256 = (string?)null,
                    proposedSha256 = proposedHash, content, targetExists = false, currentSha256 = (string?)null,
                    currentContent = (string?)null
                }
            }
        });

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class StubPreflight(GitHubWorktreeEditValidation result) : IWorkspaceEditPreflight
    {
        public bool Called { get; private set; }
        public Task<GitHubWorktreeEditValidation> ValidateProposedEditsAsync(
            string worktreeId, string expectedCommitSha, IReadOnlyList<ProposedFileEdit> edits,
            CancellationToken cancellationToken)
        {
            Called = true;
            return Task.FromResult(result);
        }
    }

    private sealed class MemoryCheckpointStore(string reference, byte[] bytes) : ITaskCheckpointStore
    {
        public byte[] Bytes { get; set; } = bytes;
        public int LoadCount { get; private set; }
        public Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken)
        {
            LoadCount++;
            return Task.FromResult(referenceId == reference ? Bytes.ToArray() : null);
        }
        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
