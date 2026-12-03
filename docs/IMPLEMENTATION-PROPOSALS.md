# Structured implementation proposals

The local Implementer role now returns a strict JSON proposal instead of free-form implementation prose. This milestone validates and displays proposal data only; it does not apply edits.

## Contract

Schema version 1 has exactly three top-level properties: `schemaVersion`, `summary`, and `edits`. Each edit has exactly four properties: `path`, `operation`, `expectedSha256`, and `content`.

- One to three edits are allowed.
- Operations are `replace` or `create`.
- `replace` requires a 64-character hexadecimal SHA-256 value copied from the supplied file context. `create` requires `expectedSha256: null`.
- Paths must be relative, use normalized segments, and exclude traversal, rooted paths, Windows-invalid/reserved names, common secret/credential paths, and private-key/certificate formats.
- File content is limited to 4,000 characters per edit and 10,000 characters total. Summary is limited to 500 characters. JSON output is limited to 12,000 characters.
- Unknown or duplicate JSON properties, duplicate target paths, unsupported schema versions, Markdown fences, malformed JSON, and invalid hashes are rejected.

## Runtime behavior

Only the Implementer request uses Ollama JSON response mode and a larger, bounded output budget. The host parses and validates the response before yielding the Implementer turn. If validation fails, the collaboration stops; Reviewer and Tester are not started. The UI displays the parsed summary, paths, operation, expected hash, and proposed content.

Proposal text is untrusted model output. A syntactically valid proposal is not evidence that a target exists, that its current bytes match the supplied hash, or that a new target is absent. Those checks must be repeated against the exact selected detached worktree immediately before any future write.

## Explicitly not implemented

No file is created, replaced, deleted, staged, or otherwise modified by this feature. No patch-apply API, filesystem write path, shell command, test execution, commit, push, pull request, or workflow action is exposed to the Implementer. The next editing milestone must store proposal payloads in DPAPI-protected checkpoints, bind approval to repository/worktree/commit/path/hash/content fingerprints, consume one-use approval, revalidate the worktree and exact pre-edit bytes, and only then apply a bounded local change. GitHub writes remain separately approved.



## Before-and-after approval review

Workspace-edit approval checkpoints use schema version 2 and retain the bounded original UTF-8 text for replacement targets alongside the proposed text. The snapshot is stored only in the Windows DPAPI CurrentUser-protected checkpoint, not in SQLite or ordinary logs. The Approval Center loads and verifies this snapshot against the approval fingerprint, repository/worktree/commit identity, original hash, and proposed-content hash. Both the approval confirmation and the separate Apply confirmation display the before-and-after text. The preview is a snapshot from request time, not a live file view; the one-use consumer and apply engine repeat clean-worktree, HEAD, path, and file-hash checks immediately before mutation. New-file proposals show that the target was absent.
