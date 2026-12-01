# Architecture

## Design
Use a modular monolith. The desktop application owns policy and orchestration; provider gateways are optional transport/routing components.

## Layers
- Presentation: WinUI 3 views and view models.
- Application: task orchestration, conversations, project context and approval workflows.
- Core: provider contracts, routing models, cost policy, task state and approval domain.
- Infrastructure: provider adapters, optional OmniRoute/LiteLLM adapter, GitHub API, SQLite, Windows secret store, Git worktrees and command execution.

## Routing sequence
1. Classify the request and required capabilities.
2. Identify allowed data handling and attachment constraints.
3. Discover eligible provider/model candidates.
4. Filter by authentication, capabilities, health, user preferences and cost policy.
5. In FreeOnly mode, reject Paid and Unknown cost classes.
6. Rank remaining candidates by capability fit, verified quota, reliability, latency and user preference.
7. Execute with bounded retries and cancellation.
8. On rate limit or transient failure, try another eligible candidate.
9. Preserve task context and show provider transitions.
10. Record provenance, usage confidence and errors.

## Optional gateway evaluation
Evaluate OmniRoute and LiteLLM as replaceable adapters. Before adopting either, verify current license and dependencies, Windows deployment, provider-specific authentication compliance, quota-data accuracy, secret handling, local network exposure, paid-fallback defaults and central policy enforcement.

The gateway must not bypass the application's cost policy. All requests pass through the application's policy enforcement point.

## Data storage
SQLite stores provider metadata and secret references, model capability snapshots, projects and exclusions, conversations, messages, tasks, task attempts, agent runs, approval requests, usage records and GitHub metadata.

Credentials remain in Windows Credential Manager or DPAPI-protected storage.

## Local Git workspace boundary
The Application layer validates the explicitly selected repository and manages a local bare clone plus detached Git worktrees. Infrastructure runs the Git CLI without a shell, with a bounded timeout and output limits. For HTTPS clone, the validated GitHub App user token is supplied only as a transient HTTP Authorization header in the Git child-process environment; it is not part of arguments, the remote URL, or persisted Git configuration. The runner disables ambient credential helpers, system/global Git configuration, prompts, hooks, and trace output. The only remote write in the current GitHub milestone is pull-request creation through the GitHub REST API after a 15-minute exact-action approval is atomically consumed. Push and Actions workflow dispatch remain disabled.

Local repository data lives below the user's AI Orchestrator workspace directory. SQLite stores only repository selection metadata and approval metadata/fingerprints; source files and Git objects stay in the local filesystem. Pull-request approval records never contain provider credentials or GitHub request authorization headers.

Local review is read-only and bounded: Git diff output is capped, and untracked previews include only small UTF-8 text files contained within a managed detached worktree. The local .NET test runner starts a fixed `dotnet test AIOrchestrator.sln --configuration Release` command without a shell, restores packages only from the public NuGet.org feed, applies a fifteen-minute timeout, and caps output. The UI requires explicit per-run confirmation. This is not a security sandbox: MSBuild targets and tests execute locally and may access the network, so users should run tests only for repositories they trust. The package restore is constrained to NuGet.org and does not use AI providers or consume AI-provider credits.

## Initial domain contracts
IAiProvider, IProviderRegistry, IProviderRouter, ICostPolicy, ICredentialStore, IApprovalService, ITaskOrchestrator, IGitHubService and IWorkspaceExecutor.

Keep provider-specific request/response types inside adapters; normalize them at the boundary.


## GitHub local push boundary

Local commit push is an explicit, one-ref remote write. It requires a clean application-managed detached worktree and a selected repository whose canonical HTTPS origin fetch and push URLs match. A 15-minute approval binds the worktree, commit SHA/subject, destination branch, repository, remote URL, and observed remote branch tip. The approval is durably consumed before fresh identity validation and a fixed non-force git push invocation. Normal Git fast-forward rules and GitHub branch protection remain in force. Ambiguous outcomes are not retried automatically; a follow-up read verifies the remote tip when possible. This operation requires GitHub App **Contents: write** and does not stage, commit, force-push, push tags, dispatch workflows, or invoke AI providers.
