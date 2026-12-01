# Anthropic API connection: read-only milestone

## Scope

AI Orchestrator can connect a user-supplied, workspace-scoped Anthropic Developer API key, store it in Windows Credential Manager, and list the model catalog returned by Anthropic's official API.

This milestone is intentionally limited to authenticated, read-only GET requests to https://api.anthropic.com/v1/models. The client follows the provider's cursor pagination with a five-page and 5,000-model safety cap. It displays the model identifier, display name, creation date, lifecycle state, and retirement date when returned.

It does not make a Messages API, token-counting, batch, embeddings, or other inference/billing request. The Anthropic catalog client is not registered in the runtime provider registry and cannot be selected by chat routing.

## Billing and entitlement

Claude app subscriptions and Claude API usage are distinct. Anthropic bills standard Claude API and playground usage through prepaid Console usage credits; some paid Claude plans may include monthly API credits when the eligible plan is linked to a Console organization. A connected API key does not prove eligibility for those credits, a remaining balance, no-cost access, or a particular model price.

AI Orchestrator stores both entitlement and billing state as Unknown. The Models API is a catalog endpoint; it does not report account credit balances, billing settings, organization spend limits, or model prices.

This milestone does not create an API key, add a payment method, purchase credits, claim plan credits, enable automatic recharge, change spend controls, or send model prompts. Review the current Console billing and credit balance before enabling any future inference integration.

## Setup

1. In the Claude Console, create a Developer API key scoped to a single workspace.
2. In AI Orchestrator, open **Providers**.
3. Paste the key into the Anthropic API password field and select **Connect and list models**.
4. The key is validated only with cursor-paginated GET /v1/models requests and then stored in Windows Credential Manager.
5. The displayed catalog is informational. Pricing, account credits, inference eligibility, and free entitlement remain unknown.

Organization-scoped keys that require the anthropic-workspace-id header are not supported in this milestone; use a workspace-scoped key.

The application clears the password field after the connection attempt. The key is never written to SQLite, logs, or the model catalog.

## Security and operational boundaries

- Use a workspace-scoped Developer API key with the minimum permissions supported by the Console.
- Do not paste the key into chat prompts, repository files, issue comments, screenshots, or logs.
- The API key is sent only in the HTTP Authorization bearer header to api.anthropic.com; it is not placed in the URL or request body.
- Requests include Anthropic's documented anthropic-version: 2026-10-21 header.
- Redirects are disabled so the credential is not forwarded to a different origin.
- Model-list responses and pagination are bounded and parsed as untrusted input.
- No retry is performed after a transport or HTTP failure.
- Disconnect removes the local credential and account metadata. It does not revoke the key in the Claude Console; revoke it separately if needed.

## Official documentation

- List Models API: https://platform.claude.com/docs/en/api/models/list
- API authentication: https://platform.claude.com/docs/en/api/overview
- API versioning: https://platform.claude.com/docs/en/api/versioning
- Developer API keys: https://platform.claude.com/docs/en/manage-claude/api-keys
- API billing and monthly credits: https://support.claude.com/en/articles/8977456-how-do-i-pay-for-my-claude-api-usage
