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
- Infrastructure: local Ollama adapter, SQLite persistence and audit history, secret-redacted local diagnostics, Windows Credential Manager, and future GitHub/Git adapters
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
- Agent edits happen in isolated Git worktrees.
- Secret files are excluded from project context by default.
- Model output is untrusted data and cannot grant permissions or approve actions.
- GitHub access uses least privilege and selected repositories.

## Current implementation

The desktop app now includes a local Chat & tasks page backed by installed Ollama text models. It uses strict JSON response envelopes for assistant messages and wait suggestions. A wait suggestion is only untrusted model data: the host supplies task identity, selected model dependency and protected checkpoint, and the user must explicitly approve scheduling. Accepted waits are rechecked and replayed through FreeOnly routing, the existing last-mile invocation gate, and an at-most-once resume ledger. Completed replay output is DPAPI CurrentUser-protected and can be inspected from the wait queue.

Chat currently supports only loopback Ollama text models classified as verified-free. It does not expose cloud inference, tools, attachments, images, GitHub actions, or multi-agent collaboration. Conversation history is session-only. See [docs/CHAT-TASK-INTEGRATION.md](docs/CHAT-TASK-INTEGRATION.md) for the protocol and data-handling details.

The Providers page also supports a read-only Google Gemini Developer API connection: the API key is stored in Windows Credential Manager and validated with a models-list request. An optional Google Cloud Desktop OAuth connection can inspect the billing-enabled flag for a user-entered project using the Cloud Billing read-only scope. The diagnostic does not verify that the project belongs to the Gemini API key and does not establish model pricing or remaining quota; Gemini model costs, entitlement and billing remain Unknown, so inference stays disabled. See [docs/GEMINI-DEVELOPER-API.md](docs/GEMINI-DEVELOPER-API.md) for the account and billing boundary.

The chat application now has a strict local text-attachment workflow: a Windows file picker, visible attachment list, text preview and removal, UTF-8 allowlist, five-file limit, per-file and aggregate size caps, and explicit untrusted-content framing. Attachment contents are included in an approved wait checkpoint only after a warning and user confirmation. See [docs/CHAT-ATTACHMENT-POLICY.md](docs/CHAT-ATTACHMENT-POLICY.md).

The Providers page can connect a GitHub App account through GitHub's official device flow. The rotating access/refresh token pair is stored in Windows Credential Manager. A user-triggered validation checks GET /user, refreshes near-expiry tokens, persists the replacement token pair in place, and marks rejected/expired authorization for reconnection. Transient failures are not mislabeled as revocation. No repository endpoint is called yet; every future repository request must pass this validation gate, and installation discovery plus explicit repository selection remain separate work. See [docs/GITHUB-APP-CONNECTION.md](docs/GITHUB-APP-CONNECTION.md).

The Usage & quotas page presents the official read-only Copilot quota snapshot when requested, keeps Gemini quota confidence Unknown until a reliable reader exists, and states explicitly that quota visibility never authorizes inference. See [docs/USAGE-AND-QUOTA-DASHBOARD.md](docs/USAGE-AND-QUOTA-DASHBOARD.md).

Other implemented foundations include .NET 10 Core/Application/Infrastructure layers, WinUI 3 approval center, provider-account metadata, versioned SQLite persistence and audit history, Windows Credential Manager, DPAPI-protected task checkpoints, and secret-redacted local operational logging. GitHub Copilot CLI authentication delegates sign-in to the official CLI but does not enable Copilot inference or quota consumption.

See docs/ for the detailed design decisions and security requirements.

## Disclaimer

**Development status and validation.** AI Orchestrator is a work in progress. Provider integrations, authentication boundaries, routing, cost and quota reporting, persistence, approval enforcement, GitHub operations, and local-machine actions have not been comprehensively validated across providers, accounts, Windows configurations, or failure conditions. Passing automated tests does not establish security, correctness, or production readiness.

**Operational risk.** Use only after reviewing the source and testing in an isolated, disposable environment. Inspect every proposed command, code change, permission, provider request, and GitHub action before approving it. Do not give unattended agents access to production systems, valuable repositories, sensitive files, or credentials. Back up important data first. Model output, repository content, and external responses are untrusted and may be incorrect or malicious; they must never be treated as permission to act.

**No warranty or liability.** This software is provided “AS IS”, without warranties or guarantees of any kind. To the fullest extent permitted by applicable law, the author and contributors disclaim responsibility and liability for loss or damage arising from its installation, use, misuse, failure, or inability to operate, including damage to computers, software, accounts, repositories, data, or other products. Nothing in this notice excludes liability that cannot lawfully be excluded.

**Reuse and licensing.** Reuse, modification, and redistribution must comply with the repository's `LICENSE` and all applicable third-party licenses and notices. A public repository is not permission to disregard copyright, attribution, or license conditions.

## License

Original project-authored source code and materials are licensed under **GNU GPL-2.0-or-later**; see `LICENSE`. Third-party dependencies and files carrying their own license or attribution notices remain under their respective terms.
