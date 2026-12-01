# Local backup, export, and recovery

## Scope

The Backup & restore page exports a versioned .aobackup archive containing:

- A consistent SQLite snapshot of orchestrator.db, created through SQLite's online backup API.
- Opaque DPAPI-protected task checkpoint/result files from the local Checkpoints directory.
- A manifest with archive format version, creation time, each file's uncompressed byte length, and SHA-256 digest.

The export is verified before it replaces the destination file. Restore validates archive structure, entry counts and sizes, every SHA-256 digest, SQLite integrity_check, and the database schema version. On Windows, checkpoint ciphertext must also decrypt under the current Windows user before the restore can be scheduled.

## Create a backup

1. Open Backup & restore.
2. Select Export backup… and choose a destination outside the AI Orchestrator data directory.
3. Wait for verification to complete. The UI shows archive size, database size, checkpoint count, and destination path.
4. Store the file somewhere protected, preferably on encrypted storage with a separate copy on a trusted backup device.

The export is bounded: database up to 512 MiB, total checkpoints up to 512 MiB, up to 10,000 checkpoint files, up to 10 MiB plus DPAPI overhead per checkpoint, a 2 MiB manifest, and a 1 GiB final archive. Unsupported files or reparse points in the checkpoint directory cause the backup to fail rather than being silently omitted.

The destination must be outside the live data directory. An incomplete temporary archive is removed and does not replace an existing destination file.

## Restore a backup

1. Open Backup & restore and select Validate and schedule restore…
2. Choose a .aobackup file.
3. The application extracts it into a private staging directory and validates the manifest, checksums, SQLite integrity/schema, all database-to-checkpoint references, and DPAPI checkpoint decryptability for the current Windows user.
4. Review the backup timestamp, database size, checkpoint count, and the restore warning. Confirm only if the archive is trusted.
5. The application moves the validated staging directory to PendingRestore. The currently running database and checkpoints remain unchanged. The Backup & restore page displays a Cancel scheduled restore action while the restore is pending; cancelling removes the pending archive and leaves current data active.
6. Close and reopen AI Orchestrator. Before SQLite initialization, startup creates a rollback snapshot of current database/checkpoint data, applies the pending files, checks the restored database, and records the restore as committed.

A per-user data-directory lock prevents a second AI Orchestrator process from opening the same data root while backup/restore is active. If an interrupted restore is detected on a later startup, the journal and rollback snapshot are used to restore the previous database and checkpoint directory. A malformed journal or missing rollback file fails closed and is left for manual recovery; do not delete the journal or rollback directory in that situation. The journal records a RolledBack state before rollback artifacts are removed, so a cleanup interruption does not trigger a second rollback with already-deleted files.

The Windows integration suite creates actual DPAPI-encrypted fixture checkpoints under the CI runner's current Windows user and verifies normal staged restore. It also simulates an interrupted Applying journal and verifies that startup restores the pre-restore database and checkpoint directory before opening SQLite. These tests run under the same Windows identity that created the protected checkpoint fixtures; they do not prove cross-user or cross-machine portability.

Restore replaces the full application database and checkpoint directory. Data created after the backup is not merged and will be lost from the live database after the restore is applied. The restore archive itself is retained at the user's chosen location.

## What is not included

- Windows Credential Manager secrets: OAuth tokens, API keys, and provider credentials are not exported. The SQLite database includes account metadata and opaque secret-reference identifiers only. On the same Windows account/device, existing Credential Manager values remain in place; on another device/account, reconnect providers and re-enter credentials as needed.
- DPAPI portability: checkpoint files remain encrypted and are validated against the current Windows user. Backups are intended for restore under the same Windows user profile on the same Windows installation. They are not a supported cross-user or cross-machine migration format.
- Operational logs.
- Local Git bare clones, detached worktrees, and repository source files.
- Ollama model files or other model caches.
- In-memory chat transcripts and collaborative role outputs; these are session-only.

## Confidentiality and integrity

The .aobackup file is not encrypted. It contains the SQLite database and opaque DPAPI checkpoint blobs. SQLite metadata may reveal provider-account identifiers, repository selections, approval summaries, and audit history. Protect the archive as sensitive application data; do not upload or share it unless you understand what it contains.

The manifest's SHA-256 digests detect accidental corruption and mismatched archive entries. They do not authenticate the archive's origin or prevent a malicious party from constructing a new archive and manifest. Only restore files from a source you trust. Archive signing and password-based encryption are not implemented.

## Operational notes

- Backups are manual; there is no scheduled or cloud backup.
- Backup export refuses to run while a restore is pending or recovery is required.
- The application will not silently restore or overwrite data. Scheduling and applying a restore require user action and an application restart.
- Keep more than one known-good backup. A backup should not be considered proven until a restore has been tested on a disposable Windows profile or machine that satisfies the DPAPI constraint.
