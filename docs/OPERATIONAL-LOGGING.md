# Secret-redacted operational logging

## Scope and location

The Windows runtime writes local JSON Lines diagnostics under
`%LOCALAPPDATA%\\AIOrchestrator\\Logs\\operational.jsonl`. Logging is local-only;
it creates no listener, telemetry exporter, or cloud connection.

## Closed event schema

The logger accepts only a closed set of event codes, outcomes, and failure categories,
plus an operation correlation GUID and optional elapsed milliseconds. It has no API
for arbitrary message strings, exception objects, prompts, source files, provider
request/response bodies, account identifiers, model names, URLs, environment variables,
API keys, OAuth tokens, or credential references. Failed events store only an
allowlisted failure category; exception messages and stack traces are not persisted.

This is a structural data-minimization boundary, not a best-effort string scrubber.
New diagnostic fields require explicit security review and tests. Do not add raw
provider/user-controlled values to the schema.

## Retention and rotation

The active file is rotated at 5 MiB by default, with up to five archived files.
Files older than 14 days are pruned on logger initialization and after writes.
Retention cleanup is best-effort. The files inherit the current user's local profile
ACLs and are not tamper-proof or encrypted by this component. Treat them as local
diagnostic data and include them in backup/retention decisions accordingly.

## Failure behavior

The logger is an infrastructure service. Callers should not pass exception text or
payloads. Logging I/O errors may be surfaced by direct logger calls; application
workflows should decide whether a diagnostic write is best-effort or operation-blocking.
The local task service catches diagnostic write failures so a disk/logging issue does
not change provider execution or its billing/approval policy.
