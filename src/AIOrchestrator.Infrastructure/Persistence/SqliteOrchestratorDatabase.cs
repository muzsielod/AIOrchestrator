using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>Owns the local SQLite database and applies ordered, transactional schema migrations.</summary>
public sealed class SqliteOrchestratorDatabase
{
    public const int CurrentSchemaVersion = 8;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _gate;
    private bool _initialized;

    public SqliteOrchestratorDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _gate = Gates.GetOrAdd(_databasePath, _ => new SemaphoreSlim(1, 1));
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 10
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000; PRAGMA synchronous = FULL;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            var directory = Path.GetDirectoryName(_databasePath)
                ?? throw new InvalidOperationException("Database path has no parent directory.");
            Directory.CreateDirectory(directory);

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragmas = connection.CreateCommand())
            {
                pragmas.CommandText = "PRAGMA busy_timeout = 10000; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;";
                await pragmas.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // BEGIN IMMEDIATE serializes first-run migration across multiple app processes.
            await using (var begin = connection.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                await begin.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                long version;
                await using (var versionCommand = connection.CreateCommand())
                {
                    versionCommand.CommandText = "PRAGMA user_version;";
                    version = (long)(await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
                }

                if (version > CurrentSchemaVersion)
                    throw new InvalidDataException($"Database schema version {version} is newer than supported version {CurrentSchemaVersion}.");

                if (version < 1)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS schema_migrations (
                            version INTEGER PRIMARY KEY,
                            applied_at TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS legacy_imports (
                            source TEXT PRIMARY KEY NOT NULL,
                            imported_at TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS provider_accounts (
                            account_id TEXT PRIMARY KEY NOT NULL,
                            provider_id TEXT NOT NULL,
                            display_name TEXT NOT NULL,
                            authentication_kind INTEGER NOT NULL,
                            connection_state INTEGER NOT NULL,
                            entitlement INTEGER NOT NULL,
                            billing INTEGER NOT NULL,
                            secret_reference_id TEXT NOT NULL,
                            created_at TEXT NOT NULL,
                            updated_at TEXT NOT NULL,
                            last_validated_at TEXT NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_provider_accounts_provider
                            ON provider_accounts(provider_id, display_name);
                        CREATE TABLE IF NOT EXISTS approval_records (
                            action_id TEXT PRIMARY KEY NOT NULL,
                            action_hash TEXT NOT NULL,
                            state INTEGER NOT NULL,
                            decided_at TEXT NULL,
                            expires_at TEXT NOT NULL,
                            action_kind INTEGER NOT NULL,
                            target TEXT NOT NULL,
                            summary TEXT NOT NULL,
                            requested_at TEXT NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_approval_records_state_expiry
                            ON approval_records(state, expires_at);
                        CREATE TABLE IF NOT EXISTS audit_events (
                            event_id TEXT PRIMARY KEY NOT NULL,
                            occurred_at TEXT NOT NULL,
                            event_type TEXT NOT NULL,
                            entity_type TEXT NOT NULL,
                            entity_id TEXT NOT NULL,
                            summary TEXT NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_audit_events_occurred
                            ON audit_events(occurred_at DESC);
                        CREATE TRIGGER IF NOT EXISTS trg_audit_events_no_update
                            BEFORE UPDATE ON audit_events BEGIN SELECT RAISE(ABORT, 'audit events are append-only'); END;
                        CREATE TRIGGER IF NOT EXISTS trg_audit_events_no_delete
                            BEFORE DELETE ON audit_events BEGIN SELECT RAISE(ABORT, 'audit events are append-only'); END;
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (1, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 1;
                        """, cancellationToken).ConfigureAwait(false);
                }

                if (version < 2)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS waiting_tasks (
                            wait_id TEXT PRIMARY KEY NOT NULL,
                            task_id TEXT NOT NULL,
                            reason INTEGER NOT NULL,
                            dependency_id TEXT NOT NULL,
                            expected_available_at TEXT NULL,
                            next_check_at TEXT NOT NULL,
                            attempt_count INTEGER NOT NULL DEFAULT 0,
                            maximum_attempts INTEGER NOT NULL,
                            state INTEGER NOT NULL,
                            checkpoint_reference_id TEXT NULL,
                            diagnostic_code TEXT NULL,
                            created_at TEXT NOT NULL,
                            updated_at TEXT NOT NULL,
                            lease_expires_at TEXT NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_waiting_tasks_due
                            ON waiting_tasks(state, next_check_at, lease_expires_at);
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (2, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 2;
                        """, cancellationToken).ConfigureAwait(false);
                }

                if (version < 3)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS task_resume_executions (
                            task_id TEXT NOT NULL,
                            wait_id TEXT NOT NULL,
                            checkpoint_reference_id TEXT NOT NULL,
                            state INTEGER NOT NULL,
                            started_at TEXT NOT NULL,
                            completed_at TEXT NULL,
                            PRIMARY KEY(task_id, checkpoint_reference_id)
                        );
                        CREATE INDEX IF NOT EXISTS ix_task_resume_executions_state
                            ON task_resume_executions(state, started_at);
                        CREATE INDEX IF NOT EXISTS ix_task_resume_executions_task
                            ON task_resume_executions(task_id, started_at DESC);
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (3, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 3;
                        """, cancellationToken).ConfigureAwait(false);
                }

                if (version < 4)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS task_resume_results (
                            checkpoint_reference_id TEXT PRIMARY KEY NOT NULL,
                            task_id TEXT NOT NULL,
                            protected_result_reference_id TEXT NOT NULL UNIQUE,
                            completed_at TEXT NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_task_resume_results_task
                            ON task_resume_results(task_id, completed_at DESC);
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (4, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 4;
                        """, cancellationToken).ConfigureAwait(false);
                }

                if (version < 5)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS github_repository_selection (
                            selection_id INTEGER PRIMARY KEY CHECK(selection_id = 1),
                            installation_id INTEGER NOT NULL CHECK(installation_id > 0),
                            repository_id INTEGER NOT NULL CHECK(repository_id > 0),
                            full_name TEXT NOT NULL,
                            default_branch TEXT NULL,
                            is_private INTEGER NOT NULL CHECK(is_private IN (0, 1)),
                            selected_at TEXT NOT NULL
                        );
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (5, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 5;
                        """, cancellationToken).ConfigureAwait(false);
                }

                if (version < 6)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS agent_conversation_state (
                            state_id INTEGER PRIMARY KEY CHECK(state_id = 1),
                            checkpoint_reference_id TEXT NOT NULL,
                            updated_at TEXT NOT NULL
                        );
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (6, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 6;
                        """, cancellationToken).ConfigureAwait(false);
                }

                if (version < 7)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS agent_conversations (
                            conversation_id TEXT PRIMARY KEY NOT NULL,
                            title TEXT NOT NULL,
                            created_at TEXT NOT NULL,
                            updated_at TEXT NOT NULL,
                            checkpoint_reference_id TEXT NOT NULL UNIQUE,
                            has_active_run INTEGER NOT NULL DEFAULT 0 CHECK(has_active_run IN (0, 1))
                        );
                        CREATE INDEX IF NOT EXISTS ix_agent_conversations_updated
                            ON agent_conversations(updated_at DESC);

                        INSERT OR IGNORE INTO agent_conversations(
                            conversation_id, title, created_at, updated_at, checkpoint_reference_id, has_active_run)
                        SELECT
                            '00000000000000000000000000000001',
                            'Recovered conversation',
                            updated_at,
                            updated_at,
                            checkpoint_reference_id,
                            0
                        FROM agent_conversation_state
                        WHERE state_id = 1;

                        DROP TABLE IF EXISTS agent_conversation_state;
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (7, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 7;
                        """, cancellationToken).ConfigureAwait(false);
                }


                if (version < 8)
                {
                    await ExecuteAsync(connection, """
                        CREATE TABLE IF NOT EXISTS local_git_repository_selection (
                            selection_id INTEGER PRIMARY KEY CHECK(selection_id = 1),
                            repository_root TEXT NOT NULL,
                            selected_at TEXT NOT NULL
                        );
                        INSERT OR IGNORE INTO schema_migrations(version, applied_at)
                            VALUES (8, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        PRAGMA user_version = 8;
                        """, cancellationToken).ConfigureAwait(false);
                }

                await using var commit = connection.CreateCommand();
                commit.CommandText = "COMMIT;";
                await commit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                _initialized = true;
            }
            catch
            {
                await using var rollback = connection.CreateCommand();
                rollback.CommandText = "ROLLBACK;";
                await rollback.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> IsLegacyImportCompletedAsync(string source, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM legacy_imports WHERE source = $source;";
        command.Parameters.AddWithValue("$source", source);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    public async Task MarkLegacyImportCompletedAsync(string source, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO legacy_imports(source, imported_at) VALUES ($source, $at);";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
