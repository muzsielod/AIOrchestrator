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

## Optional Google Cloud billing diagnostic

The Providers page can also connect a separate Google Cloud identity for a read-only project billing check. This is not the Gemini API-key connection and does not change its eligibility state.

- Create a Google OAuth client of type **Desktop app** and enter its public client ID in the app.
- Authorization opens the system browser and uses Google's installed-app authorization-code flow with PKCE S256, a random state value, and a loopback callback bound to 127.0.0.1.
- The only requested OAuth scope is `https://www.googleapis.com/auth/cloud-billing.readonly`.
- The refresh token is stored in Windows Credential Manager. Access tokens are short-lived and held only in memory while the request runs.
- The project check calls only `GET https://cloudbilling.googleapis.com/v1/projects/{projectId}/billingInfo` with a Bearer token. It reads `billingEnabled` and ignores the billing account identifier and other response fields.
- The app does not enable APIs, attach or detach billing accounts, change budgets, change quotas, create credits, or call any Gemini generation endpoint.
- Disconnect deletes the local refresh token and metadata. It does not revoke the OAuth grant in your Google Account.

**Important limitations**

The project ID is typed by the user. Google Cloud's billing response does not prove that the selected project is the project associated with the Gemini API key stored in AI Orchestrator. The app does not send the Gemini API key to the Cloud Billing API or place it in a URL.

A result of `billingEnabled: false` is only a billing-status observation for the entered project. It does not prove that the connected Gemini key belongs to that project, that the account is eligible for the Gemini Free tier, that a selected model is free, or that positive free quota remains. A result of `billingEnabled: true` indicates that Cloud Billing is enabled for the entered project and billable usage may be possible.

The diagnostic never updates the Gemini provider account's `EntitlementState`, `BillingState`, model `CostClass`, or quota confidence. These remain Unknown and Gemini inference stays blocked, even after a successful billing check. The Google Cloud OAuth account is not a Gemini inference credential.

The Google account must have permission to view billing information for the entered project (Google documents `resourcemanager.projects.get`, which can be granted by Project Viewer). The Cloud Billing API must be available to the OAuth client project; AI Orchestrator does not enable it automatically. OAuth consent or API setup can be subject to Google Cloud organization policies.

## Additional official documentation

- [Google OAuth 2.0 for Desktop Apps (PKCE and loopback callback)](https://developers.google.com/identity/protocols/oauth2/native-app)
- [Cloud Billing projects.getBillingInfo](https://cloud.google.com/billing/docs/reference/rest/v1/projects/getBillingInfo)
- [Verify billing is enabled for a project](https://cloud.google.com/billing/docs/how-to/verify-billing-enabled)

