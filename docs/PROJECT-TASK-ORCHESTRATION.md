# Planner-driven multi-provider project orchestration

## User experience

The user submits one high-level project request, for example:

> Create an Android game inspired by the classic Nokia Snake. Include gameplay, touch controls, scoring, menus, persistence and tests.

The Project work page sends that request to one planner. The planner's only responsibility is to return a structured plan: small work packages, dependencies, acceptance criteria and disjoint file ownership. AI Orchestrator—not the planner—validates and schedules the work.

The Orchestrator sends each ready work package to an independent eligible LLM worker. Workers may be different models and providers. The app combines the results and presents a single project proposal.

## Planner choices

- **Verified-free model planner:** choose one exact eligible model from the current ChatTaskService catalogue.
- **Optional GitHub Copilot planner:** one request through the official Copilot SDK with automatic model selection. Copilot is a planner only; it never implements work packages or launches its own agents. A positive official chat quota and explicit session-only Copilot Free/$0 additional-usage attestation are required.

The Copilot account's actual Free-plan SDK compatibility is not inferred from login or quota. If the official SDK rejects the account or quota is unknown, the planner call is blocked. No paid fallback or consumer-web automation is used.

## Worker pool and dispatch

Worker candidates are obtained from the existing provider candidate catalogue and filtered to text-capable models classified FreeVerified or FreeTierWithLimits. This currently means local Ollama models and, only while the user has enabled session cloud consent and current account/model/quota checks pass, exact OpenRouter :free models. Gemini and OpenAI generation remain approval-only/unknown-cost and are not silently promoted into worker execution.

The service pins every worker call to its exact ProviderId and ModelId, then uses the existing ChatTaskService and FreeOnly last-mile invocation route. It balances the assignment sequence across provider groups and wraps when there are more tasks than eligible model entries. At most three independent packages execute concurrently. A dependent package does not start until all of its declared dependencies completed successfully.

## Untrusted plan and worker output

The planner cannot select providers, models, accounts, prices, quota policy, permissions or approvals. The host rejects plans that:
- contain unknown or duplicate properties;
- exceed the task, text, dependency or output limits;
- contain duplicate task IDs, missing dependencies or dependency cycles;
- assign duplicate, overlapping, absolute, traversal or sensitive file paths;
- request edits to credentials, secrets or protected configuration paths.

Each task owns one to three exact relative paths, and path ownership cannot overlap another task. A worker can propose one to three edits only within its assigned paths. Replacements require a real SHA-256 hash in the supplied context; new files use create semantics. All proposal paths and edit schemas are validated again by the host. Output from a worker is never treated as proof that a file changed, a build ran or a test passed.

Workers have no tools, shell, filesystem, network, Git, GitHub, build or test runner. There is no autonomous code execution.

## Review and application

The combined proposal is shown with its per-task worker/provider assignment and proposed file contents. No files are changed automatically.

For an existing GitHub repository, the user must select a clean application-managed detached worktree. The user can then request the existing one-use approval for the exact combined proposal. The existing approval and application pipeline rechecks the worktree, base commit and file hashes, stores the proposal in a DPAPI-protected checkpoint, obtains explicit approval, and still requires a separate Apply confirmation. A changed file hash, dirty worktree or invalid path blocks application.

## Current implementation boundaries

- Runs and results are held in memory for the active app session; durable orchestration history and individual task retry/resume are not implemented.
- The screen currently uses an existing selected GitHub worktree for application. Creating a new local project root or repository directly from the Project work screen is not implemented.
- The existing fixed local test runner is .NET-specific. Android Gradle/SDK setup, lint, unit tests, emulator tests and APK packaging are not included in this milestone.
- General sandboxed command execution is not implemented. GitHub writes and workspace changes remain behind their existing approval flows.
- Parallel workers increase provider prompt volume; only the planner's one planning request is saved by choosing Copilot. Worker cost is independently controlled by FreeOnly eligibility and exact provider/model checks.

## Validation

Automated tests cover plan parsing, dependency validation, safe/disjoint ownership, provider assignment and worker-pool wrap-around. GitHub Actions must build the Core/Application projects, run tests, compile the WinUI desktop app on Windows, and pass the installer upgrade lifecycle before the change is considered release-ready. A real Copilot Free account test is separate and must not be claimed unless performed.
