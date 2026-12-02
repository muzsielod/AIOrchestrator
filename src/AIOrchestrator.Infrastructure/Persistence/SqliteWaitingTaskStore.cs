using AIOrchestrator.Core.Execution;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>
/// SQLite-backed durable wait queue. It stores scheduling metadata only; task prompts,
/// source files, provider tokens and credentials must live outside this table.
/// </summary>
public sealed class SqliteWaitingTaskStore : IWaitingTaskStore
{
    private readonly SqliteOrchestratorDatabase _database;

    public SqliteWaitingTaskStore(SqliteOrchestratorDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task ScheduleAsync(WaitScheduleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TaskId == Guid.Empty) throw new ArgumentException("Task ID is required.", nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DependencyId);
        if (request.MaximumAttempts < 1) throw new ArgumentOutOfRangeException(nameof(request.MaximumAttempts));
        if (request.NextCheckAt.Offset != TimeSpan.Zero) throw new ArgumentException("NextCheckAt must be UTC.", nameof(request));
        if (request.ExpectedAvailableAt is { Offset: var offset } && offset != TimeSpan.Zero)
            throw new ArgumentException("ExpectedAvailableAt must be UTC.", nameof(request));

        var now = DateTimeOffset.UtcNow;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO waiting_tasks(
                wait_id, task_id, reason, dependency_id, expected_available_at, next_check_at,
                attempt_count, maximum_attempts, state, checkpoint_reference_id, diagnostic_code,
                created_at, updated_at, lease_expires_at)
            VALUES($waitId, $taskId, $reason, $dependency, $expected, $nextCheck,
                0, $maxAttempts, $state, $checkpoint, $diagnostic, $now, $now, NULL);
            """;
        command.Parameters.AddWithValue("$waitId", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$taskId", request.TaskId.ToString("D"));
        command.Parameters.AddWithValue("$reason", (int)request.Reason);
        command.Parameters.AddWithValue("$dependency", request.DependencyId);
        command.Parameters.AddWithValue("$expected", Db(request.ExpectedAvailableAt));
        command.Parameters.AddWithValue("$nextCheck", Db(request.NextCheckAt));
        command.Parameters.AddWithValue("$maxAttempts", request.MaximumAttempts);
        command.Parameters.AddWithValue("$state", (int)WaitState.Waiting);
        command.Parameters.AddWithValue("$checkpoint", (object?)request.CheckpointReferenceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$diagnostic", (object?)request.DiagnosticCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", Db(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WaitingTask>> GetRecentAsync(int maximumCount, CancellationToken cancellationToken)
    {
        if (maximumCount is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(maximumCount));
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT wait_id, task_id, reason, dependency_id, expected_available_at, next_check_at,
                   attempt_count, maximum_attempts, state, checkpoint_reference_id, diagnostic_code,
                   created_at, updated_at, lease_expires_at
            FROM waiting_tasks
            ORDER BY created_at DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", maximumCount);
        var results = new List<WaitingTask>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(Read(reader));
        return results;
    }

    public async Task<IReadOnlyList<WaitingTask>> GetDueAsync(DateTimeOffset now, int maximumCount, CancellationToken cancellationToken)
    {
        if (maximumCount is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(maximumCount));
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT wait_id, task_id, reason, dependency_id, expected_available_at, next_check_at,
                   attempt_count, maximum_attempts, state, checkpoint_reference_id, diagnostic_code,
                   created_at, updated_at, lease_expires_at
            FROM waiting_tasks
            WHERE next_check_at <= $now
              AND (state IN ($waiting, $ready) OR (state = $resuming AND lease_expires_at <= $now))
            ORDER BY next_check_at, created_at
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$now", Db(now));
        command.Parameters.AddWithValue("$waiting", (int)WaitState.Waiting);
        command.Parameters.AddWithValue("$ready", (int)WaitState.ReadyToResume);
        command.Parameters.AddWithValue("$resuming", (int)WaitState.Resuming);
        command.Parameters.AddWithValue("$limit", maximumCount);
        var results = new List<WaitingTask>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(Read(reader));
        return results;
    }

    public async Task<bool> TryAcquireResumeLeaseAsync(Guid waitId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        if (leaseDuration <= TimeSpan.Zero || leaseDuration > TimeSpan.FromMinutes(30))
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE waiting_tasks
            SET state = $resuming, lease_expires_at = $lease, attempt_count = attempt_count + 1,
                updated_at = $now
            WHERE wait_id = $id AND next_check_at <= $now
              AND (state IN ($waiting, $ready) OR (state = $resuming AND lease_expires_at <= $now))
              AND attempt_count < maximum_attempts;
            """;
        command.Parameters.AddWithValue("$resuming", (int)WaitState.Resuming);
        command.Parameters.AddWithValue("$lease", Db(now + leaseDuration));
        command.Parameters.AddWithValue("$now", Db(now));
        command.Parameters.AddWithValue("$id", waitId.ToString("D"));
        command.Parameters.AddWithValue("$waiting", (int)WaitState.Waiting);
        command.Parameters.AddWithValue("$ready", (int)WaitState.ReadyToResume);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed == 1;
    }

