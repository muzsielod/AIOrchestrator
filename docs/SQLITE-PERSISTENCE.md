# SQLite persistence

## Location and ownership

The Windows runtime stores application metadata in `%LOCALAPPDATA%\\AIOrchestrator\\orchestrator.db`. `SqliteOrchestratorDatabase` owns connection creation and schema initialization. Provider secrets remain in Windows Credential Manager and are represented in SQLite only by opaque reference IDs.

## Schema version 1

- `schema_migrations`: applied migration versions and timestamps.
- `provider_accounts`: non-secret provider/account metadata.
- `approval_records`: exact-action approval state and descriptive metadata.
- `audit_events`: append-only operational history.

The migration runner checks `PRAGMA user_version`, rejects databases created by a newer application version, and applies the initial schema in an immediate transaction. WAL mode and a full synchronous setting are enabled for the local database.

Future schema changes must be added as a new ordered migration. Never edit an already-released migration in place. Add migration tests for both a fresh database and an upgrade from every supported prior version.

## Legacy JSON import

On startup, the runtime imports existing `provider-accounts.json` and `approvals.json` records using insert-if-absent semantics. Approval request and decision timestamps are preserved in the audit history. The JSON files are not deleted or rewritten; retain them until the user has a verified backup of the SQLite database.

The importer validates the legacy approval document and stops on malformed records rather than silently dropping approval state. A per-source completion marker is written only after that source imports successfully. Re-running an incomplete import is idempotent, while a completed import is not repeated—so later deletion of an imported account is not undone by the retained JSON backup.

## Audit event policy

Audit events are intentionally small and metadata-only: event type, entity type/ID, timestamp, and a fixed safe summary. Do not add prompt text, model request/response bodies, source code, environment variables, API keys, OAuth tokens, or arbitrary exception messages to this table.

Audit rows are inserted in the same transaction as the approval/account state change. Database triggers reject ordinary UPDATE and DELETE statements. This does not make the local file tamper-proof; users with file access can still replace the database. Use external signed/remote audit storage only if a future threat model requires stronger tamper evidence.

## Operational notes

- SQLite is local-first and does not require a service or inbound network listener.
- Each query opens a short-lived connection; database initialization is cached per database instance.
- Audit queries are bounded to 500 records; the UI currently requests 200.
- Backup should use a SQLite-aware mechanism or occur with the app closed so the WAL is handled correctly.
