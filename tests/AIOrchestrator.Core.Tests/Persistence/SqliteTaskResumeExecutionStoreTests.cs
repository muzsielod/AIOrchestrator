using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class SqliteTaskResumeExecutionStoreTests
{
    [Fact]
    public async Task TaskCanBeClaimedOnceAndCompletionSurvivesRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var taskId = Guid.NewGuid();
            var waitId = Guid.NewGuid();
            const string checkpoint = "0123456789abcdef0123456789abcdef";
            var store = new SqliteTaskResumeExecutionStore(new SqliteOrchestratorDatabase(path));

            Assert.Equal(ResumeStartDisposition.Acquired,
                await store.TryStartAsync(taskId, waitId, checkpoint, CancellationToken.None));
            Assert.Equal(ResumeStartDisposition.Indeterminate,
                await store.TryStartAsync(taskId, waitId, checkpoint, CancellationToken.None));

            await store.MarkCompletedAsync(taskId, checkpoint, CancellationToken.None);
            var restarted = new SqliteTaskResumeExecutionStore(new SqliteOrchestratorDatabase(path));
            Assert.Equal(ResumeStartDisposition.AlreadyCompleted,
                await restarted.TryStartAsync(taskId, waitId, checkpoint, CancellationToken.None));
            Assert.Equal(ResumeStartDisposition.Acquired,
                await restarted.TryStartAsync(taskId, Guid.NewGuid(), "fedcba9876543210fedcba9876543210", CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidCheckpointReferenceIsRejectedBeforeWriting()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var store = new SqliteTaskResumeExecutionStore(new SqliteOrchestratorDatabase(path));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.TryStartAsync(Guid.NewGuid(), Guid.NewGuid(), "../outside", CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ASecondWaitForTheSameTaskCannotClaimAnotherExecution()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var store = new SqliteTaskResumeExecutionStore(new SqliteOrchestratorDatabase(path));
            var taskId = Guid.NewGuid();
            Assert.Equal(ResumeStartDisposition.Acquired,
                await store.TryStartAsync(taskId, Guid.NewGuid(), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", CancellationToken.None));
            Assert.Equal(ResumeStartDisposition.Indeterminate,
                await store.TryStartAsync(taskId, Guid.NewGuid(), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
