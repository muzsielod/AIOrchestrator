# Free Coding Provider Catalog

**Review date:** 2026-11-29  
**Status:** Candidate integration policy; every provider must pass an implementation and terms-of-service review before release.

## Product rule

The orchestrator prioritizes coding-capable providers that can be used at no additional cost through an official account sign-in, device authorization, or supported CLI login. API-key providers are also eligible when the provider explicitly documents a free tier that does not require billing to be enabled.

A free client, open-source CLI, promotional credit, trial, or paid subscription is not itself proof of free inference. Entitlements belong to the provider account and must be checked independently of authentication.

**Default policy: FreeFirst + ApprovalRequiredFallback.** Try verified-free routes first. Keep every previously identified provider available as a potential connector, including subscription-based and API-key providers, so the app has a broad fallback pool. However, a paid/subscription/API-billed route must never be invoked merely because free routes failed. When only a potentially billable route remains, pause and request explicit per-operation approval showing provider, model, entitlement, estimated cost or uncertainty, and reason. A user may also choose a persistent FreeOnly mode that blocks all paid routes. Never silently fall back to a billable endpoint, consume paid credits, activate a trial, or enable overages.

## Initial provider shortlist

| Priority | Provider / route | Authentication | Free entitlement evidence | Product decision |
|---|---|---|---|---|
| P0 | Google Antigravity | Official Google account sign-in through Antigravity CLI/app | Official individual plan is $0/month, with weekly baseline limits, Gemini model access, CLI access, and unlimited tab completions. Free tier is quota-limited and model availability changes. | First OAuth/CLI integration candidate. Prefer invoking the official supported CLI or documented integration surface; do not reverse-engineer private endpoints or reuse browser cookies. Enforce no AI-credit overages. |
| P0 | GitHub Copilot Free | GitHub account sign-in through official Copilot clients/CLI where supported | GitHub advertises a $0 plan with 2,000 completions/month and selected model access. Chat/agent features have their own limits and may be restricted by plan. | First GitHub OAuth candidate. Use only officially supported interfaces. Treat completion and chat/agent entitlements separately; disable additional paid usage. |
| P0 | Gemini Developer API (free tier) | Google AI Studio API key | Google documents a free tier for selected models with limited quotas. Some free-tier data may be used to improve Google products; paid-only models/features are excluded. | Support as an optional API-key route. Require explicit display of model eligibility, privacy terms, quota, and billing status. Never assume every Gemini model is free. |
| P1 | Local Ollama models | Local installation; no cloud account required | Local inference has no provider token charge. Hardware, electricity, and model licensing still matter. | Include as a zero-cloud-cost fallback. Detect hardware/model capability and disclose local resource use. |
| P1 | OpenAI Codex / ChatGPT-supported account route | Official Codex OAuth or another provider-documented account flow | Subscription/product entitlement is distinct from API billing; eligibility and third-party client terms must be verified for the exact route. | Include as a coding-capable account connector where officially supported. Prefer existing subscription entitlement when permitted; do not infer API access from ChatGPT. |\n| P1 | Claude Code | Official Claude Code subscription login/setup-token flow, only where Anthropic terms permit the intended third-party use | Claude Code subscription entitlement is distinct from Claude.ai web access and Anthropic API billing. | Include as a candidate subscription connector after current terms review. API fallback remains approval-gated. |\n| P1 | DeepSeek API | API key | Provider pricing may include low-cost paid usage; do not assume a permanent free quota. | Include as a general API connector; eligible for free routing only if a documented free allowance is confirmed. Otherwise approval-gated. |\n| P1 | Groq API | API key | Offers documented developer free-tier limits for supported models, subject to change and rate limits. | Include as a free-tier API candidate with model-specific quota enforcement; deny if billing/entitlement is unclear. |\n| P1 | Mistral API | API key | Free experimentation/developer allowances may be available with account and model restrictions. | Include as a free-tier API candidate only for currently eligible models and accounts; otherwise approval-gated. |\n| P2 | Kimi Code | Kimi account login / OAuth in official Kimi Code clients | Official documentation describes Kimi Code as a membership benefit; current plans require a paid membership tier. | Include as a paid-entitlement fallback if the user already has a qualifying subscription. Do not label it free. |
| P2 | Qwen Code / Qwen account | Qwen OAuth in official Qwen Code | Current documentation requires an active Qwen Plus or Pro subscription for Qwen-account coding access. | Not a free-tier provider. Keep out of FreeOnly defaults; optional connector only for an existing paid entitlement, subject to terms review. |
| P3 | OpenAI API | API key | API access is billed separately from ChatGPT subscriptions; do not infer free API usage from a ChatGPT plan. | API-key connector may be implemented, but disabled under FreeOnly unless a documented, account-specific $0 allowance is verified and hard-capped. |
| P3 | Anthropic API / Claude Code | API key or supported Claude Code subscription authentication | API usage is billed separately; Claude Code subscription eligibility is distinct from Claude.ai web access and must be checked against current Anthropic terms. | No free default. Only enable supported subscription OAuth when provider terms permit this third-party use; otherwise paid API route requires explicit approval. |

