# Browser Bridge setup and operation

Browser Bridge is an optional local transport between AIOrchestrator and a Chromium extension. It is separate from API providers and disabled by default.

## Current support

- Chrome and Edge Native Messaging registration is written per-user under `HKCU`.
- The extension performs a local protocol handshake only, after the user clicks Connect in its popup. One browser connection is accepted at a time.
- **No consumer web-chat provider adapter is enabled.** No prompts are sent to ChatGPT, Claude, Gemini, Copilot, Perplexity, or any other provider website.
- No Browser Bridge model appears in the main Chat model selector.
- Existing Ollama and official API integrations are unaffected.

Provider-specific automation is gated on current terms and explicit permission. See [Browser Bridge provider policy review](BROWSER-BRIDGE-PROVIDER-POLICY.md).

## First-time transport setup

1. Install AI Orchestrator using the Windows installer that includes the `BrowserBridge` folder.
2. Open **Settings → Browser Bridge**.
3. Choose **Open extension folder**.
4. In Chrome open `chrome://extensions`; in Edge open `edge://extensions`.
5. Enable Developer mode and choose **Load unpacked**.
6. Select the extension folder opened from AI Orchestrator.
7. Confirm that the browser displays the pinned extension ID shown in AI Orchestrator Settings.
8. Select **Enable optional Browser Bridge transport**, acknowledge that this enables only the local transport, then choose **Save and enable**.
9. Open the extension's toolbar popup and click **Connect to AIOrchestrator**.
10. Refresh the connection status in AIOrchestrator. The extension connects only after this explicit user action. If the desktop app restarts or the connection is lost, click Connect again.

The extension's public manifest key pins its ID so Chrome and Edge use the same Native Messaging origin. The application rejects a different extension ID.

## Security and privacy boundaries

- The extension requests only the `nativeMessaging` permission. It has no provider host permissions and no content scripts.
- It does not read passwords, website cookies, browser profile databases, or session tokens.
- The Native Messaging host forwards bounded JSON frames over a local named pipe.
- The desktop pipe is restricted to the current Windows user and one client at a time.
- No remote relay is used.
- Disabling Browser Bridge removes the Chrome and Edge Native Messaging registrations and stops the local pipe server.
- Uninstall removes those registrations but leaves AIOrchestrator's user data outside the installation folder.

This is not a security guarantee for a managed workstation. Follow your organization's browser-extension and AI-service policies before enabling it.

## Limitations

The current extension is a transport scaffold, not a usable LLM provider. A provider adapter will be added only when its current terms or explicit written permission allow automated browser interaction and output extraction. The app will not bypass access controls, CAPTCHAs, rate limits, or subscription requirements.
