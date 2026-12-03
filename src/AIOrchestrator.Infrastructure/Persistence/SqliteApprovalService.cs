using AIOrchestrator.Core.Approvals;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace AIOrchestrator.Infrastructure.Persistence;

public sealed class SqliteApprovalService : IApprovalService, IApprovalQueryService
{
    private readonly SqliteOrchestratorDatabase _database;
    private readonly TimeProvider _timeProvider;

    public SqliteApprovalService(SqliteOrchestratorDatabase database, TimeProvider? timeProvider = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ApprovalRecord> RequestApprovalAsync(ProposedAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        var now = _timeProvider.GetUtcNow();
        if (action.Id == Guid.Empty) throw new ArgumentException("Action ID must not be empty.", nameof(action));
        if (action.ExpiresAt <= now) throw new ArgumentException("Approval request must expire in the future.", nameof(action));
        if (!ActionFingerprint.IsValid(action)) throw new ArgumentException("Action fingerprint does not match the proposed action.", nameof(action));

        var record = new ApprovalRecord(action.Id, action.ActionHash, ApprovalState.Pending, null, action.ExpiresAt)
        {
            ActionKind = action.Kind, Target = action.Target, Summary = action.Summary, RequestedAt = now
        };
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO approval_records(action_id, action_hash, state, decided_at, expires_at, action_kind, target, summary, requested_at)
                VALUES ($id, $hash, $state, NULL, $expires, $kind, $target, $summary, $requested);
                """;
            BindRecord(command, record);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
            "ApprovalRequested", "Approval", action.Id.ToString("D"), "Approval request created.", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<IReadOnlyList<ApprovalRecord>> GetPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var expired = new List<Guid>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = (SqliteTransaction)transaction;
            select.CommandText = "SELECT action_id FROM approval_records WHERE state = $pending AND expires_at <= $now;";
            select.Parameters.AddWithValue("$pending", (int)ApprovalState.Pending);
            select.Parameters.AddWithValue("$now", Format(now));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) expired.Add(Guid.Parse(reader.GetString(0)));
        }
        foreach (var id in expired)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE approval_records SET state = $expired WHERE action_id = $id AND state = $pending;";
            update.Parameters.AddWithValue("$expired", (int)ApprovalState.Expired);
            update.Parameters.AddWithValue("$id", id.ToString("D"));
            update.Parameters.AddWithValue("$pending", (int)ApprovalState.Pending);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                "ApprovalExpired", "Approval", id.ToString("D"), "Approval request expired.", cancellationToken).ConfigureAwait(false);
        }

        var pending = new List<ApprovalRecord>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "SELECT action_id, action_hash, state, decided_at, expires_at, action_kind, target, summary, requested_at FROM approval_records WHERE state = $pending ORDER BY expires_at;";
            command.Parameters.AddWithValue("$pending", (int)ApprovalState.Pending);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) pending.Add(ReadRecord(reader));
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return pending;
    }

    public async Task<IReadOnlyList<ApprovalRecord>> GetApprovedAsync(
        ProposedActionKind actionKind,
        CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var expired = new List<Guid>();

        await using (var select = connection.CreateCommand())
        {
            select.Transaction = (SqliteTransaction)transaction;
            select.CommandText = """
                SELECT action_id FROM approval_records
                WHERE action_kind = $kind AND state = $approved AND expires_at <= $now;
                """;
            select.Parameters.AddWithValue("$kind", (int)actionKind);
            select.Parameters.AddWithValue("$approved", (int)ApprovalState.Approved);
            select.Parameters.AddWithValue("$now", Format(now));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                expired.Add(Guid.Parse(reader.GetString(0)));
        }

        foreach (var id in expired)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = """
                UPDATE approval_records SET state = $expired
                WHERE action_id = $id AND state = $approved;
                """;
            update.Parameters.AddWithValue("$expired", (int)ApprovalState.Expired);
            update.Parameters.AddWithValue("$id", id.ToString("D"));
            update.Parameters.AddWithValue("$approved", (int)ApprovalState.Approved);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
                await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                    "ApprovalExpired", "Approval", id.ToString("D"),
                    "Approved workspace action expired before application.", cancellationToken).ConfigureAwait(false);
        }

        var approved = new List<ApprovalRecord>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                SELECT action_id, action_hash, state, decided_at, expires_at, action_kind, target, summary, requested_at
                FROM approval_records
                WHERE action_kind = $kind AND state = $approved AND expires_at > $now
                ORDER BY expires_at;
                """;
            command.Parameters.AddWithValue("$kind", (int)actionKind);
            command.Parameters.AddWithValue("$approved", (int)ApprovalState.Approved);
            command.Parameters.AddWithValue("$now", Format(now));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                approved.Add(ReadRecord(reader));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return approved;
    }

    public async Task<IReadOnlyList<ApprovalRecord>> GetTerminalAsync(
        ProposedActionKind actionKind,
        CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var expired = new List<Guid>();

        await using (var select = connection.CreateCommand())
        {
            select.Transaction = (SqliteTransaction)transaction;
            select.CommandText = """
                SELECT action_id FROM approval_records
                WHERE action_kind = $kind
                  AND state IN ($pending, $approved)
                  AND expires_at <= $now;
                """;
            select.Parameters.AddWithValue("$kind", (int)actionKind);
            select.Parameters.AddWithValue("$pending", (int)ApprovalState.Pending);
            select.Parameters.AddWithValue("$approved", (int)ApprovalState.Approved);
            select.Parameters.AddWithValue("$now", Format(now));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                expired.Add(Guid.Parse(reader.GetString(0)));
        }

        foreach (var id in expired)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = """
                UPDATE approval_records SET state = $expired
                WHERE action_id = $id AND state IN ($pending, $approved);
                """;
            update.Parameters.AddWithValue("$expired", (int)ApprovalState.Expired);
            update.Parameters.AddWithValue("$id", id.ToString("D"));
            update.Parameters.AddWithValue("$pending", (int)ApprovalState.Pending);
            update.Parameters.AddWithValue("$approved", (int)ApprovalState.Approved);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
                await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                    "ApprovalExpired", "Approval", id.ToString("D"),
                    "Workspace edit approval expired.", cancellationToken).ConfigureAwait(false);
        }

