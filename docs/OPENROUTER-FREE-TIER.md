# OpenRouter Free-tier inference

## Scope

AI Orchestrator supports OpenRouter as an optional cloud text-inference route. The integration uses a normal OpenRouter API key and a deliberately narrow model allowlist. It does not use a management key, the dynamic \`openrouter/free\` model alias, paid models, or generic API-key billing assumptions.

The chat route remains local-first:
- OpenRouter consent is off by default and is held in memory for the current desktop session only.
- Enabling consent only makes eligible OpenRouter models available in the selector. It does not automatically select a cloud model.
- Ollama remains preferred and is selected by default when available. The user may select OpenRouter as the primary model, or separately enable the default-off fallback option and select one exact OpenRouter model to follow the selected local Ollama primary.
- A fallback is not selected by implication: the separate checkbox and exact model selection are required in addition to session cloud consent.
- Disabling consent immediately removes OpenRouter candidates from subsequent routing plans and clears fallback consent/selection. Closing the app resets consent and fallback selection.

## Evidence required for automatic FreeOnly routing

The adapter uses the documented OpenRouter APIs:

1. \`GET /api/v1/key\` must report \`data.is_free_tier == true\`.
2. The same response must include a well-formed \`free_model_daily_requests\` allowance with a positive \`remaining\` value. The application treats this as an account-wide allowance shared across free models, not as a separate per-model quota.
3. \`GET /api/v1/models\` must contain the exact model ID. The ID must end with \`:free\`; the dynamic \`openrouter/free\` alias is explicitly excluded.
4. The model must advertise both text input and text output, streaming, \`max_tokens\`, and \`response_format\` support. It must expose numeric zero values for prompt, completion and request pricing, and every additional published price component must also be numeric zero. Missing, malformed, unknown or non-zero pricing fails closed.

OpenRouter documents \`:free\` model variants as unbilled and rate-limited. Its current documentation describes a 20-request-per-minute and 50-request-per-day free-model limit for accounts that have not bought credits; the account key endpoint's \`remaining\` field is the dynamic daily allowance the application uses. The application does not infer a rate-limit window from a model listing or assume that a positive daily allowance overrides a later HTTP 429.

### Why the adapter does not enumerate upstream endpoints

OpenRouter's per-model endpoint listing API documents a 403 response stating that only management keys can perform that operation. AI Orchestrator does not request or store this higher-privilege credential. Instead, it accepts only a pinned \`:free\` model variant with an all-zero published model price map, which OpenRouter documents as unbilled. The application therefore delegates upstream-host selection to OpenRouter for that exact free variant; it does not claim to pin a specific upstream provider or inspect provider-specific endpoint prices. Requests set `provider.require_parameters=true`, so OpenRouter only routes to endpoints that support the parameters used by the chat request.

If OpenRouter's documented \`:free\` semantics or model price data change, the model is excluded until the adapter and policy are reviewed. A normal API key cannot be treated as proof of upstream-host identity.

## Dispatch and failure handling

The candidate catalog rechecks the Free-tier key flag, the daily allowance, model metadata, the account record and credential availability. Immediately before a cloud invocation, the normal last-mile coordinator:
- re-reads the exact connected account and checks its credential reference;
- probes the OS credential vault;
- refreshes provider health, which revalidates the key and refreshes the account-validation timestamp;
- re-fetches the exact model from the current model catalog;
- refreshes the account-wide free-model allowance and binds the fresh observation to the selected account/model;
- reevaluates the existing FreeOnly billing policy before calling the adapter.

The adapter repeats the account/key/quota/model checks immediately before submitting the chat-completions request. It sends the exact selected :free model ID. When used as fallback, it can only follow the exact local Ollama primary explicitly selected in the UI, after that primary passes current discovery and FreeOnly routing and its last-mile check proves a pre-dispatch transient failure. The selected fallback model is never replaced with another model. Session consent is rechecked at the last-mile dispatch boundary; revoking consent before provider invocation blocks the call. A request already submitted upstream cannot be recalled.

An OpenRouter HTTP 429 is a provider response, not a failover signal. The host can present its bounded Retry-After (or a conservative default) as a wait proposal. Only the user's explicit **Wait and retry** confirmation creates a DPAPI-protected cloud checkpoint. That checkpoint binds the exact account ID, opaque Credential Manager reference, exact model ID and structured text request; SQLite stores only a dependency ID containing the account ID and SHA-256 hashes of the model and credential reference. At the due time, a read-only probe checks current session consent, the same connected account and credential, official Free-tier key metadata, the exact model's zero-priced text catalog entry and fresh positive quota. The normal FreeOnly router and last-mile invocation gate recheck them again before the POST. If session consent is off at due time, the task moves to Needs Attention; after enabling consent, the user must explicitly requeue that exact consent-blocked wait. A second 429 or any indeterminate resumed dispatch moves to Needs Attention and is never automatically retried. Other errors are treated as potentially dispatched, so automatic failover does not retry them.

The adapter supports bounded text-only streaming. It does not support image input, file-upload APIs, tool execution, or paid fallback. Text attachments from chat are serialized into the user prompt and leave the machine with that prompt.

## Data handling and consent

OpenRouter is a cloud intermediary and selects the upstream host for the selected free model. The prompt, session transcript and included attachment content are sent to OpenRouter and may be processed by that upstream provider. Their retention, training, moderation and regional handling policies can differ. The app does not establish zero-data-retention status or enforce a particular upstream host's privacy policy.

Before enabling session consent, the separate fallback option, or confirming an OpenRouter retry, review OpenRouter's current privacy documentation and the applicable model/provider information. If the selected OpenRouter model is used as primary, fallback or one-time 429 retry, the user prompt, conversation transcript and attached text are sent to OpenRouter and may be processed by its chosen upstream host. The delayed retry checkpoint is DPAPI CurrentUser-protected, but it contains the prompt/context and opaque credential reference (not the raw API key). Session consent is not persisted; after an app restart the user must enable it again and explicitly requeue a cloud wait that was moved to Needs Attention. Do not send secrets, credentials, private source code or regulated data unless those disclosures are acceptable.

## Validation

Automated tests cover:
- read-only key and model discovery when connecting;
- encrypted-vault abstraction use and account metadata;
- Free-tier flag and daily allowance checks;
- exact account/model-bound verified quota evidence;
- exclusion of dynamic aliases and non-zero/malformed model price maps;
- rejection of stale/replaced account credential references;
- no inference call for paid/unknown accounts;
- exact model ID in the streaming payload and no model substitution.

CI does not own a real OpenRouter account or secret. Live account verification, provider availability, and the accuracy of upstream data-handling disclosures remain external integration validation tasks.
