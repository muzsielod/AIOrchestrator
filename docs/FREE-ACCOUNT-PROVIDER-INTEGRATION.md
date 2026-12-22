# Free account-based provider integration

## GitHub Copilot — supported OAuth account route

AI Orchestrator uses the official GitHub Copilot CLI for interactive GitHub OAuth sign-in and the official Copilot SDK for read-only specialist requests.

- On a Windows desktop, the official Copilot CLI uses browser authentication. The CLI stores its credential using the supported OS credential mechanism; AI Orchestrator stores only a non-secret provider connection reference.
- The SDK uses the signed-in Copilot CLI account. The app blocks dispatch when COPILOT_GITHUB_TOKEN, GH_TOKEN or GITHUB_TOKEN is set because an ambient token can override the intended OAuth identity.
- Copilot receives only a bounded specialist assignment. Its SDK session has no tools, MCP servers, plugins, memory, source-tree attachment, shell, build/test or write capability. A fresh session is deleted after each request.
- Automatic specialist dispatch requires (1) a positive known Copilot chat allowance from the official quota RPC, (2) a session-only user attestation that the account is Copilot Free and additional paid usage is disabled or set to $0, and (3) the separate Chat session-consent switch. The quota response does not expose the plan or additional-usage budget, so the attestation is not provider verification.
- If the CLI is signed out, quota is unknown, the allowance is exhausted, consent is off or the attestation is missing, Copilot is not called. There is no automatic paid fallback.
- **Forget in AI Orchestrator** removes only local provider metadata and disables session consent. It does not sign the user out of the Copilot CLI or revoke the GitHub OAuth grant. To sign out, use /logout in Copilot CLI; OAuth revocation is managed in GitHub Settings → Applications → Authorized OAuth Apps.

Official documentation:
- [Copilot CLI authentication](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli)
- [Copilot SDK authentication](https://docs.github.com/en/copilot/how-tos/copilot-sdk/auth/authenticate)
- [Copilot SDK / CLI compatibility](https://docs.github.com/en/copilot/how-tos/copilot-sdk/troubleshooting/compatibility)
- [Copilot billing and additional usage](https://github.com/settings/billing)

## Gemini — supported API route, not consumer CLI OAuth

The Settings page supports the Gemini Developer API through a Google AI Studio API key. The key is stored in Windows Credential Manager and validated with a read-only model-list request. It is not automatically eligible for FreeOnly specialist routing.

A successful API-key check establishes access to model metadata only. It does not prove the project is in the Gemini free tier, a selected model is free, billing is disabled, or positive quota remains. Gemini inference therefore stays behind a one-use approval and may incur charges. Google Cloud OAuth in Settings is a separate read-only project/billing/quota diagnostic; it does not authenticate Gemini generation.

Do not add Gemini CLI consumer OAuth as an AI Orchestrator provider:
- Google ended the Login-with-Google route for Gemini Code Assist consumer accounts in Gemini CLI on June 18, 2026.
- Google's Gemini CLI terms state that third-party tools/services must not reuse consumer Gemini CLI / Gemini Code Assist OAuth to access the underlying services; doing so may lead to account suspension or termination.
- Use Google AI Studio API keys or Vertex AI for supported third-party integrations.

Official sources:
- [Gemini Code Assist consumer-account deprecation](https://developers.google.com/gemini-code-assist/docs/deprecations/code-assist-individuals)
- [Gemini CLI terms and privacy](https://github.com/google-gemini/gemini-cli/blob/main/docs/resources/tos-privacy.md)
- [Gemini API keys](https://ai.google.dev/gemini-api/docs/api-key)
- [Gemini API pricing](https://ai.google.dev/gemini-api/docs/pricing)

## Other providers

OpenRouter Free-only specialist routing continues to require the exact verified :free model ID, account eligibility, zero price, provider health, a positive current quota and session consent. ChatGPT is connected separately through the official Codex CLI OAuth route; Codex uses a read-only sandbox for optional specialist reviews. API-key providers are explicit API integrations and are not assumed to be free because a key or model catalog is available.
