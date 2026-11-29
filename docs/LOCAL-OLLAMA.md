# Local Ollama integration

The first provider adapter is Ollama's local HTTP API. This is intentionally a local-only integration to validate model discovery, streaming, provider health, routing, and the invocation boundary without introducing cloud API charges or subscription-account work.

## Transport boundary

- Default endpoint: `http://127.0.0.1:11434/`.
- Only literal loopback IP addresses over HTTP are accepted. Remote IPs, hostnames, HTTPS endpoints, URI credentials, query strings, fragments, and non-root base paths are rejected.
- The built-in `SocketsHttpHandler` disables automatic redirects so a local endpoint cannot redirect the client to a remote host.
- No inbound listener is created by the orchestrator.
- The user must install and run Ollama separately. The app does not download models or start background services automatically.

## Supported API operations

- `GET /api/version` for health.
- `GET /api/tags` for installed model discovery.
- `POST /api/chat` with `stream: true` for newline-delimited JSON streaming.

The first adapter exposes conservative text-only capabilities. It does not claim image, file, or tool-calling support, and rejects attachment-bearing requests rather than silently dropping attachment references. Context window size is left unknown until model-specific metadata is reliably available.

Local inference is classified as non-cloud-billable. This does not mean it is costless: hardware, electricity, storage, and model licensing may apply. The adapter does not provide any cloud-provider fallback.

## Application wiring

`OrchestratorRuntime.CreateForCurrentUser` composes:
- Versioned SQLite database (`orchestrator.db`) under the per-user application data directory.
- SQLite provider-account metadata and approval stores, with transactional audit events.
- Idempotent import of legacy JSON account and approval files; the source files are retained as backups.
- Windows Credential Manager secret-store adapter.
- Provider registry, default router, and last-mile invocation coordinator.
- Ollama local provider, local provider catalog, and local task execution service.
- Approval inbox application service with pending-list, approve, and reject operations.

The runtime is Windows-only because it wires the Windows Credential Manager adapter. Tests inject an HTTP message handler into the provider adapter; production defaults use a redirect-disabled socket handler.

## Approval review boundary

`ApprovalInboxService` exposes pending records and explicit approve/reject operations to the WinUI 3 approval center. Approval records and corresponding audit events are committed together in SQLite. The Audit History screen displays safe operational metadata only; it excludes prompts, request bodies, source files, and credentials.

## Validation

Tests cover:
- Rejecting remote and HTTPS endpoints.
- Model discovery and non-cloud cost classification.
- NDJSON text streaming.
- Explicit rejection of attachments.
- End-to-end local task routing through the router and invocation coordinator.
- Capability mismatch blocking before the chat request.
- Explicit approval and rejection through the approval inbox.
- SQLite schema migration, legacy JSON import, and audit history persistence.

## Wait dependency probing

`OllamaWaitDependencyProbe` checks `ollama-local:daemon` or `ollama-local:model:<model-id>` using the configured loopback-only provider adapter. It issues GET requests to `/api/version` and `/api/tags`; it never invokes inference, pulls models, or starts services. Missing models require explicit user action. See `docs/OLLAMA-DEPENDENCY-PROBES.md`.
