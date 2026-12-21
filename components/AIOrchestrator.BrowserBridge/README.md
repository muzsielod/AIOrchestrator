# AIOrchestrator Browser Bridge

Optional transport for consumer web-chat accounts that do not expose an approved API integration.

## Status

Scaffold / protocol design. This component is deliberately isolated from the desktop chat UI while the redesign in PR #68 is in progress. It is not enabled by default and is not yet a production-ready provider.

## Components

- `browser-extension/`: Chromium Manifest V3 extension. It owns provider tabs and interacts with the visible, authenticated website UI.
- `native-host/`: Windows Native Messaging host launched by the browser. It validates and forwards framed messages between the extension and the desktop application's local bridge endpoint.
- Desktop integration (follow-up): an opt-in transport registered with the existing provider pipeline. Its configuration and enable/disable control belong in Settings, never in the main Chat workspace.

## Design constraints

- Optional transport: no extension or browser dependency for Ollama, official APIs, or existing providers.
- Separate component and build/package boundary.
- No passwords, cookies, browser storage, session tokens, or credential extraction.
- No remote relay. Message content stays on the local machine and is sent only to the selected provider website.
- Strict provider-domain allowlist and minimal extension permissions.
- Use ordinary user-facing website controls; do not bypass CAPTCHAs, queues, rate limits, subscription checks, or other access controls.
- No automatic paid fallback, account upgrades, purchases, or hidden usage.
- Each provider adapter must be independently testable and may be disabled if the website's terms or interface do not permit reliable automation.
- New-chat and continue-chat are separate operations. Conversation IDs are local bridge IDs mapped to extension-owned tabs.
- Website DOM changes must fail closed with a visible diagnostic; never guess a send control or silently send to a different conversation.

## Message flow

1. The desktop app sends a typed request to its local bridge endpoint.
2. The extension receives it through the Native Messaging host.
3. The extension opens or reuses the explicitly mapped provider tab.
4. The provider adapter fills the visible composer and submits through the normal UI.
5. The adapter waits for a completed assistant response and returns the extracted text plus status.
6. The desktop app routes the response through its normal provider response path.

## Current implementation boundary

This initial commit defines the component boundary and extension protocol scaffold only. Desktop provider registration, Settings UI, named-pipe transport, provider-specific DOM adapters, packaging, and end-to-end tests are intentionally separate milestones so this work cannot destabilize the redesign.
