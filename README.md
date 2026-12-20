# AI Orchestrator

A personal, local-first Windows 11 application for multi-provider AI orchestration, account management, collaborative agents, and approval-controlled GitHub development.

## Product principles
- One unified workspace for supported AI providers.
- Use provider-approved authentication: OAuth/device authorization where officially supported, otherwise API keys.
- Never collect provider passwords or copy browser session cookies.
- Prioritize legitimate free-tier usage.
- No paid AI request without explicit user approval. Unknown pricing is blocked by default.
- Report quotas as known only when providers expose reliable quota information.
- Keep GitHub and local-machine actions behind application-enforced approvals.
- Store secrets in OS-protected credential storage.

## Architecture
A modular monolith with a native WinUI 3 desktop client and replaceable integrations.

- Desktop: C# / .NET 10 / WinUI 3
- Core: provider-neutral contracts, routing policy, task state and approvals
- Application: runtime composition, local chat/task orchestration, approval inbox and future project/GitHub use cases
- Infrastructure: local Ollama adapter, GitHub App/API and Git CLI integrations, SQLite persistence and audit history, secret-redacted local diagnostics, Windows Credential Manager, and DPAPI-protected checkpoints
- Storage: versioned SQLite database for metadata/history; Windows Credential Manager for secrets; Windows DPAPI CurrentUser-protected checkpoint and task-result files

OmniRoute and LiteLLM are optional routing backends, not trusted security authorities. The application remains responsible for authentication boundaries, cost policy, approvals and GitHub permissions.

## Planned capabilities
1. Unified AI chat, attachments and project context.
2. Provider connections and capability discovery.
3. Free-first routing, retry and provider failover.
4. Single, parallel and staged multi-agent execution.
5. Private GitHub repository browsing and code analysis.
6. Isolated local code changes, tests and diffs.
7. Branches, commits, pull requests and GitHub Actions.
8. Approval center, audit history, usage and cost dashboard.

## Security defaults
- Paid and unknown-cost models are blocked until approved.
- No silent paid fallback.
- Exact-action approval for pushes, PR creation, workflow dispatch, merges, deployment and sensitive local commands.
- Collaborative Implementer output is a strict, bounded JSON file-edit proposal with relative paths and expected hashes. The host can stage it in a DPAPI-protected checkpoint containing the exact proposed text and bounded original-file snapshots; a one-use approval is required, followed by a separate Apply confirmation. Both confirmations show the protected before/after contents, and the apply path repeats worktree and file-hash validation. Agent roles still cannot write files or execute commands. Applying edits does not stage, commit, push, create pull requests, dispatch workflows, or run tests. See [docs/IMPLEMENTATION-PROPOSALS.md](docs/IMPLEMENTATION-PROPOSALS.md).
- Secret files are excluded from project context by default.
- Model output is untrusted data and cannot grant permissions or approve actions.
- GitHub access uses least privilege and selected repositories.

## First-run setup

The desktop app opens a guided setup page on first launch. It checks Git for Windows by running only `git --version`, checks for the Ollama executable and separately checks the loopback service and installed model list, and reports whether a GitHub App account is saved. It does not install Git or Ollama, start services, or connect to GitHub automatically. Official download pages open in the user's browser. A model pull is sent to the configured local Ollama endpoint only after a model-specific confirmation, and can be cancelled. GitHub device authorization, installation discovery, and repository selection continue through the existing explicit Providers workflow. The setup page remains available in navigation after it is dismissed.

For the complete Windows installation and first-use walkthrough—including Git for Windows, Ollama, GitHub App creation and installation, repository discovery, local cloning, detached worktrees, Project work, and the approval/apply sequence—see the [step-by-step setup guide](docs/SETUP-GUIDE.md).

## Current implementation

The desktop app now includes a local Chat & tasks page backed by installed Ollama text models. It uses strict JSON response envelopes for assistant messages and wait suggestions. A wait suggestion is only untrusted model data: the host supplies task identity, selected model dependency and protected checkpoint, and the user must explicitly approve scheduling. Accepted waits are rechecked and replayed through FreeOnly routing, the existing last-mile invocation gate, and an at-most-once resume ledger. Completed replay output is DPAPI CurrentUser-protected and can be inspected from the wait queue.

The Providers page also offers separate one-use approved text generation for Gemini Developer API and OpenAI Responses API. Each request is bound to an exact SHA-256 fingerprint, stays in session memory until approval, revalidates its connected account/model, and is dispatched once with no automatic retry or failover. OpenAI requests set store:false. Both cloud API routes remain Unknown cost and require AskBeforePaid; neither participates in FreeOnly or automatic chat routing. The Approval Center also provides a generic paid-call request form for operations that may be billable: it records a short-lived exact-action approval request and labels missing estimates Unknown, but neither creating nor approving the record invokes a provider or enables billing. See [docs/PAID-CALL-APPROVALS.md](docs/PAID-CALL-APPROVALS.md). OpenAI model-list metadata does not prove text capability or price. See the provider-specific API documents.

