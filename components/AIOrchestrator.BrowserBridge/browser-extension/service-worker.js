/* global chrome */
"use strict";

const NATIVE_HOST = "com.muzsielod.aiorchestrator_browser_bridge";
let nativePort = null;
let desktopConnected = false;
let lastConnectionError = null;

function connectNative() {
  if (nativePort) return { ok: true, connected: desktopConnected, connecting: !desktopConnected };

  try {
    nativePort = chrome.runtime.connectNative(NATIVE_HOST);
    desktopConnected = false;
    nativePort.onMessage.addListener(message => {
      if (message?.type === "bridge.connected" && message.protocolVersion === 1) {
        desktopConnected = true;
        lastConnectionError = null;
        chrome.runtime.sendMessage({
          type: "bridge.connectionChanged",
          connected: true
        }).catch(() => {});
      }
    });
    nativePort.onDisconnect.addListener(() => {
      lastConnectionError = chrome.runtime.lastError?.message || "Native Messaging host disconnected.";
      nativePort = null;
      desktopConnected = false;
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
    return { ok: true, connected: false, connecting: true };
  } catch (error) {
    nativePort = null;
    desktopConnected = false;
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
      connected: desktopConnected,
      connecting: Boolean(nativePort) && !desktopConnected,
      error: lastConnectionError
    });
    return false;
  }
  return false;
});
