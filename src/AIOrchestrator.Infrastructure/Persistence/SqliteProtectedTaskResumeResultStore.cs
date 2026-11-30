using System.Globalization;
using AIOrchestrator.Core.Execution;
using Microsoft.Data.Sqlite;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>
/// Stores resumed output through the DPAPI checkpoint store and keeps only opaque references
/// and task identity in SQLite. Result content is never written to the database.
/// </summary>
public sealed class SqliteProtectedTaskResumeResultStore : ITaskResumeResultStore
{
    private const int MaximumResultBytes = 10 * 1024 * 1024;
    private readonly SqliteOrchestratorDatabase _database;
    private readonly ITaskCheckpointStore _protectedStore;

    public SqliteProtectedTaskResumeResultStore(
        SqliteOrchestratorDatabase database, ITaskCheckpointStore protectedStore)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _protectedStore = protectedStore ?? throw new ArgumentNullException(nameof(protectedStore));
    }

    public async Task SaveAsync(
        Guid taskId, string checkpointReferenceId, ReadOnlyMemory<byte> result,
        CancellationToken cancellationToken)
    {
        Validate(taskId, checkpointReferenceId);
        if (result.IsEmpty || result.Length > MaximumResultBytes)
            throw new ArgumentOutOfRangeException(nameof(result), "Task result must be between 1 byte and 10 MiB.");

        await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var existing = connection.CreateCommand())
        {
            existing.CommandText = "SELECT task_id FROM task_resume_results WHERE checkpoint_reference_id = $checkpoint;";
            existing.Parameters.AddWithValue("$checkpoint", checkpointReferenceId);
            var found = await existing.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (found is string existingTask)
            {
                if (!string.Equals(existingTask, taskId.ToString("D"), StringComparison.Ordinal))
                    throw new InvalidOperationException("Checkpoint result is already bound to another task.");
                return;
            }
        }

        var protectedReference = await _protectedStore.SaveAsync(result, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO task_resume_results(
                    checkpoint_reference_id, task_id, protected_result_reference_id, completed_at)
                VALUES($checkpoint, $task, $result, $completed);
                """;
            command.Parameters.AddWithValue("$checkpoint", checkpointReferenceId);
            command.Parameters.AddWithValue("$task", taskId.ToString("D"));
            command.Parameters.AddWithValue("$result", protectedReference);
            command.Parameters.AddWithValue("$completed", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { await _protectedStore.DeleteAsync(protectedReference, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* The unreferenced result remains DPAPI-protected. */ }
            throw;
        }
    }

    public async Task<byte[]?> LoadAsync(
        Guid taskId, string checkpointReferenceId, CancellationToken cancellationToken)
    {
        Validate(taskId, checkpointReferenceId);
        string? protectedReference;
        await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT protected_result_reference_id
                FROM task_resume_results
                WHERE checkpoint_reference_id = $checkpoint AND task_id = $task;
                """;
            command.Parameters.AddWithValue("$checkpoint", checkpointReferenceId);
            command.Parameters.AddWithValue("$task", taskId.ToString("D"));
            protectedReference = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        return protectedReference is null
            ? null
            : await _protectedStore.LoadAsync(protectedReference, cancellationToken).ConfigureAwait(false);
    }

    private static void Validate(Guid taskId, string checkpointReferenceId)
    {
        if (taskId == Guid.Empty) throw new ArgumentException("Task ID is required.", nameof(taskId));
        if (!Guid.TryParseExact(checkpointReferenceId, "N", out _))
            throw new ArgumentException("Checkpoint reference must be an opaque 32-character GUID.", nameof(checkpointReferenceId));
    }
}