Automatic chat/task routing remains local-first through loopback Ollama text models classified as verified-free. An optional OpenRouter Free-tier route is available only after the user connects a key whose official key metadata reports `is_free_tier=true`, the shared free-model daily allowance is positive, and the exact selected `:free` model has a complete zero-priced model catalogue entry. The dynamic `openrouter/free` alias and paid/unknown-price models are excluded. Cloud use is disabled by default and requires explicit session-only consent. The user can deliberately select OpenRouter as primary or separately enable a default-off fallback option and select one exact OpenRouter `:free` model for a local Ollama primary. The fallback is attempted only when the local primary is positively eligible at planning time and a last-mile check proves it unavailable before inference dispatch (or the adapter reports an equivalent safe pre-dispatch transient failure) before any output is emitted. Missing/ineligible primary models, ambiguous outcomes, partial output and HTTP 429 do not trigger provider switching. An OpenRouter HTTP 429 can instead produce one separately user-confirmed, account-bound delayed retry: a DPAPI-protected checkpoint binds the exact account, credential reference and model, while session consent, Free-tier status, model price/capabilities and positive quota are freshly rechecked before a single FreeOnly replay. After restart the user must re-enable cloud consent and explicitly requeue a consent-blocked wait. A second 429 or indeterminate dispatch is never retried automatically. Account, credential, model price and daily allowance are also rechecked immediately before ordinary cloud dispatch. OpenRouter chooses the upstream host for that exact free model; the app does not use a management key to inspect endpoint listings or claim a provider-specific privacy guarantee. Review [docs/OPENROUTER-FREE-TIER.md](docs/OPENROUTER-FREE-TIER.md) before sending any cloud prompt. Gemini and OpenAI inference remain separate one-use approval operations with Unknown cost. See [docs/CHAT-TASK-INTEGRATION.md](docs/CHAT-TASK-INTEGRATION.md) for the chat protocol and data-handling details.

The Project work page accepts one complete software request. A planner (an eligible FreeOnly model or one optional, quota-checked Copilot request) returns a strict task plan with dependencies and disjoint file ownership. AI Orchestrator validates the plan, schedules ready packages in waves of up to three workers, balances assignments across available providers, validates every worker proposal against its assigned paths, and combines the results. Workers are pinned to exact provider/model IDs from the verified-free candidate catalog; there is no paid or unknown-cost fallback. Copilot is never assigned worker, review, test, tool or subagent duties. The combined proposal is only staged through the existing approval workflow; the application does not silently write files. See [docs/PROJECT-TASK-ORCHESTRATION.md](docs/PROJECT-TASK-ORCHESTRATION.md).

The Providers page also supports a read-only Google Gemini Developer API connection: the API key is stored in Windows Credential Manager and validated with a models-list request. An optional Google Cloud Desktop OAuth connection can inspect the billing-enabled flag for a user-entered project using the Cloud Billing read-only, Cloud Platform read-only, and Cloud Monitoring read-only OAuth scopes. A separate read-only diagnostic resolves the connected Gemini API key to its actual Google Cloud owner project, checks Cloud Billing for that same project, reads configured Gemini quota buckets through Service Usage, and reads the dedicated, model-dimensioned Gemini Free-tier request-usage metric through Cloud Monitoring from midnight Pacific. It preserves raw DELTA samples and does not infer a complete daily total or remaining requests from potentially delayed/incomplete telemetry. Some billing-disabled projects may receive 403, which is treated as unavailable evidence rather than zero usage. Gemini entitlement, exact model pricing, cost classification and quota confidence remain Unknown, so inference stays excluded from FreeOnly and automatic routing. See [docs/GEMINI-DEVELOPER-API.md](docs/GEMINI-DEVELOPER-API.md) for the evidence and permission boundaries.

The chat application now has a strict local text-attachment workflow: a Windows file picker, visible attachment list, text preview and removal, UTF-8 allowlist, five-file limit, per-file and aggregate size caps, and explicit untrusted-content framing. Attachment contents are included in an approved wait checkpoint only after a warning and user confirmation. See [docs/CHAT-ATTACHMENT-POLICY.md](docs/CHAT-ATTACHMENT-POLICY.md).

