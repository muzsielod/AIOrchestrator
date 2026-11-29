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
- Application: runtime composition, local task execution, approval inbox and future project/GitHub use cases
- Infrastructure: local Ollama adapter, Windows Credential Manager, durable approvals and future GitHub/SQLite/Git adapters
- Storage: SQLite for metadata; Windows Credential Manager or DPAPI for secrets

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

## Target repository layout
- src/AIOrchestrator.App — WinUI 3 desktop application
- src/AIOrchestrator.Core — domain contracts and policies
- src/AIOrchestrator.Application — use cases and orchestration
- src/AIOrchestrator.Infrastructure — provider, GitHub, storage and OS adapters
- tests — unit and integration tests
- docs — product, architecture, security and roadmap

Current implementation includes the Core, Application and Infrastructure projects, Windows Credential Manager storage, durable approval persistence, an approval-inbox application service, and a loopback-only Ollama adapter. The WinUI 3 shell and visual approval center are not yet implemented.

See docs/ for the detailed design decisions and security requirements.
