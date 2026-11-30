using System.Text;
using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class SqliteProtectedTaskResumeResultStoreTests
{
    [Fact]
    public async Task PersistsOnlyOpaqueReferenceAndLoadsProtectedResult()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var protectedStore = new FakeProtectedStore();
            var store = new SqliteProtectedTaskResumeResultStore(database, protectedStore);
            var taskId = Guid.NewGuid();
            const string checkpoint = "0123456789abcdef0123456789abcdef";
            var bytes = Encoding.UTF8.GetBytes("private resumed source output");

            await store.SaveAsync(taskId, checkpoint, bytes, CancellationToken.None);
            await store.SaveAsync(taskId, checkpoint, Encoding.UTF8.GetBytes("must not overwrite"), CancellationToken.None);

            var loaded = await store.LoadAsync(taskId, checkpoint, CancellationToken.None);
            Assert.Equal("private resumed source output", Encoding.UTF8.GetString(loaded!));
            Assert.Single(protectedStore.Payloads);

            await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT protected_result_reference_id FROM task_resume_results;";
            var reference = (string)(await command.ExecuteScalarAsync())!;
            Assert.DoesNotContain("private resumed source output", reference, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DoesNotExposeResultToAnotherTaskIdentity()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests", Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var store = new SqliteProtectedTaskResumeResultStore(
                new SqliteOrchestratorDatabase(path), new FakeProtectedStore());
            var taskId = Guid.NewGuid();
            const string checkpoint = "fedcba9876543210fedcba9876543210";
            await store.SaveAsync(taskId, checkpoint, new byte[] { 1, 2, 3 }, CancellationToken.None);
            Assert.Null(await store.LoadAsync(Guid.NewGuid(), checkpoint, CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private sealed class FakeProtectedStore : ITaskCheckpointStore
    {
        public Dictionary<string, byte[]> Payloads { get; } = [];

        public Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
        {
            var reference = Guid.NewGuid().ToString("N");
            Payloads.Add(reference, checkpoint.ToArray());
            return Task.FromResult(reference);
        }

        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken) =>
            Task.FromResult(Payloads.TryGetValue(referenceId, out var value) ? value.ToArray() : null);

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            Payloads.Remove(referenceId);
            return Task.CompletedTask;
        }
    }
}
