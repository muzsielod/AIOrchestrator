"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const Core = require("../browser-extension/core.js");

test("default settings enable the nine providers used by the initial grid", () => {
  const settings = Core.createDefaultSettings();
  assert.equal(settings.providers.filter((provider) => provider.enabled).length, 9);
  assert.equal(settings.columns, 3);
  assert.ok(settings.providers.some((provider) => provider.id === "chatgpt"));
  assert.ok(settings.providers.some((provider) => provider.id === "gemini"));
  assert.ok(settings.providers.some((provider) => provider.id === "perplexity"));
  const enabledIds = settings.providers.filter((provider) => provider.enabled).map((provider) => provider.id);
  assert.deepEqual(enabledIds.slice(0, 3), ["chatgpt", "gemini", "zai"]);
  assert.equal(enabledIds[4], "perplexity");
});

test("prompt composition puts concise instructions before the user request", () => {
  const prompt = Core.buildPrompt("Compare these implementations.", "direct");
  assert.match(prompt, /^Answer the request directly and precisely\./);
  assert.match(prompt, /Request:\nCompare these implementations\.$/);
  assert.doesNotMatch(prompt, /undefined/);
});

test("technical prompt style remains separate from the direct style", () => {
  const prompt = Core.buildPrompt("Fix the failing test.", "technical");
  assert.match(prompt, /technically precise/);
  assert.match(prompt, /exact implementation or verification steps/);
});

test("provider URLs must be HTTPS and cannot embed credentials", () => {
  assert.equal(Core.validateProviderUrl("https://chatgpt.com/"), "https://chatgpt.com/");
  assert.throws(() => Core.validateProviderUrl("javascript:alert(1)"), /HTTPS/);
  assert.throws(() => Core.validateProviderUrl("http://example.com"), /HTTPS/);
  assert.throws(() => Core.validateProviderUrl("https://user:pass@example.com"), /credentials/);
});

test("grid geometry tiles the nine default windows without overlapping the composer", () => {
  const result = Core.calculateGridLayout(
    { left: 0, top: 0, width: 1920, height: 1080 },
    9,
    3,
    250,
    8
  );

  assert.equal(result.tiles.length, 9);
  assert.equal(result.columns, 3);
  assert.equal(result.rows, 3);
  assert.equal(result.composer.top, 830);
  for (const tile of result.tiles) {
    assert.ok(tile.left >= 0);
    assert.ok(tile.top >= 0);
    assert.ok(tile.left + tile.width <= 1920);
    assert.ok(tile.top + tile.height <= result.composer.top);
  }
});

test("grid layout handles fewer providers than requested columns", () => {
  const result = Core.calculateGridLayout(
    { left: 0, top: 0, width: 1440, height: 900 },
    2,
    4,
    240,
    8
  );
  assert.equal(result.columns, 2);
  assert.equal(result.rows, 1);
  assert.equal(result.tiles.length, 2);
});

test("settings preserve the selected provider and response style", () => {
  const defaults = Core.createDefaultSettings();
  const normalized = Core.normalizeSettings({
    providers: defaults.providers,
    selectedProviderId: "gemini",
    selectedStyleId: "technical"
  });
  assert.equal(normalized.selectedProviderId, "gemini");
  assert.equal(normalized.selectedStyleId, "technical");
});

test("custom provider names and duplicate IDs are normalized safely", () => {
  const normalized = Core.normalizeSettings({
    providers: [
      { id: "custom-a", name: "Custom A", url: "https://example.com/", enabled: true, custom: true },
      { id: "custom-a", name: "Duplicate", url: "https://example.net/", enabled: true, custom: true }
    ]
  });
  assert.equal(normalized.providers.length, 1);
  assert.equal(normalized.providers[0].name, "Custom A");
});

test("extension manifest requests only window management, local storage and clipboard write", () => {
  const fs = require("node:fs");
  const path = require("node:path");
  const manifest = JSON.parse(fs.readFileSync(
    path.join(__dirname, "../browser-extension/manifest.json"),
    "utf8"
  ));
  assert.deepEqual(manifest.permissions, ["windows", "storage", "clipboardWrite"]);
  assert.equal(Object.hasOwn(manifest, "host_permissions"), false);
  assert.equal(Object.hasOwn(manifest, "content_scripts"), false);
});
