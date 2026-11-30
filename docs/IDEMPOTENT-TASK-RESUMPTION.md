# Idempotent protected task resumption

## Execution contract

`ProtectedCheckpointTaskResumer` restores the checkpoint referenced by a due waiting task and delegates the restored bytes to an injected `ICheckpointTaskExecutor`. The executor receives the opaque checkpoint reference as well as TaskId so it can bind the durable result to that exact checkpoint generation.

The default Windows composition provides `LocalCheckpointTaskExecutor` for local Ollama text tasks. It validates the versioned checkpoint envelope and exact TaskId, rejects unsupported image/file/tool capabilities and non-FreeOnly policy, then re-enters `LocalTaskExecutionService`. Replay is constrained to the original selected model, performs fresh candidate selection, and passes through `ProviderInvocationCoordinator` immediately before inference. It does not silently select a different local model or a cloud provider.

The unified WinUI Chat & tasks page creates these requests through `ChatTaskService`. Normal assistant messages and wait proposals use a strict JSON response protocol. Only a valid bounded wait envelope reaches the host wait-proposal method; arbitrary model text, malformed JSON, unknown properties, and invalid delay values remain ordinary display text and cannot schedule work.

The completed output is persisted through `SqliteProtectedTaskResumeResultStore`: result bytes are DPAPI CurrentUser-protected in the checkpoint store, while SQLite retains only the task/checkpoint identity and opaque protected-result reference. The wait queue exposes a result viewer that loads by exact TaskId and checkpoint-reference pair and clears the returned byte buffer after display.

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

The chat host binds wait suggestions to the original request, selected model, FreeOnly policy and a fresh DPAPI-protected checkpoint. A separate dialog requires user confirmation before the durable wait is scheduled. If a replay itself returns another wait suggestion, the result viewer explains it; no unattended chain of repeated waits is created.

Paid or uncertain routes remain blocked by FreeOnly routing and the last-mile invocation gate. No provider API charges, paid credits, trials, or overages are enabled by this implementation.
