# Browser Bridge protocol v1 — transport-only handshake

The current release implements connection establishment only. It does not send prompts to provider websites or extract provider responses.

## Framing

All messages are UTF-8 JSON objects framed as a 4-byte little-endian signed length followed by exactly that many bytes. Frames are limited to 1 MiB.

The Windows desktop app owns a named-pipe server named `AIOrchestrator.BrowserBridge`. It creates the pipe with `PipeOptions.CurrentUserOnly` and accepts one Native Messaging host client at a time.

The Native Messaging host forwards the browser's standard-input frames to the named pipe and named-pipe frames to standard output without changing JSON payloads.

## Extension to desktop

After the user clicks **Connect** in the extension toolbar popup and Native Messaging connects, the extension sends:

```json
{
  "type": "bridge.hello",
  "protocolVersion": 1,
  "extensionId": "mefnkjjppelkhmcpopjpmimnijopgndc"
}
```

The desktop validates the protocol version and the pinned extension ID before keeping the local connection open.

After validation, the desktop acknowledges the handshake:

```json
{
  "type": "bridge.connected",
  "protocolVersion": 1
}
```

The extension popup reports **Connected** only after receiving this acknowledgement; merely launching the Native Messaging host is not considered a successful connection.

## Desktop to extension

No provider request is currently implemented. The extension has no provider host permissions, no content scripts, and no active provider adapters. No prompt or account data is sent to any provider website.

The extension recognizes a reserved `bridge.ping` message and can answer with `bridge.pong`; the current desktop app does not send pings.

## Future protocol changes

Provider request/response messages must not be added until a provider-specific adapter has passed the eligibility checklist in [BROWSER-BRIDGE-PROVIDER-POLICY.md](../../docs/BROWSER-BRIDGE-PROVIDER-POLICY.md). Any future protocol must validate request IDs, provider IDs, conversation IDs, prompt and response sizes, finite timeouts, and unknown outcomes after disconnect. It must never automatically retry a request that may already have reached a provider website.

## Security

- The Native Messaging manifest allows only the pinned Browser Bridge extension ID.
- The extension currently requests only the `nativeMessaging` permission.
- The desktop pipe is restricted to the current Windows user; this is a same-user boundary, not a process-identity boundary.
- No arbitrary provider URLs, scripts, selectors, or origins are accepted.
- No prompts, responses, cookies, credentials, or browser profile data are logged or persisted by this transport.
