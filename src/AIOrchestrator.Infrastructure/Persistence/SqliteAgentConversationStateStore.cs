using System.Globalization;
using AIOrchestrator.Core.Execution;
using Microsoft.Data.Sqlite;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>
/// Stores each conversation snapshot in the Windows DPAPI checkpoint store and retains
/// only an opaque reference plus non-sensitive list metadata in SQLite. Checkpoints are
/// rotated before the metadata transaction; old ciphertext is deleted only after commit.
/// </summary>
public sealed class SqliteAgentConversationStateStore : IAgentConversationCollectionStore
{
    private const int MaximumSnapshotBytes = 9 * 1024 * 1024;
    private const int MaximumTitleCharacters = 80;
    private readonly SqliteOrchestratorDatabase _database;
    private readonly ITaskCheckpointStore _protectedStore;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SqliteAgentConversationStateStore(
        SqliteOrchestratorDatabase database,
        ITaskCheckpointStore protectedStore)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _protectedStore = protectedStore ?? throw new ArgumentNullException(nameof(protectedStore));
    }

    public Task<byte[]?> LoadAsync(CancellationToken cancellationToken) =>
        LoadAsync(AgentConversationIds.LegacyConversationId, cancellationToken);

    public Task SaveAsync(
        ReadOnlyMemory<byte> serializedState,
        CancellationToken cancellationToken) =>
        SaveAsync(
            AgentConversationIds.LegacyConversationId,
            "Recovered conversation",
            hasActiveRun: false,
            serializedState,
            cancellationToken);

    public async Task<byte[]?> LoadAsync(
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        ValidateConversationId(conversationId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? reference;
            await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT checkpoint_reference_id
                    FROM agent_conversations
                    WHERE conversation_id = $id;
                    """;
                command.Parameters.AddWithValue("$id", conversationId.ToString("N"));
                reference = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            }

            if (reference is null)
                return null;

            var bytes = await _protectedStore.LoadAsync(reference, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
                throw new InvalidDataException("The saved conversation checkpoint is missing.");
            if (bytes.Length is 0 or > MaximumSnapshotBytes)
            {
                Array.Clear(bytes);
                throw new InvalidDataException("The saved conversation checkpoint has an invalid size.");
            }
            return bytes;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        Guid conversationId,
        string title,
        bool hasActiveRun,
        ReadOnlyMemory<byte> serializedState,
        CancellationToken cancellationToken)
    {
        ValidateConversationId(conversationId);
        var normalizedTitle = NormalizeTitle(title);
        if (serializedState.IsEmpty || serializedState.Length > MaximumSnapshotBytes)
            throw new ArgumentOutOfRangeException(nameof(serializedState),
                "Conversation state must contain 1 byte to 9 MiB.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? newReference = null;
        try
        {
            newReference = await _protectedStore.SaveAsync(serializedState, cancellationToken)
                .ConfigureAwait(false);

            string? oldReference = null;
            string createdAt;
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                await using (var read = connection.CreateCommand())
                {
                    read.Transaction = (SqliteTransaction)transaction;
                    read.CommandText = """
                        SELECT checkpoint_reference_id, created_at
                        FROM agent_conversations
                        WHERE conversation_id = $id;
                        """;
                    read.Parameters.AddWithValue("$id", conversationId.ToString("N"));
                    await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        oldReference = reader.GetString(0);
                        createdAt = reader.GetString(1);
                    }
                    else
                    {
                        createdAt = now;
                    }
                }

                await using (var write = connection.CreateCommand())
                {
                    write.Transaction = (SqliteTransaction)transaction;
                    write.CommandText = """
                        INSERT INTO agent_conversations(
                            conversation_id, title, created_at, updated_at,
                            checkpoint_reference_id, has_active_run)
                        VALUES($id, $title, $created, $updated, $reference, $active)
                        ON CONFLICT(conversation_id) DO UPDATE SET
                            title = excluded.title,
                            updated_at = excluded.updated_at,
                            checkpoint_reference_id = excluded.checkpoint_reference_id,
                            has_active_run = excluded.has_active_run;
                        """;
                    write.Parameters.AddWithValue("$id", conversationId.ToString("N"));
                    write.Parameters.AddWithValue("$title", normalizedTitle);
                    write.Parameters.AddWithValue("$created", createdAt);
                    write.Parameters.AddWithValue("$updated", now);
                    write.Parameters.AddWithValue("$reference", newReference);
                    write.Parameters.AddWithValue("$active", hasActiveRun ? 1 : 0);
                    await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(oldReference) &&
                !string.Equals(oldReference, newReference, StringComparison.Ordinal))
            {
                try { await _protectedStore.DeleteAsync(oldReference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Orphaned DPAPI ciphertext is safe; never roll back a committed reference. */ }
            }
            newReference = null;
        }
        finally
        {
            if (newReference is not null)
            {
                try { await _protectedStore.DeleteAsync(newReference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Preserve the primary persistence failure. */ }
            }
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentConversationMetadata>> ListAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var results = new List<AgentConversationMetadata>();
            await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT conversation_id, title, created_at, updated_at, has_active_run
                FROM agent_conversations
                ORDER BY updated_at DESC, created_at DESC;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!Guid.TryParseExact(reader.GetString(0), "N", out var id) || id == Guid.Empty)
                    throw new InvalidDataException("A conversation metadata row contains an invalid identifier.");
                if (!DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var created) ||
                    !DateTimeOffset.TryParse(reader.GetString(3), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var updated))
                    throw new InvalidDataException("A conversation metadata row contains an invalid timestamp.");
                results.Add(new AgentConversationMetadata(
                    id, NormalizeTitle(reader.GetString(1)), created, updated, reader.GetInt64(4) == 1));
            }
            return results;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RenameAsync(
        Guid conversationId,
        string title,
        CancellationToken cancellationToken)
    {
        ValidateConversationId(conversationId);
        var normalizedTitle = NormalizeTitle(title);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE agent_conversations
                SET title = $title, updated_at = $updated
                WHERE conversation_id = $id;
                """;
            command.Parameters.AddWithValue("$id", conversationId.ToString("N"));
            command.Parameters.AddWithValue("$title", normalizedTitle);
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new KeyNotFoundException("The conversation no longer exists.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        ValidateConversationId(conversationId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? reference = null;
            await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                await using (var read = connection.CreateCommand())
                {
                    read.Transaction = (SqliteTransaction)transaction;
                    read.CommandText = """
                        SELECT checkpoint_reference_id
                        FROM agent_conversations
                        WHERE conversation_id = $id;
                        """;
                    read.Parameters.AddWithValue("$id", conversationId.ToString("N"));
                    reference = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
                }

                if (reference is null)
                    return;

                await using (var delete = connection.CreateCommand())
                {
                    delete.Transaction = (SqliteTransaction)transaction;
                    delete.CommandText = "DELETE FROM agent_conversations WHERE conversation_id = $id;";
                    delete.Parameters.AddWithValue("$id", conversationId.ToString("N"));
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            try { await _protectedStore.DeleteAsync(reference, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* A deleted conversation's orphaned DPAPI file contains no plaintext. */ }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void ValidateConversationId(Guid conversationId)
    {
        if (conversationId == Guid.Empty)
            throw new ArgumentException("Conversation ID cannot be empty.", nameof(conversationId));
    }

    private static string NormalizeTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return "New chat";
        var value = title.Trim();
        if (value.Length > MaximumTitleCharacters)
            value = value[..MaximumTitleCharacters].TrimEnd();
        return value;
    }
}
