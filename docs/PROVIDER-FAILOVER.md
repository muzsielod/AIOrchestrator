# Runtime provider failover safety

## Scope of this milestone

The runtime can execute a ranked routing plan's automatic candidates. For Chat & tasks, PR #50 adds one narrowly scoped local-to-cloud path: only after the user separately enables the OpenRouter fallback option and selects one exact OpenRouter `:free` model may that candidate follow the exact selected local Ollama primary. The normal router remains the authority for candidate eligibility and billing classification; the invocation coordinator rechecks each candidate immediately before dispatch.

Only routes that the billing evaluator classified as AllowedFree appear in the automatic list. A cloud candidate must be bound to its exact connected account, have a fresh account validation, and pass the same account/entitlement/billing checks at the last-mile invocation gate. Limited free-tier models additionally require fresh positive quota evidence bound to the exact account, provider, and model. Paid, unknown-cost, estimated-quota, exhausted-quota, stale-evidence, disabled, unhealthy, or credential-unavailable candidates are not automatic fallbacks.

Local endpoints are explicitly identified as local candidates and remain separate from cloud-account evidence. The registered IAiProvider adapter must independently declare a local execution origin; connected cloud adapters default to non-local, and a mismatch between candidate and adapter stops invocation. Session cloud consent alone never enables fallback. The chat host supplies exactly one fallback provider/model pair from the UI selection; the candidate catalog must still expose it under the session consent and positive quota gates. That same session consent is re-read immediately before the provider adapter is invoked, so revocation after candidate discovery still blocks a pending cloud call. Generic local task calls exclude connected-account candidates unless the caller provides an exact provider/model selection. No fallback is inferred from model-name similarity.

Immediately before dispatch, the coordinator reloads the persisted connected account and checks that its provider, authentication kind, and opaque secret reference still match the candidate. It also requires the adapter to advertise the account's exact authentication method with official HTTPS documentation. It then asks a read-only credential-availability probe to verify the current OS-vault secret, refreshes provider health, and re-reads the exact model's read-only catalog descriptor. The current model must still exist, support text input/output, and not have regressed from the planned capabilities; its latest cost classification replaces the planned descriptor before billing evaluation. Account-store failures, missing credentials, account changes, or probe failures stop the invocation. The default secret-store probe deliberately denies externally managed Official CLI references; those require a separate provider-specific verifier.

## Dispatch classification

Every adapter that wants automatic failover must use ProviderInvocationException and make a conservative dispatch classification:

- NotDispatched + Transient: the adapter can prove it did not send the inference request. The coordinator may try the next verified-free candidate. The last-mile read-only health preflight also classifies a positively Unavailable local Ollama endpoint as NotDispatched + Transient, because no inference request has been submitted.
- MayHaveBeenDispatched: the request may have reached the provider. Stop; do not retry or fail over.
- ResponseReceived: the provider returned an application/HTTP response. Stop unless the response is an explicit rate-limit response handled as a deferral.
- Unclassified exceptions stop execution. Unknown behavior is never treated as proof that no request was sent.

A provider timeout, connection reset, HTTP 5xx, malformed response, or error after streaming has begun is not by itself proof that the provider did not process the request. The coordinator does not retry those outcomes. A cloud candidate is not used when the local primary is missing from discovery or already ineligible during planning: the primary must first be present in the FreeOnly automatic list. This prevents a stale model selection or general provider outage from becoming implicit cloud permission.

The coordinator also refuses fallback after any output chunk has been emitted. This prevents mixing partial output from one provider with output from another.

## Rate limits and deferral

An explicit HTTP 429 is not an immediate failover signal. The adapter returns FailureKind.RateLimited with DispatchState.ResponseReceived and, when provided, a bounded Retry-After delay.

A local Ollama 429 is converted into a host-owned wait suggestion; the application creates a protected checkpoint and asks the user to confirm scheduling. The checkpoint stores the original local primary only and resumed work stays local-only; the chat's optional fallback model is not persisted or replayed. An OpenRouter 429 never advances immediately to another provider. The host may offer one separately user-confirmed wait proposal bound to the exact cloud account, credential reference and model. The cloud checkpoint is DPAPI-protected and stores the original structured request; SQLite contains only an opaque checkpoint reference and a dependency identifier with account ID and SHA-256 hashes. At the due time, the probe requires current session consent and revalidates the same account/key, exact :free model and fresh positive quota. The executor then re-enters FreeOnly routing and the last-mile invocation gate with the exact account/model pair. If consent is missing, the wait moves to Needs Attention; only after re-enabling consent may the user explicitly requeue that specific state. A second 429, ambiguous dispatch or any failure after the at-most-once resume claim is terminal for automatic retry. Neither kind of 429 advances immediately to another provider, and model output cannot schedule a retry by itself.

## Current provider availability

The shared failover mechanism is adapter-agnostic. The current desktop runtime registers Ollama as its local inference provider and OpenRouter as an account-bound cloud adapter; OpenRouter is reachable only through the explicit chat primary/fallback selection described above. OpenAI, Anthropic and DeepSeek connections provide read-only model discovery or diagnostics, not generic inference adapters. Gemini generation remains outside this router, one-use approval-gated, and Unknown cost.

OpenRouter is the only cloud fallback currently enabled, and only through the explicit chat fallback control described above. OpenAI, Anthropic, DeepSeek and Gemini are not generic inference fallback candidates; their separate diagnostic or approval-gated routes remain outside this path. Any broader cloud fallback requires its own provider-specific account, entitlement, billing, price, quota, credential, privacy and dispatch review. This feature does not change billing settings, create credits, infer free entitlement, or bypass Gemini/OpenAI approval.

## Test coverage

Mocked tests cover proven pre-dispatch fallback, local health-preflight failover, exact explicit fallback pairs, refusal to use a fallback without an eligible primary, actual-route reporting, ambiguous post-dispatch stop, HTTP 429 manual deferral, no fallback after partial output, unclassified-failure stop, and exclusion of paid/unknown candidates. Account and quota policy tests exercise only deterministic in-memory evidence.
