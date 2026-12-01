# OpenAI API connection: read-only milestone

## Scope

AI Orchestrator can connect a user-supplied OpenAI project API key, store it in Windows Credential Manager, and list the model IDs returned by the official OpenAI API endpoint.

This milestone is intentionally limited to:

- One authenticated GET request to https://api.openai.com/v1/models when the user connects or refreshes the OpenAI connection.
- Local non-secret account metadata stored through the existing provider-account store.
- Model ID, creation timestamp, owner, and optional shutdown-date display.
- Explicit disconnection that deletes the local account record and saved credential.

It does not make a Responses, Chat Completions, embeddings, image, audio, fine-tuning, or other inference/billing request. The OpenAI catalog client is not registered in the runtime provider registry and cannot be selected by chat routing.

## Billing and entitlement

ChatGPT subscription billing and API Platform billing are separate. A ChatGPT Free subscription does not itself provide API usage or an API billing balance. Review the API Platform billing settings independently.

AI Orchestrator stores both entitlement and billing state as Unknown. A successful API-key authentication and model-list response do not prove that the account has free API access, promotional credits, an unused balance, disabled automatic recharge, or any particular model price.

This milestone does not create an API key, add a payment method, purchase credits, activate a credit offer, change spend controls, or send model prompts. Do not treat model availability as proof of free usage.

## Setup

1. Create a project API key in the OpenAI Platform.
2. In AI Orchestrator, open **Providers**.
3. Paste the key into the OpenAI API password field and select **Connect and list models**.
4. The key is validated only with GET /v1/models and then stored in Windows Credential Manager.
5. The displayed catalog is informational. Pricing, model capabilities, and inference eligibility remain unknown.

The application clears the password field after the connection attempt. The key is never written to SQLite, logs, or the model catalog.

## Security and operational boundaries

- Use a project API key with the minimum permissions supported by the project.
- Do not paste the key into chat prompts, repository files, issue comments, screenshots, or logs.
- The API key is sent only in the HTTP Authorization bearer header to api.openai.com; it is not placed in the URL or request body.
- Redirects are disabled so the credential is not forwarded to a different origin.
- Model-list responses are bounded and parsed as untrusted input.
- No retry is performed after a transport or HTTP failure.
- Disconnect removes the local credential and account metadata. It does not revoke the key on the OpenAI Platform; revoke it separately if needed.

## Official documentation

- OpenAI API authentication: https://developers.openai.com/api/reference/overview/
- List models endpoint: https://developers.openai.com/api/reference/resources/models/methods/list
- ChatGPT and API billing are separate: https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform
