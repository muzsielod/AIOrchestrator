# Secure Credential and Application Data Storage

## Provider credentials

`WindowsCredentialManagerSecretStore` implements the Core `ISecretStore` contract with Windows Credential Manager generic credentials.

- Credentials are stored under the current Windows user's credential profile.
- The vault target is namespaced as `AIOrchestrator/<opaque-guid>`; callers persist only the returned opaque reference.
- Credential blobs are UTF-8 and are limited to the Windows generic-credential blob limit (2,560 bytes).
- Store, retrieve, and delete use the Windows `CredWriteW`, `CredReadW`, and `CredDeleteW` APIs.
- The managed input/output contract uses `string`, so plaintext necessarily exists briefly in process memory during calls. The implementation clears temporary UTF-8 byte buffers and unmanaged write buffers; it cannot erase immutable .NET strings.
- The implementation refuses to run on non-Windows platforms. Do not replace it with plaintext file storage as a development fallback.

Credential Manager protects stored blobs using Windows' per-user credential protection. It does not protect a credential from malware or a process already running as the same user. Do not log secrets, include them in exceptions, or put them in provider-account metadata.

## SQLite application database

The desktop runtime uses `%LOCALAPPDATA%\\AIOrchestrator\\orchestrator.db` through `SqliteOrchestratorDatabase`.

- Schema migrations are versioned using SQLite `PRAGMA user_version` and recorded in `schema_migrations`.
- Migration startup uses an immediate SQLite transaction, a busy timeout, WAL journaling, and full synchronous durability.
- Provider-account metadata and approval records are stored in separate tables. Credential values are not stored in either table; only opaque Credential Manager references are persisted.
- Existing `provider-accounts.json` and `approvals.json` files are imported idempotently when present. Source files are retained unchanged as recovery backups.
- An unsupported future schema version, malformed legacy approvals, or database I/O failure stops startup rather than silently replacing data.

SQLite is local application storage, not a tamper-proof security boundary. A process running as the signed-in user can access or modify the database file. The approval invocation gate must continue to re-check the exact action fingerprint and billing policy immediately before execution.

## Approval history and audit events

`SqliteApprovalService` implements `IApprovalService` using transactional SQLite operations.

- Approval requests persist action ID, SHA-256 fingerprint, action kind, target, human-readable summary, request time, expiry, state, and decision time.
- Approval state changes and their audit events are committed in the same transaction.
- Duplicate action IDs and repeat decisions are rejected. Expired approvals cannot authorize an invocation.
- Historical JSON approvals are imported with their original request and decision timestamps.
- Prompts, source files, provider payloads, access tokens, and API keys are not stored in approval records or audit events.

The audit ledger records safe operational metadata for approval and provider-account events. SQLite triggers reject ordinary UPDATE and DELETE statements against the audit table. This is append-only application history, not cryptographic or remote tamper evidence; a user with database-file access can still replace the database or its schema.

The audit browser bounds each query to at most 500 records (the UI currently requests 200) and supports text search and event-family filtering. It does not expose prompts, source content, provider request/response bodies, or credentials.

## Recovery

Back up `orchestrator.db` while the application is closed, or use a SQLite-aware backup mechanism that includes the WAL state. Keep the retained legacy JSON files until a verified backup exists. Credential Manager secrets are separate from the SQLite database; copying the database alone does not back up provider credentials.

## Validation

CI runs the full solution on Ubuntu and Windows and separately builds the WinUI desktop project on Windows. SQLite tests cover schema migration, future-schema rejection, provider-account persistence, exact-action approvals, audit append-only triggers, and idempotent legacy JSON import.


## Suspended task checkpoints

`WindowsDpapiTaskCheckpointStore` implements `ITaskCheckpointStore` using Windows DPAPI with CurrentUser scope.

- Checkpoint bytes are encrypted before being written to a dedicated `%LOCALAPPDATA%\\AIOrchestrator\\Checkpoints` directory.
- SQLite wait-queue rows contain only opaque GUID references; checkpoint payloads are not placed in SQLite scheduling metadata.
- Checkpoint files use bounded sizes (10 MiB plaintext maximum), unique temporary files, write-through flushing, and atomic rename.
- DPAPI authenticates ciphertext; modified checkpoint files fail to decrypt.
- Temporary managed and unmanaged buffers are cleared on a best-effort basis.
- Callers own loaded plaintext byte arrays and must clear them after use.
- Checkpoint cleanup is the responsibility of the task lifecycle owner; this storage component does not infer completion.

DPAPI CurrentUser protects data from other Windows user profiles, but not from malware or processes already running as the same user. The files inherit the LocalAppData directory ACL. File deletion is not guaranteed secure erasure on SSDs; the remaining on-disk bytes are DPAPI ciphertext.
