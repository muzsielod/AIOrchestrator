# Browser Bridge setup and operation

Browser Bridge is an optional transport for a consumer web-chat account already signed in through Chromium. It is separate from API providers and disabled by default.

## Current support

- ChatGPT at `https://chatgpt.com/` is the only prototype adapter.
- Chrome and Edge Native Messaging registration is written per-user under `HKCU`.
- One browser extension connection is accepted at a time.
- The model appears in the main Chat model selector only after Browser Bridge is enabled in Settings.
- Enabling requires an explicit user confirmation that the signed-in account is using the provider's free web-chat access. The app cannot independently verify the account plan.
- The Browser Bridge model is manually selected. It is never used for automatic routing, automatic fallback, task workers, or scheduled retries.

The ChatGPT adapter uses visible page controls and reads the rendered assistant response. Its selectors and response-completion detection still require live compatibility testing against the current ChatGPT website. Do not treat this prototype as production-ready until that testing and a provider-terms review have been completed.

## First-time setup

1. Install AI Orchestrator using the Windows installer that includes the `BrowserBridge` folder.
2. Open **Settings → Browser Bridge**.
3. Choose **Open extension folder**.
4. In Chrome open `chrome://extensions`; in Edge open `edge://extensions`.
5. Enable Developer mode and choose **Load unpacked**.
6. Select the extension folder opened from AI Orchestrator.
7. Confirm that the browser displays the pinned extension ID shown in AI Orchestrator Settings.
8. Select **Enable optional Browser Bridge transport**, then choose **Save and enable**.
9. Sign in to ChatGPT normally in that browser profile.
10. Return to AI Orchestrator and refresh the connection status. Once connected, choose **ChatGPT · browser session** from the Chat model selector.

The extension's public manifest key pins its ID so Chrome and Edge can register the same Native Messaging origin. The application rejects a different extension ID.

## Conversation behavior

- The first message in an AI Orchestrator conversation opens a new provider tab and creates a new ChatGPT conversation.
- Follow-up messages for that same AI Orchestrator conversation reuse its provider tab.
- A different AI Orchestrator conversation receives a different provider tab.
- Browser tab mappings are temporary extension session data. After restarting the browser or AI Orchestrator, the next request starts a new provider conversation and includes the available AI Orchestrator transcript as context.
- Closing a mapped provider tab makes that continuation unavailable. The request fails visibly; it is not silently resubmitted.
- A timeout or disconnect after submission has an unknown outcome. The app does not automatically retry.

## Security and privacy boundaries

- The extension requests only `nativeMessaging` and `storage`; it has a host permission for ChatGPT only.
- It does not read passwords, website cookies, browser profile databases, or session tokens.
- The extension's own session storage holds temporary provider-tab mappings.
- The Native Messaging host forwards bounded JSON frames over a local named pipe.
- The desktop pipe is restricted to the current Windows user and one client at a time.
- No remote relay is used. Prompt content is sent to ChatGPT through the signed-in website and is therefore subject to the provider's data policies.
- Disabling Browser Bridge removes the Chrome and Edge Native Messaging registrations and stops the local pipe server.
- Uninstall removes those registrations but leaves AI Orchestrator's user data outside the installation folder.

This is not a security guarantee for a managed workstation. Follow your organization's browser-extension and AI-service policies before enabling it.

## Known limitations

- Only ChatGPT is implemented; other provider adapters are not yet available.
- The page selectors can break when the provider changes its website.
- The website may require sign-in, user verification, or other interaction before it can accept a request.
- Provider rate limits, account entitlements, availability, and terms are controlled by the website. AI Orchestrator does not bypass them.
- Browser Bridge is a manually selected chat transport only. Its usage is not certified as a verified-free quota and it is not eligible for automatic FreeOnly routing.
