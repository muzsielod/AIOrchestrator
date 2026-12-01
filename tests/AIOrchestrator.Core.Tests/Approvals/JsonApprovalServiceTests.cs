using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Infrastructure.Approvals;
using Xunit;

namespace AIOrchestrator.Core.Tests.Approvals;

public sealed class JsonApprovalServiceTests
{
    [Fact]
    public async Task ApprovedDecisionSurvivesServiceRestartAndIsExactActionBound()
    {
        var path = NewPath();
        try
        {
            var action = CreateAction();
            var first = new JsonApprovalService(path);
            await first.RequestApprovalAsync(action, CancellationToken.None);
            await first.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);

            var restarted = new JsonApprovalService(path);
            Assert.True(await restarted.IsApprovedForExactActionAsync(action.Id, action.ActionHash, CancellationToken.None));
            var persisted = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var savedRecord = persisted.RootElement.GetProperty("records")[0];
            Assert.Equal("provider/model", savedRecord.GetProperty("target").GetString());
            Assert.Equal("Run one model completion", savedRecord.GetProperty("summary").GetString());
            Assert.Equal("paidProviderCall", savedRecord.GetProperty("actionKind").GetString());
            Assert.False(await restarted.IsApprovedForExactActionAsync(action.Id, new string('0', 64), CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restarted.DecideAsync(action.Id, ApprovalState.Rejected, CancellationToken.None));
        }
        finally { DeleteStore(path); }
    }

    [Fact]
    public async Task PendingApprovalCanBeRecoveredAfterRestart()
    {
        var path = NewPath();
        try
        {
            var action = CreateAction();
            await new JsonApprovalService(path).RequestApprovalAsync(action, CancellationToken.None);

            var restarted = new JsonApprovalService(path);
            var pending = await restarted.GetPendingAsync(CancellationToken.None);
            var restored = Assert.Single(pending);
            Assert.Equal(action.Id, restored.ActionId);
            Assert.Equal(action.ActionHash, restored.ActionHash);
            Assert.Equal(action.Target, restored.Target);
        }
        finally { DeleteStore(path); }
    }

    [Fact]
    public async Task ConsumedApprovalIsDurableAndCannotBeReplayedAfterRestart()
    {
        var path = NewPath();
        try
        {
            var action = CreateAction();
            var first = new JsonApprovalService(path);
            await first.RequestApprovalAsync(action, CancellationToken.None);
            await first.DecideAsync(action.Id, ApprovalState.Approved, CancellationToken.None);
            Assert.True(await first.TryConsumeApprovedAsync(action.Id, action.ActionHash, CancellationToken.None));

            var restarted = new JsonApprovalService(path);
            Assert.False(await restarted.TryConsumeApprovedAsync(action.Id, action.ActionHash, CancellationToken.None));
            Assert.False(await restarted.IsApprovedForExactActionAsync(action.Id, action.ActionHash, CancellationToken.None));

            using var persisted = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.Equal("executed", persisted.RootElement.GetProperty("records")[0].GetProperty("state").GetString());
        }
        finally { DeleteStore(path); }
    }

    [Fact]
    public async Task CorruptStoreFailsClosed()
    {
        var path = NewPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "{not-json");
            var service = new JsonApprovalService(path);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.IsApprovedForExactActionAsync(Guid.NewGuid(), new string('a', 64), CancellationToken.None));
        }
        finally { DeleteStore(path); }
    }

    [Fact]
    public async Task ConcurrentInstancesCannotOverwriteEachOthersRequests()
    {
        var path = NewPath();
        try
        {
            var first = new JsonApprovalService(path);
            var second = new JsonApprovalService(path);
            var a = CreateAction();
            var b = CreateAction();
            await Task.WhenAll(
                first.RequestApprovalAsync(a, CancellationToken.None),
                second.RequestApprovalAsync(b, CancellationToken.None));
            var restarted = new JsonApprovalService(path);
            Assert.False(await restarted.IsApprovedForExactActionAsync(a.Id, a.ActionHash, CancellationToken.None));
            Assert.False(await restarted.IsApprovedForExactActionAsync(b.Id, b.ActionHash, CancellationToken.None));
        }
        finally { DeleteStore(path); }
    }

    private static ProposedAction CreateAction()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        const string target = "provider/model";
        const string summary = "Run one model completion";
        var kind = ProposedActionKind.PaidProviderCall;
        return new ProposedAction(Guid.NewGuid(), kind, target, summary,
            ActionFingerprint.Create(kind, target, summary, expires), expires);
    }

    private static string NewPath() => Path.Combine(Path.GetTempPath(), "AIOrchestratorTests",
        Guid.NewGuid().ToString("N"), "approvals.json");

    private static void DeleteStore(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
