# User-approved wait and retry proposals

## Proposal and consent

The LLM emits only an untrusted `LlmWaitSuggestion` containing a suggested delay and short explanation. Trusted orchestration code binds that suggestion to the active TaskId, wait reason, dependency identifier, and protected checkpoint reference to create a `WaitProposal`. Never accept task IDs, dependency IDs, or checkpoint references from model output. A proposal is advisory only: parsing or receiving it never creates a scheduled task.

The WinUI host presents a confirmation dialog with the explanation, proposed duration, and local retry-check time. Only the explicit **Wait and retry** action calls `WaitProposalService.AcceptAsync`. Choosing Not now or closing the dialog creates no wait record. The current service accepts delays from 5 seconds through 7 days and requires a valid opaque checkpoint reference.

## At the scheduled time

The existing durable queue makes the task eligible for a fresh dependency probe after the proposed delay. The timestamp is not treated as proof of availability. The coordinator must recheck the dependency, then delegate to the protected checkpoint resumer. The resumer must use the normal execution and last-mile billing, quota, account, model, and approval gates. A paid or uncertain route is never implicitly approved by accepting a wait.

Users can inspect the recent wait queue and cancel a pending wait. Cancellation prevents that wait from being resumed; it does not delete the original task or checkpoint.

## Integration boundary

`MainWindow.PresentWaitProposalAsync` is the UI entry point for the orchestration layer to present an LLM-generated proposal. The current desktop application does not yet have a unified LLM chat/task surface that produces and forwards this structured proposal, so no existing chat output is parsed automatically.

The standard desktop composition also does not yet provide a concrete checkpoint task executor or dependency-probe worker. Therefore this PR implements user consent, durable scheduling, and queue management, but does not claim that a task is automatically re-executed in the default app. That final dispatch integration remains gated on a concrete executor that restores task context and re-enters the normal invocation pipeline.

No provider inference, paid API usage, credits, trials, or overages are enabled by this feature.
