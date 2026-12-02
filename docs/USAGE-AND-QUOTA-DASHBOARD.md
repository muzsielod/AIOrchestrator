# Provider usage and quota confidence dashboard

The Usage & quotas page presents read-only observations separately from routing authorization.

## GitHub Copilot

The user-triggered refresh calls the official Copilot SDK account quota RPC through `GitHubCopilotQuotaReader`. It reads only the `premium_interactions` snapshot and reports entitlement, used requests, remaining requests/percentage, and reset date when available. It does not create a session, send a prompt, invoke a model, or execute tools.

A positive snapshot does not prove that additional paid usage or overages are disabled. The observation can become stale, and it does not establish model eligibility. The UI therefore always labels inference authorization **NO**. Quota errors and missing snapshots are shown as Unknown, never as permission to proceed.

## Gemini Developer API

The page explicitly reports quota confidence as Unknown. The account-bound diagnostic resolves the connected Gemini API key to its actual Google Cloud owner project, reads Cloud Billing for that exact project, lists effective quota buckets through Service Usage, and queries recent `serviceruntime` rate-usage samples through Cloud Monitoring. Service Usage buckets can contain model dimensions and effective configured limits; these are ceilings, not remaining quota. The Cloud Monitoring rate-usage series are project/quota-metric observations and do not expose a documented model dimension, so the app does not match those samples to an individual model bucket, calculate remaining per-model quota, or interpret missing samples as zero. Samples may be delayed by up to four minutes. The Google Cloud connection needs the read-only `monitoring.read` OAuth scope and `monitoring.timeSeries.list` IAM permission; reconnect an existing account after upgrading to grant the new scope. Gemini Free-tier entitlement and exact model pricing are still unverified, Google AI Studio remains the place to inspect active RPM/TPM/RPD limits, and Gemini remains unavailable to FreeOnly/automatic routing.

## Local Ollama

Cloud quota is not applicable. Local inference avoids provider API charges but still consumes local hardware, electricity and storage, and model licensing terms apply.

## Routing invariant

This dashboard is informational only. It does not update provider entitlement, billing state, model cost class, quota confidence used by routing, or inference authorization. FreeOnly and the last-mile invocation gate remain authoritative. No paid fallback, trial, credit, or overage is enabled by a quota observation.
