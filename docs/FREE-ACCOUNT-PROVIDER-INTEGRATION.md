# Free account-based provider integration plan

**Status:** Approved implementation scope; design and compatibility gate.  
**Scope owner:** AI Orchestrator desktop application.  
**Policy:** Free account-based inference first. Further API-provider expansion is deferred until this phase is complete.

## Product goal

Let the user connect supported AI accounts once and let AI Orchestrator dispatch small, targeted tasks to those providers in the background. The user should not need to keep a provider chat window in the foreground.

This does **not** mean automating consumer chat websites behind hidden browser windows. The application must not scrape private web-app pages, replay undocumented requests, copy browser cookies, impersonate first-party clients, or bypass provider usage controls. A provider is eligible only through an officially documented SDK, OAuth/device flow, or provider-supported CLI integration whose terms permit this application and use case.

Where an official CLI or SDK is available, run it as a bounded background process/session and collect its documented output. Where no supported programmatic interface exists, show the provider as research-only/not connected; do not simulate a human user in its website.

## User-approved provider scope

Grok is explicitly excluded. The following candidates are retained for investigation, but their inclusion in the list does not imply free entitlement or an approved integration method.

| Provider / product | Current assessment | Free-first decision |
|---|---|---|
| GitHub Copilot | The repository already has official CLI account linking and a read-only quota reader. The Copilot SDK provides supported sessions, but inference consumes plan AI credits and requires an eligible Copilot plan. | **P0 implementation candidate.** Enable inference only after the account's exact plan, remaining included allowance, selected-model eligibility, and disabled paid overages are authoritatively verified immediately before dispatch. Otherwise remain authentication/quota-only. |
| Google Antigravity | Official CLI/app and a $0 individual plan are documented, with changing quota/model availability. | **P0 investigation candidate.** Prefer its documented CLI surface; prove account identity, free entitlement, quota and no-overage behavior before routing. |
| OpenAI Codex | Codex has a distinct official account/CLI route; it is not equivalent to ChatGPT web access or API billing. | **P1 investigation candidate.** Only use a provider-documented route permitted for this third-party app. Never infer Codex entitlement from a ChatGPT web login. |
| Anthropic Claude Code | Claude Code has its own supported sign-in and plan entitlement; it is not equivalent to Claude.ai web access or API billing. | **P1 investigation candidate.** Terms and exact subscription entitlement must be verified before use. |
| Perplexity | Free consumer web chat exists, but this review did not establish a provider-supported account/CLI interface for third-party inference. | Research-only; do not automate the consumer website. Revisit only if an approved account-based integration becomes available. |
| Mistral Le Chat | Free consumer web chat exists, but no supported third-party consumer-account inference contract has been established in this review. | Research-only for this phase. Do not treat Le Chat login as Mistral API access. |
| Qwen Chat / Qwen Code | Current Qwen Code OAuth requires an active Plus or Pro subscription. The legacy free Qwen OAuth allowance was discontinued on 2026-04-15. | Not a FreeOnly fallback. Reconsider only as an explicitly identified paid-entitlement route, subject to approval and terms review. |
| Kimi / Kimi Code | Official Kimi Code models require a Kimi membership; CLI/Desktop/third-party usage consumes that membership quota. | Not a free fallback. Keep out of FreeOnly routing unless the user separately confirms an eligible paid membership route. |
| Z.ai / GLM | ZCode has an account-based sign-in, but its Start Plan is a five-day trial; ongoing Coding Plans are paid. | Trial-only, not a durable free fallback. Never present the trial as ongoing free chat. |
| Meta AI | No supported third-party personal-account inference interface was established in this review. | Research-only; do not automate the consumer website. |
| Duck.ai | Duck.ai provides free access to several hosted models, but its published terms prohibit automated querying and developing/offering AI services. | **Do not integrate as an automated provider.** A free UI is not permission to use it as an orchestration backend. |
| Grok | User explicitly excluded this provider. | Excluded. |

Existing Gemini, OpenAI, Anthropic, DeepSeek and OpenRouter API routes are not expanded in this milestone. Their current behavior and approval gates must remain unchanged.

## Implementation sequence

### 1. Copilot SDK inference gate

