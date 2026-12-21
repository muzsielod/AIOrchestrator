using AIOrchestrator.Core.Execution;
using AIOrchestrator.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class SqliteAgentConversationStateStoreTests
{
    [Fact]
    public async Task PersistsEncryptedSnapshotAndRotatesOpaqueCheckpointReference()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests",
            Guid.NewGuid().ToString("N"), "orchestrator.db");
        var protectedStore = new FakeCheckpointStore();
        const string privatePrompt = "private test prompt that must not appear in SQLite";
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var store = new SqliteAgentConversationStateStore(database, protectedStore);
            var first = System.Text.Encoding.UTF8.GetBytes(privatePrompt);
            await store.SaveAsync(first, CancellationToken.None);
            var firstReference = Assert.Single(protectedStore.Items.Keys);

            var loaded = await new SqliteAgentConversationStateStore(
                new SqliteOrchestratorDatabase(path), protectedStore).LoadAsync(CancellationToken.None);
            Assert.Equal(privatePrompt, System.Text.Encoding.UTF8.GetString(loaded!));

            var second = System.Text.Encoding.UTF8.GetBytes("updated conversation");
            await store.SaveAsync(second, CancellationToken.None);
            var secondReference = Assert.Single(protectedStore.Items.Keys);
            Assert.NotEqual(firstReference, secondReference);

            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT checkpoint_reference_id FROM agent_conversations WHERE conversation_id = '00000000000000000000000000000001';";
            var persistedReference = (string?)await command.ExecuteScalarAsync();
            Assert.Equal(secondReference, persistedReference);
            Assert.DoesNotContain(privatePrompt, persistedReference, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task KeepsConversationSnapshotsAndMetadataIsolated()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests",
            Guid.NewGuid().ToString("N"), "orchestrator.db");
        var protectedStore = new FakeCheckpointStore();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        try
        {
            var store = new SqliteAgentConversationStateStore(
                new SqliteOrchestratorDatabase(path), protectedStore);
            await store.SaveAsync(firstId, "First chat", false,
                System.Text.Encoding.UTF8.GetBytes("first private transcript"), CancellationToken.None);
            await store.SaveAsync(secondId, "Second chat", true,
                System.Text.Encoding.UTF8.GetBytes("second private transcript"), CancellationToken.None);

            var first = await store.LoadAsync(firstId, CancellationToken.None);
            var second = await store.LoadAsync(secondId, CancellationToken.None);
            Assert.Equal("first private transcript", System.Text.Encoding.UTF8.GetString(first!));
            Assert.Equal("second private transcript", System.Text.Encoding.UTF8.GetString(second!));

            var conversations = await store.ListAsync(CancellationToken.None);
            Assert.Equal(2, conversations.Count);
            Assert.Contains(conversations, item =>
                item.ConversationId == firstId && item.Title == "First chat" && !item.HasActiveRun);
            Assert.Contains(conversations, item =>
                item.ConversationId == secondId && item.Title == "Second chat" && item.HasActiveRun);

            await store.RenameAsync(firstId, "Renamed chat", CancellationToken.None);
            Assert.Contains(await store.ListAsync(CancellationToken.None),
                item => item.ConversationId == firstId && item.Title == "Renamed chat");

            await store.DeleteAsync(firstId, CancellationToken.None);
            Assert.Null(await store.LoadAsync(firstId, CancellationToken.None));
            Assert.NotNull(await store.LoadAsync(secondId, CancellationToken.None));
            Assert.Single(protectedStore.Items);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MissingProtectedCheckpointFailsClosedInsteadOfReturningEmptyHistory()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorTests",
            Guid.NewGuid().ToString("N"), "orchestrator.db");
        try
        {
            var database = new SqliteOrchestratorDatabase(path);
            var protectedStore = new FakeCheckpointStore();
            var store = new SqliteAgentConversationStateStore(database, protectedStore);
            await store.SaveAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
            protectedStore.Items.Clear();

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.LoadAsync(CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class FakeCheckpointStore : ITaskCheckpointStore
    {
        public Dictionary<string, byte[]> Items { get; } = new(StringComparer.Ordinal);

        public Task<string> SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference = Guid.NewGuid().ToString("N");
            Items.Add(reference, checkpoint.ToArray());
            return Task.FromResult(reference);
        }

        public Task<byte[]?> LoadAsync(string referenceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Items.TryGetValue(referenceId, out var value)
                ? (byte[]?)value.ToArray()
                : null);
        }

        public Task DeleteAsync(string referenceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Items.Remove(referenceId, out var value))
                Array.Clear(value);
            return Task.CompletedTask;
        }
    }
}
