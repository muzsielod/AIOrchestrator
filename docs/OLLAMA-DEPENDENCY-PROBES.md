# Ollama dependency probes

The wait dependency probe performs bounded, read-only checks against the configured `OllamaLocalProvider` endpoint.

## Dependency identifiers

- `ollama-local:daemon` checks `GET /api/version`.
- `ollama-local:model:<model-id>` checks daemon health and then `GET /api/tags` for an installed model ID (case-insensitive comparison).

## Outcomes

- Available: daemon responds and, for model dependencies, the requested model is installed.
- TemporarilyUnavailable: daemon is unreachable, times out, or returns an unusable response. The durable coordinator can retry with backoff.
- RequiresUserAction: daemon is running but the requested model is not installed. The user must install it through their chosen Ollama workflow.
- PermanentlyUnavailable: dependency identifier is malformed or unsupported.

## Safety boundaries

- GET requests only. No prompts, inference, `/api/chat`, model downloads/pulls, service startup, or remote hosts.
- Probe calls are bounded by a four-second cancellation timeout.
- Unknown dependency IDs are rejected before any HTTP request.
- This PR does not enable the background worker in default desktop composition. An idempotent resumer and checkpoint lifecycle integration are still required.
