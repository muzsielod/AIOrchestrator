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
- [x] Versioned SQLite database and transactional schema migration baseline.
- [x] SQLite provider-account and approval stores.
- [x] One-time/idempotent import of existing JSON account and approval metadata (legacy files retained).
- [x] Windows Credential Manager adapter.
- [x] Append-only audit event ledger for approval and provider-account metadata events.
- [x] Historical audit browser with bounded search and event-type filtering.
- [x] Secret-redacted structured local operational logging.

## Phase 2 — Provider connections
- [x] Provider registry and capability model.
- [x] OpenRouter normal API-key connection, read-only `/key` and `/models` inspection, strict `:free` model pricing allowlist, and account-wide daily free quota evidence; no management key or dynamic free-model alias is used (PR #49).
- [x] Opt-in OpenRouter Free-tier chat streaming with session-only consent, explicit provider/model selection, current account/credential/quota/model revalidation, JSON-parameter filtering, and no paid-model substitution or retry (PR #49).
- [x] Local Ollama adapter (loopback only; text streaming and JSON response mode).
- [x] Google Gemini Developer API key connection and read-only model discovery; keys stored in Windows Credential Manager.
- [x] Optional Google Cloud Desktop OAuth PKCE connection and read-only project billing diagnostic; project/key binding and free quota remain unverified.
- [x] Read-only Gemini API-key-to-Google-Cloud-project binding through the official API Keys lookup API, project identity revalidation, and same-owner-project Cloud Billing inspection (PR #52); no eligibility fields are mutated.
- [x] Read-only Gemini quota evidence diagnostic: Service Usage effective quota buckets plus Cloud Monitoring project-level rate-usage samples, with separate evidence states, bounded pagination, and no remaining-quota math or routing authorization (PR #53).
- [ ] Gemini Free-tier inference only after project entitlement, exact-model price, and positive model-specific quota can be verified reliably.
- [x] OpenAI project API-key connection and read-only GET /v1/models discovery; no generation/routing, pricing, or free entitlement is inferred (PR #42).
- [x] OpenAI Responses API text generation behind a separate one-use AskBeforePaid approval, exact request SHA-256, account/model revalidation, store:false, and no retries; billing/entitlement remain Unknown and the route is excluded from automatic routing (PR #47).
- [x] Anthropic Developer API key connection and read-only, cursor-paginated GET /v1/models discovery; no generation/routing or billing entitlement is inferred (PR #43).
- [x] DeepSeek API-key connection, read-only model discovery and user-triggered read-only balance diagnostic; no inference, free entitlement, or billing authorization is inferred (PR #44).
- [x] Provider connection UI for read-only Gemini, OpenAI, Anthropic and DeepSeek API model-catalog/balance diagnostic flows.
- [x] Unified local chat/task UI with bounded in-memory transcript and strict structured response protocol.
- [x] Local text attachment ingestion policy and untrusted-content framing.
- [x] WinUI local file picker, attachment preview, removal, and protected-checkpoint disclosure.

- [x] Optional one-shot GitHub Copilot planner using the official CLI/SDK, automatic model selection, explicit empty tool allowlist, fresh chat-quota check, and session-only Free/$0 user attestation. Copilot is not a chat worker, implementation worker, subagent launcher, or code executor; actual project work is delegated by the Orchestrator to separate FreeOnly providers. Actual Copilot Free SDK entitlement still requires account-level validation. See [docs/FREE-ACCOUNT-PROVIDER-INTEGRATION.md](FREE-ACCOUNT-PROVIDER-INTEGRATION.md).

## Phase 3 — Free-first orchestration
- [x] Cost classification and FreeOnly enforcement.
- [x] Durable wait queue and supervised periodic worker foundation.
- [x] Protected task checkpoint storage using Windows DPAPI CurrentUser.
- [x] Read-only Ollama daemon/model dependency probes.
- [x] At-most-once protected checkpoint resumer and durable resume execution claims.
- [x] User-confirmed LLM wait proposals and durable wait queue controls.
- [x] Concrete FreeOnly local Ollama checkpoint executor, DPAPI-protected result persistence, and structured LLM wait-suggestion integration.
- [x] Chat-originated wait proposals are host-bound, explicitly confirmed, and replay the selected local model through the normal invocation gate.
- [x] Deterministic FreeOnly routing plan with ranked verified-free fallback candidates; paid/unknown-cost candidates remain separate approval-only proposals (PR #45).
- [x] Dispatch-safe provider fallback and rate-limit handling: advance only after proven pre-dispatch transient failures, stop on ambiguous outcomes/partial output, and keep local HTTP 429 waits user-confirmed (PR #46); OpenRouter HTTP 429 is manual-retry guidance because cloud wait/resume is not yet supported.
- [x] Account-bound cloud free-route eligibility enforced by routing and the last-mile invocation gate; quota evidence includes a provider-documented-source assertion, is bound to the exact account/provider/model and expires after five minutes, account validation expires after 24 hours, and connected accounts/credentials/provider health/model cost/capabilities are rechecked immediately before dispatch, and candidate origin and officially documented authentication method are matched against the registered provider adapter.
- [x] Scoped runtime cross-provider fallback for Chat & tasks: the explicitly selected local Ollama primary may fall back to one separately selected OpenRouter `:free` model only after a proven last-mile `NotDispatched + Transient` failure and before any output; session consent and account/model/quota/FreeOnly gates are rechecked, and ambiguous outcomes or HTTP 429 never trigger provider switching (PR #50).
- [x] One user-confirmed OpenRouter HTTP 429 deferral with a DPAPI-protected, exact-account/credential-reference/`:free`-model checkpoint; fresh session consent, Free-tier metadata, model price/capability and positive quota are rechecked before a single FreeOnly replay. Consent loss requires explicit user requeue; a second 429 or indeterminate dispatch is terminal for automatic retry (PR #51).
- [ ] Broader cloud failover beyond the scoped Ollama-to-OpenRouter chat fallback and one-time OpenRouter 429 retry; additional cloud providers, generic cross-provider plans and their provider-specific billing/quota/deferral controls remain disabled.
- [x] Read-only usage and quota confidence dashboard with Copilot quota snapshot, explicit Gemini Unknown state, and no inference authorization.
- [x] One-use explicit Gemini text-generation approval UI; request SHA-256 binds exact prompt/model/configuration, prompt remains session-memory-only, account/model are revalidated before one non-retried request; Gemini remains Unknown cost and requires AskBeforePaid (PR #40).
- [x] Generic paid/uncertain-cost call approval request UI with an exact-action fingerprint, optional estimate/explicit Unknown cost, five-minute expiry, and no provider execution path; approval records consent only (PR #54).

## Phase 4 — GitHub integration
- [x] GitHub App device-flow user authorization and identity validation; token bundle stored in Windows Credential Manager.
- [x] Refresh rotating GitHub user-token pairs and explicitly validate identity; classify invalid authorization separately from transient/access-restriction failures.
- [x] Require a successful token-lifecycle preflight immediately before every repository API request; each discovery page, browser read, clone token acquisition, PR write, commit push, and workflow dispatch validates identity immediately before use. No webhook receiver is introduced.
- [x] Discover GitHub App installations and let the user explicitly select a repository (read-only metadata; session-scoped selection).
- [x] Persist one explicitly selected GitHub repository (metadata only; no credentials in SQLite).
- [x] Read-only repository browser for directories and bounded UTF-8 text previews (Contents: read only).
- [x] Local HTTPS read-only bare clone with transient GitHub App token handling and application-managed detached disposable worktrees; dirty/ignored worktrees cannot be removed.
- [x] Bounded local diff preview including safe UTF-8 untracked-file previews, plus explicit-confirmation fixed .NET test runner with NuGet.org-only restore, sanitized credential environment, time/output limits.
- [x] Approval-controlled GitHub pull-request creation from a previously pushed branch; exact 15-minute approval is consumed durably before one POST, identity is revalidated immediately before the write (PR #31).
- [x] Approval-controlled local commit push from a clean managed detached worktree to one explicit branch (Contents: write; one-use approval, no force push).
- [x] Approval-controlled Actions workflow dispatch (Actions: write; one-use approval, one workflow/ref, no inputs, explicit billing warning; PR #33).

## Phase 5 — Collaborative agents
- [x] Planner, implementer, reviewer and tester roles with explicit non-executing responsibilities.
- [x] Planner-driven Project work MVP: strict bounded plan schema, dependency validation, disjoint owned paths, up to three parallel workers, provider-balanced assignment across verified-free models, exact provider pinning through FreeOnly routing, combined file-edit proposals, and one-shot Copilot planning only. See [docs/PROJECT-TASK-ORCHESTRATION.md](PROJECT-TASK-ORCHESTRATION.md).
- [ ] Durable project-run/task history, retry/resume of individual worker packages, user-selectable worker pools, local project-root creation, and non-.NET build/test runners (including Android Gradle/SDK support).
- [x] Bounded four-role sequence and per-role/overall token and output budgets; local FreeOnly route only.
- [x] Optional user-supplied shared project context, bounded to 4,000 characters and passed identically to all roles; no automatic repository indexing.
- [x] Explicit read-only coding context from up to eight user-selected relative paths in the selected detached worktree; strict UTF-8, sensitive-path/reparse-point filtering, 8 KiB per-file and 16 KiB aggregate byte limits, 4,000-character serialized context cap, no repository scan or file writes (PR #55).
- [x] Strict versioned JSON implementation proposals from the local Implementer: bounded create/replace edits, safe relative-path validation, exact expected SHA-256 syntax, fail-closed parsing before Reviewer/Tester, and proposal-only UI display; no file-write path (PR #56).
- [x] Read-only edit preflight for the selected detached worktree: clean-state and exact-HEAD checks, strict path/sensitive-file/reparse-point checks, existing-file SHA-256 verification, create-target absence checks, and bounded UTF-8 content; no file writes (PR #57).
- [x] DPAPI-protected staging for validated implementation proposals and metadata-only `ModifyWorkspaceFiles` approval requests. The approval fingerprint binds repository, worktree, commit, checkpoint reference, paths, pre-edit hashes/absence, and proposed-content hashes; no file writes or apply path (PR #58).
- [x] One-use workspace-edit approval consumption: validates the persisted action fingerprint, reloads and verifies the protected checkpoint and content hashes, repeats read-only worktree/file preflight, then atomically consumes the exact approval. Returns an in-memory plan only; no file writes yet (PR #59).
- [x] Applies only immutable plans returned by the one-use consumer: durable transaction files outside the worktree, per-worktree in-process serialization, a second clean/HEAD/hash preflight, no-overwrite atomic creates, atomic replacements with backups, reverse-order rollback that preserves concurrent edits, and no Git command/test/commit/push path (PR #60); UI wiring remains separate.
- [x] Wires proposal cards to DPAPI-backed approval requests, persists approved workspace edits in a separate inbox section, and requires a distinct explicit Apply confirmation. Approval alone never writes files; terminal rejected/expired/consumed proposals trigger protected checkpoint cleanup (PR #61).
- [x] Captures a bounded original UTF-8 snapshot for replacements in a DPAPI-protected checkpoint and displays verified before/after contents in both approval and apply confirmations. Previewing is read-only and does not consume approval; final apply still repeats all worktree/file-hash checks (PR #62).
- [x] Ephemeral per-role trace and user cancellation; no automatic retries or later-role execution after cancellation.

## Phase 6 — Release hardening
- [ ] Guided first-run setup for read-only Git/Ollama/GitHub readiness checks and explicitly confirmed local Ollama model downloads (PR #64). Git and Ollama installers remain user-driven; GitHub device authorization and repository selection use the existing protected flow.
- [x] Security and permission review, including Git process output caps, GitHub permission boundaries, cost/approval limitations, and documentation reconciliation (PR #36).
- [x] Automated tests: Linux and Windows test suites plus WinUI build are required CI checks; PR #38 adds seven focused backup/recovery tests.
- [x] Per-user Windows installer build and manual update strategy, plus Windows CI compilation and per-user install/upgrade/uninstall lifecycle validation (PR #37/#39/#61).
- [ ] Publish the validated installer and checksum from CI, then complete the documented interactive Windows 11 launch and workspace-edit acceptance test (PR #63 adds artifact publication and the test protocol; unsigned Authenticode status remains a release limitation).
- [x] Local database/checkpoint backup, staged restore, and startup rollback recovery, including interrupted-restore simulation with real CurrentUser DPAPI fixtures on Windows CI (PR #38/#39).
- [x] Documentation updated for installation, backup/export, DPAPI portability, restore/rollback, permissions, and current feature boundaries (PR #38).
