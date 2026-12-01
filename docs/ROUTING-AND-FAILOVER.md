# Free-first routing plans

## Scope

The core router can produce a deterministic routing plan from provider candidates supplied by an inventory/discovery layer. A plan separates:

- Automatic fallback candidates: only routes whose billing policy evaluation is AllowedFree.
- Approval-required candidates: paid or uncertain-cost routes that may be proposed only under AskBeforePaid; they are not eligible for automatic fallback.
- Rejected candidates: candidates that fail health, credential, user-enabled, task-capability, quota, or policy checks.

The automatic fallback list is ordered deterministically: verified-free model class, free-tier model class with verified positive quota, descending remaining quota, then provider/model identifier. The same router selection method now selects the first automatic route, and only considers an approval-required proposal when no automatic route exists and the policy is AskBeforePaid.

## Billing rules

- FreeOnly includes only FreeVerified, or FreeTierWithLimits with verified positive quota.
- Unknown and paid candidates are denied under FreeOnly.
- AskBeforePaid keeps paid and unknown-cost candidates in a separate approval-only collection. The plan does not invoke them or treat them as free.
- UserConfiguredBudget remains fail-closed for paid/unknown candidates until a budget evaluator is implemented.
- Connection success, model-list visibility, and a positive DeepSeek balance are not free-entitlement evidence.
- Candidate health must be positively Available; unknown or degraded health is not eligible.
- Credentials must be present, the provider must be user-enabled, and declared model capabilities/context must fit the task.

## Current execution boundary

This change produces a routing plan only. The runtime currently registers local Ollama as an IAiProvider. Gemini's text-generation path remains a separate explicit one-use approval flow. OpenAI, Anthropic, and DeepSeek are currently read-only connection/catalog (and DeepSeek balance-diagnostic) integrations, not inference adapters; they therefore cannot enter the executable provider registry merely because their accounts are connected.

Automatic runtime fallback after transient/rate-limit failures is deliberately not implemented here. Streaming failures can occur after a provider has already received a request, so blindly retrying another route can duplicate billed work. A later transient-error milestone must distinguish safe pre-dispatch failures from ambiguous post-dispatch failures and must re-evaluate billing eligibility immediately before every attempted route.

## Validation

ProviderRoutingPlanTests verify the partition and order of automatic versus approval-only routes across FreeOnly, AskBeforePaid, and UserConfiguredBudget, plus health/credential exclusion and selection behavior. These tests use in-memory candidates only and do not call any provider.
