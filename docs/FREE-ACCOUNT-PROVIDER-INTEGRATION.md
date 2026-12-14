# Free account-based provider integration

**Status:** Copilot SDK chat implementation in progress.  
**Priority:** Complete the official GitHub Copilot account route before expanding to any other API or account-based provider.  
**API expansion:** Deferred until this milestone is complete.

## Product goal

Provide a dedicated **Copilot Chat** tab inside the existing AI Orchestrator WinUI application. The user signs in once through the official GitHub Copilot CLI. AI Orchestrator then uses the official Copilot SDK in a background session, without requiring the CLI or a provider web page to stay in the foreground.

The tab is separate from the existing local-first **Chat & tasks** experience. It provides ordinary text chat with Copilot, session-only conversation history, current quota display, and an explicit $0 additional-usage confirmation.

This is not hidden browser automation. The application must not scrape private web-app pages, replay undocumented web requests, copy browser cookies, collect account passwords, impersonate first-party clients, or bypass provider usage controls. A consumer web chat page being free does not make automated use permitted.

## Provider scope

### Active implementation

| Provider / product | Status | Scope |
|---|---|---|
| GitHub Copilot Free through the official Copilot CLI + Copilot SDK | **P0 — current milestone** | Reuse the official CLI sign-in and OS credential store. Use Copilot SDK text sessions with automatic model selection, no tool execution, and a fresh quota check before every send. |
| Google Antigravity | Future candidate | Investigate its official CLI only after Copilot is complete. It must prove non-interactive support, free entitlement, quota, account binding, and a no-overage path before routing. |

### Research-only, not active integrations

| Provider | Current decision |
|---|---|
| Perplexity | Free web chat exists, but no provider-supported personal-account SDK/CLI inference route has been established here. Do not automate its consumer website. Revisit only if an approved third-party interface becomes available. |
| Mistral Le Chat | Free web chat exists, but no supported third-party consumer-account inference contract has been established here. Do not treat Le Chat login as Mistral API access. |
| Meta AI | No supported third-party personal-account inference interface has been established here. Do not automate the consumer website. |
| Duck.ai | Excluded from automation because its published terms prohibit automated querying for this type of service. |
| Grok | Explicitly excluded by the user. |

Qwen, Kimi and Z.ai are excluded from the free-provider scope because the account/CLI routes reviewed require paid membership or provide only a short trial. OpenAI Codex and Claude Code subscription routes are also outside this FreeOnly milestone. Existing Gemini, OpenAI, Anthropic, DeepSeek and OpenRouter API implementations are not being expanded in this milestone; their current behavior and approval gates must remain unchanged.

## Copilot Free entitlement and billing boundary

GitHub documents a monthly AI-credit allowance for Copilot Free and model selection through automatic selection. Copilot chat/CLI features consume AI credits. When included credits are exhausted, additional usage can be charged if the account has an additional-usage budget.

The Copilot SDK quota RPC can report account quota snapshots (including `chat`, `premium_interactions`, and `completions` where available). It does **not** expose the user's additional-usage budget setting. Therefore:

- The user must verify that the account is on **Copilot Free** (not a paid Copilot plan) and set the GitHub Copilot additional-usage budget to **$0** in GitHub billing before using this tab.
- The tab requires an explicit session-only checkbox attesting to both the Free-plan status and the $0 additional-usage budget. The checkbox resets when the app closes.
- This is a user attestation, not automatic verification of the plan or GitHub billing setting. Changing the plan or budget in GitHub while the app remains open is not detected.
- The application reads quota before every message and blocks when quota is missing or exhausted. A successful login or positive quota snapshot alone is not proof of a $0 additional-usage budget.
- Use automatic model selection only; do not allow manual selection of a potentially paid model on the Copilot Free path.
- If the official SDK authentication/runtime rejects a Copilot Free account or the exact plan entitlement is unclear, the route must remain unavailable. Do not switch to a paid API or attempt hidden web automation as a workaround.

**Important:** The Copilot SDK documentation describes the signed-in-user authentication route as requiring a Copilot subscription. The implementation must test the actual Free-plan account path. Do not claim that every free Copilot account is supported until that test succeeds under the current provider rules. If the route is unavailable to Free accounts, report that limitation and keep inference disabled.

## Copilot Chat implementation requirements

1. **Authentication**
   - Discover an already-installed official Copilot CLI through its documented installation path or PATH.
   - If it is not installed, show the official installation instructions. Do not silently install it.
   - Delegate browser/device sign-in to `copilot login --web-flow`.
   - The CLI owns its authentication credential. AI Orchestrator stores only the non-secret external credential reference in SQLite; it must never read, copy, export or log the token.
   - Do not assume a ChatGPT, GitHub or Copilot web login is equivalent to Copilot SDK entitlement.

