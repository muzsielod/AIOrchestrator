"use strict";

importScripts("core.js");

const WORKSPACE_WINDOW_KEY = "browserWorkspaceWindowId";
const SETTINGS_KEY = "browserWorkspaceSettings";
const PROVIDER_WINDOWS_KEY = "providerWindowIds";

async function initializeDefaults() {
  const stored = await chrome.storage.local.get([SETTINGS_KEY]);
  if (!stored[SETTINGS_KEY]) {
    await chrome.storage.local.set({
      [SETTINGS_KEY]: globalThis.BrowserWorkspaceCore.createDefaultSettings()
    });
  }
}

async function openWorkspaceWindow() {
  const stored = await chrome.storage.local.get([WORKSPACE_WINDOW_KEY]);
  const existingId = stored[WORKSPACE_WINDOW_KEY];

  if (Number.isInteger(existingId)) {
    try {
      await chrome.windows.update(existingId, { state: "normal", focused: true });
      return;
    } catch {
      await chrome.storage.local.remove(WORKSPACE_WINDOW_KEY);
    }
  }

  const created = await chrome.windows.create({
    url: chrome.runtime.getURL("workspace.html"),
    type: "popup",
    width: 760,
    height: 380,
    focused: true
  });

  if (created && Number.isInteger(created.id)) {
    await chrome.storage.local.set({ [WORKSPACE_WINDOW_KEY]: created.id });
  }
}

chrome.runtime.onInstalled.addListener(() => {
  initializeDefaults().catch((error) => console.error("Browser Workspace setup failed:", error));
});

chrome.action.onClicked.addListener(() => {
  openWorkspaceWindow().catch((error) => console.error("Browser Workspace could not be opened:", error));
});

chrome.windows.onRemoved.addListener((closedWindowId) => {
  (async () => {
    const stored = await chrome.storage.local.get([WORKSPACE_WINDOW_KEY, PROVIDER_WINDOWS_KEY]);

    if (stored[WORKSPACE_WINDOW_KEY] === closedWindowId) {
      await chrome.storage.local.remove(WORKSPACE_WINDOW_KEY);
    }

    const providerWindowIds = stored[PROVIDER_WINDOWS_KEY] || {};
    let changed = false;
    for (const providerId of Object.keys(providerWindowIds)) {
      if (providerWindowIds[providerId] === closedWindowId) {
        delete providerWindowIds[providerId];
        changed = true;
      }
    }

    if (changed) {
      await chrome.storage.local.set({ [PROVIDER_WINDOWS_KEY]: providerWindowIds });
    }
  })().catch((error) => console.warn("Browser Workspace window cleanup failed:", error));
});
