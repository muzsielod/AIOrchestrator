# Provider account eligibility and free-first policy

## Scope

Every provider-hosted routing candidate must be bound to the exact connected account used for the request. The router and the last-mile invocation coordinator apply the same billing evaluator; a candidate cannot become an automatic free route solely because its model descriptor says FreeVerified.

Local endpoints are represented separately and do not require a cloud provider account. The current local Ollama catalog is the only runtime producer of LocalEndpoint candidates. A future cloud adapter must use ConnectedAccount and attach its account record. Candidate origin is also checked against the registered IAiProvider adapter: only the trusted local adapter may declare itself local; cloud adapters default to connected-account execution.

## Free route requirements

A connected-account route is eligible for FreeOnly only when all of the following hold:

- Account provider and selected model provider match.
- Account state is Connected and an OS-vault credential is available.
- Account validation timestamp exists, is not in the future, and is no older than 24 hours.
- Entitlement is explicitly Free. Unknown, Paid, and Trial entitlements are denied.
- Billing state is known and not Blocked.
- Model is positively classified as FreeVerified, or is FreeTierWithLimits with a safe billing state and fresh, positive, verified quota evidence.

A FreeVerified model does not require a separate quota observation, but it still requires a connected account with explicit Free entitlement and known billing state. A known PayAsYouGo billing profile is permitted only because that exact model is independently classified as verified free; the model adapter is responsible for that classification.

## Limited free-tier quota evidence

For FreeTierWithLimits, PayAsYouGo billing is denied even when the provider exposes a nominal free tier. Allowed billing states are FreeAllowance, NoBillingMethod, or SpendingDisabled.

Quota evidence is a structured observation bound to:

- Exact provider account ID.
- Exact provider ID and model ID.
- Remaining quota and Verified confidence.
- Observation timestamp no older than five minutes.
- An absolute HTTPS evidence-source URI without embedded user information.
- An explicit provider-adapter assertion that the quota endpoint is officially documented.

The routing candidate's quota value and confidence must match the bound evidence. The provider adapter must set the documented-source assertion only for the provider's official quota endpoint; HTTPS alone is not proof of provenance. The provider adapter must set the documented-source assertion only for the provider's official quota endpoint; HTTPS alone is not proof of provenance. Missing, estimated, exhausted, stale, future-dated, mismatched, undocumented, or malformed evidence is never classified as free. A positive quota observation from another account or model cannot be reused.

## Authentication and evidence policy

An authentication method is accepted only if the provider adapter declares that exact method, marks it officially documented, and supplies an absolute HTTPS documentation URI without embedded user information. The last-mile coordinator enforces this contract against the registered provider adapter before dispatch. This is a policy check, not an OAuth implementation.

Authentication success, model-list visibility, a positive balance, or a quota RPC by itself does not establish a free entitlement or disabled overages. Provider adapters must obtain each required signal from authoritative, provider-supported sources. Do not add password collection, browser-cookie import, login-page scraping, or undocumented subscription-token extraction.

## Approval and fail-closed behavior

Unknown or paid entitlement, unknown billing, uncertain free-tier quota, or pay-as-you-go free-tier use cannot enter automatic fallback. Under AskBeforePaid, eligible connected candidates may be listed as approval-required proposals; they remain outside automatic execution and require a separate exact operation approval. Account mismatch, stale identity validation, blocked billing, invalid quota binding, and malformed evidence are denied rather than approval-bypassed.

The last-mile invocation coordinator reloads the account from the provider-account store, rejects changed account/credential references, checks the current credential through a read-only probe, refreshes provider health and the exact model's cost/capability descriptor, and then re-evaluates billing eligibility immediately before every provider attempt. The generic secret-store probe denies externally managed Official CLI credentials until a provider-specific read-only verifier is supplied. No paid fallback, trial activation, credit purchase, or overage setting is changed by this policy.
