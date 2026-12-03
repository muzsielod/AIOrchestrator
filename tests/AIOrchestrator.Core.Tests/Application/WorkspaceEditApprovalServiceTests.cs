using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOrchestrator.Application.Accounts;
using AIOrchestrator.Application.Approvals;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class WorkspaceEditApprovalServiceTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string CheckpointId = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task StagesExactProposalInCheckpointAndCreatesMetadataOnlyApproval()
    {
        var now = new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var checkpointStore = new MemoryCheckpointStore();
        var approvals = new InMemoryApprovalService(clock);
        var original = "old source\n";
        var originalHash = Hash(Encoding.UTF8.GetBytes(original));
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit,
            [
                new GitHubWorktreeEditPrecondition("src/Program.cs", "replace", originalHash, true, originalHash, 11, original),
                new GitHubWorktreeEditPrecondition("src/New.cs", "create", null, false, null, null)
            ]));
        var service = new WorkspaceEditApprovalService(preflight, checkpointStore, approvals, clock);
        var proposal = new ImplementationProposal(1, "Add a small feature",
        [
            new ProposedFileEdit("src/Program.cs", "replace", originalHash, "new source\n"),
            new ProposedFileEdit("src/New.cs", "create", null, "new file\n")
        ]);

        var record = await service.RequestAsync(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit, proposal, CancellationToken.None);

        Assert.Equal(ApprovalState.Pending, record.State);
        Assert.Equal(ProposedActionKind.ModifyWorkspaceFiles, record.ActionKind);
        Assert.Equal(now.AddMinutes(10), record.ExpiresAt);
        Assert.Contains("octo/example", record.Target);
        Assert.Contains("worktree=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", record.Target);
        Assert.Contains("commit=" + Commit, record.Target);
        Assert.Contains("checkpoint=" + CheckpointId, record.Target);
        Assert.Contains("src/Program.cs", record.Summary);
        Assert.Contains("src/New.cs", record.Summary);
        Assert.Contains(Hash(Encoding.UTF8.GetBytes("new source\n")), record.Summary);
        Assert.DoesNotContain("new source", record.Summary);
        Assert.DoesNotContain("new file", record.Summary);
        Assert.False(await approvals.IsApprovedForExactActionAsync(
            record.ActionId, record.ActionHash, CancellationToken.None));

        Assert.NotNull(checkpointStore.Bytes);
        using var document = JsonDocument.Parse(checkpointStore.Bytes!);
        var root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(12345, root.GetProperty("repositoryId").GetInt64());
        Assert.Equal("octo/example", root.GetProperty("repositoryFullName").GetString());
        var edits = root.GetProperty("edits");
        Assert.Equal("new source\n", edits[0].GetProperty("content").GetString());
        Assert.Equal(original, edits[0].GetProperty("currentContent").GetString());
        Assert.Null(edits[1].GetProperty("currentContent").GetString());
        Assert.Equal("new file\n", edits[1].GetProperty("content").GetString());
        Assert.Equal(Hash(Encoding.UTF8.GetBytes("new source\n")),
            edits[0].GetProperty("proposedSha256").GetString());
        Assert.Equal(CheckpointId, checkpointStore.SavedReference);
        Assert.Null(checkpointStore.DeletedReference);
    }

    [Fact]
    public async Task LoadsProtectedBeforeAndAfterSnapshotWithoutConsumingPendingApproval()
    {
        var now = new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var checkpointStore = new MemoryCheckpointStore();
        var approvals = new InMemoryApprovalService(clock);
        const string original = "original source\n";
        const string replacement = "replacement source\n";
        var originalHash = Hash(Encoding.UTF8.GetBytes(original));
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit,
            [new GitHubWorktreeEditPrecondition(
                "src/Program.cs", "replace", originalHash, true, originalHash, Encoding.UTF8.GetByteCount(original), original)]));
        var requestService = new WorkspaceEditApprovalService(preflight, checkpointStore, approvals, clock);
        var proposal = new ImplementationProposal(1, "Update program",
            [new ProposedFileEdit("src/Program.cs", "replace", originalHash, replacement)]);
        var approval = await requestService.RequestAsync(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit, proposal, CancellationToken.None);
        var previewService = new WorkspaceEditApprovalConsumptionService(
            preflight, checkpointStore, approvals, clock);

        var preview = await previewService.GetPreviewAsync(approval, CancellationToken.None);

        var pending = await approvals.GetPendingAsync(CancellationToken.None);
        Assert.Contains(pending, item => item.ActionId == approval.ActionId && item.State == ApprovalState.Pending);
        Assert.Equal("octo/example", preview.RepositoryFullName);
        Assert.Equal("Update program", preview.Summary);
        Assert.Single(preview.Edits);
        Assert.Equal(original, preview.Edits[0].OriginalContent);
        Assert.Equal(replacement, preview.Edits[0].ProposedContent);
        Assert.Equal(originalHash, preview.Edits[0].OriginalSha256);
        Assert.Equal(Hash(Encoding.UTF8.GetBytes(replacement)), preview.Edits[0].ProposedSha256);
    }

    [Fact]
    public async Task RejectsOriginalSnapshotLargerThanEightKiBBeforeSavingCheckpoint()
    {
        var store = new MemoryCheckpointStore();
        var approvals = new InMemoryApprovalService();
        var original = new string('x', 8 * 1024 + 1);
        var originalBytes = Encoding.UTF8.GetBytes(original);
        var originalHash = Hash(originalBytes);
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit,
            [new GitHubWorktreeEditPrecondition(
                "src/Program.cs", "replace", originalHash, true, originalHash, originalBytes.Length, original)]));
        var service = new WorkspaceEditApprovalService(preflight, store, approvals);
        var proposal = new ImplementationProposal(1, "Replace oversized file",
            [new ProposedFileEdit("src/Program.cs", "replace", originalHash, "replacement")]);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.RequestAsync(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit, proposal, CancellationToken.None));

        Assert.Null(store.Bytes);
        Assert.Null(store.SavedReference);
        Assert.Empty(await approvals.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DoesNotSaveCheckpointWhenPreflightDoesNotMatchProposal()
    {
        var store = new MemoryCheckpointStore();
        var approvals = new InMemoryApprovalService();
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit,
            [new GitHubWorktreeEditPrecondition("other.cs", "create", null, false, null, null)]));
        var service = new WorkspaceEditApprovalService(preflight, store, approvals);
        var proposal = new ImplementationProposal(1, "Create file",
            [new ProposedFileEdit("expected.cs", "create", null, "content")]);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.RequestAsync(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit, proposal, CancellationToken.None));

        Assert.Null(store.Bytes);
        Assert.Null(store.SavedReference);
        Assert.Empty(await approvals.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DeletesProtectedCheckpointIfApprovalRequestFails()
    {
        var store = new MemoryCheckpointStore();
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit,
            [new GitHubWorktreeEditPrecondition("new.cs", "create", null, false, null, null)]));
        var service = new WorkspaceEditApprovalService(preflight, store, new ThrowingApprovalService());
        var proposal = new ImplementationProposal(1, "Create file",
            [new ProposedFileEdit("new.cs", "create", null, "content")]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RequestAsync(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit, proposal, CancellationToken.None));

        Assert.Equal(CheckpointId, store.SavedReference);
        Assert.Equal(CheckpointId, store.DeletedReference);
        Assert.Null(store.Bytes);
    }

    [Fact]
    public async Task DeletesCheckpointOnlyForTerminalWorkspaceApproval()
    {
        var store = new MemoryCheckpointStore();
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        var approvals = new InMemoryApprovalService(clock);
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit,
            [new GitHubWorktreeEditPrecondition("new.cs", "create", null, false, null, null)]));
        var service = new WorkspaceEditApprovalService(preflight, store, approvals, clock);
        var proposal = new ImplementationProposal(1, "Create file",
            [new ProposedFileEdit("new.cs", "create", null, "content")]);
        var requested = await service.RequestAsync(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit, proposal, CancellationToken.None);

        await service.CleanupTerminalCheckpointAsync(
            requested with { State = ApprovalState.Approved }, CancellationToken.None);
        Assert.NotNull(store.Bytes);
        Assert.Null(store.DeletedReference);

        await service.CleanupTerminalCheckpointAsync(
            requested with { State = ApprovalState.Rejected }, CancellationToken.None);
        Assert.Null(store.Bytes);
        Assert.Equal(CheckpointId, store.DeletedReference);
    }

    [Fact]
    public async Task RejectsInvalidProposalBeforePreflightOrCheckpoint()
    {
        var store = new MemoryCheckpointStore();
        var preflight = new StubPreflight(new GitHubWorktreeEditValidation(
            12345, "octo/example", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit, []));
        var service = new WorkspaceEditApprovalService(preflight, store, new InMemoryApprovalService());

        await Assert.ThrowsAsync<ArgumentException>(() => service.RequestAsync(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Commit,
            new ImplementationProposal(2, "wrong schema", [new ProposedFileEdit("x.cs", "create", null, "x")]),
            CancellationToken.None));

        Assert.False(preflight.Called);
        Assert.Null(store.Bytes);
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class StubPreflight(GitHubWorktreeEditValidation result) : IWorkspaceEditPreflight
    {
        public bool Called { get; private set; }

        public Task<GitHubWorktreeEditValidation> ValidateProposedEditsAsync(
            string worktreeId, string expectedCommitSha, IReadOnlyList<ProposedFileEdit> edits,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Called = true;
            return Task.FromResult(result);
        }
    }

    private sealed class MemoryCheckpointStore : ITaskCheckpointStore
    {
        public byte[]? Bytes { get; private set; }
        public string? SavedReference { get; private set; }
        public string? DeletedReference { get; private set; }

        public Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Bytes = checkpoint.ToArray();
            SavedReference = CheckpointId;
            return Task.FromResult(CheckpointId);
        }

        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(referenceId == SavedReference ? Bytes?.ToArray() : null);
        }

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeletedReference = referenceId;
            Bytes = null;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingApprovalService : IApprovalService
    {
        public Task<ApprovalRecord> RequestApprovalAsync(ProposedAction action, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated approval persistence failure.");

        public Task<IReadOnlyList<ApprovalRecord>> GetPendingAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ApprovalRecord>>([]);

        public Task<bool> IsApprovedForExactActionAsync(Guid actionId, string actionHash, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> TryConsumeApprovedAsync(Guid actionId, string actionHash, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<ApprovalRecord> DecideAsync(Guid actionId, ApprovalState decision, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
