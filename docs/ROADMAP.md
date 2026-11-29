# Roadmap

## Phase 0 — Architecture and security baseline
- Product scope and non-goals.
- Threat model and security defaults.
- Provider authentication matrix.
- Evaluate OmniRoute and LiteLLM; select neither until verified.

## Phase 1 — Windows desktop foundation
- [x] .NET 10 Core, Application and Infrastructure projects.
- [x] WinUI 3 shell and dark Fluent Design navigation.
- [x] Explicit application composition root.
- [ ] SQLite migrations.
- [x] Windows Credential Manager adapter.
- [x] Durable approval store and application approval inbox service.
- [x] Visual approval center for pending approve/reject decisions.
- [ ] Historical audit browser and filtering.
- [ ] Logging with secret redaction.

## Phase 2 — Provider connections
- [x] Provider registry and capability model.
- [x] Local Ollama adapter (loopback only; text streaming).
- [ ] First cloud API adapters: Gemini, OpenAI, Anthropic and DeepSeek.
- [ ] Provider connection screen.
- [ ] Unified chat and streaming UI.
- [ ] File attachment policy and context preview.

## Phase 3 — Free-first orchestration
- Cost classification and FreeOnly enforcement.
- Candidate selection and fallback.
- Rate-limit and transient error handling.
- Usage and quota confidence dashboard.
- Explicit paid-call approval.

## Phase 4 — GitHub integration
- GitHub App/OAuth connection.
- Selected private repository access.
- Read-only repository browser.
- Local clone and disposable worktrees.
- Diff preview and test runner.
- Approval-controlled push, PR and workflow dispatch.

## Phase 5 — Collaborative agents
- Planner, implementer, reviewer and tester roles.
- Bounded iterations and budgets.
- Shared project context.
- Agent trace and cancellation.

## Phase 6 — Release hardening
- Security and permission review.
- Automated tests.
- Installer and update strategy.
- Backup/export and recovery.
- Documentation.
