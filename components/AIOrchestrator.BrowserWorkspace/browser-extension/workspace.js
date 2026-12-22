"use strict";

const Core = globalThis.BrowserWorkspaceCore;
const SETTINGS_KEY = "browserWorkspaceSettings";
const PROVIDER_WINDOWS_KEY = "providerWindowIds";
const $ = (id) => document.getElementById(id);

let settings = Core.createDefaultSettings();
let providerWindowIds = {};
let workspaceWindowId = null;
let providerShortcutsRenderId = 0;

function currentScreenRect() {
  const screenInfo = window.screen;
  return {
    left: Number.isFinite(screenInfo.availLeft) ? screenInfo.availLeft : 0,
    top: Number.isFinite(screenInfo.availTop) ? screenInfo.availTop : 0,
    width: screenInfo.availWidth || 1280,
    height: screenInfo.availHeight || 800
  };
}

function enabledProviders() {
  return settings.providers.filter((provider) => provider.enabled);
}

function selectedProvider() {
  return settings.providers.find((provider) => provider.id === $("provider-target").value) || enabledProviders()[0] || null;
}

function setStatus(message, kind) {
  const status = $("status");
  status.textContent = message;
  status.className = "status" + (kind ? " " + kind : "");
}

async function loadState() {
  const stored = await chrome.storage.local.get([SETTINGS_KEY, PROVIDER_WINDOWS_KEY]);
  settings = Core.normalizeSettings(stored[SETTINGS_KEY]);
  providerWindowIds = stored[PROVIDER_WINDOWS_KEY] || {};
  const currentWindow = await chrome.windows.getCurrent();
  workspaceWindowId = currentWindow && Number.isInteger(currentWindow.id) ? currentWindow.id : null;

  if (!stored[SETTINGS_KEY]) {
    await chrome.storage.local.set({ [SETTINGS_KEY]: settings });
  }

  populateControls();
  await renderProviderShortcuts();
  await dockComposer(false);
  updatePromptPreview();
}

function populateControls() {
  const providers = enabledProviders();
  const select = $("provider-target");
  select.replaceChildren();

  for (const provider of providers) {
    const option = document.createElement("option");
    option.value = provider.id;
    option.textContent = provider.name;
    select.append(option);
  }

  if (providers.length === 0) {
    const option = document.createElement("option");
    option.value = "";
    option.textContent = "Enable a provider in Settings";
    select.append(option);
  } else if (!providers.some((provider) => provider.id === settings.selectedProviderId)) {
    select.value = providers[0].id;
  } else {
    select.value = settings.selectedProviderId;
  }
  $("response-style").value = settings.selectedStyleId || "direct";
}

async function saveWindowIds() {
  await chrome.storage.local.set({ [PROVIDER_WINDOWS_KEY]: providerWindowIds });
}

async function getExistingWindow(providerId) {
  const windowId = providerWindowIds[providerId];
  if (!Number.isInteger(windowId)) return null;

  try {
    return await chrome.windows.get(windowId);
  } catch {
    delete providerWindowIds[providerId];
    await saveWindowIds();
    return null;
  }
}

async function ensureProviderWindow(provider, bounds, focus) {
  const existing = await getExistingWindow(provider.id);

  if (existing) {
    const update = {};
    if (bounds) {
      update.state = "normal";
      Object.assign(update, bounds);
    }
    if (focus) update.focused = true;
    if (Object.keys(update).length) {
      await chrome.windows.update(existing.id, update);
    }
    return existing.id;
  }

  const createData = {
    url: provider.url,
    type: "normal",
    focused: Boolean(focus)
  };
  if (bounds) Object.assign(createData, bounds);

  const created = await chrome.windows.create(createData);
  if (!created || !Number.isInteger(created.id)) {
    throw new Error("The browser did not create a window for " + provider.name + ".");
  }

  providerWindowIds[provider.id] = created.id;
  await saveWindowIds();
  return created.id;
}

async function dockComposer(focus) {
  if (!Number.isInteger(workspaceWindowId)) return;
  const rect = currentScreenRect();
  const height = Math.min(settings.composerHeight, Math.max(200, rect.height - 220));
  const bounds = {
    left: Math.round(rect.left),
    top: Math.round(rect.top + rect.height - height),
    width: Math.round(rect.width),
    height: Math.round(height)
  };
  if (focus) bounds.focused = true;

  try {
    await chrome.windows.update(workspaceWindowId, bounds);
  } catch (error) {
    setStatus("The composer window could not be docked automatically: " + error.message, "error");
  }
}

async function renderProviderShortcuts() {
  const renderId = ++providerShortcutsRenderId;
  const container = $("provider-shortcuts");
  container.replaceChildren();

  for (const provider of enabledProviders()) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = "provider-chip closed";
    button.textContent = provider.name;
    button.title = "Focus " + provider.name;
    button.addEventListener("click", async () => {
      $("provider-target").value = provider.id;
      settings.selectedProviderId = provider.id;
      await chrome.storage.local.set({ [SETTINGS_KEY]: settings });
      await focusProvider(provider, true);
    });

    const existing = await getExistingWindow(provider.id);
    if (renderId !== providerShortcutsRenderId) return;
    button.classList.toggle("open", Boolean(existing));
    button.classList.toggle("closed", !existing);
    container.append(button);
  }
}