- Reuse the existing Copilot CLI sign-in and credential reference; never read or copy the CLI token.
- Replace the quota-only limitation only if an authoritative, fresh pre-dispatch check can prove all of: eligible Free entitlement, positive included allowance for the exact request/model, paid additional usage disabled, and no paid-model substitution.
- Keep the existing FreeOnly policy and last-mile invocation coordinator authoritative.
- Do not use Copilot agent/tool execution. AI Orchestrator owns tools, permissions and approvals.
- Stop on ambiguous dispatch, partial output, quota uncertainty, authentication errors or billing uncertainty. Never retry a request that may already have been dispatched.
- Add tests proving that unknown entitlement, unknown overage state, stale quota, exhausted quota and paid model selection all deny inference.

### 2. Antigravity official CLI proof of concept

- Confirm the official CLI's supported non-interactive/background invocation and authentication ownership.
- Delegate login to the official CLI. Store only a non-secret external credential reference if supported.
- Determine whether the provider exposes authoritative plan/quota and no-overage evidence. If not, do not enable automatic FreeOnly inference.
- Use bounded input/output, timeout, cancellation, process-tree cleanup, sanitized environment and secret-redacted diagnostics.

### 3. Shared account-based provider adapter

Only after a provider passes its integration review, add it through the existing provider registry and account-bound invocation path. Keep provider IDs, model IDs, account IDs, authentication methods, entitlements, quota evidence, privacy classification and terms-review dates explicit. Do not create a generic browser scraper.

### 4. Fallback routing

- Rank only candidates that pass the existing FreeOnly eligibility gate.
- Keep provider/model diversity visible; aggregators or aliases must not be counted as independent model families.
- Fail over only after a provider proves the request was not dispatched. Stop on ambiguous dispatch or any partial output.
- Never route around a quota limit, account restriction, region restriction, or provider policy.
- If no verified-free candidate remains, pause and explain why. Do not silently use a paid API or trial.

### 5. UI and persistence

- Add provider status for Connected, Available, Limited, Authentication Required, Unsupported, and Unknown; do not equate login success with inference eligibility.
- Show product identity (for example Copilot CLI/SDK, Codex, Claude Code, Antigravity) rather than misleadingly labelling every route as ChatGPT/Claude/Gemini web chat.
- Persist account metadata and non-secret references using the existing SQLite/Credential Manager pattern.
- Preserve all current GitHub, LLM and Ollama configuration during upgrades. No database reset or destructive migration.
- Keep session history and provider output handling within the existing privacy and retention boundaries.

## Acceptance criteria

1. No consumer chat website is scraped or driven through hidden browser automation.
2. No password, browser cookie, private web-app endpoint or undocumented token store is collected.
3. No provider is marked FreeVerified solely because login succeeded or a UI says "free".
4. Copilot and Antigravity inference are disabled unless their exact free entitlement, positive quota and no-overage conditions can be established.
5. Every cloud request is account-bound, model-bound, cost-classified, quota-checked where authoritative, and revalidated immediately before dispatch.
6. No paid API, paid model, paid subscription, trial activation, overage or automatic purchase is invoked.
7. Existing API routes, GitHub integration, Ollama behavior, settings, credentials and upgrade persistence remain unchanged.
8. Tests cover pre-dispatch failure, ambiguous dispatch, partial output, quota exhaustion, account change, session expiry, cancellation and restart.
9. Windows CI builds and tests pass before a release package is offered.

## Official references reviewed

- GitHub Copilot SDK authentication: https://docs.github.com/en/copilot/how-tos/copilot-sdk/auth/authenticate
- GitHub Copilot SDK usage and billing: https://docs.github.com/en/copilot/how-tos/copilot-sdk/features/usage-and-billing
- GitHub Copilot CLI authentication: https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli
- Qwen Code terms and privacy: https://qwenlm.github.io/qwen-code-docs/en/users/support/tos-privacy/
- Qwen Code authentication: https://qwenlm.github.io/qwen-code-docs/en/users/configuration/auth/
- Kimi Code membership guide: https://www.kimi.com/en/help/kimi-code/membership-guide
- Kimi Code membership benefits: https://www.kimi.com/code/docs/en/kimi-code/membership.html
- ZCode account and plan configuration: https://zcode.z.ai/en/docs/configuration
- Duck.ai terms: https://duckduckgo.com/duckai/privacy-terms
- Duck.ai model availability: https://duckduckgo.com/duckduckgo-help-pages/duckai

Provider terms, plans, model availability and quotas change. Recheck official documentation and account-specific evidence before enabling any provider.