## Authentication and integration constraints

1. Prefer provider-published OAuth/device authorization or an official CLI that performs its own login.
2. Do not collect provider passwords, scrape consumer login pages, extract browser cookies, or impersonate first-party clients.
3. Do not assume a consumer web subscription grants API access or permits use by a third-party application.
4. Keep each provider's access token, refresh token, scopes, account identity, entitlement, and quota state isolated.
5. Where an official CLI is the only supported account-login surface, integrate through its documented process and local IPC/process boundary rather than copying its private token store.
6. If a provider does not publish a supported third-party integration contract, mark it unsupported rather than bypassing its controls.
7. Revalidate provider terms, OAuth scopes, quota rules, model catalog, and privacy terms before each release.

## Entitlement model

Every configured route must carry these fields (or equivalent):

- auth_method: OAuth, device code, API key, local endpoint, or official CLI.
- entitlement_type: free, subscription-included, promotional, paid-prepaid, pay-as-you-go, or local.
- billing_required: true/false/unknown.
- overage_policy: disabled by default.
- free_quota: provider-documented limits and reset window, when available.
- quota_confidence: verified, provider-reported, estimated, or unknown.
- allowed_models: explicit model allowlist; never infer that all models inherit a free entitlement.
- privacy_classification: provider data-use terms and whether submitted code may be used for product improvement/training.
- terms_reviewed_at: date and source references.

Unknown billing or entitlement state means **deny the request in FreeOnly mode** and **pause for approval in FreeFirst mode**. A provider returning a quota or billing error must be marked unavailable for the relevant reset window; do not retry through a paid endpoint without explicit approval.

## Routing behavior

1. Filter candidate routes to verified-free entitlements before ranking for coding quality.
2. Prefer OAuth/official account routes when they provide a legitimate free entitlement.
3. Consider free API-key routes only when billing is not required and the exact model is free.
4. Consider local models when cloud-free routes are exhausted or unavailable.
5. On quota exhaustion, rate limiting, unsupported capability, or provider outage, fail over only to another route that passes the same FreeOnly filter.
6. Before every request, re-check policy and entitlement. Before any potentially billable operation, require a separate explicit approval with provider, model, estimated cost, and reason.
7. Record usage and quota observations without storing source code or prompts unnecessarily.

## Initial implementation order

1. Provider/entitlement contracts and a global FreeOnly policy gate.
2. Google Antigravity official CLI/account integration proof of concept.
3. GitHub Copilot Free official integration proof of concept.
4. Gemini Developer API free-tier adapter with strict model allowlist and billing guard.
5. Ollama local adapter.
6. Additional providers only after documented free entitlement and third-party integration permission are verified.

## Official references

- Google Antigravity pricing: https://antigravity.google/pricing
- Google Antigravity plans and quota behavior: https://antigravity.google/docs/plans
- GitHub Copilot plans: https://github.com/features/copilot
- GitHub Copilot usage limits: https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/usage-limits
- Gemini CLI authentication guide: https://github.com/google-gemini/gemini-cli/blob/main/docs/get-started/authentication.mdx
- Gemini CLI quota and pricing: https://google-gemini.github.io/gemini-cli/docs/quota-and-pricing.html
- Gemini Developer API pricing: https://ai.google.dev/gemini-api/docs/pricing
- Kimi Code membership benefits: https://www.kimi.com/en/help/kimi-code/benefits
- Qwen Code authentication: https://github.com/QwenLM/qwen-code/blob/main/docs/users/configuration/auth.md

## Important limitations

Provider quotas, model availability, account eligibility, and terms can change without notice. The figures above are not promises of permanent availability. Before shipping an adapter, confirm current official documentation and test that the integration does not trigger paid usage. A successful OAuth login proves identity/authorization, not free entitlement.
