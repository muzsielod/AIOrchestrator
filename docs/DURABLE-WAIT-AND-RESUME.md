# Durable wait and automatic resume

AIOrchestrator can suspend work when a required provider, model, quota, tool, capability, or external dependency is temporarily unavailable, then resume after a fresh availability check.

## Required behavior

- Persist wait metadata in SQLite so a process restart or Windows reboot does not discard the wait.
- Record the dependency identifier, reason, next check time, optional expected availability time, retry count/limit, state, and an opaque checkpoint reference.
- Do not persist prompts, source code, API keys, OAuth tokens, or provider credentials in the SQLite wait queue. A separately user-confirmed cloud retry stores its request snapshot only in the DPAPI-protected checkpoint; the raw API key is not copied there.
- Use bounded exponential backoff (15 seconds, doubling, capped at six hours) when no reliable reset time is supplied.
- If a provider supplies a trustworthy reset/availability time, schedule the next check no earlier than that time.
- Recheck actual availability before resuming; a reset timestamp is a hint, not proof.
- Use a five-minute SQLite lease so two app instances cannot resume the same wait concurrently. An expired lease can be reclaimed after a crash.
- Resume from a protected checkpoint and require at-most-once dispatch for each TaskId/checkpoint generation. A later checkpoint for the same task may represent a subsequent suspension.
- Stop and surface a NeedsAttention state for user action, exhausted retries, changed permissions, or approval requirements.
- Cancellation and explicit user pause must be respected.

## Billing and approval invariants

A wait does not grant permission to invoke a provider. Every resumed model call must pass the same last-mile billing, entitlement, quota, account, model, and approval checks as a new call. When a free quota resets, the orchestrator must re-query the provider and verify that the exact model and account are still eligible. Never infer quota availability from elapsed time alone. Never cross into paid usage, overages, paid credits, or trials during automatic resume.

If no verified-free route is available, the task remains waiting. If every possible route is paid or uncertain, it remains paused for explicit user approval; the scheduler must not convert that pause into an automatic approval.

## Current implementation boundary

- Core contracts describe wait reasons, state, dependency identity, and a protected checkpoint reference.
- SQLite schema migration v2 adds the durable `waiting_tasks` queue and due-work index.
- `SqliteWaitingTaskStore` persists queue state and acquires transactional resume leases.
- `WaitResumeCoordinator.ProcessDueAsync` performs bounded polling, fresh dependency probes, retry scheduling, and idempotent resume delegation.

The standard Windows composition starts a supervised periodic worker for local Ollama waits and explicitly confirmed OpenRouter HTTP 429 retries. The local path uses a read-only Ollama dependency probe and a local-only checkpoint executor. The cloud path uses a separate dependency namespace and checkpoint schema bound to the exact OpenRouter account ID, opaque credential reference, exact `:free` model, and original structured request. Its read-only probe requires current session cloud consent, verifies that the same account/key remains connected and officially Free-tier, checks the exact model's zero-priced text metadata, and obtains fresh verified positive quota evidence. The cloud executor re-enters the normal FreeOnly routing and last-mile invocation gate; it does not call the provider adapter directly.

Session cloud consent resets at application restart. If a cloud wait becomes due without current session consent, the probe moves it to Needs Attention before claiming the at-most-once resume ledger. The user can re-enable session consent and explicitly requeue only that exact consent-required diagnostic. If resume has already started, any second HTTP 429, ambiguous dispatch, cancellation or failure after the durable Started claim moves the task to Needs Attention and is never automatically replayed. The user must create a new chat request for another attempt. The standard scheduler's five-minute lease, bounded retry backoff and maximum attempt count still apply.

## Operational limits

The scheduler should process a bounded number of due tasks per tick, use cancellation, expose waiting/next-check/retry status in the UI, and provide pause/resume/cancel controls. Provider-specific reset windows and tool health checks belong in dependency probes, not hard-coded assumptions in the scheduler.
