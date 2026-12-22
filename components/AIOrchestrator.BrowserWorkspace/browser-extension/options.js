"use strict";

const Core = globalThis.BrowserWorkspaceCore;
const SETTINGS_KEY = "browserWorkspaceSettings";
const $ = (id) => document.getElementById(id);
let settings = Core.createDefaultSettings();

function setStatus(message, kind) {
  const status = $("status");
  status.textContent = message;
  status.className = kind || "";
}

function createProviderRow(provider) {
  const row = document.createElement("div");
  row.className = "provider-row";
  row.dataset.providerId = provider.id;
  row.dataset.custom = provider.custom ? "true" : "false";

  const enabledLabel = document.createElement("label");
  enabledLabel.className = "enabled";
  const enabled = document.createElement("input");
  enabled.type = "checkbox";
  enabled.checked = Boolean(provider.enabled);
  enabled.dataset.field = "enabled";
  enabledLabel.append(enabled, document.createTextNode("Enabled"));

  const name = document.createElement("input");
  name.type = "text";
  name.maxLength = 48;
  name.value = provider.name;
  name.placeholder = "Provider name";
  name.dataset.field = "name";
  name.setAttribute("aria-label", "Provider name");

  const url = document.createElement("input");
  url.type = "url";
  url.value = provider.url;
  url.placeholder = "https://provider.example/";
  url.dataset.field = "url";
  url.setAttribute("aria-label", "Provider HTTPS address");

  const remove = document.createElement("button");
  remove.type = "button";
  remove.className = "remove danger";
  remove.textContent = provider.custom ? "Remove" : "Built-in";
  remove.disabled = !provider.custom;
  remove.addEventListener("click", () => row.remove());

  row.append(enabledLabel, name, url, remove);
  return row;
}

function render() {
  $("columns").value = String(settings.columns);
  $("composer-height").value = String(settings.composerHeight);
  $("gap").value = String(settings.gap);

  const list = $("provider-list");
  list.replaceChildren();
  for (const provider of settings.providers) {
    list.append(createProviderRow(provider));
  }

  $("style-direct").value = settings.styles.direct;
  $("style-technical").value = settings.styles.technical;
  $("style-thorough").value = settings.styles.thorough;
}

function collectSettings() {
  const providers = [];
  for (const row of $("provider-list").querySelectorAll(".provider-row")) {
    const name = row.querySelector('[data-field="name"]').value.trim();
    const rawUrl = row.querySelector('[data-field="url"]').value.trim();
    if (!name) throw new Error("Every provider needs a name.");
    const url = Core.validateProviderUrl(rawUrl);
    providers.push({
      id: row.dataset.providerId,
      name: name,
      url: url,
      enabled: row.querySelector('[data-field="enabled"]').checked,
      custom: row.dataset.custom === "true"
    });
  }

  if (!providers.length) throw new Error("Keep at least one provider in the list.");

  return Core.normalizeSettings({
    providers: providers,
    columns: $("columns").value,
    composerHeight: $("composer-height").value,
    gap: $("gap").value,
    selectedProviderId: settings.selectedProviderId,
    selectedStyleId: settings.selectedStyleId,
    styles: {
      direct: $("style-direct").value,
      technical: $("style-technical").value,
      thorough: $("style-thorough").value
    }
  });
}

async function save() {
  try {
    settings = collectSettings();
    await chrome.storage.local.set({ [SETTINGS_KEY]: settings });
    render();
    setStatus("Settings saved locally. Use Restore grid in the workspace to apply the new layout.", "success");
  } catch (error) {
    setStatus(error.message, "error");
  }
}

$("add-provider").addEventListener("click", () => {
  const id = "custom-" + crypto.randomUUID().toLowerCase();
  const provider = {
    id: id,
    name: "Custom provider",
    url: "https://example.com/",
    enabled: true,
    custom: true
  };
  settings.providers.push(provider);
  const row = createProviderRow(provider);
  $("provider-list").append(row);
  row.querySelector('[data-field="name"]').focus();
});

$("save").addEventListener("click", save);
$("reset").addEventListener("click", async () => {
  settings = Core.createDefaultSettings();
  await chrome.storage.local.set({ [SETTINGS_KEY]: settings });
  render();
  setStatus("Default providers and prompt instructions restored.", "success");
});

(async function initialize() {
  try {
    const stored = await chrome.storage.local.get([SETTINGS_KEY]);
    settings = Core.normalizeSettings(stored[SETTINGS_KEY]);
    render();
  } catch (error) {
    setStatus("Could not load settings: " + error.message, "error");
  }
})();
