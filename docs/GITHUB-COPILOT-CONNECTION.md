# GitHub Copilot CLI account connection

## Supported authentication path

The first cloud-provider account connector delegates sign-in to GitHub's official Copilot CLI. GitHub documents the interactive OAuth browser flow and device-code flow; this implementation selects the browser flow:

`copilot login --web-flow`

The CLI owns the OAuth token and stores it in the operating-system credential store. On Windows, GitHub documents Windows Credential Manager and the service name `copilot-cli`. AI Orchestrator stores only the non-secret external reference `copilot-cli:default`; it never reads, copies, exports, or logs the token.

The runtime exposes the connection service only when `CreateForCurrentUser` receives the configured CLI executable path. The configured CLI executable path must be absolute. The process is started without a shell and with fixed arguments. Ambient `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, and `GITHUB_TOKEN` values are removed from the child process so they cannot silently override the account explicitly authorized by the user. CLI output is forwarded only to the caller's transient UI progress callback and is not written to operational logs; token-shaped strings are redacted.

## Critical billing boundary

This PR implements account authentication and non-secret account metadata only. It does not start a Copilot SDK session, list models, send prompts, consume AI credits, or enable inference.

Authentication success is not proof of a free plan, a remaining allowance, or a zero-dollar route. The account is deliberately persisted with `EntitlementState.Unknown` and `BillingState.Unknown`. The free-route eligibility policy therefore rejects it until entitlement and quota are positively established.

GitHub's current Copilot billing documentation states that Copilot Free has a monthly AI-credit allowance, Copilot CLI and third-party coding agents consume AI credits, and users may pay for additional usage after included credits are exhausted. The SDK's interactive signed-in-user authentication requires a Copilot subscription. The application must therefore verify the current account plan, remaining included credits, and absence of paid additional-usage authorization before enabling any Copilot inference. If that cannot be established from an authoritative source, the route remains blocked.

## Deliberate limitations

- One active CLI-managed account is represented by the CLI's default credential profile; multi-account selection is not exposed by this connector yet.
- Disconnect/revoke is not implemented here. Use the official Copilot CLI logout command and GitHub's OAuth authorization settings to revoke access.
- The application does not automate the provider's login page or handle passwords.
- The Copilot SDK adapter and quota preflight are separate follow-up work. No inference path is registered by this PR.

## Official references

- [Authenticating GitHub Copilot CLI](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli)
- [GitHub Copilot SDK authentication](https://docs.github.com/en/copilot/how-tos/copilot-sdk/auth/authenticate)
- [Copilot AI credits and usage-based billing](https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/billing)
- [Monitoring AI credits usage](https://docs.github.com/en/copilot/how-tos/manage-and-track-spending/monitor-ai-usage)
