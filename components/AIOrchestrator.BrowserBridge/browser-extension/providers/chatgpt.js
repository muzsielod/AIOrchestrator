/* global chrome */
"use strict";

/*
 * ChatGPT adapter scaffold.
 *
 * The adapter deliberately uses visible DOM controls only. It fails closed if the page
 * structure is unfamiliar; selectors must be verified against the current website before
 * this adapter is considered supported.
 */

function findComposer() {
  return document.querySelector("textarea#prompt-textarea")
    || document.querySelector('[contenteditable="true"][data-testid=" რთcomposer"]')
    || document.querySelector('[contenteditable="true"][role="textbox"]');
}

function readAssistantText() {
  const messages = document.querySelectorAll('[data-message-author-role="assistant"]');
  const last = messages[messages.length - 1];
  return last?.innerText?.trim() || "";
}

function isGenerating() {
  return Boolean(
    document.querySelector('button[aria-label*="Stop"]')
    || document.querySelector('button[data-testid*="stop"]')
  );
}

function waitForCompletion(timeoutMs = 180000) {
  return new Promise((resolve, reject) => {
    const started = Date.now();
    let lastText = "";
    let stableSince = 0;
    const poll = () => {
      if (Date.now() - started > timeoutMs) {
        reject(new Error("Timed out waiting for the ChatGPT response."));
        return;
      }
      const text = readAssistantText();
      if (text && text === lastText && !isGenerating()) {
        if (!stableSince) stableSince = Date.now();
        if (Date.now() - stableSince >= 1800) {
          resolve(text);
          return;
        }
      } else {
        stableSince = 0;
      }
      lastText = text;
      setTimeout(poll, 350);
    };
    poll();
  });
}

async function submitPrompt(prompt) {
  const composer = findComposer();
  if (!composer) {
    throw new Error("ChatGPT composer was not found. The page may have changed or require sign-in.");
  }

  composer.focus();
  if (composer instanceof HTMLTextAreaElement) {
    const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set;
    setter.call(composer, prompt);
    composer.dispatchEvent(new Event("input", { bubbles: true }));
  } else {
    composer.textContent = prompt;
    composer.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: prompt }));
  }

  const form = composer.closest("form");
  const submit = form?.querySelector('button[type="submit"]')
    || document.querySelector('button[data-testid="send-button"]');
  if (submit && !submit.disabled) {
    submit.click();
  } else {
    composer.dispatchEvent(new KeyboardEvent("keydown", {
      key: "Enter",
      code: "Enter",
      bubbles: true,
      cancelable: true
    }));
  }

  return await waitForCompletion();
}

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  if (message?.type !== "provider.execute") return false;
  (async () => {
    try {
      const text = await submitPrompt(message.prompt);
      sendResponse({ ok: true, text });
    } catch (error) {
      sendResponse({ ok: false, error: String(error?.message || error) });
    }
  })();
  return true;
});
