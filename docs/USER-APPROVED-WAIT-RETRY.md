# User-approved wait and retry proposals

## Proposal and consent

The LLM emits only an untrusted `LlmWaitSuggestion` containing a suggested delay and short explanation. The WinUI orchestration entry point `PresentLlmWaitSuggestionAsync` receives the active task identity and task request from trusted host code, creates a protected checkpoint, and binds the suggestion to the host-owned TaskId, wait reason, local model dependency identifier, and opaque checkpoint reference. Model output cannot choose any of those identifiers.

Only the explicit **Wait and retry** action calls `WaitProposalService.AcceptAsync`. Choosing Not now or closing the dialog creates no wait record; the newly created DPAPI checkpoint is deleted. Automatic checkpoint capture currently accepts only `FreeOnly` tasks.

## At the scheduled time

The default Windows runtime starts the supervised wait worker when local Ollama is enabled. At the due time, the worker performs a fresh, read-only check of the loopback Ollama daemon and requested model. A future timestamp is never treated as proof of availability.

If the dependency is available, `ProtectedCheckpointTaskResumer` restores the checkpoint and claims that exact checkpoint generation in SQLite. `LocalCheckpointTaskExecutor` validates the embedded schema version and TaskId, rejects unsupported capabilities, and re-enters `LocalTaskExecutionService` with `FreeOnly`. That service performs fresh candidate selection and passes through `ProviderInvocationCoordinator` immediately before inference. The executor persists the completed output through Windows DPAPI before the resume ledger is marked complete. SQLite stores only the opaque result reference and task/checkpoint identity.

If execution is interrupted after dispatch begins, the durable Started claim is indeterminate and automatic redispatch is blocked. The wait moves to Needs Attention rather than risking duplicate inference. If the daemon/model is unavailable, the worker retries with bounded backoff or requests user action.

## Scope and limitations

- Automatic replay currently supports local Ollama text tasks only. Cloud-provider task replay is not enabled.
- Checkpoints with image/file/tool requirements or non-FreeOnly policy are rejected.
- The result is encrypted with DPAPI CurrentUser; the result index contains no prompt or output text.
- The public WinUI method is an integration point for a future unified chat/task surface. The current app still does not contain a full chat UI or automatically parse arbitrary model text into structured wait suggestions.
- The user must explicitly accept every wait proposal. Accepting a wait does not grant paid-call approval or override current provider eligibility, quota, billing, or last-mile checks.

No paid inference, paid API usage, credits, trials, or overages are enabled by this feature.
