# Browser Bridge protocol v1

All messages are UTF-8 JSON objects framed as a 4-byte little-endian signed length followed by exactly that many bytes. Frames are limited to 1 MiB. The desktop app owns a current-user-only named-pipe server named `AIOrchestrator.BrowserBridge`. The Native Messaging host forwards frames without modifying their JSON payload.

## Desktop to extension

```json
{
  "type": "provider.send",
  "requestId": "unique-id-8-or-more",
  "providerId": "chatgpt",
  "conversationMode": "new",
  "conversationId": null,
  "prompt": "Question text"
}
```

- `conversationMode` is `new` or `continue`.
- A new conversation returns an opaque extension-owned `conversationId`.
- Continue requests must use the same provider and a live tab previously created by this extension.
- The extension rejects provider IDs outside its compiled allowlist.

## Extension to desktop

Success:

```json
{
  "type": "bridge.response",
  "requestId": "unique-id-8-or-more",
  "ok": true,
  "providerId": "chatgpt",
  "conversationId": "opaque-id",
  "text": "Assistant response",
  "completedAt": "2026-12-21T20:00:00.000Z"
}
```

Failure:

```json
{
  "type": "bridge.response",
  "requestId": "unique-id-8-or-more",
  "ok": false,
  "error": "A concise diagnostic"
}
```

The desktop must match responses to the exact outstanding request ID, reject unknown/late responses, apply a finite request timeout, and never retry a request after it may have been submitted to the website. A lost connection after dispatch is an unknown outcome, not proof that the request was not sent.

## Security

- The desktop pipe server must use a current-user-only ACL and reject multiple concurrent clients unless explicitly supported.
- Validate message type, request ID, provider ID, conversation mode, prompt length, and response size at both ends.
- Do not accept arbitrary URLs, JavaScript, selectors, or provider origins from desktop messages.
- Do not log prompts or full responses by default.
- Do not persist website credentials or cookies.
