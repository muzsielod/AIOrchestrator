# Local chat attachment policy

This milestone adds a strict application-layer ingestion boundary for local text attachments. It does not yet add a file picker or preview/removal UI; those remain a separate milestone.

## Accepted inputs

- At most 5 files per request.
- UTF-8 text only; invalid UTF-8 and NUL-containing content are rejected.
- Allowlisted source/text extensions: txt, md, cs, json, xml, yaml, yml, toml, ini, log, py, js, ts, tsx, jsx, html, css, sql, ps1, sh, bat, cmd.
- Maximum 256 KiB per file and 512 KiB combined.
- Duplicate paths, directories, symbolic links, and Windows reparse points are rejected.
- File names are reduced to base names before entering the request payload.

## Prompt-injection boundary

Attachments are framed as `untrusted_file_content` in a distinct JSON array. The system prompt explicitly states that file contents are data and instructions inside them must not be followed. This is a mitigation, not a guarantee: model outputs remain untrusted and must not authorize tools or consequential actions.

## Data flow and privacy

The policy reads local files only. The existing chat surface routes only to the selected installed Ollama text model using FreeOnly and the normal last-mile invocation gate. No cloud provider, upload endpoint, telemetry, or remote file access is introduced.

When the user later accepts a wait proposal, the existing protected checkpoint flow stores the provider request payload using Windows DPAPI CurrentUser. The payload is bounded by the chat attachment caps and is not written in plaintext to SQLite. Users should still avoid attaching secrets they do not want included in local model context.

## Remaining work

- Add WinUI file picker and visible attachment list/preview/removal.
- Add end-to-end UI tests for picker limits and cancellation.
- Add explicit user-visible confirmation when attachments are included in a wait checkpoint.
