# AIOrchestrator Browser Bridge

Optional, separately packaged local transport between AIOrchestrator and a Chromium extension.

## Current status

The Windows named-pipe server, Native Messaging host, per-user browser registration, Settings-only activation, and installer packaging are implemented. The extension currently performs only a local connection handshake, initiated by clicking Connect in its toolbar popup. **No consumer web-chat provider adapter is enabled.** No prompt is sent to any provider website, no provider output is extracted, and no Browser Bridge model is exposed in the Chat selector.

This restriction is intentional. The initial ChatGPT prototype was removed after reviewing the current provider terms. Provider-specific automation will be added only when the provider explicitly permits automated browser interaction and output extraction, or grants written permission.

## Components

- `browser-extension/`: Minimal Chromium Manifest V3 extension. It requests only Native Messaging and connects to the local host.
- `native-host/`: Windows Native Messaging host. It forwards bounded, length-prefixed JSON frames between the browser and the desktop's local named pipe.
- `src/AIOrchestrator.Infrastructure/BrowserBridge/`: Desktop named-pipe server, settings persistence, extension identity validation, and Chrome/Edge Native Messaging registration.
- Settings UI: Optional activation lives under Settings, never in the main Chat workspace.

## Design constraints

- Optional transport; existing local models and official API integrations do not depend on it.
- No passwords, cookies, browser profile data, session tokens, or credential extraction.
- No remote relay.
- The extension has no provider host permissions or content scripts in the current build.
- One browser Native Messaging host client is accepted at a time.
- No automatic provider routing, paid fallback, retries, or website actions.
- Do not bypass CAPTCHAs, queues, rate limits, subscription checks, robots directives, or other access controls.
- A provider adapter requires a documented terms-and-permissions review before it can be enabled.

## Local connection flow

1. The user loads the unpacked extension from the installed Browser Bridge folder.
2. The user enables Browser Bridge in Settings.
3. AIOrchestrator registers the pinned extension ID in the current user's Chrome and Edge Native Messaging registry locations.
4. The extension connects to the Native Messaging host.
5. The host connects to the desktop's current-user-only named pipe and forwards a protocol handshake.
6. AIOrchestrator displays the local transport connection status.

## Provider adapter gate

See [BROWSER-BRIDGE-PROVIDER-POLICY.md](../../docs/BROWSER-BRIDGE-PROVIDER-POLICY.md). No adapter should be added until the required provider permission, usage limits, and data handling conditions have been verified.
