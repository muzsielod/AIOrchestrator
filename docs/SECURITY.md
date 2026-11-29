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
- Enforce per-task and monthly hard limits in application code.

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
