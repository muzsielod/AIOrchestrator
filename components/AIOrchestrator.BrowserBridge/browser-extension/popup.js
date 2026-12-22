/* global chrome */
"use strict";

const statusElement = document.getElementById("status");
const connectButton = document.getElementById("connect");

function showStatus(connected, error, connecting = false) {
  if (connected) {
    statusElement.textContent = "Connected to the local desktop transport. No provider adapters are enabled.";
    connectButton.textContent = "Connected";
    connectButton.disabled = true;
  } else if (connecting) {
    statusElement.textContent = "Waiting for the desktop app to acknowledge the local connection…";
    connectButton.textContent = "Connecting…";
    connectButton.disabled = true;
  } else {
    statusElement.textContent = error
      ? "Not connected: " + error
      : "Not connected. Start AIOrchestrator and enable Browser Bridge in Settings.";
    connectButton.textContent = "Connect to AIOrchestrator";
    connectButton.disabled = false;
  }
}

function refreshStatus() {
  chrome.runtime.sendMessage({ type: "bridge.status" }, response => {
    if (chrome.runtime.lastError) {
      showStatus(false, chrome.runtime.lastError.message);
      return;
    }
    showStatus(Boolean(response?.connected), response?.error, Boolean(response?.connecting));
  });
}

connectButton.addEventListener("click", () => {
  connectButton.disabled = true;
  statusElement.textContent = "Connecting to the local desktop app…";
  chrome.runtime.sendMessage({ type: "bridge.connect" }, response => {
    if (chrome.runtime.lastError) {
      showStatus(false, chrome.runtime.lastError.message);
      return;
    }
    showStatus(Boolean(response?.connected), response?.error, Boolean(response?.connecting));
  });
});

chrome.runtime.onMessage.addListener(message => {
  if (message?.type === "bridge.connectionChanged") {
    showStatus(Boolean(message.connected), message.error, false);
  }
});

refreshStatus();
