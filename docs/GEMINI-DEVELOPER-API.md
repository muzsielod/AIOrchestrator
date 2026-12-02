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
- The app requests `https://www.googleapis.com/auth/cloud-billing.readonly`, `https://www.googleapis.com/auth/cloud-platform.read-only`, and `https://www.googleapis.com/auth/monitoring.read`. The Cloud Platform scope is broad but read-only and is used by Google's API Keys lookup, Resource Manager and Service Usage APIs. Cloud Monitoring's `timeSeries.list` method specifically documents the `monitoring.read` scope; the Cloud Platform read-only scope is not listed for that method. The account must have `apikeys.keys.lookup` permission on the Gemini key's owning project, `resourcemanager.projects.get` and `serviceusage.quotas.get` permission on that project, and `monitoring.timeSeries.list` permission to read quota usage.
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


## Quota evidence diagnostic (PR #53)

The account-bound project verification action performs independent, read-only checks against the exact Google Cloud project that owns the connected Gemini API key:

- **Service Usage**: `GET https://serviceusage.googleapis.com/v1beta1/projects/{projectNumber}/services/generativelanguage.googleapis.com/consumerQuotaMetrics?view=FULL`. The app reads quota metric names, limit names, effective/default limit values, precision flags, and quota-bucket dimensions returned by Google. A model dimension is shown only when Google returns it. An effective limit is a configured ceiling, not a remaining-requests counter or proof that the project belongs to a Free tier.
- **Gemini Free-tier request usage (Cloud Monitoring)**: `GET https://monitoring.googleapis.com/v3/projects/{projectId}/timeSeries` filtered to `generativelanguage.googleapis.com/quota/generate_content_free_tier_requests/usage` and the `generativelanguage.googleapis.com/Location` monitored resource. Google documents this BETA metric as per-model Free-tier request usage. Its `model`, `limit_name`, and `method` metric labels are retained with each raw DELTA sample; the monitored resource carries `resource_container` and `location`. The query covers the current quota day from midnight Pacific through the observation time. The metric is sampled every 60 seconds and may take up to 150 seconds to appear.
- The app shows the raw per-model samples, but does not calculate a daily sum, subtract observed usage from configured limits, or claim a complete daily usage total. Samples may be delayed or incomplete, and a 403 (reported by some billing-disabled projects) is unavailable evidence, never zero usage or positive remaining quota.
- Google AI Developers Forum support states that Gemini rate limits apply per project, RPD resets at midnight Pacific, the Free-tier quota-usage metric is the supported source, and no time series since midnight Pacific means no requests have been recorded yet (subject to telemetry lag). This support reply is useful operational guidance, not a completeness SLA. The application remains conservative and does not infer a positive allowance from absent samples.
- The Google Cloud identity needs `serviceusage.quotas.get` and `monitoring.timeSeries.list` IAM permissions, and the Service Usage and Cloud Monitoring APIs must be available to the project. Either source can fail independently; a failure does not invalidate the verified key owner/billing result and never grants eligibility.
- Service Usage uses the existing `cloud-platform.read-only` OAuth scope. Cloud Monitoring `timeSeries.list` requires the additional read-only `monitoring.read` scope; Google does not list `cloud-platform.read-only` for that method. No write scope is requested. Reconnect the Google Cloud account after upgrading the app so the new `monitoring.read` grant is included in its refresh token.

The result remains diagnostic only. It does not establish project Free-tier entitlement, exact model price, complete per-model quota, positive remaining per-model usage, or permission to invoke Gemini. The persisted entitlement, billing classification, model cost and `GeminiQuotaConfidence` remain Unknown. Gemini remains excluded from FreeOnly and automatic routing. The user-approved one-use `AskBeforePaid` operation is unchanged.

Official references:
- [Service Usage consumerQuotaMetrics.list](https://cloud.google.com/service-usage/docs/reference/rest/v1beta1/services.consumerQuotaMetrics/list)
- [Service Usage quota bucket dimensions and effective limits](https://cloud.google.com/service-usage/docs/reference/rest/v1beta1/services.consumerQuotaMetrics.limits)
- [Gemini API Free-tier request usage, per-model dimensions, sample cadence and lag](https://docs.cloud.google.com/monitoring/api/metrics_gcp_d_h)
- [Monitored resource generativelanguage.googleapis.com/Location](https://docs.cloud.google.com/monitoring/api/resources)
- [Cloud Monitoring timeSeries.list](https://cloud.google.com/monitoring/api/ref_v3/rest/v3/projects.timeSeries/list)
- [Gemini API team guidance: Free-tier usage metric, project-wide accounting and midnight Pacific reset](https://discuss.ai.google.dev/t/gemini-api-free-tier-ai-studio-usage-shows-no-data-available-how-can-we-verify-complete-per-model-rpd-consumption-without-billing/199831)

