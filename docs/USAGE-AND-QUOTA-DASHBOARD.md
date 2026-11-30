# Provider usage and quota confidence dashboard

The Usage & quotas page presents read-only observations separately from routing authorization.

## GitHub Copilot

The user-triggered refresh calls the official Copilot SDK account quota RPC through `GitHubCopilotQuotaReader`. It reads only the `premium_interactions` snapshot and reports entitlement, used requests, remaining requests/percentage, and reset date when available. It does not create a session, send a prompt, invoke a model, or execute tools.

A positive snapshot does not prove that additional paid usage or overages are disabled. The observation can become stale, and it does not establish model eligibility. The UI therefore always labels inference authorization **NO**. Quota errors and missing snapshots are shown as Unknown, never as permission to proceed.

## Gemini Developer API

The page explicitly reports quota confidence as Unknown. The current integration has no verified reader for the actual per-project/per-model Gemini Developer API limits and remaining allowance. Consult the active limits in Google AI Studio. The separate Cloud Billing diagnostic does not establish API-key project binding, free-tier entitlement, model price, or remaining quota.

## Local Ollama

Cloud quota is not applicable. Local inference avoids provider API charges but still consumes local hardware, electricity and storage, and model licensing terms apply.

## Routing invariant

This dashboard is informational only. It does not update provider entitlement, billing state, model cost class, quota confidence used by routing, or inference authorization. FreeOnly and the last-mile invocation gate remain authoritative. No paid fallback, trial, credit, or overage is enabled by a quota observation.
