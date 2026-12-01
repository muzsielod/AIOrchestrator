# OpenAI API connection and approved text generation

## Scope

AI Orchestrator can connect a user-supplied OpenAI project API key, store it in Windows Credential Manager, and list the model IDs returned by the official OpenAI API endpoint.

The Providers page also supports a separate one-use, approval-gated text generation action through the OpenAI Responses API. This action is not part of local chat/task routing and is never an automatic fallback.

## Read-only connection

The connection step is limited to:

- One authenticated GET request to https://api.openai.com/v1/models when the user connects or refreshes the OpenAI connection.
- Local non-secret account metadata stored through the existing provider-account store.
- Model ID, creation timestamp, owner, and optional shutdown-date display.
- Explicit disconnection that deletes the local account record and saved credential.

A successful model-list response establishes only that the credential can access model metadata. The response does not establish text-generation capability, model price, free entitlement, promotional-credit balance, billing configuration, automatic recharge state, or remaining quota.

## One-use Responses API approval

The user can select a catalog model and prepare a one-use request from the Providers page:

1. The application requires AskBeforePaid. FreeOnly and UserConfiguredBudget deny this route.
2. The connected account must still be present, connected, and have Unknown entitlement and billing state.
3. The selected model ID must still exist in the current read-only model catalog.
4. The exact model, system prompt, user prompt, attachment list, output limit, and JSON mode are bound into a SHA-256 request fingerprint. Prompt contents are not saved to SQLite or the approval summary.
5. The approval expires after ten minutes and can be consumed only once.
6. After approval, the app revalidates the account and model, consumes the exact approval, and sends one POST to /v1/responses.

The request is deliberately narrow:

- store:false is set explicitly.
- No tools, file inputs, attachments, background mode, conversation persistence, or streaming are enabled.
- Maximum output is bounded to 8,192 tokens; the current UI requests 1,024.
- Response bodies and generated text are bounded before parsing/display.
- No retry or provider failover is attempted. A transport failure can occur after the provider accepted the request and may still incur usage charges.
- The API model-list metadata does not prove that the selected model supports this text request. An unsupported model is reported as an error; the application does not try another model automatically.

The generated response is shown in the current app session only. The approval record contains the provider/account/model target and request digest, not prompt content or API credentials.

## Billing and entitlement

ChatGPT subscription billing and API Platform billing are separate. A ChatGPT Free subscription does not itself provide API usage or an API billing balance. Review the API Platform billing settings independently.

AI Orchestrator stores both entitlement and billing state as Unknown. A successful API-key authentication and model-list response do not prove that the account has free API access, promotional credits, an unused balance, disabled automatic recharge, or any particular model price.

Every generation request may incur API charges and requires a separate explicit approval that names the provider, account, model, and request digest. The application does not create an API key, add a payment method, purchase credits, activate a credit offer, change spend controls, enable automatic recharge, or infer a maximum possible charge. Do not approve a request unless you have checked the account's own billing and spend controls and accept any resulting charges.

The OpenAI API is not an eligible FreeOnly routing candidate. Automatic cloud routing and failover remain disabled until a provider has a positively verified free entitlement and quota.

## Setup

1. Create a project API key in the OpenAI Platform.
2. In AI Orchestrator, open Providers.
3. Paste the key into the OpenAI API password field and select Connect and list models.
4. The key is validated only with GET /v1/models and then stored in Windows Credential Manager.
5. Select a model, enter a prompt, and choose Prepare one-use approval.
6. Review the exact provider/model/request digest in Approval Center. Only the explicit Approve action sends the single Responses API request.

The application clears the password field after the connection attempt. The key is never written to SQLite, logs, or the model catalog.

## Security and operational boundaries

- Use a project API key with the minimum permissions supported by the project.
- Do not paste the key into chat prompts, repository files, issue comments, screenshots, or logs.
- The API key is sent only in the HTTP Authorization bearer header to api.openai.com; it is not placed in the URL or request body.
- Redirects are disabled so the credential is not forwarded to a different origin.
- Model-list and response payloads are bounded and parsed as untrusted input.
- Prompt contents are held in memory while the one-use approval is pending. Restarting the app invalidates the pending request because the exact prompt is intentionally not persisted.
- The app sets Responses API store:false; this does not change any separate provider-side account, billing, or data-governance settings.
- No retry is performed after a transport or HTTP failure.
- Disconnect removes the local credential and account metadata. It does not revoke the key on the OpenAI Platform; revoke it separately if needed.

## Official documentation

- OpenAI API authentication: https://developers.openai.com/api/reference/overview/
- Responses API quickstart: https://platform.openai.com/docs/quickstart
- List models endpoint: https://developers.openai.com/api/reference/resources/models/methods/list
- ChatGPT and API billing are separate: https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform
