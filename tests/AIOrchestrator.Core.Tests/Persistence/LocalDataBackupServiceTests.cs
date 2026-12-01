using System.IO.Compression;
using Microsoft.Data.Sqlite;
using AIOrchestrator.Infrastructure.Persistence;
using AIOrchestrator.Infrastructure.Security;
using Xunit;

namespace AIOrchestrator.Core.Tests.Persistence;

public sealed class LocalDataBackupServiceTests
{
    [Fact]
    public async Task BackupContainsConsistentDatabaseAndDpapiCheckpointsButExcludesOtherLocalData()
    {
        var root = NewRoot();
        var data = Path.Combine(root, "data");
        var backupPath = Path.Combine(root, "exports", "orchestrator.aobackup");
        var checkpointName = Guid.NewGuid().ToString("N") + ".dpapi";
        var checkpointBytes = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 };
        try
        {
            var database = await SeedAsync(data, "backup-source", checkpointName, checkpointBytes);
            var storedCheckpointBytes = await File.ReadAllBytesAsync(Path.Combine(data, "Checkpoints", checkpointName));
            Directory.CreateDirectory(Path.Combine(data, "Logs"));
            await File.WriteAllTextAsync(Path.Combine(data, "Logs", "app.log"), "private log");
            Directory.CreateDirectory(Path.Combine(data, "Workspaces", "GitHub", "clone"));
            await File.WriteAllTextAsync(Path.Combine(data, "Workspaces", "GitHub", "clone", "source.cs"), "not backed up");

            using var service = new LocalDataBackupService(database, data);
            var result = await service.CreateBackupAsync(backupPath, CancellationToken.None);

            Assert.True(File.Exists(backupPath));
            Assert.True(result.ArchiveBytes > 0);
            Assert.Equal(1, result.CheckpointCount);
            Assert.True(result.DatabaseBytes > 0);

            using var archive = ZipFile.OpenRead(backupPath);
            var names = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[]
            {
                "checkpoints/" + checkpointName,
                "manifest.json",
                "orchestrator.db"
            }, names);

