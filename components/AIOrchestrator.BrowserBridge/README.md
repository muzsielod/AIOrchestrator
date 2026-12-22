# AIOrchestrator Browser Bridge

Optional transport for consumer web-chat accounts that do not expose an approved API integration.

## Status

The desktop Settings and local transport integration are implemented on the isolated Browser Bridge branch. It is disabled by default. The ChatGPT DOM adapter remains a prototype and has not yet passed live browser compatibility or terms review.

## Components

- `browser-extension/`: Chromium Manifest V3 extension. It owns provider tabs and interacts with the visible, authenticated website UI.
- `native-host/`: Windows Native Messaging host launched by the browser. It validates and forwards framed messages between the extension and the desktop application's local bridge endpoint.
- Desktop integration: an opt-in named-pipe server and a manually selected ChatGPT chat route. Configuration and enable/disable controls live only under Settings; no Browser Bridge control is added to the main workspace.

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

1. The desktop app sends a typed request to its current-user-only local named pipe.
2. The extension receives it through the Native Messaging host.
3. The extension opens or reuses the explicitly mapped provider tab.
4. The provider adapter fills the visible composer and submits through the normal UI.
5. The adapter waits for a completed assistant response and returns the extracted text plus status.
6. The desktop app parses the existing chat response envelope for display. Browser-session output is never used to infer tool calls, file edits, approvals, or scheduled retries.

## Current implementation boundary

Current scope: Windows named-pipe transport, Native Messaging host registration for Chrome and Edge, Settings-only activation, installer packaging, and a manually selected ChatGPT model entry. The extension ID is pinned through the manifest public key and verified before native-host registration. Remaining validation: Windows CI build/installer run, live ChatGPT sign-in and selector testing, response-completion testing, and provider terms review. No automatic routing or fallback is enabled.