        var terminal = new List<ApprovalRecord>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                SELECT action_id, action_hash, state, decided_at, expires_at, action_kind, target, summary, requested_at
                FROM approval_records
                WHERE action_kind = $kind
                  AND state IN ($rejected, $expired, $executed)
                ORDER BY expires_at;
                """;
            command.Parameters.AddWithValue("$kind", (int)actionKind);
            command.Parameters.AddWithValue("$rejected", (int)ApprovalState.Rejected);
            command.Parameters.AddWithValue("$expired", (int)ApprovalState.Expired);
            command.Parameters.AddWithValue("$executed", (int)ApprovalState.Executed);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                terminal.Add(ReadRecord(reader));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return terminal;
    }

    public async Task<bool> IsApprovedForExactActionAsync(Guid actionId, string actionHash, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actionHash)) return false;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        ApprovalRecord? record;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "SELECT action_id, action_hash, state, decided_at, expires_at, action_kind, target, summary, requested_at FROM approval_records WHERE action_id = $id;";
            command.Parameters.AddWithValue("$id", actionId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            record = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRecord(reader) : null;
        }
        if (record is null) { await transaction.CommitAsync(cancellationToken).ConfigureAwait(false); return false; }
        if (record.State == ApprovalState.Approved && record.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE approval_records SET state = $expired WHERE action_id = $id;";
            update.Parameters.AddWithValue("$expired", (int)ApprovalState.Expired);
            update.Parameters.AddWithValue("$id", actionId.ToString("D"));
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                "ApprovalExpired", "Approval", actionId.ToString("D"), "Approved action expired before invocation.", cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
        var approved = record.State == ApprovalState.Approved &&
            record.ExpiresAt > _timeProvider.GetUtcNow() &&
            string.Equals(record.ActionHash, actionHash, StringComparison.Ordinal);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return approved;
    }

    public async Task<bool> TryConsumeApprovedAsync(
        Guid actionId,
        string actionHash,
        CancellationToken cancellationToken)
    {
        if (actionId == Guid.Empty || string.IsNullOrWhiteSpace(actionHash) ||
            actionHash.Length != 64 || !actionHash.All(Uri.IsHexDigit))
            return false;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        await using (var expire = connection.CreateCommand())
        {
            expire.Transaction = (SqliteTransaction)transaction;
            expire.CommandText = """
                UPDATE approval_records SET state = $expired
                WHERE action_id = $id AND action_hash = $hash
                  AND state = $approved AND expires_at <= $now;
                """;
            expire.Parameters.AddWithValue("$expired", (int)ApprovalState.Expired);
            expire.Parameters.AddWithValue("$id", actionId.ToString("D"));
            expire.Parameters.AddWithValue("$hash", actionHash);
            expire.Parameters.AddWithValue("$approved", (int)ApprovalState.Approved);
            expire.Parameters.AddWithValue("$now", Format(now));
            if (await expire.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                    "ApprovalExpired", "Approval", actionId.ToString("D"),
                    "Approved action expired before execution.", cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
        }
        int consumed;
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = """
                UPDATE approval_records SET state = $executed
                WHERE action_id = $id AND action_hash = $hash
                  AND state = $approved AND expires_at > $now;
                """;
            update.Parameters.AddWithValue("$executed", (int)ApprovalState.Executed);
            update.Parameters.AddWithValue("$id", actionId.ToString("D"));
            update.Parameters.AddWithValue("$hash", actionHash);
            update.Parameters.AddWithValue("$approved", (int)ApprovalState.Approved);
            update.Parameters.AddWithValue("$now", Format(now));
            consumed = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        if (consumed == 1)
            await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                "ApprovalExecuted", "Approval", actionId.ToString("D"),
                "Approved action was consumed for one execution attempt.", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return consumed == 1;
    }

    public async Task<ApprovalRecord> DecideAsync(Guid actionId, ApprovalState decision, CancellationToken cancellationToken)
    {
        if (decision is not (ApprovalState.Approved or ApprovalState.Rejected))
            throw new ArgumentOutOfRangeException(nameof(decision), "Decision must be Approved or Rejected.");
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        ApprovalRecord current;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = (SqliteTransaction)transaction;
            select.CommandText = "SELECT action_id, action_hash, state, decided_at, expires_at, action_kind, target, summary, requested_at FROM approval_records WHERE action_id = $id;";
            select.Parameters.AddWithValue("$id", actionId.ToString("D"));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new KeyNotFoundException("Approval request was not found.");
            current = ReadRecord(reader);
        }
        if (current.State != ApprovalState.Pending)
            throw new InvalidOperationException("Approval request has already been decided or expired.");
        var now = _timeProvider.GetUtcNow();
        if (current.ExpiresAt <= now)
        {
            await using var expire = connection.CreateCommand();
            expire.Transaction = (SqliteTransaction)transaction;
            expire.CommandText = "UPDATE approval_records SET state = $expired WHERE action_id = $id;";
            expire.Parameters.AddWithValue("$expired", (int)ApprovalState.Expired);
            expire.Parameters.AddWithValue("$id", actionId.ToString("D"));
            await expire.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
                "ApprovalExpired", "Approval", actionId.ToString("D"), "Approval request expired.", cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Approval request has expired.");
        }
        var next = current with { State = decision, DecidedAt = now };
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE approval_records SET state = $state, decided_at = $decided WHERE action_id = $id AND state = $pending;";
            update.Parameters.AddWithValue("$state", (int)decision);
            update.Parameters.AddWithValue("$decided", Format(now));
            update.Parameters.AddWithValue("$id", actionId.ToString("D"));
            update.Parameters.AddWithValue("$pending", (int)ApprovalState.Pending);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Approval request changed concurrently; reload the approval inbox.");
        }
        var eventType = decision == ApprovalState.Approved ? "ApprovalApproved" : "ApprovalRejected";
        await SqliteAuditEventStore.InsertAsync(connection, (SqliteTransaction)transaction,
            eventType, "Approval", actionId.ToString("D"),
            decision == ApprovalState.Approved ? "Approval decision recorded." : "Approval request rejected.",
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return next;
    }

    public async Task ImportLegacyAsync(IEnumerable<ApprovalRecord> records, CancellationToken cancellationToken)
    {
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.ActionId == Guid.Empty || string.IsNullOrEmpty(record.ActionHash) || record.ActionHash.Length != 64 ||
                !record.ActionHash.All(Uri.IsHexDigit) || record.ActionKind is null ||
                !Enum.IsDefined(record.ActionKind.Value) || !Enum.IsDefined(record.State) ||
                string.IsNullOrWhiteSpace(record.Target) || string.IsNullOrWhiteSpace(record.Summary) ||
                record.RequestedAt is null || record.RequestedAt > record.ExpiresAt ||
                (record.State is ApprovalState.Approved or ApprovalState.Rejected or ApprovalState.Executed &&
                 (record.DecidedAt is null || record.DecidedAt < record.RequestedAt || record.DecidedAt >= record.ExpiresAt)))
                throw new InvalidDataException("Legacy approval data contains an invalid record; import was stopped.");

            await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            int inserted;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    INSERT OR IGNORE INTO approval_records(action_id, action_hash, state, decided_at, expires_at, action_kind, target, summary, requested_at)
                    VALUES ($id, $hash, $state, $decided, $expires, $kind, $target, $summary, $requested);
                    """;
                BindRecord(command, record);
                inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (inserted > 0)
            {
                await SqliteAuditEventStore.InsertHistoricalAsync(connection, (SqliteTransaction)transaction,
                    "ApprovalRequested", "Approval", record.ActionId.ToString("D"),
                    "Imported legacy approval request.", record.RequestedAt.Value, cancellationToken).ConfigureAwait(false);
                if (record.State is ApprovalState.Approved or ApprovalState.Rejected && record.DecidedAt is not null)
                {
                    var eventType = record.State == ApprovalState.Approved ? "ApprovalApproved" : "ApprovalRejected";
                    var summary = record.State == ApprovalState.Approved
                        ? "Imported legacy approval decision."
                        : "Imported legacy rejection decision.";
                    await SqliteAuditEventStore.InsertHistoricalAsync(connection, (SqliteTransaction)transaction,
                        eventType, "Approval", record.ActionId.ToString("D"), summary,
                        record.DecidedAt.Value, cancellationToken).ConfigureAwait(false);
                }
                else if (record.State == ApprovalState.Executed)
                {
                    await SqliteAuditEventStore.InsertHistoricalAsync(connection, (SqliteTransaction)transaction,
                        "ApprovalExecuted", "Approval", record.ActionId.ToString("D"),
                        "Imported previously executed approval.", record.DecidedAt!.Value, cancellationToken).ConfigureAwait(false);
                }
                else if (record.State == ApprovalState.Expired)
                {
                    await SqliteAuditEventStore.InsertHistoricalAsync(connection, (SqliteTransaction)transaction,
                        "ApprovalExpired", "Approval", record.ActionId.ToString("D"),
                        "Imported expired legacy approval request.", record.ExpiresAt, cancellationToken).ConfigureAwait(false);
                }
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void BindRecord(SqliteCommand command, ApprovalRecord record)
    {
        command.Parameters.AddWithValue("$id", record.ActionId.ToString("D"));
        command.Parameters.AddWithValue("$hash", record.ActionHash);
        command.Parameters.AddWithValue("$state", (int)record.State);
        command.Parameters.AddWithValue("$decided", record.DecidedAt is null ? DBNull.Value : Format(record.DecidedAt.Value));
        command.Parameters.AddWithValue("$expires", Format(record.ExpiresAt));
        command.Parameters.AddWithValue("$kind", (int)record.ActionKind!.Value);
        command.Parameters.AddWithValue("$target", record.Target!);
        command.Parameters.AddWithValue("$summary", record.Summary!);
        command.Parameters.AddWithValue("$requested", Format(record.RequestedAt!.Value));
    }

    private static ApprovalRecord ReadRecord(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), reader.GetString(1), (ApprovalState)reader.GetInt32(2),
        reader.IsDBNull(3) ? null : Parse(reader.GetString(3)), Parse(reader.GetString(4)))
    {
        ActionKind = (ProposedActionKind)reader.GetInt32(5), Target = reader.GetString(6),
        Summary = reader.GetString(7), RequestedAt = Parse(reader.GetString(8))
    };

    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
