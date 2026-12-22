# AIOrchestrator Browser Workspace

An optional Chromium extension that arranges real AI provider websites in separate browser windows and gives them one shared prompt composer.

## What it does

- Opens enabled provider websites in ordinary browser windows using the current Chrome or Edge profile.
- Arranges those windows in a configurable grid on the current display.
- Reserves a bottom strip for the extension's shared prompt composer.
- Lets the user select a provider, choose a response style, copy the composed prompt, and focus the selected provider window.
- Supports maximizing one provider and restoring the grid.
- Stores provider, layout, and prompt-style settings locally in the extension profile.

## What it does not do

- It does not embed provider pages in iframes or read their page contents.
- It does not inject content scripts or use provider host permissions.
- It does not inspect tabs, cookies, passwords, browser profiles, or provider conversations.
- It does not type into a provider, click Submit, read responses, or automate account activity.
- It does not read the clipboard. The clipboard permission is used only when the user clicks Copy prompt or Copy & focus chat.
- It does not merge provider transcripts into one central history. Each provider continues to own and display its own conversation history.

The extension opens real sites. The user manually pastes and submits the prompt, then works with the provider response in the original website. This avoids claiming unsupported browser-account automation.

## Browser permissions

The extension requests only:

- windows: create, focus, maximize, move, and resize browser windows.
- storage: store local workspace settings and IDs of windows it created.
- clipboardWrite: copy the composed prompt after an explicit user click.

It does not request tabs, clipboardRead, nativeMessaging, host permissions, or content scripts.

## Install

Before installing, remove any earlier "AIOrchestrator Browser Bridge" unpacked extension from chrome://extensions or edge://extensions. The new Browser Workspace no longer uses Native Messaging. The updated desktop installer cleans up the old local BrowserBridge folder and stale Native Messaging registry entries, but it does not remove browser extensions from your browser profile.

1. Open Chrome and visit chrome://extensions, or open Edge and visit edge://extensions.
2. Enable Developer mode.
3. Choose Load unpacked.
4. Select this browser-extension folder. For an installed desktop build, the packaged folder is under BrowserWorkspace/Extension beside the AIOrchestrator executable.
5. Pin AIOrchestrator Browser Workspace to the toolbar and click it to open the composer window.

The extension is optional and can be removed from the browser's extension settings at any time.

## Use

1. Click Open / Arrange. The enabled providers open in separate real browser windows and are tiled above the composer.
2. Choose a provider and a response style.
3. Write the task, then click Copy & focus chat.
4. Paste the prompt into that provider's normal chat composer and submit it yourself.
5. Use the actual provider website to read, copy, and continue the response.
6. Click the extension toolbar button to bring the composer back. Use Maximize selected to focus on one provider, or Restore grid to return the provider windows to their tiled positions.

The nine default enabled providers are ChatGPT, Gemini, Perplexity, Microsoft Copilot, Mistral Le Chat, Qwen Chat, Kimi, Z.ai, and Meta AI. Claude and Duck.ai are available to enable in Settings. Provider addresses can be edited, and custom HTTPS websites can be added.

## Prompt styles

- Direct: concise answer first, no generic introduction, no speculation, and explicit uncertainty.
- Technical: precise implementation steps, APIs, files, settings, commands, and validation details.
- Thorough: enough context and trade-offs to verify a more complex answer without repetition.

These are prompt instructions, not a guarantee. A provider's own system instructions, model behavior, or service limitations can affect the final response. The exact composed prompt can be previewed before copying.

## Layout notes

The extension uses the display on which the composer window is currently open. Three columns are the default for nine enabled providers. On smaller displays, use fewer columns in Settings. The extension cannot guarantee that every provider website remains equally usable at very small window sizes. Maximizing a provider covers the composer; click the extension toolbar button to return to it.

Provider windows are created and managed by the extension. Closing a provider window removes its saved window association; the next arrange action will open it again. Closing the composer does not close provider windows.

## Privacy and managed devices

Workspace settings are stored in the browser's local extension storage. The extension does not send settings or prompts to an AIOrchestrator server. The prompt goes to the clipboard only after the user initiates a copy action; the user then decides where to paste it.

On a company-managed browser or PC, install the extension only if your organization's policy permits browser extensions and the required window/clipboard permissions.
