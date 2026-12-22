/* global chrome */
"use strict";

const NATIVE_HOST = "com.muzsielod.aiorchestrator_browser_bridge";
let nativePort = null;
let lastConnectionError = null;

function connectNative() {
  if (nativePort) return { ok: true, connected: true };

  try {
    nativePort = chrome.runtime.connectNative(NATIVE_HOST);
    nativePort.onMessage.addListener(message => {
      // Reserved for a future, explicitly approved provider adapter.
      if (message?.type === "bridge.ping") {
        nativePort?.postMessage({
          type: "bridge.pong",
          protocolVersion: 1,
          extensionId: chrome.runtime.id
        });
      }
    });
    nativePort.onDisconnect.addListener(() => {
      lastConnectionError = chrome.runtime.lastError?.message || "Native Messaging host disconnected.";
      nativePort = null;
      chrome.runtime.sendMessage({
        type: "bridge.connectionChanged",
        connected: false,
        error: lastConnectionError
      }).catch(() => {});
    });
    nativePort.postMessage({
      type: "bridge.hello",
      protocolVersion: 1,
      extensionId: chrome.runtime.id
    });
    lastConnectionError = null;
    return { ok: true, connected: true };
  } catch (error) {
    nativePort = null;
    lastConnectionError = String(error?.message || error);
    return { ok: false, connected: false, error: lastConnectionError };
  }
}

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  if (message?.type === "bridge.connect") {
    sendResponse(connectNative());
    return false;
  }
  if (message?.type === "bridge.status") {
    sendResponse({
      ok: true,
      connected: Boolean(nativePort),
      error: lastConnectionError
    });
    return false;
  }
  return false;
});
