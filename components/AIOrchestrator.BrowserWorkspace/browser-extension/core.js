"use strict";

(function attachBrowserWorkspaceCore(root) {
  const DEFAULT_PROMPT_STYLES = {
    direct: "Answer the request directly and precisely. Put the answer or result first. Keep the response as short as correctness allows. Include only information needed to answer the request. Do not repeat the request, add a generic introduction, speculate, or list unrelated alternatives. Distinguish verified facts from assumptions and state uncertainty plainly. Ask one focused clarification question only when essential; otherwise proceed.",
    technical: "Give a concise, technically precise answer. State the conclusion first, then the exact implementation or verification steps needed. Name concrete APIs, files, settings, and commands where applicable. Distinguish verified facts from assumptions; do not invent missing details. Include only material caveats and validation steps.",
    thorough: "Give a complete but economical answer. Start with the conclusion, then organize the necessary explanation logically. Explain material trade-offs and assumptions. Distinguish facts from uncertainty. Avoid repetition, generic introductions, and unrelated alternatives."
  };

  const BUILTIN_PROVIDERS = [
    { id: "chatgpt", name: "ChatGPT", url: "https://chatgpt.com/", enabled: true },
    { id: "gemini", name: "Gemini", url: "https://gemini.google.com/", enabled: true },
    { id: "perplexity", name: "Perplexity", url: "https://www.perplexity.ai/", enabled: true },
    { id: "copilot", name: "Microsoft Copilot", url: "https://copilot.microsoft.com/", enabled: true },
    { id: "mistral", name: "Mistral Le Chat", url: "https://chat.mistral.ai/chat", enabled: true },
    { id: "qwen", name: "Qwen Chat", url: "https://chat.qwen.ai/", enabled: true },
    { id: "claude", name: "Claude", url: "https://claude.ai/new", enabled: false },
    { id: "kimi", name: "Kimi", url: "https://www.kimi.com/", enabled: false },
    { id: "zai", name: "Z.ai", url: "https://chat.z.ai/", enabled: false },
    { id: "meta-ai", name: "Meta AI", url: "https://www.meta.ai/", enabled: false },
    { id: "duck-ai", name: "Duck.ai", url: "https://duck.ai/", enabled: false }
  ];

  function createDefaultSettings() {
    return {
      providers: BUILTIN_PROVIDERS.map(function (provider) {
        return { id: provider.id, name: provider.name, url: provider.url, enabled: provider.enabled, custom: false };
      }),
      columns: 3,
      composerHeight: 250,
      gap: 8,
      selectedProviderId: "chatgpt",
      selectedStyleId: "direct",
      styles: Object.assign({}, DEFAULT_PROMPT_STYLES)
    };
  }

  function validateProviderUrl(value) {
    const raw = String(value || "").trim();
    let parsed;
    try { parsed = new URL(raw); } catch { throw new Error("Enter a complete HTTPS address."); }
    if (parsed.protocol !== "https:" || !parsed.hostname) throw new Error("Provider addresses must use HTTPS.");
    if (parsed.username || parsed.password) throw new Error("Provider addresses cannot contain embedded credentials.");
    parsed.hash = "";
    return parsed.toString();
  }

  function clampInteger(value, fallback, minimum, maximum) {
    const number = Number(value);
    if (!Number.isFinite(number)) return fallback;
    return Math.max(minimum, Math.min(maximum, Math.round(number)));
  }

  function normalizeSettings(value) {
    const defaults = createDefaultSettings();
    const source = value && typeof value === "object" ? value : {};
    const incomingProviders = Array.isArray(source.providers) ? source.providers : defaults.providers;
    const seen = new Set();
    const providers = [];

    for (const candidate of incomingProviders) {
      if (!candidate || typeof candidate !== "object") continue;
      const id = String(candidate.id || "").trim();
      const name = String(candidate.name || "").trim().slice(0, 48);
      if (!/^[a-z0-9][a-z0-9-]{0,63}$/i.test(id) || !name || seen.has(id)) continue;
      let url;
      try { url = validateProviderUrl(candidate.url); } catch { continue; }
      seen.add(id);
      providers.push({ id: id, name: name, url: url, enabled: Boolean(candidate.enabled), custom: Boolean(candidate.custom) });
    }

    const effectiveProviders = providers.length ? providers : defaults.providers;
    const requestedProviderId = String(source.selectedProviderId || defaults.selectedProviderId);
    const selectedProvider = effectiveProviders.find((provider) => provider.id === requestedProviderId && provider.enabled)
      || effectiveProviders.find((provider) => provider.enabled)
      || effectiveProviders[0];
    const requestedStyleId = String(source.selectedStyleId || defaults.selectedStyleId);
    const selectedStyleId = Object.prototype.hasOwnProperty.call(DEFAULT_PROMPT_STYLES, requestedStyleId)
      ? requestedStyleId
      : defaults.selectedStyleId;

    const styles = {};
    for (const key of Object.keys(DEFAULT_PROMPT_STYLES)) {
      const proposed = source.styles && source.styles[key];
      const text = typeof proposed === "string" ? proposed.trim().slice(0, 2000) : "";
      styles[key] = text || DEFAULT_PROMPT_STYLES[key];
    }

    return {
      providers: effectiveProviders,
      columns: clampInteger(source.columns, defaults.columns, 1, 4),
      composerHeight: clampInteger(source.composerHeight, defaults.composerHeight, 200, 360),
      gap: clampInteger(source.gap, defaults.gap, 0, 24),
      selectedProviderId: selectedProvider ? selectedProvider.id : defaults.selectedProviderId,
      selectedStyleId: selectedStyleId,
      styles: styles
    };
  }

  function buildPrompt(request, styleId, styles) {
    const text = String(request || "").trim();
    if (!text) throw new Error("Write a request before copying the prompt.");
    const availableStyles = styles && typeof styles === "object" ? styles : DEFAULT_PROMPT_STYLES;
    const instruction = String(availableStyles[styleId] || availableStyles.direct || DEFAULT_PROMPT_STYLES.direct).trim();
    if (!instruction) throw new Error("The selected response instruction is empty.");
    return instruction + "\n\nRequest:\n" + text;
  }

  function calculateGridLayout(screenRect, itemCount, requestedColumns, reservedBottom, requestedGap) {
    const count = clampInteger(itemCount, 0, 0, 100);
    if (count === 0) return { tiles: [], columns: 0, rows: 0, cramped: false, composer: null };
    const rect = screenRect || {};
    const left = Math.round(Number(rect.left) || 0);
    const top = Math.round(Number(rect.top) || 0);
    const width = clampInteger(rect.width, 1280, 480, 20000);
    const height = clampInteger(rect.height, 800, 480, 20000);
    const columns = Math.max(1, Math.min(count, clampInteger(requestedColumns, 3, 1, 4)));
    const rows = Math.ceil(count / columns);
    const gap = clampInteger(requestedGap, 8, 0, 24);
    const composerHeight = Math.min(clampInteger(reservedBottom, 250, 200, 360), Math.max(200, height - 220));
    const tileAreaHeight = Math.max(220, height - composerHeight - gap);
    const tileWidth = Math.max(1, Math.floor((width - gap * (columns - 1)) / columns));
    const tileHeight = Math.max(1, Math.floor((tileAreaHeight - gap * (rows - 1)) / rows));
    const tiles = [];
    for (let index = 0; index < count; index += 1) {
      const column = index % columns;
      const row = Math.floor(index / columns);
      tiles.push({
        left: left + column * (tileWidth + gap),
        top: top + row * (tileHeight + gap),
        width: tileWidth,
        height: tileHeight
      });
    }
    return {
      tiles: tiles,
      columns: columns,
      rows: rows,
      tileWidth: tileWidth,
      tileHeight: tileHeight,
      cramped: tileWidth < 360 || tileHeight < 250,
      composer: { left: left, top: top + height - composerHeight, width: width, height: composerHeight }
    };
  }

  const api = {
    DEFAULT_PROMPT_STYLES: DEFAULT_PROMPT_STYLES,
    BUILTIN_PROVIDERS: BUILTIN_PROVIDERS,
    createDefaultSettings: createDefaultSettings,
    validateProviderUrl: validateProviderUrl,
    normalizeSettings: normalizeSettings,
    buildPrompt: buildPrompt,
    calculateGridLayout: calculateGridLayout
  };

  root.BrowserWorkspaceCore = api;
  if (typeof module !== "undefined" && module.exports) module.exports = api;
})(globalThis);
