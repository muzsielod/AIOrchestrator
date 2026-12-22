using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using AIOrchestrator.Infrastructure.Security;

namespace AIOrchestrator.Infrastructure.Persistence;

/// <summary>
/// Creates a consistent SQLite snapshot plus opaque DPAPI checkpoint files. Credential
/// Manager contents, logs, local Git clones/worktrees, model files, and provider tokens
/// are deliberately excluded. Restore is staged and applied only before runtime startup.
/// </summary>
public sealed class LocalDataBackupService : IDisposable
{
    private const int BackupFormatVersion = 1;
    private const long MaximumDatabaseBytes = 512L * 1024 * 1024;
    private const long MaximumCheckpointBytes = 10L * 1024 * 1024 + 4096;
    private const long MaximumCheckpointTotalBytes = 512L * 1024 * 1024;
    private const int MaximumCheckpointCount = 10_000;
    private const long MaximumArchiveBytes = 1024L * 1024 * 1024;
    private const int MaximumManifestBytes = 2 * 1024 * 1024;
    private const int MaximumSchemaVersion = SqliteOrchestratorDatabase.CurrentSchemaVersion;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        MaxDepth = 8,
        PropertyNameCaseInsensitive = false,
        WriteIndented = true
    };

    private readonly SqliteOrchestratorDatabase _database;
    private readonly string _root;
    private readonly string _checkpointDirectory;
    private readonly string _pendingRestoreDirectory;
    private readonly string _restoreJournalPath;
    private readonly FileStream _instanceLock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;

    public bool IsRestorePending => Directory.Exists(_pendingRestoreDirectory) || File.Exists(_restoreJournalPath);

    public LocalDataBackupService(SqliteOrchestratorDatabase database, string dataDirectory)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _root = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(_root);
        _checkpointDirectory = Path.Combine(_root, "Checkpoints");
        _pendingRestoreDirectory = Path.Combine(_root, "PendingRestore");
        _restoreJournalPath = Path.Combine(_root, "restore-journal.json");
        try
        {
            // Held for the runtime lifetime so a second app instance cannot race restore.
            _instanceLock = new FileStream(
                Path.Combine(_root, ".runtime.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                "Another AI Orchestrator process is already using this data directory. Close the other instance and try again.",
                exception);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _instanceLock.Dispose();
        _gate.Dispose();
    }

    public async Task<LocalDataBackupResult> CreateBackupAsync(
        string destinationPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var destination = Path.GetFullPath(destinationPath);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var staging = Path.Combine(Path.GetTempPath(), "AIOrchestratorBackup", Guid.NewGuid().ToString("N"));
        var temporaryArchive = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(_pendingRestoreDirectory) || File.Exists(_restoreJournalPath))
                throw new InvalidOperationException("A restore is pending or requires recovery. Restart AI Orchestrator before creating another backup.");
            EnsureDestinationOutsideDataDirectory(destination);
            var parent = Path.GetDirectoryName(destination)
                ?? throw new InvalidOperationException("Backup destination has no parent directory.");
            Directory.CreateDirectory(parent);
            Directory.CreateDirectory(staging);

            var databaseSnapshot = Path.Combine(staging, "orchestrator.db");
            await CreateSqliteSnapshotAsync(_database.DatabasePath, databaseSnapshot, cancellationToken)
                .ConfigureAwait(false);
            var databaseInfo = new FileInfo(databaseSnapshot);
            if (databaseInfo.Length is <= 0 or > MaximumDatabaseBytes)
                throw new InvalidDataException("The SQLite snapshot is empty or exceeds the 512 MiB backup limit.");

            var checkpoints = EnumerateCheckpointFiles(_checkpointDirectory);
            if (checkpoints.Count > MaximumCheckpointCount)
                throw new InvalidDataException("The checkpoint count exceeds the backup limit.");
            var checkpointBytes = checkpoints.Sum(file => file.Length);
            if (checkpointBytes > MaximumCheckpointTotalBytes)
                throw new InvalidDataException("The combined checkpoint size exceeds the 512 MiB backup limit.");
            await ValidateCheckpointReferencesAsync(databaseSnapshot, checkpoints.Select(item => item.Name), cancellationToken).ConfigureAwait(false);
            await ValidateDpapiFilesForCurrentUserAsync(_checkpointDirectory, checkpoints.Select(item => item.Name), cancellationToken).ConfigureAwait(false);

            await using (var output = new FileStream(temporaryArchive, FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var descriptors = new List<BackupFileDescriptor>(checkpoints.Count + 1);
                    descriptors.Add(await AddFileEntryAsync(
                        archive, "orchestrator.db", databaseSnapshot, MaximumDatabaseBytes, cancellationToken)
                        .ConfigureAwait(false));

                    foreach (var checkpoint in checkpoints)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        descriptors.Add(await AddFileEntryAsync(
                            archive, "checkpoints/" + checkpoint.Name,
                            checkpoint.FullPath, MaximumCheckpointBytes, cancellationToken)
                            .ConfigureAwait(false));
                    }

                    var manifest = new LocalBackupManifest(
                        BackupFormatVersion, DateTimeOffset.UtcNow, descriptors);
                    var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
                    try
                    {
                        if (manifestBytes.Length > MaximumManifestBytes)
                            throw new InvalidDataException("Backup manifest exceeds the size limit.");
                        var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                        await using var manifestStream = manifestEntry.Open();
                        await manifestStream.WriteAsync(manifestBytes, cancellationToken).ConfigureAwait(false);
                    }
                    finally { CryptographicOperations.ZeroMemory(manifestBytes); }
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            var archiveInfo = new FileInfo(temporaryArchive);
            if (archiveInfo.Length <= 0 || archiveInfo.Length > MaximumArchiveBytes)
                throw new InvalidDataException("The backup archive exceeds the 1 GiB limit.");

            var verificationDirectory = Path.Combine(staging, "verification");
            var verified = await ExtractAndValidateArchiveAsync(
                temporaryArchive, verificationDirectory, cancellationToken).ConfigureAwait(false);
            _ = await ValidateStagedDirectoryAsync(verificationDirectory, cancellationToken).ConfigureAwait(false);
            Directory.Delete(verificationDirectory, recursive: true);
            File.Move(temporaryArchive, destination, overwrite: true);

            return new LocalDataBackupResult(
                destination,
                verified.Manifest.CreatedAtUtc,
                new FileInfo(destination).Length,
                verified.CheckpointCount,
                verified.Manifest.Files.Single(item => item.Path == "orchestrator.db").Length);
        }
        finally
        {
            TryDeleteFile(temporaryArchive);
            TryDeleteDirectory(staging);
            _gate.Release();
        }
    }

    /// <summary>
    /// Extracts to a private draft area and validates every entry and the SQLite database.
    /// The draft is inert until CommitPreparedRestoreAsync atomically renames it to PendingRestore.
    /// </summary>
    public async Task<LocalRestorePreparation> PrepareRestoreAsync(
        string backupPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(_pendingRestoreDirectory) || Directory.Exists(_pendingRestoreDirectory))
                throw new InvalidOperationException("A restore is already pending. Restart the application to apply it before preparing another restore.");
            if (File.Exists(_restoreJournalPath))
                throw new InvalidOperationException("A previous restore journal needs startup recovery. Restart AI Orchestrator before preparing another restore.");

            var draftId = Guid.NewGuid();
            var draftDirectory = GetDraftDirectory(draftId);
            Directory.CreateDirectory(_root);
            Directory.CreateDirectory(draftDirectory);
            try
            {
                var validation = await ExtractAndValidateArchiveAsync(
                    Path.GetFullPath(backupPath), draftDirectory, cancellationToken).ConfigureAwait(false);
                _ = await ValidateStagedDirectoryAsync(draftDirectory, cancellationToken).ConfigureAwait(false);
                var databaseFile = validation.Manifest.Files.Single(item => item.Path == "orchestrator.db");
                return new LocalRestorePreparation(
                    draftId, validation.Manifest.CreatedAtUtc, databaseFile.Length,
                    validation.CheckpointCount);
            }
            catch
            {
                TryDeleteDirectory(draftDirectory);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    public async Task CommitPreparedRestoreAsync(Guid preparationId, CancellationToken cancellationToken)
    {
        if (preparationId == Guid.Empty)
            throw new ArgumentException("Restore preparation ID is invalid.", nameof(preparationId));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_pendingRestoreDirectory) || File.Exists(_pendingRestoreDirectory))
                throw new InvalidOperationException("A restore is already pending.");
            if (File.Exists(_restoreJournalPath))
                throw new InvalidOperationException("A previous restore needs startup recovery.");

            var draftDirectory = GetDraftDirectory(preparationId);
            if (!Directory.Exists(draftDirectory))
                throw new InvalidOperationException("The prepared restore was not found or has expired.");

            _ = await ValidateStagedDirectoryAsync(draftDirectory, cancellationToken).ConfigureAwait(false);
            Directory.Move(draftDirectory, _pendingRestoreDirectory);
        }
        finally { _gate.Release(); }
    }

    public async Task CancelPreparedRestoreAsync(Guid preparationId, CancellationToken cancellationToken)
    {
        if (preparationId == Guid.Empty) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { TryDeleteDirectory(GetDraftDirectory(preparationId)); }
        finally { _gate.Release(); }
    }

    public async Task CancelPendingRestoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(_restoreJournalPath))
                throw new InvalidOperationException("A restore is already being recovered or applied and cannot be cancelled from the running application.");
            if (File.Exists(_pendingRestoreDirectory))
                throw new InvalidDataException("The pending restore path is not a directory.");
            if (Directory.Exists(_pendingRestoreDirectory))
            {
                if ((File.GetAttributes(_pendingRestoreDirectory) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Pending restore directory cannot be a symbolic link or reparse point.");
                Directory.Delete(_pendingRestoreDirectory, recursive: true);
            }
            if (Directory.Exists(_pendingRestoreDirectory) || File.Exists(_pendingRestoreDirectory))
                throw new IOException("The scheduled restore could not be removed.");
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Must be called before SqliteOrchestratorDatabase.InitializeAsync on each startup.
    /// Applies a staged restore with a rollback snapshot or recovers an interrupted attempt.
    /// </summary>
    public async Task ApplyPendingRestoreOnStartupAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_root);
            await RecoverInterruptedRestoreAsync(cancellationToken).ConfigureAwait(false);
            if (!File.Exists(_restoreJournalPath))
                CleanupOrphanedRestoreDirectories();
            if (!Directory.Exists(_pendingRestoreDirectory))
                return;

            _ = await ValidateStagedDirectoryAsync(
                _pendingRestoreDirectory, cancellationToken).ConfigureAwait(false);
            var rollbackName = "RestoreRollback-" + Guid.NewGuid().ToString("N");
            var rollbackDirectory = Path.Combine(_root, rollbackName);
            Directory.CreateDirectory(rollbackDirectory);

            var databaseExists = File.Exists(_database.DatabasePath);
            var checkpointsExist = Directory.Exists(_checkpointDirectory);
            try
            {
                if (databaseExists)
                    await CreateSqliteSnapshotAsync(
                        _database.DatabasePath, Path.Combine(rollbackDirectory, "orchestrator.db"), cancellationToken)
                        .ConfigureAwait(false);
                if (checkpointsExist)
                    await CopyCheckpointDirectoryAsync(
                        _checkpointDirectory, Path.Combine(rollbackDirectory, "Checkpoints"), cancellationToken)
                        .ConfigureAwait(false);

                var journal = new LocalRestoreJournal(
                    "Applying", rollbackName, databaseExists, checkpointsExist);
                await WriteJournalAsync(journal, cancellationToken).ConfigureAwait(false);

                SqliteConnection.ClearAllPools();
                await ReplaceFileAtomicallyAsync(
                    Path.Combine(_pendingRestoreDirectory, "orchestrator.db"),
                    _database.DatabasePath, cancellationToken).ConfigureAwait(false);
                DeleteSqliteSidecars(_database.DatabasePath);
                ReplaceCheckpointDirectory(
                    Path.Combine(_pendingRestoreDirectory, "Checkpoints"), rollbackDirectory);

                _ = await ValidateDatabaseAsync(_database.DatabasePath, cancellationToken).ConfigureAwait(false);
                await WriteJournalAsync(journal with { State = "Committed" }, cancellationToken)
                    .ConfigureAwait(false);
                CleanupRestoreArtifacts(rollbackDirectory);
            }
            catch
            {
                if (File.Exists(_restoreJournalPath))
                {
                    try { await RollbackRestoreAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception rollbackException)
                    {
                        throw new InvalidOperationException(
                            "Restore failed and automatic rollback also failed. Preserve the restore journal and rollback directory for manual recovery.",
                            rollbackException);
                    }
                }
                else
                {
                    TryDeleteDirectory(rollbackDirectory);
                }
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private void CleanupOrphanedRestoreDirectories()
    {
        foreach (var directory in Directory.EnumerateDirectories(_root, "RestoreDraft-*", SearchOption.TopDirectoryOnly)
                     .Concat(Directory.EnumerateDirectories(_root, "RestoreRollback-*", SearchOption.TopDirectoryOnly)))
        {
            var name = Path.GetFileName(directory);
            var prefix = name.StartsWith("RestoreDraft-", StringComparison.Ordinal)
                ? "RestoreDraft-"
                : "RestoreRollback-";
            if (!Guid.TryParseExact(name[prefix.Length..], "N", out _) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                continue;
            TryDeleteDirectory(directory);
        }

        foreach (var file in Directory.EnumerateFiles(_root, "restore-journal.json.tmp-*", SearchOption.TopDirectoryOnly))
            TryDeleteFile(file);
    }

    private async Task RecoverInterruptedRestoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_restoreJournalPath))
            return;

        var journal = await ReadJournalAsync(cancellationToken).ConfigureAwait(false);
        var rollbackDirectory = GetRollbackDirectory(journal.RollbackDirectoryName);
        if (journal.State is "Committed" or "RolledBack")
        {
            CleanupRestoreArtifacts(rollbackDirectory);
            return;
        }

        await RollbackRestoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RollbackRestoreAsync(CancellationToken cancellationToken)
    {
        var journal = await ReadJournalAsync(cancellationToken).ConfigureAwait(false);
        var rollbackDirectory = GetRollbackDirectory(journal.RollbackDirectoryName);
        SqliteConnection.ClearAllPools();

        if (journal.HadDatabase)
        {
            var rollbackDatabase = Path.Combine(rollbackDirectory, "orchestrator.db");
            if (!File.Exists(rollbackDatabase))
                throw new InvalidDataException("Restore rollback database snapshot is missing.");
            await ReplaceFileAtomicallyAsync(
                rollbackDatabase, _database.DatabasePath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            TryDeleteFile(_database.DatabasePath);
        }
        DeleteSqliteSidecars(_database.DatabasePath);

        if (journal.HadCheckpoints)
        {
            var rollbackCheckpoints = Path.Combine(rollbackDirectory, "Checkpoints");
            if (!Directory.Exists(rollbackCheckpoints))
                throw new InvalidDataException("Restore rollback checkpoint directory is missing.");
            ReplaceDirectoryFromBackup(rollbackCheckpoints, _checkpointDirectory, rollbackDirectory);
        }
        else
        {
            TryDeleteDirectory(_checkpointDirectory);
        }

        // Persist the successful rollback state before cleanup so an interruption while
        // deleting the rollback snapshot cannot turn a recovered restore into a dead end.
        await WriteJournalAsync(journal with { State = "RolledBack" }, cancellationToken).ConfigureAwait(false);
        CleanupRestoreArtifacts(rollbackDirectory);
    }

    private async Task<ValidatedBackup> ExtractAndValidateArchiveAsync(
        string archivePath, string destinationDirectory, CancellationToken cancellationToken)
    {
        var archiveInfo = new FileInfo(archivePath);
        if (!archiveInfo.Exists || archiveInfo.Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidDataException("Backup file is missing, empty, or exceeds the 1 GiB limit.");

        await using var file = new FileStream(
            archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: false);

        var names = archive.Entries.Select(entry => entry.FullName).ToArray();
        if (names.Length < 2 || names.Length > MaximumCheckpointCount + 2 ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            names.Count(name => name == "manifest.json") != 1)
            throw new InvalidDataException("Backup archive entry names are invalid or duplicated.");

        var manifestEntry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("Backup manifest is missing.");
        if (manifestEntry.Length is <= 0 or > MaximumManifestBytes)
            throw new InvalidDataException("Backup manifest size is invalid.");
        LocalBackupManifest? manifest;
        byte[] manifestBytes;
        await using (var manifestStream = manifestEntry.Open())
            manifestBytes = await ReadBoundedAsync(manifestStream, MaximumManifestBytes, cancellationToken)
                .ConfigureAwait(false);
        try
        {
            manifest = JsonSerializer.Deserialize<LocalBackupManifest>(manifestBytes, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Backup manifest JSON is invalid.", exception);
        }
        finally { CryptographicOperations.ZeroMemory(manifestBytes); }
        if (manifest is null || manifest.FormatVersion != BackupFormatVersion ||
            manifest.CreatedAtUtc.Offset != TimeSpan.Zero || manifest.Files is null ||
            manifest.Files.Count is < 1 or > MaximumCheckpointCount + 1)
            throw new InvalidDataException("Backup manifest metadata is invalid or unsupported.");

        var expectedNames = new HashSet<string>(StringComparer.Ordinal) { "manifest.json" };
        var checkpointCount = 0;
        long totalCheckpointBytes = 0;
        var databaseDescriptors = 0;
        foreach (var descriptor in manifest.Files)
        {
            if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Path) ||
                descriptor.Length <= 0 || !IsSha256(descriptor.Sha256) ||
                !expectedNames.Add(descriptor.Path))
                throw new InvalidDataException("Backup manifest contains an invalid or duplicate file descriptor.");

            if (descriptor.Path == "orchestrator.db")
            {
                databaseDescriptors++;
                if (descriptor.Length > MaximumDatabaseBytes)
                    throw new InvalidDataException("Backup database exceeds the size limit.");
                continue;
            }

            if (!descriptor.Path.StartsWith("checkpoints/", StringComparison.Ordinal))
                throw new InvalidDataException("Backup contains an unsupported file path.");
            var checkpointName = descriptor.Path["checkpoints/".Length..];
            if (!IsCheckpointFileName(checkpointName) || descriptor.Length > MaximumCheckpointBytes)
                throw new InvalidDataException("Backup checkpoint file name or size is invalid.");
            checkpointCount++;
            totalCheckpointBytes = checked(totalCheckpointBytes + descriptor.Length);
            if (totalCheckpointBytes > MaximumCheckpointTotalBytes)
                throw new InvalidDataException("Combined checkpoint size exceeds the backup limit.");
        }
        if (databaseDescriptors != 1 || !expectedNames.Contains("orchestrator.db") ||
            names.Length != expectedNames.Count || names.Any(name => !expectedNames.Contains(name)))
            throw new InvalidDataException("Backup archive entries do not match the manifest.");

        Directory.CreateDirectory(destinationDirectory);
        var stagedManifestPath = Path.Combine(destinationDirectory, "manifest.json");
        var stagedManifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        try
        {
            if (stagedManifestBytes.Length is <= 0 or > MaximumManifestBytes)
                throw new InvalidDataException("Staged backup manifest exceeds the size limit.");
            await using var stagedManifest = new FileStream(
                stagedManifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
            await stagedManifest.WriteAsync(stagedManifestBytes, cancellationToken).ConfigureAwait(false);
            await stagedManifest.FlushAsync(cancellationToken).ConfigureAwait(false);
            stagedManifest.Flush(flushToDisk: true);
        }
        finally { CryptographicOperations.ZeroMemory(stagedManifestBytes); }

        foreach (var descriptor in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = archive.GetEntry(descriptor.Path)
                ?? throw new InvalidDataException($"Backup entry is missing: {descriptor.Path}");
            var maximum = descriptor.Path == "orchestrator.db"
                ? MaximumDatabaseBytes
                : MaximumCheckpointBytes;
            if (entry.Length != descriptor.Length || entry.Length > maximum)
                throw new InvalidDataException($"Backup entry size does not match its manifest: {descriptor.Path}");

            var targetPath = descriptor.Path == "orchestrator.db"
                ? Path.Combine(destinationDirectory, "orchestrator.db")
                : Path.Combine(destinationDirectory, "Checkpoints", descriptor.Path["checkpoints/".Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await ExtractEntryAsync(entry, targetPath, descriptor, maximum, cancellationToken)
                .ConfigureAwait(false);
        }

        var databasePath = Path.Combine(destinationDirectory, "orchestrator.db");
        var databaseValidation = await ValidateDatabaseAsync(databasePath, cancellationToken).ConfigureAwait(false);
        await ValidateCheckpointReferencesAsync(databasePath,
            manifest.Files.Where(item => item.Path.StartsWith("checkpoints/", StringComparison.Ordinal))
                .Select(item => item.Path["checkpoints/".Length..]), cancellationToken).ConfigureAwait(false);
        return new ValidatedBackup(manifest, databaseValidation.SchemaVersion, checkpointCount);
    }

    private async Task<ValidatedBackup> ValidateStagedDirectoryAsync(
        string directory, CancellationToken cancellationToken)
    {
        var rootAttributes = File.GetAttributes(directory);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Staged restore directory cannot be a symbolic link or reparse point.");
        var manifestPath = Path.Combine(directory, "manifest.json");
        var manifestAttributes = File.GetAttributes(manifestPath);
        var manifestInfo = new FileInfo(manifestPath);
        if ((manifestAttributes & FileAttributes.ReparsePoint) != 0 ||
            !manifestInfo.Exists || manifestInfo.Length is <= 0 or > MaximumManifestBytes)
            throw new InvalidDataException("Staged restore manifest is missing, linked, or invalid.");

        LocalBackupManifest? manifest;
        byte[] manifestBytes;
        await using (var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            manifestBytes = await ReadBoundedAsync(stream, MaximumManifestBytes, cancellationToken)
                .ConfigureAwait(false);
        try
        {
            manifest = JsonSerializer.Deserialize<LocalBackupManifest>(manifestBytes, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Staged restore manifest JSON is invalid.", exception);
        }
        finally { CryptographicOperations.ZeroMemory(manifestBytes); }
        if (manifest is null || manifest.FormatVersion != BackupFormatVersion ||
            manifest.CreatedAtUtc.Offset != TimeSpan.Zero || manifest.Files is null ||
            manifest.Files.Count is < 1 or > MaximumCheckpointCount + 1)
            throw new InvalidDataException("Staged restore manifest is invalid.");

        var expectedFiles = new HashSet<string>(StringComparer.Ordinal) { "manifest.json" };
        var hasDatabase = false;
        long checkpointBytes = 0;
        var checkpointCount = 0;
        foreach (var descriptor in manifest.Files)
        {
            if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Path) ||
                !IsSha256(descriptor.Sha256) || descriptor.Length <= 0 ||
                !expectedFiles.Add(descriptor.Path))
                throw new InvalidDataException("Staged restore manifest contains an invalid descriptor.");
            if (descriptor.Path == "orchestrator.db")
            {
                hasDatabase = true;
                if (descriptor.Length > MaximumDatabaseBytes)
                    throw new InvalidDataException("Staged database is too large.");
            }
            else
            {
                if (!descriptor.Path.StartsWith("checkpoints/", StringComparison.Ordinal) ||
                    !IsCheckpointFileName(descriptor.Path["checkpoints/".Length..]) ||
                    descriptor.Length > MaximumCheckpointBytes)
                    throw new InvalidDataException("Staged checkpoint path or size is invalid.");
                checkpointCount++;
                checkpointBytes = checked(checkpointBytes + descriptor.Length);
                if (checkpointBytes > MaximumCheckpointTotalBytes)
                    throw new InvalidDataException("Staged checkpoints exceed the size limit.");
            }

            var path = descriptor.Path == "orchestrator.db"
                ? Path.Combine(directory, "orchestrator.db")
                : Path.Combine(directory, "Checkpoints", descriptor.Path["checkpoints/".Length..]);
            var attributes = File.GetAttributes(path);
            var info = new FileInfo(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                !info.Exists || info.Length != descriptor.Length)
                throw new InvalidDataException($"Staged restore file is missing, linked, or has changed: {descriptor.Path}");
            await VerifyFileHashAsync(path, descriptor, cancellationToken).ConfigureAwait(false);
        }

        var stagedCheckpoints = Path.Combine(directory, "Checkpoints");
        if (checkpointCount == 0 && !Directory.Exists(stagedCheckpoints))
            Directory.CreateDirectory(stagedCheckpoints);
        var entries = Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly).ToArray();
        var actualTopNames = entries.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        if (!hasDatabase || !actualTopNames.SetEquals(["manifest.json", "orchestrator.db", "Checkpoints"]))
            throw new InvalidDataException(
                "Staged restore directory contains unexpected top-level items: " +
                string.Join(", ", actualTopNames.OrderBy(name => name, StringComparer.Ordinal)));
        if (Directory.Exists(stagedCheckpoints))
        {
            if ((File.GetAttributes(stagedCheckpoints) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Staged checkpoint directory cannot be a symbolic link or reparse point.");
            var actualNames = Directory.EnumerateFileSystemEntries(stagedCheckpoints, "*", SearchOption.TopDirectoryOnly)
                .Select(path =>
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                        (File.GetAttributes(path) & FileAttributes.Directory) != 0)
                        throw new InvalidDataException("Staged checkpoint directory contains a linked or nested entry.");
                    return Path.GetFileName(path);
                }).ToHashSet(StringComparer.Ordinal);
            var expectedCheckpointNames = manifest.Files
                .Where(item => item.Path.StartsWith("checkpoints/", StringComparison.Ordinal))
                .Select(item => item.Path["checkpoints/".Length..])
                .ToHashSet(StringComparer.Ordinal);
            if (!actualNames.SetEquals(expectedCheckpointNames))
                throw new InvalidDataException("Staged checkpoint directory contains unexpected files.");
        }

        if (!hasDatabase)
            throw new InvalidDataException("Staged restore does not contain a database.");
        await ValidateDpapiFilesForCurrentUserAsync(
            Path.Combine(directory, "Checkpoints"),
            manifest.Files.Where(item => item.Path.StartsWith("checkpoints/", StringComparison.Ordinal))
                .Select(item => item.Path["checkpoints/".Length..]),
            cancellationToken).ConfigureAwait(false);
        var databasePath = Path.Combine(directory, "orchestrator.db");
        var dbValidation = await ValidateDatabaseAsync(databasePath, cancellationToken).ConfigureAwait(false);
        await ValidateCheckpointReferencesAsync(databasePath,
            manifest.Files.Where(item => item.Path.StartsWith("checkpoints/", StringComparison.Ordinal))
                .Select(item => item.Path["checkpoints/".Length..]), cancellationToken).ConfigureAwait(false);
        return new ValidatedBackup(manifest, dbValidation.SchemaVersion, checkpointCount);
    }

    private static async Task ValidateCheckpointReferencesAsync(
        string databasePath, IEnumerable<string> checkpointNames,
        CancellationToken cancellationToken)
    {
        var available = checkpointNames.ToHashSet(StringComparer.Ordinal);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var tables = new HashSet<string>(StringComparer.Ordinal);
        await using (var tableCommand = connection.CreateCommand())
        {
            tableCommand.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var tableReader = await tableCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await tableReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                tables.Add(tableReader.GetString(0));
        }

        var references = new List<string>();
        var queries = new (string Table, string Column, string Filter)[]
        {
            // Completed/cancelled waits intentionally have their original checkpoint deleted.
            ("waiting_tasks", "checkpoint_reference_id", "state NOT IN (3, 4)"),
            // A Started-but-not-completed claim is ambiguous and retains its checkpoint for attention.
            ("task_resume_executions", "checkpoint_reference_id", "state = 0"),
            // Resume output remains in a separate protected file after the original checkpoint is deleted.
            ("task_resume_results", "protected_result_reference_id", "1 = 1")
        };

        foreach (var (table, column, filter) in queries)
        {
            if (!tables.Contains(table)) continue;
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT DISTINCT {column} FROM {table} WHERE {column} IS NOT NULL AND ({filter});";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0)) continue;
                var value = reader.GetString(0);
                if (!Guid.TryParseExact(value, "N", out var reference))
                    throw new InvalidDataException($"Database contains an invalid DPAPI checkpoint reference in {table}.{column}.");
                references.Add(reference.ToString("N") + ".dpapi");
            }
        }

        var missing = references.Distinct(StringComparer.Ordinal)
            .Where(reference => !available.Contains(reference))
            .Take(10)
            .ToArray();
        if (missing.Length != 0)
            throw new InvalidDataException(
                "The database references DPAPI checkpoint files that are missing from the backup: " +
                string.Join(", ", missing));
    }

    private static async Task ValidateDpapiFilesForCurrentUserAsync(
        string checkpointDirectory, IEnumerable<string> checkpointNames,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var store = new WindowsDpapiTaskCheckpointStore(checkpointDirectory);
        foreach (var name in checkpointNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCheckpointFileName(name))
                throw new InvalidDataException("A DPAPI checkpoint file name is invalid.");
            var reference = name[..^".dpapi".Length];
            var plaintext = await store.LoadAsync(reference, cancellationToken).ConfigureAwait(false);
            if (plaintext is null)
                throw new InvalidDataException($"DPAPI checkpoint {reference} could not be decrypted for the current Windows user.");
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static async Task<(int SchemaVersion, string Integrity)> ValidateDatabaseAsync(
        string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > MaximumDatabaseBytes)
            throw new InvalidDataException("Backup database is missing, empty, or too large.");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (var integrity = connection.CreateCommand())
        {
            integrity.CommandText = "PRAGMA integrity_check;";
            var result = Convert.ToString(
                await integrity.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup database failed SQLite integrity_check.");
        }

        await using (var journalModeCommand = connection.CreateCommand())
        {
            journalModeCommand.CommandText = "PRAGMA journal_mode;";
            var journalMode = Convert.ToString(
                await journalModeCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
            if (!string.Equals(journalMode, "delete", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup database must use standalone DELETE journal mode.");
        }

        await using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(
            await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        if (version is < 1 or > MaximumSchemaVersion)
            throw new InvalidDataException($"Backup database schema version {version} is not supported.");

        var requiredTables = new HashSet<string>(StringComparer.Ordinal)
        {
            "schema_migrations", "legacy_imports", "provider_accounts",
            "approval_records", "audit_events"
        };
        if (version >= 2) requiredTables.Add("waiting_tasks");
        if (version >= 3) requiredTables.Add("task_resume_executions");
        if (version >= 4) requiredTables.Add("task_resume_results");
        if (version >= 5) requiredTables.Add("github_repository_selection");

        var actualTables = new HashSet<string>(StringComparer.Ordinal);
        await using (var schema = connection.CreateCommand())
        {
            schema.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var reader = await schema.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                actualTables.Add(reader.GetString(0));
        }

        requiredTables.ExceptWith(actualTables);
        if (requiredTables.Count != 0)
            throw new InvalidDataException(
                "Backup database schema is incomplete. Missing tables: " + string.Join(", ", requiredTables));

        return (version, "ok");
    }

    private static async Task CreateSqliteSnapshotAsync(
        string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("The application database was not found.", sourcePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var sourceString = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();
        var destinationString = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();

        // SQLite can report BUSY/LOCKED while a short-lived application transaction
        // is completing. Retry only these pre-snapshot lock errors, with fresh handles;
        // never retry validation, I/O, corruption, or cancellation failures.
        const int maximumAttempts = 5;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var source = new SqliteConnection(sourceString);
                await using var destination = new SqliteConnection(destinationString);
                await source.OpenAsync(cancellationToken).ConfigureAwait(false);
                await destination.OpenAsync(cancellationToken).ConfigureAwait(false);
                source.BackupDatabase(destination);
                break;
            }
            catch (SqliteException exception) when (
                (exception.SqliteErrorCode is 5 or 6) && attempt < maximumAttempts - 1)
            {
                TryDeleteFile(destinationPath);
                DeleteSqliteSidecars(destinationPath);
                var delayMilliseconds = Math.Min(1000, 100 * (1 << attempt));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMilliseconds), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // A SQLite online backup can preserve WAL mode from the source database. Normalize
        // the snapshot to a standalone DELETE-journal database before archiving it so
        // validation never creates sidecars that are absent from the backup manifest.
        await using (var normalizer = new SqliteConnection(destinationString))
        {
            await normalizer.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var checkpoint = normalizer.CreateCommand())
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await using var reader = await checkpoint.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.GetInt32(0) != 0)
                    throw new InvalidDataException("SQLite snapshot WAL could not be fully checkpointed.");
            }
            await using (var journalMode = normalizer.CreateCommand())
            {
                journalMode.CommandText = "PRAGMA journal_mode=DELETE;";
                var actualMode = Convert.ToString(
                    await journalMode.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture);
                if (!string.Equals(actualMode, "delete", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SQLite snapshot could not be normalized to DELETE journal mode.");
            }
            await normalizer.CloseAsync().ConfigureAwait(false);
        }
        DeleteSqliteSidecars(destinationPath);
        _ = await ValidateDatabaseAsync(destinationPath, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadBoundedAsync(
        Stream source, int maximumBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(Math.Min(maximumBytes, 16 * 1024));
        var chunk = new byte[8192];
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > maximumBytes)
                    throw new InvalidDataException("A backup metadata stream exceeds its configured size limit.");
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return buffer.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(chunk); }
    }

    private static async Task<BackupFileDescriptor> AddFileEntryAsync(
        ZipArchive archive, string entryPath, string sourcePath, long maximumBytes,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total = checked(total + read);
                if (total > maximumBytes)
                    throw new InvalidDataException($"Backup source exceeds size limit: {entryPath}");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            if (total == 0)
                throw new InvalidDataException($"Backup source is empty: {entryPath}");
            return new BackupFileDescriptor(
                entryPath, total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static async Task ExtractEntryAsync(
        ZipArchiveEntry entry, string destinationPath, BackupFileDescriptor descriptor,
        long maximumBytes, CancellationToken cancellationToken)
    {
        await using var input = entry.Open();
        await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total = checked(total + read);
                if (total > maximumBytes || total > descriptor.Length)
                    throw new InvalidDataException($"Backup entry expands beyond its declared limit: {descriptor.Path}");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            var actualHash = hash.GetHashAndReset();
            var expectedHash = Convert.FromHexString(descriptor.Sha256);
            try
            {
                if (total != descriptor.Length ||
                    !CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                    throw new InvalidDataException($"Backup entry checksum failed: {descriptor.Path}");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(actualHash);
                CryptographicOperations.ZeroMemory(expectedHash);
            }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static async Task VerifyFileHashAsync(
        string path, BackupFileDescriptor descriptor, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total = checked(total + read);
                hash.AppendData(buffer, 0, read);
            }
            var actualHash = hash.GetHashAndReset();
            var expectedHash = Convert.FromHexString(descriptor.Sha256);
            try
            {
                if (total != descriptor.Length ||
                    !CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                    throw new InvalidDataException($"Staged restore checksum failed: {descriptor.Path}");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(actualHash);
                CryptographicOperations.ZeroMemory(expectedHash);
            }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static List<CheckpointSourceFile> EnumerateCheckpointFiles(string directory)
    {
        var results = new List<CheckpointSourceFile>();
        if (!Directory.Exists(directory)) return results;
        var rootAttributes = File.GetAttributes(directory);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Checkpoint directory cannot be a symbolic link or reparse point.");

        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
        {
            var attributes = File.GetAttributes(path);
            var info = new FileInfo(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !IsCheckpointFileName(info.Name) || !info.Exists ||
                info.Length is <= 0 or > MaximumCheckpointBytes)
                throw new InvalidDataException("Checkpoint directory contains an unsupported or unsafe entry.");
            results.Add(new CheckpointSourceFile(info.Name, path, info.Length));
        }
        return results.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
    }

    private static async Task CopyCheckpointDirectoryAsync(
        string sourceDirectory, string destinationDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var item in EnumerateCheckpointFiles(sourceDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destinationDirectory, item.Name);
            await CopyFileAtomicallyAsync(item.FullPath, target, cancellationToken).ConfigureAwait(false);
        }
    }

    private void ReplaceCheckpointDirectory(string stagedDirectory, string rollbackDirectory)
    {
        if (!Directory.Exists(stagedDirectory))
            Directory.CreateDirectory(stagedDirectory);
        if ((File.GetAttributes(stagedDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Staged checkpoint directory is unsafe.");

        var oldDirectory = Path.Combine(rollbackDirectory, "CheckpointsOriginal");
        if (Directory.Exists(oldDirectory))
            throw new InvalidOperationException("Unexpected checkpoint rollback directory already exists.");
        if (Directory.Exists(_checkpointDirectory))
            Directory.Move(_checkpointDirectory, oldDirectory);
        try
        {
            Directory.Move(stagedDirectory, _checkpointDirectory);
        }
        catch
        {
            if (!Directory.Exists(_checkpointDirectory) && Directory.Exists(oldDirectory))
                Directory.Move(oldDirectory, _checkpointDirectory);
            throw;
        }
    }

    private void ReplaceDirectoryFromBackup(
        string backupDirectory, string targetDirectory, string rollbackDirectory)
    {
        var temporary = Path.Combine(rollbackDirectory, "CheckpointsRestoreTmp");
        TryDeleteDirectory(temporary);
        CopyDirectoryStrict(backupDirectory, temporary);
        TryDeleteDirectory(targetDirectory);
        Directory.Move(temporary, targetDirectory);
    }

    private static void CopyDirectoryStrict(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Backup directory cannot be a symbolic link or reparse point.");
        Directory.CreateDirectory(destination);
        foreach (var path in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.TopDirectoryOnly))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                (attributes & FileAttributes.Directory) != 0 ||
                !IsCheckpointFileName(Path.GetFileName(path)))
                throw new InvalidDataException("Backup checkpoint directory contains a linked, nested, or unexpected file.");
            var target = Path.Combine(destination, Path.GetFileName(path));
            File.Copy(path, target, overwrite: false);
        }
    }

    private static async Task ReplaceFileAtomicallyAsync(
        string source, string destination, CancellationToken cancellationToken)
    {
        var temporary = destination + ".restore-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await CopyFileAtomicallyAsync(source, temporary, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { TryDeleteFile(temporary); }
    }

    private static async Task CopyFileAtomicallyAsync(
        string source, string destination, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await input.CopyToAsync(output, 64 * 1024, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private async Task WriteJournalAsync(LocalRestoreJournal journal, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(journal, JsonOptions);
        var temporary = _restoreJournalPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _restoreJournalPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            TryDeleteFile(temporary);
        }
    }

    private async Task<LocalRestoreJournal> ReadJournalAsync(CancellationToken cancellationToken)
    {
        if ((File.GetAttributes(_restoreJournalPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Restore journal cannot be a symbolic link or reparse point.");
        await using var stream = new FileStream(_restoreJournalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > 16 * 1024)
            throw new InvalidDataException("Restore journal size is invalid.");
        var journalBytes = await ReadBoundedAsync(stream, 16 * 1024, cancellationToken).ConfigureAwait(false);
        LocalRestoreJournal? journal;
        try
        {
            journal = JsonSerializer.Deserialize<LocalRestoreJournal>(journalBytes, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Restore journal JSON is invalid.", exception);
        }
        finally { CryptographicOperations.ZeroMemory(journalBytes); }
        if (journal is null || string.IsNullOrWhiteSpace(journal.State) ||
            string.IsNullOrWhiteSpace(journal.RollbackDirectoryName) ||
            (journal.State != "Applying" && journal.State != "Committed" && journal.State != "RolledBack") ||
            !journal.RollbackDirectoryName.StartsWith("RestoreRollback-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(journal.RollbackDirectoryName["RestoreRollback-".Length..], "N", out _))
            throw new InvalidDataException("Restore journal is malformed; automatic recovery was not attempted.");
        return journal;
    }

    private string GetDraftDirectory(Guid id) =>
        Path.Combine(_root, "RestoreDraft-" + id.ToString("N"));

    private string GetRollbackDirectory(string name)
    {
        if (!name.StartsWith("RestoreRollback-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name["RestoreRollback-".Length..], "N", out _))
            throw new InvalidDataException("Restore rollback directory name is invalid.");
        var path = Path.Combine(_root, name);
        if (Directory.Exists(path) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Restore rollback directory cannot be a symbolic link or reparse point.");
        return path;
    }

    private void CleanupRestoreArtifacts(string rollbackDirectory)
    {
        TryDeleteDirectory(_pendingRestoreDirectory);
        TryDeleteDirectory(rollbackDirectory);
        TryDeleteFile(_restoreJournalPath);
    }

    private void EnsureDestinationOutsideDataDirectory(string destination)
    {
        var relative = Path.GetRelativePath(_root, destination);
        if (relative == "." ||
            (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
             !Path.IsPathRooted(relative)))
            throw new ArgumentException("Choose a backup destination outside the AI Orchestrator data directory.", nameof(destination));
    }

    private static bool IsCheckpointFileName(string name) =>
        name.EndsWith(".dpapi", StringComparison.Ordinal) &&
        Guid.TryParseExact(name[..^".dpapi".Length], "N", out _);

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(ch =>
            ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void DeleteSqliteSidecars(string databasePath)
    {
        TryDeleteFile(databasePath + "-wal");
        TryDeleteFile(databasePath + "-shm");
        TryDeleteFile(databasePath + "-journal");
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record LocalBackupManifest(
        int FormatVersion, DateTimeOffset CreatedAtUtc, List<BackupFileDescriptor> Files);
    private sealed record BackupFileDescriptor(string Path, long Length, string Sha256);
    private sealed record LocalRestoreJournal(
        string State, string RollbackDirectoryName, bool HadDatabase, bool HadCheckpoints);
    private sealed record CheckpointSourceFile(string Name, string FullPath, long Length);
    private sealed record ValidatedBackup(
        LocalBackupManifest Manifest, int SchemaVersion, int CheckpointCount);
}

public sealed record LocalDataBackupResult(
    string DestinationPath, DateTimeOffset CreatedAtUtc, long ArchiveBytes,
    int CheckpointCount, long DatabaseBytes);

public sealed record LocalRestorePreparation(
    Guid PreparationId, DateTimeOffset BackupCreatedAtUtc, long DatabaseBytes,
    int CheckpointCount);
