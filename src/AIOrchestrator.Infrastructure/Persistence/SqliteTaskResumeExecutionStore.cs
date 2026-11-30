using System.Globalization;
using AIOrchestrator.Core.Execution;
using Microsoft.Data.Sqlite;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>
/// Persists a unique resume claim per task checkpoint generation. A crash after Started is never retried
/// automatically because the external provider side effect may already have occurred.
/// </summary>
public sealed class SqliteTaskResumeExecutionStore : ITaskResumeExecutionStore
{
    private readonly SqliteOrchestratorDatabase _database;

    public SqliteTaskResumeExecutionStore(SqliteOrchestratorDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<ResumeStartDisposition> TryStartAsync(
        Guid taskId, Guid waitId, string checkpointReferenceId, CancellationToken cancellationToken)
    {
        if (taskId == Guid.Empty) throw new ArgumentException("Task ID is required.", nameof(taskId));
        if (waitId == Guid.Empty) throw new ArgumentException("Wait ID is required.", nameof(waitId));
        if (!Guid.TryParseExact(checkpointReferenceId, "N", out _))
            throw new ArgumentException("Checkpoint reference must be an opaque 32-character GUID.", nameof(checkpointReferenceId));

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT OR IGNORE INTO task_resume_executions(
                    task_id, wait_id, checkpoint_reference_id, state, started_at, completed_at)
                VALUES($task, $wait, $checkpoint, 0, $now, NULL);
                """;
            insert.Parameters.AddWithValue("$task", taskId.ToString("D"));
            insert.Parameters.AddWithValue("$wait", waitId.ToString("D"));
            insert.Parameters.AddWithValue("$checkpoint", checkpointReferenceId);
            insert.Parameters.AddWithValue("$now", Db(DateTimeOffset.UtcNow));
            if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return ResumeStartDisposition.Acquired;
            }
        }

        await using var read = connection.CreateCommand();
        read.Transaction = (SqliteTransaction)transaction;
        read.CommandText = "SELECT state FROM task_resume_executions WHERE task_id = $task AND checkpoint_reference_id = $checkpoint;";
        read.Parameters.AddWithValue("$task", taskId.ToString("D"));
        read.Parameters.AddWithValue("$checkpoint", checkpointReferenceId);
        var state = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return state is long value && value == 1
            ? ResumeStartDisposition.AlreadyCompleted
            : ResumeStartDisposition.Indeterminate;
    }

    public async Task MarkCompletedAsync(Guid taskId, string checkpointReferenceId, CancellationToken cancellationToken)
    {
        if (taskId == Guid.Empty) throw new ArgumentException("Task ID is required.", nameof(taskId));
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointReferenceId);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE task_resume_executions
            SET state = 1, completed_at = $now
            WHERE task_id = $task AND checkpoint_reference_id = $checkpoint AND state = 0;
            """;
        command.Parameters.AddWithValue("$task", taskId.ToString("D"));
        command.Parameters.AddWithValue("$checkpoint", checkpointReferenceId);
        command.Parameters.AddWithValue("$now", Db(DateTimeOffset.UtcNow));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Resume execution claim was not found or was already completed.");
    }

    private static string Db(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
