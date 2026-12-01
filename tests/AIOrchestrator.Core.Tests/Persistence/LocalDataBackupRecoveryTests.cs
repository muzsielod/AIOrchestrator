using System.Text.Json;
using Microsoft.Data.Sqlite;
using AIOrchestrator.Infrastructure.Persistence;
using AIOrchestrator.Infrastructure.Security;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class LocalDataBackupRecoveryTests
{
    [Fact]
    public async Task StartupRollsBackAnInterruptedRestoreBeforeOpeningTheDatabase()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIOrchestratorRecoveryTests", Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        var checkpointName = Guid.NewGuid().ToString("N") + ".dpapi";
        var partialCheckpointName = Guid.NewGuid().ToString("N") + ".dpapi";
        var originalCheckpointPayload = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55 };
        try
        {
            var databasePath = Path.Combine(data, "orchestrator.db");
            var originalDatabase = await SeedAsync(data, "before-interrupted-restore", checkpointName, originalCheckpointPayload);
            var originalCheckpoint = await File.ReadAllBytesAsync(Path.Combine(data, "Checkpoints", checkpointName));

            var rollbackName = "RestoreRollback-" + Guid.NewGuid().ToString("N");
            var rollbackDirectory = Path.Combine(data, rollbackName);
            Directory.CreateDirectory(rollbackDirectory);
            Directory.CreateDirectory(Path.Combine(rollbackDirectory, "Checkpoints"));

            SqliteConnection.ClearAllPools();
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString()))
            await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(rollbackDirectory, "orchestrator.db"),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString()))
            {
                await source.OpenAsync();
                await destination.OpenAsync();
                source.BackupDatabase(destination);
            }

            File.Copy(
                Path.Combine(data, "Checkpoints", checkpointName),
                Path.Combine(rollbackDirectory, "Checkpoints", checkpointName));

            await AddAuditMarkerAsync(originalDatabase, "partially-applied-restore");
            File.Delete(Path.Combine(data, "Checkpoints", checkpointName));
            await File.WriteAllBytesAsync(
                Path.Combine(data, "Checkpoints", partialCheckpointName),
                [0xAA, 0xBB, 0xCC]);

            var journal = new
            {
                State = "Applying",
                RollbackDirectoryName = rollbackName,
                HadDatabase = true,
                HadCheckpoints = true
            };
            await File.WriteAllTextAsync(
                Path.Combine(data, "restore-journal.json"),
                JsonSerializer.Serialize(journal));

            SqliteConnection.ClearAllPools();
            using (var startupRecovery = new LocalDataBackupService(
                       new SqliteOrchestratorDatabase(databasePath), data))
            {
                await startupRecovery.ApplyPendingRestoreOnStartupAsync(CancellationToken.None);
            }

            var recoveredDatabase = new SqliteOrchestratorDatabase(databasePath);
            await recoveredDatabase.InitializeAsync(CancellationToken.None);
            Assert.Equal("before-interrupted-restore", await ReadAuditMarkerAsync(recoveredDatabase));
            Assert.Equal(originalCheckpoint, await File.ReadAllBytesAsync(
                Path.Combine(data, "Checkpoints", checkpointName)));
            Assert.False(File.Exists(Path.Combine(data, "Checkpoints", partialCheckpointName)));
            Assert.False(File.Exists(Path.Combine(data, "restore-journal.json")));
            Assert.False(Directory.Exists(rollbackDirectory));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<SqliteOrchestratorDatabase> SeedAsync(
        string dataDirectory, string marker, string checkpointName, byte[] checkpointPayload)
    {
        Directory.CreateDirectory(dataDirectory);
        var database = new SqliteOrchestratorDatabase(Path.Combine(dataDirectory, "orchestrator.db"));
        await database.InitializeAsync(CancellationToken.None);
        await AddAuditMarkerAsync(database, marker);

        var checkpointDirectory = Path.Combine(dataDirectory, "Checkpoints");
        Directory.CreateDirectory(checkpointDirectory);
        if (OperatingSystem.IsWindows())
        {
            var store = new WindowsDpapiTaskCheckpointStore(checkpointDirectory);
            var reference = await store.SaveAsync(checkpointPayload, CancellationToken.None);
            File.Move(
                Path.Combine(checkpointDirectory, reference + ".dpapi"),
                Path.Combine(checkpointDirectory, checkpointName));
        }
        else
        {
            await File.WriteAllBytesAsync(Path.Combine(checkpointDirectory, checkpointName), checkpointPayload);
        }

        return database;
    }

    private static async Task AddAuditMarkerAsync(SqliteOrchestratorDatabase database, string marker)
    {
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit_events(event_id, occurred_at, event_type, entity_type, entity_id, summary)
            VALUES($id, $at, 'BackupRecoveryTest', 'Test', 'recovery', $summary);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$summary", marker);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ReadAuditMarkerAsync(SqliteOrchestratorDatabase database)
    {
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT summary FROM audit_events
            WHERE event_type = 'BackupRecoveryTest'
            ORDER BY occurred_at DESC LIMIT 1;
            """;
        return Convert.ToString(await command.ExecuteScalarAsync());
    }
}
