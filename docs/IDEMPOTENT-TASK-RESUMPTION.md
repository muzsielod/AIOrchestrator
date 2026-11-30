# Idempotent protected task resumption

## Execution contract

`ProtectedCheckpointTaskResumer` restores the checkpoint referenced by a due waiting task and delegates the restored bytes to an injected `ICheckpointTaskExecutor`. The executor adapter is required to validate that the checkpoint envelope contains the exact TaskId supplied by the wait record before using any restored state, then re-enter the normal application routing and last-mile provider invocation pipeline. It must not call provider adapters directly, trust a previous route, or treat a checkpoint as permission to spend. It must durably persist the task result before returning successfully; only then may the resumer write its completion marker and delete the checkpoint.

The checkpoint payload remains opaque to the resumer. Its schema and any application-specific result persistence belong to the executor adapter. The returned byte array is cleared after dispatch on a best-effort basis.

## At-most-once safety

SQLite schema migration v3 adds `task_resume_executions`, keyed by the TaskId and opaque checkpoint reference. This allows one task to suspend and resume multiple times with a fresh checkpoint while preventing duplicate dispatch of the same checkpoint generation:

- A new task receives a durable Started claim before checkpoint loading or dispatch.
- A Completed claim makes subsequent calls idempotent; they only retry checkpoint cleanup.
- A Started claim with no completion marker is indeterminate. The system will not dispatch it again automatically because the provider may have completed work before a crash or transport failure.
- Executor failures and missing/corrupt checkpoints are surfaced as `NeedsAttention` by the wait coordinator.
- The completion marker is written before deleting the checkpoint. If deletion fails, a later pass observes Completed and retries deletion without re-executing the task.

This intentionally provides at-most-once automatic dispatch, not exactly-once provider execution. Exactly-once behavior cannot be guaranteed across a local database and a remote provider unless the provider offers a compatible idempotency contract. An interrupted Started record requires user review.

## Activation boundary

The standard desktop composition still does not activate the wait-resume worker. A host must explicitly provide both a dependency probe and an `ICheckpointTaskExecutor` (or an explicitly supplied `IWaitingTaskResumer`) to enable it. The executor adapter must be independently reviewed and tested to prove that it uses the standard routing, account eligibility, quota, billing and approval gates. Paid or uncertain routes remain blocked unless the existing per-operation approval mechanism approves the exact action.

No provider inference, API charges, paid credits, trials, or overages are enabled by this implementation.
