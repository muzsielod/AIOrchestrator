# Native Messaging host

The browser launches this process through Chromium Native Messaging. It bridges the browser's framed standard input/output stream to the desktop application's local named pipe:

- Pipe name: `AIOrchestrator.BrowserBridge`
- Direction: duplex
- Frame: 4-byte little-endian byte length followed by UTF-8 JSON
- Maximum frame: 1 MiB

The desktop app is the named-pipe server and creates it with a current-user-only restriction. The host is a client and does not create a listening network socket.

The host validates frame lengths and JSON syntax, then forwards payloads unchanged. In the current transport-only build, the extension sends a `bridge.hello` handshake and no provider prompts or responses are exchanged.

The Native Messaging manifest is generated/registered during optional activation in AIOrchestrator Settings. Its `allowed_origins` contains only the pinned extension ID; no wildcard is used.

The host does not read browser cookies, credentials, profile databases, or password stores.
