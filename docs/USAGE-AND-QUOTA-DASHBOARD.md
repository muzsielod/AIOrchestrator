# Provider usage and quota confidence dashboard

The Usage & quotas page presents read-only observations separately from routing authorization.

## GitHub Copilot

The user-triggered refresh calls the official Copilot SDK account quota RPC through `GitHubCopilotQuotaReader`. It reads only the `premium_interactions` snapshot and reports entitlement, used requests, remaining requests/percentage, and reset date when available. It does not create a session, send a prompt, invoke a model, or execute tools.

A positive snapshot does not prove that additional paid usage or overages are disabled. The observation can become stale, and it does not establish model eligibility. The UI therefore always labels inference authorization **NO**. Quota errors and missing snapshots are shown as Unknown, never as permission to proceed.

## Gemini Developer API

The page explicitly reports quota confidence as Unknown. The read-only project diagnostic resolves the connected Gemini API key to its Google Cloud owner project through Google's API Keys lookup API, then reads Cloud Billing status for that exact project. This proves project binding and same-project billing state only; it does not establish Gemini Free-tier entitlement, exact model pricing, or remaining per-model allowance. Gemini's active RPM/TPM/RPD limits remain sourced from Google AI Studio. Generic Cloud Monitoring quota telemetry is not guaranteed for every API and is not treated as model-specific Gemini Free-tier evidence.

## Local Ollama

Cloud quota is not applicable. Local inference avoids provider API charges but still consumes local hardware, electricity and storage, and model licensing terms apply.

## Routing invariant

This dashboard is informational only. It does not update provider entitlement, billing state, model cost class, quota confidence used by routing, or inference authorization. FreeOnly and the last-mile invocation gate remain authoritative. No paid fallback, trial, credit, or overage is enabled by a quota observation.
