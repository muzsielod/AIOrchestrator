# Runtime provider failover safety

## Scope of this milestone

The runtime can execute a ranked routing plan's automatic candidates. The router remains the authority for candidate eligibility and billing classification; the invocation coordinator rechecks each candidate immediately before dispatch.

Only routes that the billing evaluator classified as AllowedFree appear in the automatic list. A cloud candidate must be bound to its exact connected account, have a fresh account validation, and pass the same account/entitlement/billing checks at the last-mile invocation gate. Limited free-tier models additionally require fresh positive quota evidence bound to the exact account, provider, and model. Paid, unknown-cost, estimated-quota, exhausted-quota, stale-evidence, disabled, unhealthy, or credential-unavailable candidates are not automatic fallbacks.

Local endpoints are explicitly identified as local candidates and remain separate from cloud-account evidence. The registered IAiProvider adapter must independently declare a local execution origin; connected cloud adapters default to non-local, and a mismatch between candidate and adapter stops invocation.

Immediately before dispatch, the coordinator reloads the persisted connected account and checks that its provider, authentication kind, and opaque secret reference still match the candidate. It also requires the adapter to advertise the account's exact authentication method with official HTTPS documentation. It then asks a read-only credential-availability probe to verify the current OS-vault secret, refreshes provider health, and re-reads the exact model's read-only catalog descriptor. The current model must still exist, support text input/output, and not have regressed from the planned capabilities; its latest cost classification replaces the planned descriptor before billing evaluation. Account-store failures, missing credentials, account changes, or probe failures stop the invocation. The default secret-store probe deliberately denies externally managed Official CLI references; those require a separate provider-specific verifier.

## Dispatch classification

Every adapter that wants automatic failover must use ProviderInvocationException and make a conservative dispatch classification:

- NotDispatched + Transient: the adapter can prove it did not send the inference request. The coordinator may try the next verified-free candidate.
- MayHaveBeenDispatched: the request may have reached the provider. Stop; do not retry or fail over.
- ResponseReceived: the provider returned an application/HTTP response. Stop unless the response is an explicit rate-limit response handled as a deferral.
- Unclassified exceptions stop execution. Unknown behavior is never treated as proof that no request was sent.

A provider timeout, connection reset, HTTP 5xx, malformed response, or error after streaming has begun is not by itself proof that the provider did not process the request. The coordinator does not retry those outcomes.

The coordinator also refuses fallback after any output chunk has been emitted. This prevents mixing partial output from one provider with output from another.

## Rate limits and deferral

An explicit HTTP 429 is not an immediate failover signal. The adapter returns FailureKind.RateLimited with DispatchState.ResponseReceived and, when provided, a bounded Retry-After delay.

The chat layer converts this into a host-owned wait suggestion. The application creates a protected checkpoint and asks the user to confirm scheduling. A model or provider response cannot schedule a retry by itself. The existing worker rechecks the local model before replay and forces the replay through FreeOnly routing.

## Current provider availability

The shared failover mechanism is adapter-agnostic, but the current desktop runtime registers Ollama as its generic inference provider. OpenAI, Anthropic and DeepSeek connections provide read-only model discovery or diagnostics, not generic inference adapters. Gemini generation remains outside this router, one-use approval-gated, and Unknown cost.

Consequently, no cloud provider is automatically eligible today. A future cloud adapter must implement IAiProvider, bind the correct credential/account, expose truthful capabilities and cost/quota evidence, establish free entitlement and safe billing state, and use the dispatch classification above. Until a route is positively verified free, it remains outside automatic failover. This feature does not change billing settings, create credits, infer free entitlement, or bypass Gemini/OpenAI approval.

## Test coverage

Mocked tests cover proven pre-dispatch fallback, ambiguous post-dispatch stop, HTTP 429 deferral, no fallback after partial output, unclassified-failure stop, and exclusion of paid/unknown candidates. Account and quota policy tests exercise only deterministic in-memory evidence.
