# GitHub Copilot quota observation

The official Microsoft Copilot SDK exposes the account-level `account.getQuota` RPC. The .NET SDK surface is `client.Rpc.Account.GetQuotaAsync()`; quota snapshots include the `premium_interactions` key and report entitlement, used requests, remaining percentage, and reset date when available.

AIOrchestrator's `GitHubCopilotQuotaReader` uses `CopilotClientMode.Empty` and calls only this quota RPC. It does not create an assistant session, send a prompt, execute tools, or request model output.

## Critical billing boundary

A positive remaining premium-interaction quota is **not** sufficient to authorize a request. The quota response does not prove that GitHub's additional paid usage setting is disabled, and the quota observation can become stale between preflight and execution.

Therefore this adapter always returns `InferenceAuthorized = false`. It is an informational preflight component only. Copilot inference remains blocked until a separate, authoritative check can establish all of the following immediately before a request:

- The account is on an eligible free entitlement.
- Remaining included quota is positive and the observation is fresh.
- Additional paid usage / overage is disabled.
- The selected model is permitted by that plan.
- The request cannot silently switch to a paid model or route.

If any item is unknown, the request must be denied in FreeOnly mode and paused for explicit approval in FreeFirst mode. Do not treat a quota lookup failure as quota exhaustion or as permission to proceed.

## SDK pin

The infrastructure project pins `Microsoft.Copilot.SDK` to version `2.0.4`. The SDK and its local Copilot runtime must be reviewed and updated together. The adapter intentionally does not use `CodingAgent` mode because this application must own tool execution and approval.

## References

- Microsoft Copilot SDK usage and billing: https://github.com/microsoft/copilot-sdk/blob/main/docs/features/usage-and-billing.md
- Microsoft Copilot SDK authentication: https://github.com/microsoft/copilot-sdk/blob/main/docs/auth/authenticate.md
- GitHub Copilot usage limits: https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/usage-limits
