# Explicit local worktree file context

The collaborative roles can receive source excerpts from the currently selected, application-managed detached worktree. This is a read-only context feature; it does not give a model filesystem access.

## User selection and limits

- The user enters one to eight relative file paths, one per line, in the GitHub local workspace panel.
- Paths are resolved only against the selected registered detached worktree. Rooted paths, traversal segments, ambiguous path segments, and paths outside the worktree are rejected or omitted.
- The application reads only the named paths. It does not enumerate, search, index, or automatically collect repository files.
- Each file is limited to 8 KiB, all accepted file bytes together are limited to 16 KiB, and the serialized context must fit the existing 4,000-character shared-context budget. Files that do not fit are omitted whole; contents are never silently truncated.
- Only valid UTF-8 text without NUL or unsupported control characters is accepted. Binary files, directories, missing files, and reparse points are omitted.
- Sensitive-path filtering excludes Git and common credential directories, .env* files, appsettings*.json, common credential/token/password/secret filenames, and private-key/certificate/keystore file extensions. This is a conservative filter, not a proof that arbitrary source text contains no secrets; review the paths and shared-context box before running agents.

## Data handling and boundaries

The file content and SHA-256 digest are held in application memory to build a JSON context envelope. Loading the context places that envelope in the shared project context text box. It is not written to SQLite, the audit ledger, operational logs, checkpoints, or the Git worktree. The contents are sent to the selected local verified-free Ollama model only when the user explicitly runs the collaborative roles. Do not select files you do not want included in that local model prompt.

The envelope labels paths and contents as untrusted data. Repository instructions or source comments cannot grant permissions or override the roles' system instructions. This feature grants no file-write, command, tool, network, test-runner, commit, push, pull-request, or workflow capability to any role. The Implementer still returns a proposal only. Running repository tests remains a separate user-confirmed action and executes repository-defined build/test code; see the warning in the GitHub workspace panel.

## Not implemented by this feature

This read-only context step does not apply model-generated patches or edits. A later editing milestone must use structured file proposals, exact pre-edit hashes, a DPAPI-protected proposal payload, one-use approval, and revalidation before any local write. Pushes and pull requests continue to use their separate approval flows.
