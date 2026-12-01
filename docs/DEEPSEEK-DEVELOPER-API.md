# DeepSeek API connection: read-only milestone

## Scope

AI Orchestrator can connect a user-supplied DeepSeek API key, store it in Windows Credential Manager, list the model catalog, and inspect the API balance returned by DeepSeek's official read-only endpoints.

The model catalog uses GET https://api.deepseek.com/models. The separate balance diagnostic uses GET https://api.deepseek.com/user/balance. Both requests use bearer authentication and have bounded responses. The model response is capped at 1 MB and 1,000 entries. The catalog displays the model identifier, display name, owner, context window, maximum output tokens, and input/output modalities when returned.

This milestone does not make Chat Completions, Responses, Anthropic Messages, Search, Fetch, embeddings, or other inference/billed requests. The DeepSeek API client is not registered in the runtime provider registry and cannot be selected by chat routing.

## Billing, credits, and entitlement

The balance endpoint reports whether the balance is currently sufficient for API calls, and returns per-currency totals split into granted balance and topped-up balance. The total includes both granted and topped-up funds. A positive or sufficient balance therefore does not prove free access: it can include paid top-ups. Granted balance is also not a universal proof of a no-charge entitlement or permission to consume a particular credit.

AI Orchestrator stores both entitlement and billing state as Unknown. The returned is_available value is displayed only as a point-in-time balance-sufficiency observation. It is not an inference authorization signal and does not establish that automatic top-up is disabled, that all balance is free, that a credit will remain available, or that a model is free.

This milestone does not create an API key, add a payment method, purchase or claim credits, top up an account, change spend controls, enable/disable automatic recharge, or send model prompts. No provider inference is enabled.

## Setup

1. Create a DeepSeek API key in the DeepSeek Platform.
2. In AI Orchestrator, open **Providers**.
3. Paste the key into the DeepSeek API password field and select **Connect and list models**.
4. The key is validated only with GET /models and then stored in Windows Credential Manager.
5. The model catalog is informational. Use **Refresh API balance** to make the separate read-only balance request.
6. Review the currency, granted, and topped-up breakdown in the DeepSeek Platform. The app does not infer a free entitlement from any balance value.

The application clears the password field after the connection attempt. The key is never written to SQLite, logs, or the model catalog.

## Security and operational boundaries

- Use a dedicated API key with the minimum permissions supported by the platform.
- Do not paste the key into chat prompts, repository files, issue comments, screenshots, or logs.
- The API key is sent only in the HTTP Authorization bearer header to api.deepseek.com; it is not placed in the URL or request body.
- Redirects are disabled so the credential is not forwarded to a different origin.
- Model and balance responses are bounded and parsed as untrusted input.
- No retry is performed after a transport or HTTP failure.
- Balance refresh is a separate user-triggered read-only action; it is not run automatically during connection or navigation.
- Disconnect removes the local credential and account metadata. It does not revoke the key on the DeepSeek Platform; revoke it separately if needed.

## Official documentation

- List models: https://api-docs.deepseek.com/api/list-models/
- Get user balance: https://api-docs.deepseek.com/api/get-user-balance/
- API authentication: https://api-docs.deepseek.com/api/deepseek-api/
- Models and pricing: https://api-docs.deepseek.com/quick_start/pricing/
