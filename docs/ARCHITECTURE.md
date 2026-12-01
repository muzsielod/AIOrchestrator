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
SQLite stores provider-account metadata and opaque secret references, selected GitHub repository metadata, approval records/fingerprints, audit history, wait-queue metadata, and resume claims/results metadata. Chat transcripts and collaborative role outputs remain in memory for the app session; protected task checkpoint/result payloads use DPAPI CurrentUser files.

Credentials remain in Windows Credential Manager; task checkpoint/result payloads use DPAPI CurrentUser.

## Local Git workspace boundary
The Application layer validates the explicitly selected repository and manages a local bare clone plus detached Git worktrees. Infrastructure runs Git without a shell, with a bounded timeout and output capped while stdout/stderr are drained. For HTTPS clone and push, the validated GitHub App user token is supplied only as a transient HTTP Authorization header in the Git child-process environment; it is not part of arguments, the remote URL, persisted Git configuration, SQLite, or logs. The runner disables ambient credential helpers, system/global Git configuration, prompts, hooks, and trace output. Remote GitHub writes are limited to three separate, exact one-use approval flows: pull-request creation (Pull requests: write), one-branch non-force commit push (Contents: write), and one workflow dispatch (Actions: write). Each approval expires after 15 minutes, is durably consumed before identity revalidation and the remote write, and is never automatically retried after an ambiguous result. The application never changes GitHub App permissions. Workflow dispatch can start billable GitHub-hosted jobs or downstream paid services; the app cannot inspect quotas or spending limits and requires a separate explicit confirmation acknowledging that risk. It sends only a workflow ref; workflow inputs and secrets are unsupported.

Local repository data lives below the user's AI Orchestrator workspace directory. SQLite stores only repository selection metadata and approval metadata/fingerprints; source files and Git objects stay in the local filesystem. GitHub approval records never contain provider credentials or GitHub request authorization headers.

Local review is read-only and bounded: Git diff output is capped, and untracked previews include only small UTF-8 text files contained within a managed detached worktree. The local .NET test runner starts a fixed dotnet test AIOrchestrator.sln --configuration Release command without a shell, restores packages only from the public NuGet.org feed, applies a fifteen-minute timeout, and caps output while draining both streams. The UI requires explicit per-run confirmation. This is not a security sandbox: MSBuild targets and tests execute locally and may access the network, so users should run tests only for repositories they trust. The package restore is constrained to NuGet.org and does not use AI providers or consume AI-provider credits.

## Initial domain contracts
IAiProvider, IProviderRegistry, IProviderRouter, ICostPolicy, ICredentialStore, IApprovalService, ITaskOrchestrator, IGitHubService and IWorkspaceExecutor.

Keep provider-specific request/response types inside adapters; normalize them at the boundary.


## GitHub local push boundary

Local commit push is an explicit, one-ref remote write. It requires a clean application-managed detached worktree and a selected repository whose canonical HTTPS origin fetch and push URLs match. A 15-minute approval binds the worktree, commit SHA/subject, destination branch, repository, remote URL, and observed remote branch tip. The approval is durably consumed before fresh identity validation and a fixed non-force git push invocation. Normal Git fast-forward rules and GitHub branch protection remain in force. Ambiguous outcomes are not retried automatically; a follow-up read verifies the remote tip when possible. This operation requires GitHub App **Contents: write** and does not stage, commit, force-push, push tags, dispatch workflows, or invoke AI providers.


## Local backup and restore

LocalDataBackupService snapshots SQLite using SQLite's online backup API and archives it with all supported DPAPI checkpoint/result files. A manifest records the format version, byte lengths, and per-file SHA-256 digests. Entry paths, counts, lengths, checksums, SQLite integrity/schema, database checkpoint references, and current-user DPAPI decryptability are validated before restore can be scheduled. Backup destinations are outside the live data directory. Restore extracts to a draft, requires explicit confirmation, moves to PendingRestore, and applies before database initialization on the next startup. A per-user data-directory process lock prevents concurrent app instances from racing restore. A rollback snapshot and durable restore journal, including an explicit RolledBack state before cleanup, allow recovery after interruption. A user can cancel a scheduled restore before startup applies it. Credentials in Windows Credential Manager, logs, Git workspaces, model files, and session-only chat remain outside this archive. The archive is not encrypted; hash validation detects corruption but not authenticity. See docs/BACKUP-AND-RESTORE.md.


## Gemini Developer API inference boundary

Gemini model discovery remains read-only and all discovered model costs, project entitlement, billing state, and free quota remain Unknown. Text generation is available only through the Application-layer GeminiApprovedInferenceService: the user prepares a request, the service hashes the exact model/system/user prompt/output limit/JSON-mode request, and the approval record stores only that digest and non-sensitive metadata. Prompt text is held in memory only and is not written to SQLite or audit logs. Approval is valid for ten minutes and can be consumed once. The service revalidates the connected account and model before consumption and again immediately before generation. The Gemini adapter sends one native `generateContent` HTTPS request using the API key header; it has no automatic retries, streaming, attachments, tool calling, or provider failover. A transport failure after sending is treated as ambiguous and is not retried. `FreeOnly` and `UserConfiguredBudget` reject Gemini while cost is Unknown; only `AskBeforePaid` permits creating an explicit per-request approval. Google AI Studio's applicable data-use terms still apply to prompts, so users must not submit private code or data unless those terms are acceptable.
