using System.Globalization;
using AIOrchestrator.Core.Execution;
using Microsoft.Data.Sqlite;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>
/// Stores one persistent agent conversation by placing its serialized state in the
/// DPAPI checkpoint store and retaining only an opaque reference in SQLite.
/// New ciphertext is written before the reference swap; old ciphertext is deleted
/// only after the database transaction commits.
/// </summary>
public sealed class SqliteAgentConversationStateStore : IAgentConversationStateStore
{
    private const int MaximumSnapshotBytes = 9 * 1024 * 1024;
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

    public async Task<byte[]?> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? reference;
            await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT checkpoint_reference_id FROM agent_conversation_state WHERE state_id = 1;";
                reference = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            }

            if (reference is null)
                return null;

            var bytes = await _protectedStore.LoadAsync(reference, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
                throw new InvalidDataException("The saved agent conversation checkpoint is missing.");
            if (bytes.Length is 0 or > MaximumSnapshotBytes)
            {
                Array.Clear(bytes);
                throw new InvalidDataException("The saved agent conversation checkpoint has an invalid size.");
            }
            return bytes;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        ReadOnlyMemory<byte> serializedState,
        CancellationToken cancellationToken)
    {
        if (serializedState.IsEmpty || serializedState.Length > MaximumSnapshotBytes)
            throw new ArgumentOutOfRangeException(nameof(serializedState),
                "Agent conversation state must contain 1 byte to 9 MiB.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? newReference = null;
        try
        {
            newReference = await _protectedStore.SaveAsync(serializedState, cancellationToken)
                .ConfigureAwait(false);

            string? oldReference = null;
            await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                await using (var read = connection.CreateCommand())
                {
                    read.Transaction = (SqliteTransaction)transaction;
                    read.CommandText = "SELECT checkpoint_reference_id FROM agent_conversation_state WHERE state_id = 1;";
                    oldReference = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
                }

                await using (var write = connection.CreateCommand())
                {
                    write.Transaction = (SqliteTransaction)transaction;
                    write.CommandText = """
                        INSERT INTO agent_conversation_state(state_id, checkpoint_reference_id, updated_at)
                        VALUES(1, $reference, $updated)
                        ON CONFLICT(state_id) DO UPDATE SET
                            checkpoint_reference_id = excluded.checkpoint_reference_id,
                            updated_at = excluded.updated_at;
                        """;
                    write.Parameters.AddWithValue("$reference", newReference);
                    write.Parameters.AddWithValue("$updated",
                        DateTimeOffset.UtcNow.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                    await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(oldReference) &&
                !string.Equals(oldReference, newReference, StringComparison.Ordinal))
            {
                try { await _protectedStore.DeleteAsync(oldReference, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* An orphaned previous DPAPI checkpoint is safe and recoverable by cleanup. */ }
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
}
