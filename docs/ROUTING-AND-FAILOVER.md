# Free-first routing plans

## Scope

The core router produces a deterministic routing plan from provider candidates supplied by an inventory/discovery layer. A plan separates:

- Automatic fallback candidates: only routes whose billing policy evaluation is AllowedFree.
- Approval-required candidates: paid or uncertain-cost routes that may be proposed only under AskBeforePaid; they are not eligible for automatic fallback.
- Rejected candidates: candidates that fail health, credential, user-enabled, task-capability, account, quota, or policy checks.

LocalEndpoint candidates are explicitly marked as local and do not carry a cloud account. ConnectedAccount candidates must carry the provider account used for the request. The invocation coordinator also compares the candidate origin with the registered IAiProvider adapter's execution-origin declaration; a candidate cannot self-label a cloud adapter as local. The provider account ID and model provider ID are checked by the shared free-route policy.

## Billing rules

- A cloud model classified FreeVerified is not sufficient on its own. Its connected account must be current, explicitly Free, and have a known non-blocked billing state.
- FreeTierWithLimits requires a safe billing state and positive, Verified quota evidence bound to the exact account/provider/model. The observation must be from an absolute HTTPS source and no older than five minutes.
- Account validation must be no older than 24 hours and the credential must still be available.
- Unknown and paid candidates are denied under FreeOnly.
- AskBeforePaid keeps paid and uncertain-cost candidates in a separate approval-only collection. The plan does not invoke them or treat them as free.
- UserConfiguredBudget remains fail-closed for paid/unknown candidates until a budget evaluator is implemented.
- Connection success, model-list visibility, and a positive DeepSeek balance are not free-entitlement evidence.
- Candidate health must be positively Available; unknown or degraded health is not eligible.
- Credentials must be present, the provider must be user-enabled, and declared model capabilities/context must fit the task. Connected-account authentication must be explicitly advertised by the registered adapter with an official HTTPS documentation reference.

The same BillingPolicyEvaluator is used by DefaultProviderRouter and ProviderInvocationCoordinator. The last-mile coordinator reloads the account record, checks that the account identity and credential reference still match the planned candidate, probes the current OS-vault credential, refreshes provider health and the exact model's cost/capability descriptor, and repeats account/billing/quota checks immediately before dispatch. A stale plan cannot authorize a request after the account disconnects, a key is removed/replaced, or quota evidence expires. External Official CLI credentials remain unavailable to generic routing until a provider-specific read-only credential probe exists.

## Current execution boundary

The generic chat runtime registers local Ollama and the account-bound OpenRouter adapter. Gemini text generation remains a separate explicit one-use approval flow. OpenAI, Anthropic, and DeepSeek are connection/catalog or diagnostic integrations, not generic inference adapters; they cannot enter executable routing merely because their accounts are connected.

Automatic cloud fallback is limited to the explicit Chat & tasks policy in PR #50: session cloud consent plus a separate default-off fallback checkbox and one exact selected OpenRouter `:free` model, paired only with the user's exact local Ollama primary. Both primary and fallback must appear in the current FreeOnly automatic candidate list, and the primary must be positively eligible before dispatch begins. Session consent is rechecked immediately before cloud adapter invocation. Generic local task calls exclude connected-account candidates unless an exact provider/model pair was selected. The coordinator can advance only after a proven local pre-dispatch transient failure and before any output. An already missing/ineligible primary, ambiguous dispatch, partial output, HTTP 429 or unclassified failure does not trigger provider switching. Local checkpoint replay and collaborative roles are pinned to Ollama and do not inherit this fallback option. Broader automatic cloud routing remains disabled. Any additional cloud adapter must implement IAiProvider, bind the correct credential/account, provide authoritative entitlement and billing evidence, supply model-specific quota evidence where required, expose truthful capabilities and cost classification, and use the dispatch classification in PROVIDER-FAILOVER.md.

## Validation

ProviderRoutingPlanTests verify the partition and order of automatic versus approval-only routes across FreeOnly, AskBeforePaid, and UserConfiguredBudget. BillingPolicyEvaluatorTests and FreeRouteAccountPolicyTests verify account/model binding, entitlement, billing state, quota source, quota freshness, positive quota, and fail-closed behavior. Tests use in-memory accounts and mocked evidence; they do not call provider APIs.
