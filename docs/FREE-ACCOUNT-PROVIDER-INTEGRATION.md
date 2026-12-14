# Free account-based provider integration

**Status:** Optional GitHub Copilot planning-only integration.  
**Product boundary:** Copilot may plan a request once; AI Orchestrator and other verified-free providers execute the work packages.

## Product goal

Provide one project-work chat surface. The user submits the complete software request to AI Orchestrator. The application sends a single bounded planning request to the selected planner. When the planner is GitHub Copilot, it receives the user's request and bounded project context and returns only a strict task plan. AI Orchestrator validates that plan, schedules work packages, and assigns implementation to separate eligible workers through the existing FreeOnly routing and last-mile provider invocation boundary.

Copilot is not used as a coding agent, worker, subagent launcher, tool host, repository reader, or test runner. It does not receive worker prompts or implementation file contents. There is no separate Copilot Chat tab and no Copilot chat transcript.

## Copilot planner boundary

- Use the official GitHub Copilot CLI sign-in and Microsoft Copilot SDK only.
- Use automatic model selection (auto).
- Use a fresh SDK session for one planning call, then delete and dispose it.
- Disable config discovery, cross-session storage, memory, infinite sessions, MCP servers, plugins and all available tools.
- Do not provide a repository working directory containing source code. The planner receives only the explicitly supplied user request and bounded context.
- Read the official chat quota bucket immediately before each planning call. Missing, malformed, exhausted or unknown quota blocks the call.
- Require a session-only user attestation that the account is Copilot Free and the additional-usage budget is $0. The SDK does not independently verify either setting.
- Do not automatically retry a timeout or ambiguous dispatch. No paid API, paid model, overage, trial or hidden consumer-web automation is permitted.
- If the Copilot Free account is rejected by the official SDK, leave the Copilot planner unavailable; the user can choose another eligible planner model.

## Worker execution

The planner output is data, never authority. AI Orchestrator validates the schema, task count, dependency references, dependency acyclicity, task IDs, acceptance criteria, safe relative file paths, path ownership uniqueness, and bounded sizes. Provider/model identifiers, billing decisions, tool permissions and approval decisions are not part of the task-plan schema.

The Orchestrator:
1. Gets the current eligible text-model catalogue through ChatTaskService.
2. Uses only models already classified FreeVerified or FreeTierWithLimits by that catalogue and accepted by the existing account, credential, health, quota, pricing and session-consent checks.
3. Pins every worker request to the exact provider and model ID. Each request passes through ChatTaskService, LocalTaskExecutionService, the FreeOnly policy and the last-mile ProviderInvocationCoordinator.
4. Schedules tasks only after all dependencies have completed. Up to three independent packages run concurrently.
5. Assigns workers using a deterministic provider-balanced round-robin sequence. If fewer models are eligible than tasks, the sequence wraps; the Orchestrator never invents or substitutes a model.
6. Gives each worker only its task description, acceptance criteria, owned paths, bounded project context and outputs from its completed dependencies.
7. Parses strict file-edit proposals and rejects any edit outside the exact owned paths, duplicates, unsafe paths or malformed hashes.
8. Combines all worker proposals into one bounded result for user review.

Workers have no provider tools, filesystem, shell, Git, GitHub, network, build system or test-runner capability. They return proposed file contents only.

## Applying worker proposals

The Project work screen does not write files. A user may request approval for the combined proposal only after selecting a clean, application-managed detached GitHub worktree. The existing approval pipeline validates the worktree and file hashes, stores the exact proposal in a DPAPI-protected checkpoint, requires a one-use approval, and then requires a separate Apply confirmation with a fresh preflight. Applying does not stage, commit, push, create a pull request, dispatch Actions, run tests, or execute commands.

## Current limitations and next milestones

- Project run plans, progress and worker results are session-memory-only; they are not yet persisted or resumable after restart.
- The first milestone uses an existing selected GitHub worktree for applying edits. Creating a new local project root or a GitHub repository from the Project work screen is not implemented.
- The existing local test execution is a fixed .NET runner, not a general build sandbox. Android Gradle/SDK setup, lint, unit tests, emulator tests and APK packaging support are a follow-up milestone.
- Gemini, OpenAI and other connected API integrations remain excluded from automatic workers unless their exact free entitlement, pricing, quota and execution route are verified by the existing policy.
- Provider quotas and free-tier terms can change. Eligibility must be revalidated immediately before every worker request.

## Official references

- GitHub Copilot SDK authentication: https://docs.github.com/en/copilot/how-tos/copilot-sdk/auth/authenticate
- GitHub Copilot SDK usage and billing: https://docs.github.com/en/copilot/how-tos/copilot-sdk/features/usage-and-billing
- GitHub Copilot individual usage limits: https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/usage-limits
- GitHub Copilot billing and additional usage: https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/billing

Plans, entitlement, model access, terms and quotas can change. Recheck official documentation and verify the actual account before enabling the Copilot planner.
