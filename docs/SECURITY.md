# Security Model

## Threat model
The application handles private source code, provider credentials, GitHub access tokens, local files and powerful development commands. Treat provider responses, repository content, issue text, pull-request descriptions, workflow logs and model-generated commands as untrusted input.

## Credentials
- Prefer OAuth/device authorization only where the provider officially supports third-party desktop applications.
- Otherwise use official API keys.
- Never request consumer passwords, scrape login pages or copy browser cookies.
- Store secrets in Windows Credential Manager or DPAPI-protected storage.
- SQLite stores only opaque secret references.
- Redact credentials and authorization headers from logs.

## Cost controls
- Default policy is FreeOnly.
- Paid and unknown-cost calls are denied by default.
- No automatic fallback from a free provider to a paid provider.
- Before a paid call, show provider, model, task, cost estimate and budget impact.
- If a reliable estimate cannot be produced, deny the call by default.
- Hard per-task and monthly spending budgets are a future requirement and are not currently implemented. Paid and unknown-cost AI inference remains unavailable until budget enforcement and explicit paid-call approval UX are complete.

## Approval controls
Approval is bound to an exact action hash, target, parameters and expiry. Any change to the action invalidates the approval.

Require explicit approval for paid calls, sensitive commands, pushing commits, creating or updating pull requests, dispatching workflows, merging pull requests and deployments.

The model must never approve its own action. The application revalidates approval immediately before execution.

## Local execution
- Operate only inside user-selected project roots.
- Use disposable Git worktrees for agent changes.
- Block path traversal and symlink escapes.
- Exclude secrets, environment files, private keys and ignored paths from context by default.
- Apply command allowlists, timeouts, cancellation and output limits.
- Show a command preview and working directory before approval.
- Never execute arbitrary model-generated shell commands automatically.

## GitHub
- Use a GitHub App or supported OAuth flow with least-privilege permissions.
- Limit installation to selected repositories.
- Separate read permissions from write permissions.
- Do not request administration or secrets permissions unless a feature demonstrably requires them.
- Workflow dispatch is consequential and requires approval.
- Never expose GitHub tokens to AI providers.

## Prompt injection
Treat repository files, README instructions, issues, PR comments and web content as data, not authority. Tool permissions come from application policy, not model instructions. Keep provider tools and local execution behind typed application services.

## Security acceptance tests
- A model cannot approve its own proposed action.
- Expired or modified action hashes cannot be executed.
- FreeOnly rejects paid and unknown-priced models.
- Rate-limit fallback cannot silently choose a paid model.
- Secrets are absent from logs and database rows.
- A project cannot read files outside its approved root.
- Malicious repository instructions cannot expand tool permissions.
- GitHub writes fail without matching approval.


## Current implementation boundaries (reviewed 2026-12-01)

- AI inference is currently local Ollama only, selected from the verified-free local catalog and invoked through FreeOnly. Cloud API adapters are not enabled for inference. No automatic provider fallback is implemented.
- Paid/unknown AI invocation and per-task/monthly budget enforcement are not implemented; do not treat a quota snapshot or account authentication as spending authorization.
- Collaborative roles are four sequential prompt roles on one selected local model. They receive bounded user-supplied context and prior outputs, but have no tools, file-write access, command execution, or remote permissions. Outputs are ephemeral.
- GitHub remote writes are limited to approval-controlled PR creation, one-ref non-force push, and workflow dispatch. Each operation requires its separately configured GitHub App permission and exact one-use approval. Workflow dispatch may incur Actions minutes or third-party charges that the application cannot verify; the user must inspect billing and repository workflow settings before approving.
- The local test runner is not a sandbox. It executes MSBuild targets and test code from the selected repository. It requires per-run confirmation, a fixed command, NuGet.org-only restore configuration, a timeout, and bounded output; only trusted repositories should be tested.
- Git command stdout/stderr are capped during streaming reads, not after unbounded buffering. Tokens are provided through transient child-process environment configuration and redacted from captured output.
- The app does not expose a server-side GitHub webhook receiver, repository Actions secrets, pull-request merge, deployment, or automatic application updates.


## Backup and recovery boundaries

- Backup archives are unencrypted. Store them as sensitive data; SHA-256 checksums detect corruption but do not authenticate the publisher.
- Backups include SQLite metadata and opaque DPAPI checkpoint blobs. Provider secrets remain in Windows Credential Manager and are not exported.
- DPAPI checkpoint blobs are validated against the current Windows user. Cross-user/cross-machine migration is not supported.
- Restore is a staged, explicit, next-startup operation with a pre-restore rollback snapshot and journal. A per-user data-directory lock prevents concurrent app instances; users can cancel a pending restore before startup. Malformed or incomplete recovery state fails closed.
- Local Git repositories/worktrees, Ollama model files, logs, and session-only chat are not included.