async function focusProvider(provider, focus) {
  if (!provider) {
    setStatus("Choose an enabled provider in Settings first.", "error");
    return;
  }

  try {
    await ensureProviderWindow(provider, null, focus);
    await renderProviderShortcuts();
    setStatus(provider.name + " is ready. Paste your prompt into its chat and submit it manually.", "success");
  } catch (error) {
    setStatus("Could not open " + provider.name + ": " + error.message, "error");
  }
}

async function arrangeAll() {
  const providers = enabledProviders();
  if (providers.length === 0) {
    setStatus("No providers are enabled. Open Settings and enable at least one.", "error");
    return;
  }

  const rect = currentScreenRect();
  const layout = Core.calculateGridLayout(
    rect,
    providers.length,
    settings.columns,
    settings.composerHeight,
    settings.gap
  );

  let opened = 0;
  const failures = [];

  for (let index = 0; index < providers.length; index += 1) {
    try {
      await ensureProviderWindow(providers[index], layout.tiles[index], false);
      opened += 1;
    } catch (error) {
      failures.push(providers[index].name + ": " + error.message);
    }
  }

  await dockComposer(true);
  await renderProviderShortcuts();

  if (failures.length) {
    setStatus("Arranged " + opened + " of " + providers.length + " provider windows. " + failures.join(" | "), "error");
  } else if (layout.cramped) {
    setStatus("Arranged " + opened + " windows. This layout is tight on this display; choose fewer columns in Settings for larger chat panes.", "");
  } else {
    setStatus("Arranged " + opened + " real provider windows. The composer is docked below them.", "success");
  }
}

async function maximizeSelected() {
  const provider = selectedProvider();
  if (!provider) {
    setStatus("Choose an enabled provider first.", "error");
    return;
  }

  try {
    const windowId = await ensureProviderWindow(provider, null, false);
    await chrome.windows.update(windowId, { state: "maximized", focused: true });
    setStatus(provider.name + " is maximized. Click the extension button to return to the composer and restore the grid.", "success");
  } catch (error) {
    setStatus("Could not maximize " + provider.name + ": " + error.message, "error");
  }
}

async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text);
    return;
  } catch {
    const fallback = document.createElement("textarea");
    fallback.value = text;
    fallback.setAttribute("readonly", "readonly");
    fallback.style.position = "fixed";
    fallback.style.opacity = "0";
    document.body.append(fallback);
    fallback.select();
    const copied = document.execCommand("copy");
    fallback.remove();
    if (!copied) throw new Error("Clipboard access was denied by the browser.");
  }
}

function updatePromptPreview() {
  try {
    $("prompt-preview").textContent = Core.buildPrompt(
      $("request-text").value,
      $("response-style").value,
      settings.styles
    );
  } catch {
    $("prompt-preview").textContent = "Your prompt and selected response instruction will appear here.";
  }
}

async function copyPrompt(focusAfterCopy) {
  const provider = selectedProvider();
  try {
    if (focusAfterCopy && !provider) {
      throw new Error("Choose an enabled provider first.");
    }
    const prompt = Core.buildPrompt(
      $("request-text").value,
      $("response-style").value,
      settings.styles
    );
    await copyText(prompt);

    if (focusAfterCopy) {
      await ensureProviderWindow(provider, null, true);
      await renderProviderShortcuts();
      setStatus("Prompt copied. " + provider.name + " is focused; paste the prompt and submit it yourself.", "success");
    } else {
      setStatus("Prompt copied. Paste it into the provider chat when ready.", "success");
    }
  } catch (error) {
    setStatus(error.message, "error");
  }
}

$("arrange-all").addEventListener("click", () => arrangeAll());
$("restore-grid").addEventListener("click", () => arrangeAll());
$("maximize-selected").addEventListener("click", () => maximizeSelected());
$("copy-only").addEventListener("click", () => copyPrompt(false));
$("copy-and-focus").addEventListener("click", () => copyPrompt(true));
$("open-settings").addEventListener("click", () => chrome.runtime.openOptionsPage());
$("provider-target").addEventListener("change", async () => {
  settings.selectedProviderId = $("provider-target").value;
  await chrome.storage.local.set({ [SETTINGS_KEY]: settings });
});
$("response-style").addEventListener("change", async () => {
  settings.selectedStyleId = $("response-style").value;
  await chrome.storage.local.set({ [SETTINGS_KEY]: settings });
  updatePromptPreview();
});
$("request-text").addEventListener("input", updatePromptPreview);

chrome.storage.onChanged.addListener((changes, areaName) => {
  if (areaName !== "local") return;

  if (changes[SETTINGS_KEY]) {
    settings = Core.normalizeSettings(changes[SETTINGS_KEY].newValue);
    populateControls();
    updatePromptPreview();
    renderProviderShortcuts().catch((error) =>
      setStatus("Could not refresh provider shortcuts: " + error.message, "error")
    );
  }

  if (changes[PROVIDER_WINDOWS_KEY]) {
    providerWindowIds = changes[PROVIDER_WINDOWS_KEY].newValue || {};
    renderProviderShortcuts().catch((error) =>
      setStatus("Could not refresh provider windows: " + error.message, "error")
    );
  }
});

loadState().catch((error) => setStatus("Workspace initialization failed: " + error.message, "error"));