    public Task MarkReadyAsync(Guid waitId, DateTimeOffset nextCheckAt, string? diagnosticCode, CancellationToken cancellationToken) =>
        UpdateAsync(waitId, """
            UPDATE waiting_tasks SET state = $state, next_check_at = $nextCheck, diagnostic_code = $diagnostic,
                lease_expires_at = NULL, updated_at = $now WHERE wait_id = $id AND state = $resuming;
            """, cancellationToken, ("$state", (int)WaitState.Waiting), ("$nextCheck", Db(nextCheckAt)),
            ("$diagnostic", (object?)diagnosticCode ?? DBNull.Value));

    public Task MarkResumingAsync(Guid waitId, CancellationToken cancellationToken) =>
        UpdateAsync(waitId, "UPDATE waiting_tasks SET state = $state, updated_at = $now WHERE wait_id = $id;",
            cancellationToken, ("$state", (int)WaitState.Resuming));

    public Task CompleteAsync(Guid waitId, CancellationToken cancellationToken) =>
        TerminalAsync(waitId, WaitState.Completed, null, cancellationToken);

    public Task CancelAsync(Guid waitId, CancellationToken cancellationToken) =>
        TerminalAsync(waitId, WaitState.Cancelled, null, cancellationToken);

    public Task FailAsync(Guid waitId, string diagnosticCode, bool needsAttention, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diagnosticCode);
        return TerminalAsync(waitId, needsAttention ? WaitState.NeedsAttention : WaitState.Failed,
            diagnosticCode, cancellationToken);
    }

    public async Task<bool> TryRequeueAfterUserActionAsync(
        Guid waitId,
        string expectedDiagnosticCode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (waitId == Guid.Empty)
            throw new ArgumentException("Wait ID is required.", nameof(waitId));
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDiagnosticCode);
        if (!string.Equals(expectedDiagnosticCode, "openrouter_session_consent_required", StringComparison.Ordinal))
            return false;

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE waiting_tasks SET
                state = $waiting,
                next_check_at = $now,
                attempt_count = 0,
                diagnostic_code = NULL,
                lease_expires_at = NULL,
                updated_at = $now
            WHERE wait_id = $id
              AND state = $needsAttention
              AND diagnostic_code = $diagnostic
              AND dependency_id LIKE 'openrouter-free:%';
            """;
        command.Parameters.AddWithValue("$waiting", (int)WaitState.Waiting);
        command.Parameters.AddWithValue("$now", Db(now));
        command.Parameters.AddWithValue("$id", waitId.ToString("D"));
        command.Parameters.AddWithValue("$needsAttention", (int)WaitState.NeedsAttention);
        command.Parameters.AddWithValue("$diagnostic", expectedDiagnosticCode);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private Task TerminalAsync(Guid id, WaitState state, string? diagnostic, CancellationToken ct) =>
        UpdateAsync(id, """
            UPDATE waiting_tasks SET state = $state, diagnostic_code = $diagnostic,
                lease_expires_at = NULL, updated_at = $now WHERE wait_id = $id;
            """, ct, ("$state", (int)state), ("$diagnostic", (object?)diagnostic ?? DBNull.Value));

    private async Task UpdateAsync(Guid id, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using var connection = await _database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$now", Db(DateTimeOffset.UtcNow));
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        var changed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (changed != 1) throw new InvalidOperationException("Waiting task was not found or was in an invalid state.");
    }

    private static WaitingTask Read(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), (WaitReason)reader.GetInt32(2),
        reader.GetString(3), ParseNullable(reader, 4), Parse(reader.GetString(5)),
        reader.GetInt32(6), reader.GetInt32(7), (WaitState)reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
        Parse(reader.GetString(11)), Parse(reader.GetString(12)), ParseNullable(reader, 13));

    private static string Db(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static object Db(DateTimeOffset? value) => value is null ? DBNull.Value : Db(value.Value);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static DateTimeOffset? ParseNullable(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : Parse(reader.GetString(index));
}
