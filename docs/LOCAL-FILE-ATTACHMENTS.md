# Local file attachments and context preview

The Chat & tasks page supports explicitly selected text/code files for the local Ollama route only.

## Selection and limits

- Windows file picker; no directory crawling, recursive indexing, or background filesystem access.
- Up to four files per message.
- Allowlisted text/code extensions only: txt, md, cs, json, xml, yaml/yml, toml, py, js/ts/tsx/jsx, html, css, sql, sh, ps1, csproj, sln, props, targets, gitignore, editorconfig.
- Secret-like filenames (including .env, credentials, tokens, passwords and private-key names) are rejected.
- Each file must be 1 byte to 8 KiB; combined attachment text is capped at 12 KiB.
- Binary content is rejected.

## User control and context handling

The user sees the full text preview and filenames before sending. Attachments are not sent merely by selecting them; pressing Send is the explicit action. Content is inserted as untrusted reference material and the system instruction tells the model not to follow instructions embedded in files. This is a prompt-injection mitigation, not a guarantee that a model will obey it.

Attachments remain in app memory until sent or cleared. The send action clears the attachment list after constructing the request. The resulting chat request goes only through the existing loopback Ollama adapter, selected installed model, FreeOnly policy and last-mile invocation gate. No cloud provider, Gemini, Copilot, API, GitHub action, tool execution, or model download is involved.

The bounded chat request may be included in a DPAPI CurrentUser-protected checkpoint only if the user later accepts a wait proposal. The existing session-only transcript and secret-redacted operational logging boundaries remain in force.

## Limitations

This is text/code context only; no image, PDF, Office document, archive, executable, source-control secret, or entire-folder attachment. The filename denylist and extension allowlist reduce accidental disclosure but cannot detect secrets embedded in otherwise ordinary source files. Review the preview before sending and do not attach secrets or private keys.
