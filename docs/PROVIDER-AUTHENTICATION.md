# Provider Authentication and Account Connections

## User experience
The Providers screen offers a Connect action per provider and explains the actual supported method:
- Official OAuth/device authorization for a provider/product that explicitly supports third-party clients.
- Official CLI sign-in where the provider documents that integration and its terms permit our use case.
- API key entry for official developer APIs.
- Local endpoint configuration for Ollama.

The goal is to use the user's existing account wherever a supported integration exists. Do not promise universal consumer-account login: a provider's web subscription, developer API, CLI product and OAuth grants may have different entitlements.

## Mandatory rules
1. Never collect provider account passwords.
2. Never copy browser session cookies, scrape private web-app pages or impersonate a first-party client.
3. Use only documented OAuth/device authorization, supported CLI integration or official API credentials.
4. Verify current provider terms and supported scopes before enabling each OAuth connector.
5. Explain whether API billing is separate from the consumer subscription.
6. Show the exact product/account type being connected (for example ChatGPT API OAuth vs Codex vs ChatGPT web).
7. Allow disconnect/revoke and credential replacement.
8. Do not silently substitute API billing for a consumer subscription entitlement.

## Candidate account-connection matrix
This matrix is an implementation investigation list, not a blanket claim of provider approval. Every row must pass a current documentation/terms review before release.

| Provider/product | Candidate method | Important distinction |
|---|---|---|
| OpenAI ChatGPT | Official ChatGPT OAuth integration where supported | A published OmniRoute release describes sign-in for eligible public Responses API requests. This is not the same as automating ChatGPT Web. Verify current OpenAI authorization and plan restrictions. |
| OpenAI Codex | Official Codex OAuth/device flow where supported | Codex product entitlement and API-key billing are distinct. |
| Anthropic Claude Code | Claude Code OAuth / documented setup-token flow, only if terms permit the intended third-party client | This is Claude Code product authentication, not a general Claude.ai web-session integration. |
| GitHub Copilot CLI | Official Copilot CLI OAuth browser/device flow | Initial account-linking adapter delegates login to the official CLI; SDK inference and quota preflight remain disabled until billing safety is verified. |
| Google Gemini CLI | Official Gemini CLI OAuth where supported | Distinguish Gemini CLI access from Gemini web-app subscription and Gemini Developer API access. Direct third-party use of Gemini CLI OAuth is restricted by Google's published terms; do not reuse its consumer OAuth token in this app. |
| Google Gemini Developer API | Official developer credentials / supported Google authorization | API free-tier limits and billing are separate from consumer Gemini subscription benefits. |
| DeepSeek | Official API key | Do not reuse DeepSeek web-app sessions. |
| Groq | Official API key | Developer API account and quotas. |
| Mistral | Official API key / supported authorization | Verify available account flow and API billing. |
| Ollama | Local endpoint | No cloud account. |

## Gateway-assisted OAuth
OmniRoute currently documents provider-specific sign-in integrations, including ChatGPT/Codex and Claude Code/Gemini-related flows. We may use it as an optional connector only after:
- Checking the exact provider/product OAuth flow and current terms.
- Reviewing the relevant implementation and token storage.
- Pinning a release with verified security fixes.
- Running it on loopback with authentication enabled.
- Keeping our own cost and action-approval policies in front of every request.

A gateway's support for a login flow does not itself prove that the provider authorizes every third-party use of that credential.

## Adapter contract
Each adapter exposes supported authentication methods, credential validation, model discovery where available, model-specific capabilities, text/streaming requests, file/image support, usage metadata, quota confidence and structured error classification.

## Quota confidence
- Verified: returned by an official quota endpoint or authoritative response metadata.
- Estimated: inferred from observed usage and clearly labeled.
- Unknown: provider does not expose sufficient information.

Never fabricate remaining free messages or reset times.
