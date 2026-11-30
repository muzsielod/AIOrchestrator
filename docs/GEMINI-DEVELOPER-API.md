# Google Gemini Developer API connection

## Scope of this milestone

The Providers page can connect one Google Gemini Developer API key and discover the text-generation models visible to its Google Cloud project. The key is stored in Windows Credential Manager. Validation uses only the read-only `GET /v1beta/models?pageSize=100` request, with the key in the `x-goog-api-key` header. The model-list response is not a generation request and does not send prompts or source files.

The adapter intentionally does not implement `generateContent` or streaming inference. Its `StreamAsync` method throws `NotSupportedException`. The Gemini adapter is not registered in the runtime provider registry and is not included in chat routing.

## Why a valid key is not enough

A Gemini API key is associated with a Google Cloud project. Google documents both standard API keys and authorization keys; new keys created in AI Studio have defaulted to authorization keys since May 28, 2026. Unrestricted standard keys are rejected, while standard keys with explicit restrictions can continue to work. API keys must be kept secret because an exposed key can consume project quota and cause unexpected billing.

A successful model-list request establishes only that the credential can access model metadata. It does not establish:
- that the project is in the Gemini free usage tier;
- that billing is disabled or that no paid billing account is linked;
- that any particular model is free for this project;
- that positive free quota remains for the selected model.

Gemini rate limits are project-level and can depend on model and usage tier. Google's documented dimensions include requests per minute, input tokens per minute, and requests per day; daily request quotas reset at midnight Pacific time. Active limits are shown in AI Studio and are not inferred by this connector.

For those reasons, the stored account is always created with `EntitlementState.Unknown` and `BillingState.Unknown`. Every discovered Gemini model is assigned `CostClass.Unknown`. The existing FreeOnly policy therefore denies Gemini inference until a separate, reliable billing and quota verifier is implemented. No manual assertion, successful API-key test, or model-list response changes those values.

## Data handling

- The API key is stored as an opaque reference in SQLite and the actual secret in Windows Credential Manager.
- The key is sent only in the `x-goog-api-key` request header, never in the request URL.
- The connector does not log the key, request headers, prompt content, or response body.
- Only a bounded model catalog is parsed. Model costs and quota are not inferred from the model names or metadata.
- Disconnect removes the local account metadata and Credential Manager secret. It does not revoke the key in Google AI Studio; revoke or delete it there separately when required.
- The adapter does not invoke model generation, grounding, tools, file search, context caching, or any other billable feature.

## Privacy warning

Google's current pricing documentation states that content submitted on the Free tier may be used to improve its products, while Paid-tier content is not used for that purpose. This connection milestone sends no prompts, but future inference support must clearly disclose the applicable data-use tier and must provide a way to block private/sensitive projects from being sent to a Free-tier account.

## Official documentation

- [Gemini API keys](https://ai.google.dev/gemini-api/docs/api-key)
- [Gemini API rate limits](https://ai.google.dev/gemini-api/docs/rate-limits)
- [Gemini API pricing](https://ai.google.dev/gemini-api/docs/pricing)
