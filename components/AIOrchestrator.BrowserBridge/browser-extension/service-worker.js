/* global chrome */
"use strict";

const NATIVE_HOST = "com.muzsielod.aiorchestrator_browser_bridge";
let nativePort = null;
let reconnectTimer = null;

function connectNative() {
  if (nativePort) return;
  if (reconnectTimer) {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
  }

  try {
    nativePort = chrome.runtime.connectNative(NATIVE_HOST);
    nativePort.onMessage.addListener(message => {
      // No provider adapter is currently enabled. The desktop may send a future
      // protocol capability probe, but this build does not automate provider websites.
      if (message?.type === "bridge.ping") {
        nativePort?.postMessage({
          type: "bridge.pong",
          protocolVersion: 1,
          extensionId: chrome.runtime.id
        });
      }
    });
    nativePort.onDisconnect.addListener(() => {
      nativePort = null;
      reconnectTimer = setTimeout(connectNative, 10000);
    });
    nativePort.postMessage({
      type: "bridge.hello",
      protocolVersion: 1,
      extensionId: chrome.runtime.id
    });
  } catch {
    nativePort = null;
    reconnectTimer = setTimeout(connectNative, 10000);
  }
}

chrome.runtime.onStartup.addListener(connectNative);
chrome.runtime.onInstalled.addListener(connectNative);
connectNative();
