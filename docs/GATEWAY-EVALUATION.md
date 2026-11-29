# Gateway Evaluation: OmniRoute and LiteLLM

## Decision
Do not embed either gateway as a trusted security boundary. Keep the application as the policy enforcement point. Evaluate OmniRoute first as an optional, locally isolated provider connector. Do not adopt LiteLLM in the first implementation unless a later need justifies its additional operational and security surface.

## Why OmniRoute is the leading candidate
- MIT-licensed project according to its public repository.
- Provider aggregation, routing, quota-aware fallback and model discovery.
- Provider-specific OAuth/account connection flows are documented, including ChatGPT/Codex and Claude Code/Gemini-related products.
- Windows-compatible installation options and a desktop distribution are documented.
- Its security documentation describes authentication, authorization, encrypted credential storage and route guards.

These are project claims and documented capabilities, not an independent security certification.

## Security findings and constraints
- A critical ACP custom-agent remote-code-execution advisory affected older OmniRoute versions. The maintainer states the issue was fixed in later code; public advisory mirrors differ on the exact patched-version boundary. Before adoption, inspect the fix commit, verify the release artifact contains it, and run regression tests.
- OmniRoute has optional high-privilege features, including agent/process integration and traffic inspection. Do not enable these by default.
- Never disable dashboard authentication.
- Bind the service to 127.0.0.1 only; do not expose its management/API port to the LAN or internet.
- Require a strong unique management password and API key.
- Keep the service updated and pin an exact release; do not use floating latest tags in production.
- Run as a standard user, not Administrator.
- Store gateway data under a dedicated application data directory with restrictive ACLs.
- Back up encrypted configuration securely.
- Review dependencies, npm package provenance, release signatures and security advisories before each upgrade.
- Do not let the gateway make cost-policy decisions on behalf of our application.

## LiteLLM assessment
LiteLLM provides strong provider abstraction, retries, routing and budget controls, but it has had serious security advisories and a supply-chain incident. It is not the preferred first dependency for this single-user Windows desktop application. If reconsidered, require a patched pinned version, isolated deployment, authenticated loopback-only access, disabled client-side credential overrides, and a fresh advisory/dependency review.

## Required proof-of-concept gates
1. Install a pinned OmniRoute release in a disposable Windows environment.
2. Verify dashboard login is required from first boot.
3. Verify API requests fail without a local API key.
4. Verify the service binds only to loopback.
5. Verify the known ACP RCE regression is fixed in the exact pinned build.
6. Disable ACP custom-agent registration, traffic inspection/MITM and unrelated process execution features unless explicitly needed.
7. Test each OAuth connector against provider documentation and account terms.
8. Confirm access tokens are stored encrypted and never appear in logs.
9. Confirm no request can route to paid/unknown-cost models when our app is in FreeOnly mode.
10. Confirm all provider requests pass through our own cost and data-handling policy.

## Final architecture position
Our application owns:
- Provider/account connection UX and the authoritative connection inventory.
- User consent and provider-specific capability labels.
- FreeOnly policy and paid-call approvals.
- Project context, redaction and file-transfer consent.
- Agent orchestration and action approvals.
- GitHub authorization and audit history.

OmniRoute may provide provider transport, supported OAuth adapters, model catalog and fallback as an optional local service. If any security gate fails, use direct official provider adapters instead.
