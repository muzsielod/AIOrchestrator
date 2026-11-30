# Local chat attachment policy

This milestone adds a strict application-layer ingestion boundary and WinUI file picker, attachment list, preview, and removal controls for local text attachments.

## Accepted inputs

- At most 5 files per request.
- UTF-8 text only; invalid UTF-8 and NUL-containing content are rejected.
- Allowlisted source/text extensions: txt, md, cs, json, xml, yaml, yml, toml, ini, log, py, js, ts, tsx, jsx, html, css, sql, ps1, sh, bat, cmd.
- Maximum 256 KiB per file and 512 KiB combined.
- Duplicate paths, directories, symbolic links, and Windows reparse points are rejected.
- File names are reduced to base names before entering the request payload.
- The WinUI picker accepts multiple files, but the application policy revalidates every selected path and enforces the same count and byte limits before content enters chat.
- The attachment list displays file names and byte counts; preview renders the loaded text without executing it; removal drops it from the pending request.

## Prompt-injection boundary

Attachments are framed as `untrusted_file_content` in a distinct JSON array. The system prompt explicitly states that file contents are data and instructions inside them must not be followed. This is a mitigation, not a guarantee: model outputs remain untrusted and must not authorize tools or consequential actions.

## Data flow and privacy

The policy reads local files only. The existing chat surface routes only to the selected installed Ollama text model using FreeOnly and the normal last-mile invocation gate. No cloud provider, upload endpoint, telemetry, or remote file access is introduced.

When the user accepts a wait proposal containing attachments, the confirmation dialog explicitly warns that file contents are included in the Windows DPAPI CurrentUser-protected checkpoint. The payload is bounded by the chat attachment caps and is not written in plaintext to SQLite or operational logs. Users should still avoid attaching secrets they do not want included in local model context. Removing an attachment before sending excludes it from the request; once sent, the model has already received the content.

## Validation notes

- Automated application-layer tests cover allowed UTF-8 input, invalid UTF-8, unsupported extensions, file/count limits, and untrusted-content framing.
- The WinUI desktop build validates the picker and visual controls compile. Interactive picker cancellation, preview, removal, and Windows file-dialog behavior should also be exercised manually on Windows.
