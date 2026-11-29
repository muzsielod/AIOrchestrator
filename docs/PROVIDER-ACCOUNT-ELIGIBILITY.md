# Provider account eligibility and free-first policy

## Scope of this milestone

This change establishes provider-neutral eligibility checks before implementing any provider-specific OAuth/device flow or cloud API adapter. It does not initiate authentication, open a browser, exchange tokens, call provider APIs, activate trials, or incur usage charges.

## Free route requirements

A free-only route is eligible only when all of the following hold:

- Account provider and selected model provider match.
- Account state is Connected and an OS-vault credential is available.
- Account validation timestamp exists and is no older than 24 hours.
- Entitlement is explicitly Free. Unknown, Paid, and Trial entitlements are denied.
- Billing state is known and not Blocked.
- Model is positively classified as FreeVerified, or is FreeTierWithLimits with a safe billing state and a positive, verified remaining quota.

For a limited free tier, PayAsYouGo billing is denied even when the provider exposes a nominal free tier. Estimated or unknown quota is not treated as available. Paid and unknown-cost model classes are denied.

A model classified FreeVerified may be used with a known PayAsYouGo billing profile only because the model's cost class is independently asserted as verified free; account entitlement must still be Free. The model adapter and its evidence remain responsible for the correctness and freshness of that classification.

## Authentication method policy

An authentication method is accepted only if the provider adapter declares that exact method, marks it officially documented, and supplies an absolute HTTPS documentation URI without embedded user information. This is a policy check, not an OAuth implementation. Do not add password collection, browser-cookie import, login-page scraping, or undocumented subscription-token extraction.

## Fail-closed behavior

Any missing, stale, contradictory, or unknown account entitlement/billing/quota evidence denies free-route eligibility. This policy does not grant paid fallback permission. Existing invocation approval and billing gates remain mandatory.
