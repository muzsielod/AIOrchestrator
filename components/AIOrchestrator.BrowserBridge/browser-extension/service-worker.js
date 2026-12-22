/* global chrome */
"use strict";

const NATIVE_HOST = "com.muzsielod.aiorchestrator_browser_bridge";
const PROVIDERS = Object.freeze({});

let nativePort = null;
let reconnectTimer = null;

function sendNative(message) {
  if (!nativePort) throw new Error("Browser Bridge native host is not connected.");
  nativePort.postMessage(message);
}

function connectNative() {
  if (nativePort) return;
  if (reconnectTimer) {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
  }

  try {
    nativePort = chrome.runtime.connectNative(NATIVE_HOST);
    nativePort.postMessage({
      type: "bridge.hello",
      protocolVersion: 1,
      extensionId: chrome.runtime.id
    });
    nativePort.onMessage.addListener(handleNativeMessage);
    nativePort.onDisconnect.addListener(() => {
      const reason = chrome.runtime.lastError?.message || "Native host disconnected.";
      nativePort = null;
      console.warn("AIOrchestrator Browser Bridge:", reason);
      reconnectTimer = setTimeout(connectNative, 10000);
    });
  } catch (error) {
    nativePort = null;
    console.warn("AIOrchestrator Browser Bridge:", error);
    reconnectTimer = setTimeout(connectNative, 10000);
  }
}

function handleNativeMessage(message) {
  if (!message || typeof message !== "object") return;
  if (message.type !== "bridge.request") return;

  void handleRequest(message).catch(error => {
    try {
      sendNative({
        type: "bridge.response",
        requestId: message.requestId || null,
        ok: false,
        error: String(error?.message || error)
      });
    } catch (sendError) {
      console.error("AIOrchestrator Browser Bridge response failed:", sendError);
    }
  });
}

function validateRequest(message) {
  if (message.type !== "bridge.request") throw new Error("Unsupported Browser Bridge request.");
  if (!/^[a-zA-Z0-9_-]{8,80}$/.test(message.requestId || "")) {
    throw new Error("Invalid request identifier.");
  }
  if (!Object.hasOwn(PROVIDERS, message.providerId)) {
    throw new Error("Provider is not enabled in this extension build.");
  }
  if (!["new", "continue"].includes(message.conversationMode)) {
    throw new Error("Conversation mode must be new or continue.");
  }
  if (typeof message.prompt !== "string" || !message.prompt.trim() || message.prompt.length > 100000) {
    throw new Error("Prompt is empty or exceeds the bridge limit.");
  }
}

async function getOrCreateTab(message) {
  const provider = PROVIDERS[message.providerId];
  const stored = await chrome.storage.session.get("conversations");
  const conversations = stored.conversations || {};

  if (message.conversationMode === "continue") {
    const existing = conversations[message.conversationId];
    if (!existing || existing.providerId !== message.providerId) {
      throw new Error("The requested browser conversation is not available for this provider.");
    }
    const tab = await chrome.tabs.get(existing.tabId);
    if (!tab.url || !tab.url.startsWith(provider.origin + "/")) {
      throw new Error("Conversation tab no longer points to the expected provider.");
    }
    if (existing.url && tab.url !== existing.url) {
      throw new Error("The mapped provider tab was navigated to a different conversation. Start a new AI Orchestrator chat to avoid sending into the wrong thread.");
    }
    return { tab, conversationId: message.conversationId };
  }

  const tab = await chrome.tabs.create({ url: provider.startUrl, active: false });
  const conversationId = crypto.randomUUID();
  conversations[conversationId] = { providerId: message.providerId, tabId: tab.id, url: null };
  await chrome.storage.session.set({ conversations });
  return { tab, conversationId };
}

async function waitForTabReady(tabId, timeoutMs = 30000) {
  const tab = await chrome.tabs.get(tabId);
  if (tab.status === "complete") return;
  await new Promise((resolve, reject) => {
    const timeout = setTimeout(() => {
      chrome.tabs.onUpdated.removeListener(onUpdated);
      reject(new Error("Timed out waiting for provider page load."));
    }, timeoutMs);
    function onUpdated(updatedId, changeInfo) {
      if (updatedId === tabId && changeInfo.status === "complete") {
        clearTimeout(timeout);
        chrome.tabs.onUpdated.removeListener(onUpdated);
        resolve();
      }
    }
    chrome.tabs.onUpdated.addListener(onUpdated);
  });
}

async function handleRequest(message) {
  validateRequest(message);
  const { tab, conversationId } = await getOrCreateTab(message);
  await waitForTabReady(tab.id);

  const response = await chrome.tabs.sendMessage(tab.id, {
    type: "provider.execute",
    requestId: message.requestId,
    prompt: message.prompt,
    conversationMode: message.conversationMode
  });

  if (!response || response.ok !== true || typeof response.text !== "string") {
    throw new Error(response?.error || "Provider adapter did not return a completed response.");
  }

  const latestTab = await chrome.tabs.get(tab.id);
  if (!latestTab.url || !latestTab.url.startsWith(PROVIDERS[message.providerId].origin + "/")) {
    throw new Error("Provider tab navigated away before the response could be confirmed.");
  }
  if (message.conversationMode === "continue" && tab.url !== latestTab.url) {
    throw new Error("The provider conversation changed while the request was running. The response was not attached to the AI Orchestrator conversation.");
  }
  const stored = await chrome.storage.session.get("conversations");
  const conversations = stored.conversations || {};
  if (!conversations[conversationId]) {
    throw new Error("The browser conversation mapping disappeared before completion.");
  }
  conversations[conversationId].url = latestTab.url;
  await chrome.storage.session.set({ conversations });

  sendNative({
    type: "bridge.response",
    requestId: message.requestId,
    ok: true,
    providerId: message.providerId,
    conversationId,
    text: response.text,
    completedAt: new Date().toISOString()
  });
}

chrome.runtime.onStartup.addListener(connectNative);
chrome.runtime.onInstalled.addListener(connectNative);
connectNative();
