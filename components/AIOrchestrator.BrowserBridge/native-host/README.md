# Native Messaging host

The browser launches this process through Chromium Native Messaging. It bridges the browser's framed standard input/output stream to the desktop application's local named pipe:

- Pipe name: `AIOrchestrator.BrowserBridge`
- Direction: duplex
- Frame: 4-byte little-endian byte length followed by UTF-8 JSON
- Maximum frame: 1 MiB

The desktop application is the named-pipe server and must create the pipe with a restrictive current-user-only ACL. The host is a client and does not create a listening network socket.

The host does not read browser cookies, credentials, profile databases, or password stores. It validates frame lengths and JSON syntax, then forwards the payload unchanged.

The Native Messaging manifest is generated/registered during the optional component installation step. Its `allowed_origins` must contain the exact ID of the installed extension; do not use a wildcard.
