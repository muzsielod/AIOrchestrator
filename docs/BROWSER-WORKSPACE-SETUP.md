# Browser Workspace setup

## Purpose

Browser Workspace is an optional Chrome/Edge extension for keeping several consumer AI chat websites visible at once. It uses actual provider pages in separate normal browser windows. It does not embed, inspect, or automate those pages.

## Install the extension

Before installing, remove any earlier "AIOrchestrator Browser Bridge" unpacked extension from chrome://extensions or edge://extensions. The new Browser Workspace no longer uses Native Messaging. The updated desktop installer cleans up the old local BrowserBridge folder and stale Native Messaging registry entries, but it does not remove browser extensions from your browser profile.

1. In Chrome, open chrome://extensions. In Edge, open edge://extensions.
2. Enable Developer mode.
3. Choose Load unpacked.
4. Select the Browser Workspace extension folder:
   - Source checkout: components/AIOrchestrator.BrowserWorkspace/browser-extension
   - Installed desktop release: BrowserWorkspace/Extension in the AIOrchestrator installation directory.
5. Pin the extension icon to the browser toolbar.

The extension does not require the AIOrchestrator desktop application to be running. It works inside the Chrome or Edge profile where it is installed.

## Open and arrange provider windows

Click the extension icon to open its composer window. Choose Open / Arrange to open every enabled provider in a normal browser window and tile the windows above the composer. The initial enabled providers are ChatGPT, Gemini, Perplexity, Microsoft Copilot, Mistral Le Chat, Qwen Chat, Kimi, Z.ai, and Meta AI. Claude and Duck.ai are available in Settings.

Choose one provider in Send prompt to. Select Direct, Technical, or Thorough response style, write the request, and click Copy & focus chat. The extension copies the completed prompt and focuses the selected provider window. Paste the text into the provider's own input box and submit it yourself.

To work on one chat at full size, choose Maximize selected. Click the extension toolbar icon to bring the composer back, then choose Restore grid to return the provider windows to their tiled positions.

## Configure providers and layout

Open Settings from the composer to:

- Enable or disable built-in providers.
- Change a provider's display name or HTTPS URL.
- Add a custom HTTPS provider website.
- Choose one, two, three, or four grid columns.
- Change the reserved composer height and the gap between windows.
- Edit the Direct, Technical, and Thorough prompt instructions.

Settings remain in the browser's local extension storage and are not synced by this extension.

## Security and privacy boundaries

The extension requests only the browser windows, local extension storage, and clipboard-write permissions. It does not request permission to read tabs or clipboard contents. It has no provider host permissions, no content scripts, no Native Messaging, and no remote service.

The extension never types into provider pages, presses Submit, extracts responses, reads cookies, or captures credentials. You paste and submit the prompt yourself and use the website normally. Provider conversation history remains on the provider's website; the extension does not copy it into a central transcript.

The prompt style instructions guide the selected model but cannot guarantee a concise response or override that provider's own instructions.

On managed/company devices, follow the organization's extension-installation policy before loading the extension.