            await using var savedCheckpoint = archive.GetEntry("checkpoints/" + checkpointName)!.Open();
            using var savedBytes = new MemoryStream();
            await savedCheckpoint.CopyToAsync(savedBytes);
            Assert.Equal(storedCheckpointBytes, savedBytes.ToArray());
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task RestoreIsPreparedWithoutMutationAndAppliedOnNextStartup()
    {
        var root = NewRoot();
        var sourceData = Path.Combine(root, "source");
        var targetData = Path.Combine(root, "target");
        var backupPath = Path.Combine(root, "exports", "restore.aobackup");
        var sourceCheckpoint = Guid.NewGuid().ToString("N") + ".dpapi";
        var targetCheckpoint = Guid.NewGuid().ToString("N") + ".dpapi";
        var sourceBytes = new byte[] { 1, 3, 5, 7 };
        var targetBytes = new byte[] { 2, 4, 6, 8 };
        try
        {
            var sourceDatabase = await SeedAsync(sourceData, "from-backup", sourceCheckpoint, sourceBytes);
            var storedSourceCheckpoint = await File.ReadAllBytesAsync(Path.Combine(sourceData, "Checkpoints", sourceCheckpoint));
            using var sourceBackup = new LocalDataBackupService(sourceDatabase, sourceData);
            await sourceBackup.CreateBackupAsync(backupPath, CancellationToken.None);

            var targetDatabase = await SeedAsync(targetData, "current-data", targetCheckpoint, targetBytes);
            using var restore = new LocalDataBackupService(targetDatabase, targetData);
            var preparation = await restore.PrepareRestoreAsync(backupPath, CancellationToken.None);

            Assert.Equal("current-data", await ReadAuditMarkerAsync(targetDatabase));
            Assert.Equal(1, preparation.CheckpointCount);
            Assert.True(preparation.DatabaseBytes > 0);

            await restore.CommitPreparedRestoreAsync(preparation.PreparationId, CancellationToken.None);
            Assert.True(restore.IsRestorePending);
            Assert.Equal("current-data", await ReadAuditMarkerAsync(targetDatabase));

            // Startup recovery runs before SqliteOrchestratorDatabase.InitializeAsync.
            restore.Dispose(); // The following instance simulates the next application startup.
            using var startupRestore = new LocalDataBackupService(
                new SqliteOrchestratorDatabase(Path.Combine(targetData, "orchestrator.db")), targetData);
            await startupRestore.ApplyPendingRestoreOnStartupAsync(CancellationToken.None);

            var reopened = new SqliteOrchestratorDatabase(Path.Combine(targetData, "orchestrator.db"));
            await reopened.InitializeAsync(CancellationToken.None);
            Assert.Equal("from-backup", await ReadAuditMarkerAsync(reopened));
            Assert.Equal(storedSourceCheckpoint, await File.ReadAllBytesAsync(
                Path.Combine(targetData, "Checkpoints", sourceCheckpoint)));
            Assert.False(File.Exists(Path.Combine(targetData, "Checkpoints", targetCheckpoint)));
            Assert.False(Directory.Exists(Path.Combine(targetData, "PendingRestore")));
            Assert.False(File.Exists(Path.Combine(targetData, "restore-journal.json")));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task CorruptCheckpointChecksumRejectsRestoreBeforeSchedulingIt()
    {
        var root = NewRoot();
        var sourceData = Path.Combine(root, "source");
        var targetData = Path.Combine(root, "target");
        var backupPath = Path.Combine(root, "exports", "corrupt.aobackup");
        var checkpointName = Guid.NewGuid().ToString("N") + ".dpapi";
        try
        {
            var sourceBytes = new byte[] { 0x11, 0x22, 0x33, 0x44 };
            var sourceDatabase = await SeedAsync(sourceData, "source-marker", checkpointName, sourceBytes);
            var storedSourceCheckpoint = await File.ReadAllBytesAsync(Path.Combine(sourceData, "Checkpoints", checkpointName));
            using var sourceBackup = new LocalDataBackupService(sourceDatabase, sourceData);
            await sourceBackup.CreateBackupAsync(backupPath, CancellationToken.None);

            using (var archive = ZipFile.Open(backupPath, ZipArchiveMode.Update))
            {
                archive.GetEntry("checkpoints/" + checkpointName)!.Delete();
                var replacement = archive.CreateEntry("checkpoints/" + checkpointName, CompressionLevel.NoCompression);
                await using var output = replacement.Open();
                await output.WriteAsync(Enumerable.Repeat((byte)0x99, storedSourceCheckpoint.Length).ToArray());
            }

            var targetDatabase = await SeedAsync(targetData, "must-remain", null, []);
            using var restore = new LocalDataBackupService(targetDatabase, targetData);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                restore.PrepareRestoreAsync(backupPath, CancellationToken.None));

            Assert.False(restore.IsRestorePending);
            Assert.Equal("must-remain", await ReadAuditMarkerAsync(targetDatabase));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task BackupCannotBeWrittenInsideLiveDataDirectory()
    {
        var root = NewRoot();
        var data = Path.Combine(root, "data");
        try
        {
            var database = await SeedAsync(data, "local-only", null, []);
            using var service = new LocalDataBackupService(database, data);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.CreateBackupAsync(Path.Combine(data, "backup.aobackup"), CancellationToken.None));
        }
        finally { DeleteRoot(root); }
    }


    [Fact]
    public async Task BackupRefusesToExportDatabaseWithMissingCheckpointFiles()
    {
        var root = NewRoot();
        var data = Path.Combine(root, "data");
        try
        {
            var database = await SeedAsync(data, "broken-reference", null, []);
            var missingReference = Guid.NewGuid().ToString("N");
            await using (var connection = await database.OpenConnectionAsync(CancellationToken.None))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    INSERT INTO waiting_tasks(
                        wait_id, task_id, reason, dependency_id, expected_available_at, next_check_at,
                        attempt_count, maximum_attempts, state, checkpoint_reference_id, diagnostic_code,
                        created_at, updated_at, lease_expires_at)
                    VALUES($wait, $task, 0, 'local-probe', NULL, $now, 0, 3, 0, $checkpoint, NULL, $now, $now, NULL);
                    """;
                command.Parameters.AddWithValue("$wait", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$task", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                command.Parameters.AddWithValue("$checkpoint", missingReference);
                await command.ExecuteNonQueryAsync();
            }

            using var service = new LocalDataBackupService(database, data);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.CreateBackupAsync(Path.Combine(root, "backup.aobackup"), CancellationToken.None));
        }
        finally { DeleteRoot(root); }
    }


    [Fact]
    public async Task PreventsTwoRuntimeInstancesFromUsingTheSameDataDirectory()
    {
        var root = NewRoot();
        var data = Path.Combine(root, "data");
        try
        {
            using var first = new LocalDataBackupService(
                new SqliteOrchestratorDatabase(Path.Combine(data, "orchestrator.db")), data);

            Assert.Throws<InvalidOperationException>(() =>
                new LocalDataBackupService(
                    new SqliteOrchestratorDatabase(Path.Combine(data, "orchestrator.db")), data));
        }
        finally { DeleteRoot(root); }
    }


    [Fact]
    public async Task ScheduledRestoreCanBeCancelledWithoutChangingLiveData()
    {
        var root = NewRoot();
        var sourceData = Path.Combine(root, "source");
        var targetData = Path.Combine(root, "target");
        var backupPath = Path.Combine(root, "exports", "cancel.aobackup");
        try
        {
            var sourceDatabase = await SeedAsync(sourceData, "backup-marker", null, []);
            using var sourceBackup = new LocalDataBackupService(sourceDatabase, sourceData);
            await sourceBackup.CreateBackupAsync(backupPath, CancellationToken.None);

            var targetDatabase = await SeedAsync(targetData, "live-marker", null, []);
            using var targetBackup = new LocalDataBackupService(targetDatabase, targetData);
            var preparation = await targetBackup.PrepareRestoreAsync(backupPath, CancellationToken.None);
            await targetBackup.CommitPreparedRestoreAsync(preparation.PreparationId, CancellationToken.None);
            Assert.True(targetBackup.IsRestorePending);

            await targetBackup.CancelPendingRestoreAsync(CancellationToken.None);

            Assert.False(targetBackup.IsRestorePending);
            Assert.Equal("live-marker", await ReadAuditMarkerAsync(targetDatabase));
            Assert.False(Directory.Exists(Path.Combine(targetData, "PendingRestore")));
            Assert.False(File.Exists(Path.Combine(targetData, "restore-journal.json")));
        }
        finally { DeleteRoot(root); }
    }

    private static async Task<SqliteOrchestratorDatabase> SeedAsync(
        string dataDirectory, string marker, string? checkpointName, byte[] checkpointBytes)
    {
        Directory.CreateDirectory(dataDirectory);
        var database = new SqliteOrchestratorDatabase(Path.Combine(dataDirectory, "orchestrator.db"));
        await database.InitializeAsync(CancellationToken.None);
        await using (var connection = await database.OpenConnectionAsync(CancellationToken.None))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO audit_events(event_id, occurred_at, event_type, entity_type, entity_id, summary)
                VALUES($id, $at, 'BackupTest', 'Test', 'backup', $summary);
                """;
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$summary", marker);
            await command.ExecuteNonQueryAsync();
        }

        if (checkpointName is not null)
        {
            var checkpointDirectory = Path.Combine(dataDirectory, "Checkpoints");
            Directory.CreateDirectory(checkpointDirectory);
            if (OperatingSystem.IsWindows())
            {
                var store = new WindowsDpapiTaskCheckpointStore(checkpointDirectory);
                var generatedReference = await store.SaveAsync(checkpointBytes, CancellationToken.None);
                var generatedPath = Path.Combine(checkpointDirectory, generatedReference + ".dpapi");
                File.Move(generatedPath, Path.Combine(checkpointDirectory, checkpointName));
            }
            else
            {
                await File.WriteAllBytesAsync(Path.Combine(checkpointDirectory, checkpointName), checkpointBytes);
            }
        }
        return database;
    }

    private static async Task<string?> ReadAuditMarkerAsync(SqliteOrchestratorDatabase database)
    {
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT summary FROM audit_events WHERE event_type = 'BackupTest' ORDER BY occurred_at DESC LIMIT 1;";
        return Convert.ToString(await command.ExecuteScalarAsync());
    }

    private static string NewRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "AIOrchestratorBackupTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteRoot(string path)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
