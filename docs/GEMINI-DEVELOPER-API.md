# Google Gemini Developer API connection

## Scope of this milestone

The Providers page can connect one Google Gemini Developer API key and discover the text-generation models visible to its Google Cloud project. The key is stored in Windows Credential Manager. Validation uses only the read-only `GET /v1beta/models?pageSize=100` request, with the key in the `x-goog-api-key` header. The model-list response is not a generation request and does not send prompts or source files.

The adapter now implements one non-streaming `generateContent` request. Inference is exposed only through the Application-layer `GeminiApprovedInferenceService`; the Providers page prepares a ten-minute, one-use approval, and the Approval Center requires an explicit user approval before execution. The adapter is registered for model discovery and the approved request path, but it is not an automatically eligible chat-routing candidate.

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
- Generation sends exactly one `generateContent` request after the Application layer consumes the exact one-use approval. There are no automatic retries, provider failover, streaming, attachments, grounding, tools, file search, or context caching.

## Privacy warning

Google's current pricing documentation states that content submitted on the Free tier may be used to improve its products, while Paid-tier content is not used for that purpose. Before approving a generation request, review the applicable data-use terms and do not submit private or sensitive code/data unless those terms are acceptable. AI Orchestrator does not infer the project's tier or claim Gemini is free.

## Official documentation

- [Gemini API keys](https://ai.google.dev/gemini-api/docs/api-key)
- [Gemini API rate limits](https://ai.google.dev/gemini-api/docs/rate-limits)
- [Gemini API pricing](https://ai.google.dev/gemini-api/docs/pricing)

## Account-bound Google Cloud project diagnostic

The Providers page can connect a separate Google Cloud identity and verify the actual project that owns the connected Gemini API key. The diagnostic uses only read-only Google APIs and never changes Gemini entitlement, billing state, model cost, quota confidence, or inference authorization.

- Create a Google OAuth client of type **Desktop app** and enter its public client ID in the app.
- Authorization opens the system browser and uses Google's installed-desktop authorization-code flow with PKCE S256, a random state value, and a loopback callback bound to 127.0.0.1.
- The app requests `https://www.googleapis.com/auth/cloud-billing.readonly` and `https://www.googleapis.com/auth/cloud-platform.read-only`. The latter is required by Google's API Keys `keys.lookupKey` method and Resource Manager project lookup; it is a broad read-only Cloud Platform scope. The account must have `apikeys.keys.lookup` permission on the Gemini key's owning project and `resourcemanager.projects.get` permission to read that project's metadata and billing information.
- The refresh token is stored in Windows Credential Manager. Access tokens are short-lived and held only in memory while requests run.
- The app calls Google's documented `GET https://apikeys.googleapis.com/v2/keys:lookupKey?keyString=...` method to obtain the API key's owning project number. Google's API requires the key string in the `keyString` query parameter; the app sends it only to that HTTPS Google API endpoint, does not persist the request URI, and never logs or displays the key or URI.
- The app then calls read-only Resource Manager `GET https://cloudresourcemanager.googleapis.com/v3/projects/{projectNumber}` to resolve the project ID and validate that the returned project number matches the key lookup.
- Only after that binding succeeds does the app call Cloud Billing `GET https://cloudbilling.googleapis.com/v1/projects/{projectId}/billingInfo` for the resolved project. It reads `billingEnabled` and ignores the billing account identifier and other response fields.
- The service rechecks both connected account IDs, credential references, and the Gemini key after the remote reads. A changed account or key invalidates the complete observation.
- Disconnect deletes the local refresh token and metadata. It does not revoke the OAuth grant in your Google Account.

**What this proves—and what it does not**

A successful result proves that Google resolved the connected Gemini API key to the displayed project and that Cloud Billing returned a status for that same project. `billingEnabled: true` means the project is associated with an open billing account to which usage can be charged. `billingEnabled: false` means no active Cloud Billing account is currently associated; it does not prove Gemini Free-tier entitlement.

The diagnostic does **not** establish:
- that the Gemini API project is eligible for the Free tier;
- that a particular Gemini model is free for this project;
- that the project has positive requests-per-minute, input-tokens-per-minute, or requests-per-day quota remaining;
- that a quota metric is complete, current, or model-specific.

Google documents that Gemini limits vary by project, model, and usage tier and directs users to AI Studio for active limits. Cloud Monitoring's generic `serviceruntime` quota metrics are not emitted by every Google API; even when present, the generic service-level metrics are not treated as proof of model-specific Gemini Free-tier allowance. The app therefore continues to report Gemini entitlement, billing classification, model cost, and quota confidence as **Unknown**. Gemini remains unavailable to FreeOnly and automatic routing. The existing one-use AskBeforePaid approval path remains separate.

The app does not enable APIs, attach or detach billing accounts, change budgets or quotas, create credits, or call any Gemini generation endpoint during this diagnostic.

## Official documentation

- [Google API Keys — look up the owner project by key string](https://cloud.google.com/api-keys/docs/reference/rest/v2/keys/lookupKey)
- [Google API Keys — getting information about API keys](https://cloud.google.com/api-keys/docs/get-info-api-keys)
- [Resource Manager v3 projects.get](https://cloud.google.com/resource-manager/docs/reference/rest/v3/projects/get)
- [Cloud Billing projects.getBillingInfo](https://cloud.google.com/billing/docs/reference/rest/v1/projects/getBillingInfo)
- [Gemini API rate limits](https://ai.google.dev/gemini-api/docs/rate-limits)
- [Cloud Monitoring quota metrics and limitations](https://cloud.google.com/monitoring/alerts/using-quota-metrics)