2. **Dedicated UI**
   - Add a navigation item named **Copilot Chat**, separate from **Chat & tasks**.
   - Show account connection state, quota observation, reset time if supplied, and a warning that the additional-usage budget cannot be read by the SDK.
   - Provide links to official CLI setup and GitHub billing settings.
   - Require the session-only $0 additional-usage confirmation before enabling Send.
   - Keep conversation history available in the active app session; do not copy it into AI Orchestrator SQLite. The Copilot SDK persists its own session transcript locally while active, so delete the SDK session on app shutdown and write a local diagnostic warning if deletion fails.
   - Do not claim a response is free when entitlement, quota or billing evidence is unknown.

3. **SDK session**
   - Use the official Microsoft Copilot SDK; do not drive a Copilot website.
   - Use `Model = "auto"` on the Copilot Free path.
   - Set an explicit empty tool allowlist on every chat session. No shell, file, MCP, browser, coding-agent, extension or sub-agent tools.
   - Keep SDK calls serialized per chat session; bound prompt length and response time; support application shutdown and cancellation.
   - Do not send project files, attachments or repository context implicitly. The user must place any text they choose to share in the chat prompt.
   - Never automatically retry a timeout or ambiguous dispatch. Explain that the request may already have reached the provider and ask the user to inspect the conversation before manually retrying.

4. **Quota and billing safety**
   - Read the official account quota immediately before each prompt.
   - Prefer the provider's `chat` quota snapshot for the Free Chat interface; if unavailable, treat the relevant evidence as unknown unless a documented fallback snapshot safely applies.
   - Block if no usable snapshot exists or the included allowance is exhausted.
   - Never use API keys, API billing, paid model substitution, trials, paid add-ons, or a paid fallback.
   - Do not infer the $0 additional-usage budget from account identity or remaining quota; require the explicit user confirmation described above.

5. **Failure behavior**
   - Authentication error, unsupported plan, missing quota, rate limit, expired account or SDK startup failure must leave the provider unavailable.
   - Do not fall back to another cloud provider in this initial Copilot Chat implementation.
   - Preserve the existing Ollama local route and existing API approval boundaries.

## Upgrade and persistence requirements

- Keep the current SQLite database and schema migrations backward-compatible.
- Keep provider-account metadata in the current account store and continue using the official CLI's existing OS credential store.
- Do not recreate, reset or overwrite existing GitHub App authentication, provider API keys, Ollama settings, selected repositories, approvals, audit history, task checkpoints or user preferences.
- Use the existing per-user installer and in-place upgrade path. The current upgrade preservation test must continue to pass before release.
- The user should be able to install the completed release over the existing installation. No existing configuration should need to be re-entered, but the new Copilot tab may require the user to sign in once through the official Copilot CLI if no CLI account is already connected.

## Acceptance criteria

1. The dedicated Copilot Chat tab is present and separate from Chat & tasks.
2. The official CLI sign-in works without the app reading or copying CLI credentials.
3. Free-plan support is verified using an actual Copilot Free account; otherwise the feature reports unsupported and stays disabled.
4. Copilot Free uses automatic model selection only.
5. The SDK session has an explicit empty tool allowlist and no agent/tool execution.
6. A fresh quota check is performed before every send; missing or exhausted quota blocks the request.
7. The Copilot Free / $0 additional-usage checkbox is required, resets on restart, and is clearly labelled as user attestation rather than SDK-verified account state.
8. No API billing, paid model, paid fallback, trial activation, overage or automatic purchase is invoked.
9. Ambiguous dispatch or timeout is never automatically retried.
10. Existing configuration and credentials survive the app upgrade; Windows installer upgrade lifecycle tests pass.
11. Windows CI builds and tests pass, including the backup/restore regression suite, before a release package is offered.

## Official references

- GitHub Copilot CLI authentication: https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli
- GitHub Copilot CLI installation: https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli
- GitHub Copilot SDK authentication: https://docs.github.com/en/copilot/how-tos/copilot-sdk/auth/authenticate
- GitHub Copilot SDK usage and billing: https://docs.github.com/en/copilot/how-tos/copilot-sdk/features/usage-and-billing
- GitHub Copilot plans: https://github.com/features/copilot
- GitHub Copilot individual usage limits: https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/usage-limits
- GitHub Copilot billing and additional usage: https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/billing

Plans, entitlement, model access, terms and quotas can change. Recheck the official documentation and verify the actual account before enabling inference.
