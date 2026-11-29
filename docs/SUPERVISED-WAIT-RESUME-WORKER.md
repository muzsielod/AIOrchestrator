# Supervised wait-resume worker

The application layer now includes a supervised periodic worker for the durable wait queue.

## Worker lifecycle

- Starts with one immediate bounded processing tick.
- Uses `PeriodicTimer` for subsequent ticks (30 seconds by default).
- Limits each tick to 1–100 tasks (20 by default).
- Supports cancellation and awaits the in-flight tick during shutdown.
- Is idempotent on repeated Start calls and can be restarted after Stop.
- A failed tick does not terminate the worker. It writes only a closed-schema operational event; exception messages and task data are never logged.
- The worker must be stopped before disposing the runtime and its logger.

## Host integration contract

The runtime can create a worker only when both a concrete dependency probe and an idempotent checkpoint resumer are supplied to its composition root. The current default WinUI composition deliberately supplies neither, so the worker is not started in the normal desktop configuration yet. This avoids marking tasks failed or invoking incomplete resume behavior. Once those adapters are implemented and registered, the window starts the worker during runtime initialization and awaits its shutdown before disposing the runtime.

The host must stop and await the worker before disposing provider clients and logging infrastructure. The worker runs only while the desktop process is alive; it does not run after the app exits or Windows signs out/reboots.

## Safety boundary

The worker only calls `WaitResumeCoordinator.ProcessDueAsync`. It does not invoke providers itself, grant billing permission, change entitlement, or bypass the last-mile invocation gate. A concrete resumer must be idempotent by TaskId and must re-enter the normal task execution and billing/approval pipeline.

## Remaining integration

- Implement and register protected checkpoint storage.
- Implement provider/model/tool dependency probes that fail closed on unknown entitlement or billing.
- Implement an idempotent resumer that re-enters normal execution policy.
- Add a user-facing wait-queue view and pause/resume/cancel controls.
- Add an optional Windows background host if work must continue while the desktop UI is closed.
