# User-approved wait and retry proposals

## Proposal and consent

The LLM emits only an untrusted `LlmWaitSuggestion` containing a suggested delay and short explanation. The WinUI orchestration entry point `PresentLlmWaitSuggestionAsync` receives the active task identity and request from trusted host code, creates a protected checkpoint, and binds the suggestion to the host-owned TaskId, wait reason, dependency identifier and opaque checkpoint reference. Model output cannot choose any of those identifiers. Local waits bind to the exact Ollama model. An OpenRouter HTTP 429 wait is created only from the actual last-mile route callback, and binds the exact OpenRouter account ID, opaque credential reference and `:free` model; a model cannot choose or change those values.

Only the explicit **Wait and retry** action calls `WaitProposalService.AcceptAsync`. Choosing Not now or closing the dialog creates no wait record; the newly created DPAPI checkpoint is deleted. Automatic checkpoint capture currently accepts only `FreeOnly` tasks.

## At the scheduled time

The default Windows runtime starts the supervised wait worker for local Ollama and the explicit OpenRouter Free-tier retry path. Local waits get a fresh, read-only check of the loopback daemon and requested model. Cloud waits get a separate read-only probe that requires current session cloud consent and revalidates the same connected account, credential reference, official Free-tier key metadata, exact zero-priced `:free` model and fresh positive quota. A future timestamp is never treated as proof of availability.

If the dependency is available, `ProtectedCheckpointTaskResumer` restores the checkpoint and claims that exact checkpoint generation in SQLite. `LocalCheckpointTaskExecutor` validates the local schema and TaskId, rejects unsupported capabilities, and re-enters `LocalTaskExecutionService` with `FreeOnly`, pinned to the original Ollama model. `OpenRouterCheckpointTaskExecutor` validates its distinct cloud checkpoint schema, TaskId, exact account/credential-reference binding, and `:free` model, then re-enters `LocalTaskExecutionService` with `FreeOnly` pinned to that exact OpenRouter account/model. The OpenRouter dependency probe has already verified current session consent, account identity, credential availability, Free-tier key metadata, model price/capabilities and positive fresh quota; the standard last-mile coordinator and adapter recheck them before dispatch. Both executors persist completed output through Windows DPAPI before the resume ledger is marked complete. SQLite stores only scheduling metadata, a dependency ID containing account ID and hashes (not raw model or credential reference), and opaque checkpoint/result references.

If execution is interrupted after dispatch begins, the durable Started claim is indeterminate and automatic redispatch is blocked. The wait moves to Needs Attention rather than risking duplicate inference. A second OpenRouter 429 also moves the one-time cloud retry to Needs Attention; a 429 never starts an immediate provider switch. If OpenRouter session consent is off when the cloud wait becomes due, the probe moves it to Needs Attention before the resume claim. Re-enable session consent and explicitly requeue only the exact consent-required state. If the account/key changes, the model disappears or becomes paid, or quota is not verified and positive, no inference request is sent.

## Scope and limitations

- Automatic local replay supports Ollama text tasks. In addition, one separately user-confirmed OpenRouter HTTP 429 retry is supported for an exact account-bound `:free` text model; there is no general cloud task replay or broad cloud failover.
- Checkpoints with image/file/tool requirements or non-FreeOnly policy are rejected.
- The result is encrypted with DPAPI CurrentUser; the result index contains no prompt or output text.
- The public WinUI method is an integration point for a future unified chat/task surface. The current app still does not contain a full chat UI or automatically parse arbitrary model text into structured wait suggestions.
- The user must explicitly accept every wait proposal. Accepting a wait does not grant paid-call approval or override current provider eligibility, quota, billing, or last-mile checks.

No paid inference, paid API usage, credits, trials, or overages are enabled by this feature.