The Providers page connects a GitHub App account through GitHub's official device flow and stores the rotating token pair in Windows Credential Manager. It supports installation/repository discovery, explicit repository selection, a bounded read-only browser, local bare clones and detached worktrees, local diff preview, and a user-confirmed fixed .NET test runner. Remote writes are limited to exact one-use approval flows for pull-request creation, one-branch non-force commit push, and one workflow dispatch. Each repository API request or write obtains a fresh token-lifecycle/identity validation. GitHub App permissions remain user-configured: Metadata: read and Contents: read for discovery/clone, Pull requests: write for PR creation, Contents: write for commit push, and Actions: write for workflow dispatch. Workflow dispatch may incur GitHub Actions or downstream service charges; the app cannot verify quotas or spending limits and warns before explicit approval. See [docs/GITHUB-APP-CONNECTION.md](docs/GITHUB-APP-CONNECTION.md). The local collaboration workflow can also load up to eight explicitly named relative paths from a selected detached worktree as read-only, bounded UTF-8 context. It does not scan the repository, persist file contents, or let agents edit files; sensitive-path filtering and byte/character limits apply. See [docs/GITHUB-WORKTREE-CONTEXT.md](docs/GITHUB-WORKTREE-CONTEXT.md).

The Usage & quotas page presents the official read-only Copilot quota snapshot when requested and keeps Gemini quota confidence Unknown despite the new read-only Service Usage/Cloud Monitoring diagnostics; quota visibility never authorizes inference. See [docs/USAGE-AND-QUOTA-DASHBOARD.md](docs/USAGE-AND-QUOTA-DASHBOARD.md).

The Backup & restore page exports a consistent SQLite snapshot plus DPAPI-protected task checkpoints to a bounded, checksum-verified archive. Restore validates and stages the archive, then applies it on next startup with a rollback snapshot. Credential Manager secrets, logs, local Git clones/worktrees, Ollama model files, and session-only chat history are not included. The archive is not encrypted and is intended for the same Windows user profile because checkpoints use DPAPI CurrentUser. See [docs/BACKUP-AND-RESTORE.md](docs/BACKUP-AND-RESTORE.md).

Other implemented foundations include .NET 10 Core/Application/Infrastructure layers, WinUI 3 approval center, provider-account metadata, versioned SQLite persistence and audit history, Windows Credential Manager, DPAPI-protected task checkpoints, and secret-redacted local operational logging. The Project work page provides planner-driven multi-provider task orchestration: one planner produces a bounded dependency graph, then the Orchestrator assigns independent work packages to exact verified-free Ollama/OpenRouter models and combines strict file-edit proposals. GitHub Copilot is optional and is called once for planning only; it is never a worker and cannot launch subagents. All provider prompts pass through the existing FreeOnly path and last-mile invocation checks. Proposals remain in memory and are not written until the existing clean-worktree, one-use approval and separate Apply workflow is used. See [docs/PROJECT-TASK-ORCHESTRATION.md](docs/PROJECT-TASK-ORCHESTRATION.md). The first UI milestone does not yet persist orchestration runs across restarts, create a new local project root, or build/test Android Gradle projects; those remain follow-up work. Per-task/monthly spending budgets, broad cloud provider failover beyond the explicitly selected OpenRouter fallback and one-time account-bound OpenRouter 429 retry, and a sandbox for repository build/test code are also not implemented.

See docs/ for the detailed design decisions and security requirements. For the per-user Windows installer build and manual update policy, see [docs/INSTALLER-AND-UPDATES.md](docs/INSTALLER-AND-UPDATES.md). For local SQLite/checkpoint backup and staged restore, see [docs/BACKUP-AND-RESTORE.md](docs/BACKUP-AND-RESTORE.md).

## Disclaimer

**Development status and validation.** AI Orchestrator is a work in progress. Provider integrations, authentication boundaries, routing, cost and quota reporting, persistence, approval enforcement, GitHub operations, and local-machine actions have not been comprehensively validated across providers, accounts, Windows configurations, or failure conditions. Passing automated tests does not establish security, correctness, or production readiness.

**Operational risk.** Use only after reviewing the source and testing in an isolated, disposable environment. Inspect every proposed command, code change, permission, provider request, and GitHub action before approving it. Do not give unattended agents access to production systems, valuable repositories, sensitive files, or credentials. Back up important data first. Model output, repository content, and external responses are untrusted and may be incorrect or malicious; they must never be treated as permission to act.

**No warranty or liability.** This software is provided “AS IS”, without warranties or guarantees of any kind. To the fullest extent permitted by applicable law, the author and contributors disclaim responsibility and liability for loss or damage arising from its installation, use, misuse, failure, or inability to operate, including damage to computers, software, accounts, repositories, data, or other products. Nothing in this notice excludes liability that cannot lawfully be excluded.

**Reuse and licensing.** Reuse, modification, and redistribution must comply with the repository's `LICENSE` and all applicable third-party licenses and notices. A public repository is not permission to disregard copyright, attribution, or license conditions.

## License

Original project-authored source code and materials are licensed under **GNU GPL-2.0-or-later**; see `LICENSE`. Third-party dependencies and files carrying their own license or attribution notices remain under their respective terms.
