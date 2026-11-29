using AIOrchestrator.Core.Audit;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace AIOrchestrator.Infrastructure.Persistence;

public sealed class SqliteAuditEventStore : IAuditEventStore
{
    private readonly SqliteOrchestratorDatabase _database;
    public SqliteAuditEventStore(SqliteOrchestratorDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditEventQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 1, 500);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var predicates = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            predicates.Add("(event_type LIKE $search ESCAPE '\\' OR entity_type LIKE $search ESCAPE '\\' OR entity_id LIKE $search ESCAPE '\\' OR summary LIKE $search ESCAPE '\\')");
            command.Parameters.AddWithValue("$search", "%" + EscapeLike(query.SearchText.Trim()) + "%");
        }
        if (!string.IsNullOrWhiteSpace(query.EventType))
        {
            predicates.Add(query.EventType.TrimEnd('%').Length == query.EventType.Length ? "event_type = $eventType" : "event_type LIKE $eventType");
            command.Parameters.AddWithValue("$eventType", query.EventType.Trim());
        }
        if (query.From is not null)
        {
            predicates.Add("occurred_at >= $from");
            command.Parameters.AddWithValue("$from", query.From.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }
        if (query.To is not null)
        {
            predicates.Add("occurred_at <= $to");
            command.Parameters.AddWithValue("$to", query.To.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }
        command.CommandText = $"""
            SELECT event_id, occurred_at, event_type, entity_type, entity_id, summary
            FROM audit_events
            {(predicates.Count == 0 ? "" : "WHERE " + string.Join(" AND ", predicates))}
            ORDER BY occurred_at DESC, event_id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        var events = new List<AuditEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new AuditEvent(
                Guid.Parse(reader.GetString(0)),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        }
        return events;
    }

    internal static async Task InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventType,
        string entityType,
        string entityId,
        string summary,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audit_events(event_id, occurred_at, event_type, entity_type, entity_id, summary)
            VALUES ($id, $at, $type, $entityType, $entityId, $summary);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$type", eventType);
        command.Parameters.AddWithValue("$entityType", entityType);
        command.Parameters.AddWithValue("$entityId", entityId);
        command.Parameters.AddWithValue("$summary", summary);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task InsertHistoricalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventType,
        string entityType,
        string entityId,
        string summary,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audit_events(event_id, occurred_at, event_type, entity_type, entity_id, summary)
            VALUES ($id, $at, $type, $entityType, $entityId, $summary);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$at", occurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$type", eventType);
        command.Parameters.AddWithValue("$entityType", entityType);
        command.Parameters.AddWithValue("$entityId", entityId);
        command.Parameters.AddWithValue("$summary", summary);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
