# Idempotent protected task resumption

## Execution contract

`ProtectedCheckpointTaskResumer` restores the checkpoint referenced by a due waiting task and delegates the restored bytes to an injected `ICheckpointTaskExecutor`. The executor receives the opaque checkpoint reference as well as TaskId so it can bind the durable result to that exact checkpoint generation.

The default Windows composition now provides `LocalCheckpointTaskExecutor` for local Ollama text tasks. It validates the versioned checkpoint envelope and exact TaskId, rejects unsupported image/file/tool capabilities and non-FreeOnly policy, then re-enters `LocalTaskExecutionService`. That service performs fresh candidate selection and passes through `ProviderInvocationCoordinator` immediately before inference. The executor does not invoke provider adapters directly and never treats a checkpoint as authorization.

The completed output is persisted through `SqliteProtectedTaskResumeResultStore`: result bytes are DPAPI CurrentUser-protected in the checkpoint store, while SQLite retains only the task/checkpoint identity and opaque protected-result reference. The result is durable before the resumer writes its completion marker and deletes the input checkpoint. Result retrieval uses the same TaskId and checkpoint-reference pair.

The checkpoint payload remains opaque to the resumer. The returned plaintext byte array is cleared after dispatch on a best-effort basis.

## At-most-once safety

SQLite schema migration v3 adds `task_resume_executions`, keyed by TaskId and opaque checkpoint reference. Migration v4 adds the protected result-reference index:

- A new task receives a durable Started claim before checkpoint loading or dispatch.
- A Completed claim makes subsequent calls idempotent; they only retry input-checkpoint cleanup.
- A Started claim with no completion marker is indeterminate. The system will not dispatch it again automatically because the provider may have completed work before a crash or transport failure.
- Executor failures and missing/corrupt checkpoints are surfaced as `NeedsAttention` by the wait coordinator.
- The completion marker is written before deleting the input checkpoint. If deletion fails, a later pass observes Completed and retries deletion without re-executing the task.
- Result payloads remain separately DPAPI-protected; SQLite never stores task output text.

This intentionally provides at-most-once automatic dispatch, not exactly-once provider execution. Exactly-once behavior cannot be guaranteed across a local database and a remote provider unless the provider offers a compatible idempotency contract. An interrupted Started record requires user review.

## Activation boundary

When local Ollama is enabled, the default Windows runtime composes the read-only Ollama dependency probe, protected checkpoint resumer, and FreeOnly local task executor into the supervised wait worker. At each due time it rechecks the daemon and model before replay. This automatic replay path is limited to local Ollama text tasks; cloud-provider replay is not enabled.

The WinUI host exposes `PresentLlmWaitSuggestionAsync` for the future unified chat/task surface. The current app still has no full chat UI and does not parse arbitrary model text into structured suggestions. The model supplies only a delay and explanation; task identity, request, dependency and checkpoint are host-bound. The user must accept the proposal.

Paid or uncertain routes remain blocked by FreeOnly routing and the last-mile invocation gate. No provider API charges, paid credits, trials, or overages are enabled by this implementation.
