/* global chrome */
"use strict";

const NATIVE_HOST = "com.muzsielod.aiorchestrator_browser_bridge";
const PROVIDERS = Object.freeze({
  chatgpt: {
    origin: "https://chatgpt.com",
    startUrl: "https://chatgpt.com/"
  }
});

let nativePort = null;
const pending = new Map();
const conversations = new Map();

function sendNative(message) {
  if (!nativePort) {
    throw new Error("Browser Bridge native host is not connected.");
  }
  nativePort.postMessage(message);
}

function connectNative() {
  if (nativePort) return;
  try {
    nativePort = chrome.runtime.connectNative(NATIVE_HOST);
    nativePort.onMessage.addListener(handleNativeMessage);
    nativePort.onDisconnect.addListener(() => {
      const reason = chrome.runtime.lastError?.message || "Native host disconnected.";
      nativePort = null;
      for (const [requestId, waiter] of pending) {
        waiter.reject(new Error(reason));
        pending.delete(requestId);
      }
    });
  } catch (error) {
    nativePort = null;
    throw error;
  }
}

function handleNativeMessage(message) {
  if (!message || typeof message !== "object") return;
  if (message.type === "bridge.request") {
    void handleRequest(message).catch(error => {
      sendNative({
        type: "bridge.response",
        requestId: message.requestId || null,
        ok: false,
        error: String(error?.message || error)
      });
    });
  }
}

function validateRequest(message) {
  if (!message || message.type !== "provider.send") {
    throw new Error("Unsupported Browser Bridge request.");
  }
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
  if (message.conversationMode === "continue") {
    const existing = conversations.get(message.conversationId);
    if (!existing) throw new Error("The requested browser conversation is not available.");
    const tab = await chrome.tabs.get(existing.tabId);
    if (!tab.url || !tab.url.startsWith(provider.origin + "/")) {
      throw new Error("Conversation tab no longer points to the expected provider.");
    }
    return tab;
  }

  const tab = await chrome.tabs.create({ url: provider.startUrl, active: false });
  const conversationId = crypto.randomUUID();
  conversations.set(conversationId, { providerId: message.providerId, tabId: tab.id });
  return { ...tab, __bridgeConversationId: conversationId };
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
  const tab = await getOrCreateTab(message);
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

  sendNative({
    type: "bridge.response",
    requestId: message.requestId,
    ok: true,
    providerId: message.providerId,
    conversationId: tab.__bridgeConversationId || message.conversationId,
    text: response.text,
    completedAt: new Date().toISOString()
  });
}

chrome.runtime.onConnect.addListener(port => {
  if (port.name !== "orchestrator-ui") return;
  port.onMessage.addListener(message => {
    try {
      connectNative();
      sendNative({ type: "bridge.request", ...message });
    } catch (error) {
      port.postMessage({ type: "bridge.error", error: String(error?.message || error) });
    }
  });
});
