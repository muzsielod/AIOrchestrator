# Structured implementation proposals

The local collaborative workflow uses four non-executing prompt roles: Planner, Implementer, Reviewer, and Tester. The Implementer returns a strict JSON proposal; the host validates it and can stage it for explicit human approval. A valid proposal is still untrusted model output, not permission to change files.

## Proposal contract

Schema version 1 has exactly three top-level properties: schemaVersion, summary, and edits. Each edit has exactly four properties: path, operation, expectedSha256, and content.

- One to three edits are allowed.
- Operations are replace or create; delete is not supported.
- Replace requires a 64-character hexadecimal SHA-256 value. Create requires a null expectedSha256.
- Paths must be relative and normalized. Traversal, rooted paths, Windows-invalid/reserved names, common secret/credential paths, and private-key/certificate formats are rejected.
- Proposed content is limited to 4,000 characters per edit and 10,000 characters total. The summary is limited to 500 characters. JSON output is bounded.
- Unknown or duplicate JSON properties, duplicate target paths, unsupported schema versions, Markdown fences, malformed JSON, and invalid hashes are rejected.

## Approval and application lifecycle

1. The local Implementer produces a proposal. The host parses it strictly; malformed proposals stop the collaboration before later roles run.
2. The user selects an application-managed detached worktree. Read-only preflight requires a clean worktree and exact HEAD, checks path and sensitive-file policy, verifies the replacement's exact SHA-256, and confirms create targets are absent with existing parent directories.
3. The host stores proposed contents and bounded original UTF-8 content for replacements in a Windows DPAPI CurrentUser-protected checkpoint. Each replacement source file is limited to 8 KiB. SQLite approval metadata contains the action fingerprint, repository/worktree/commit/checkpoint identity, target paths, and hashes—not source text.
4. The Approval Center loads the protected snapshot and verifies its action fingerprint, identities, original-content hash, and proposed-content hash. The approval dialog displays the request-time BEFORE and PROPOSED contents. Preview is read-only and does not approve or consume the action.
5. Approving records consent only. It does not write files. The approved request appears in a separate queue.
6. Applying requires a separate explicit Apply action and a second confirmation displaying the same protected before/after snapshot. The one-use consumer reloads the protected checkpoint and repeats preflight. The application service then repeats clean-worktree, HEAD, path, and file-hash checks immediately before mutation.
7. New files are created with no-overwrite atomic moves; replacements are atomic per file with backups. Ordinary failures trigger reverse-order rollback. Concurrent edits are preserved rather than silently overwritten. A failed rollback or incomplete cleanup retains a recovery directory and reports it.

The preview is a snapshot captured when the approval request was created, not a live file view. If the worktree or any target changes after approval, final preflight fails closed. Rejected, expired, and consumed workspace approvals cause their protected checkpoint payloads to be cleaned up on inbox refresh.

## Explicit boundaries and limitations

- Agent roles cannot write files, call tools, execute commands/tests, or perform GitHub writes.
- Applying a proposal does not stage, commit, push, create a pull request, dispatch a workflow, run a test, or execute a repository command.
- Each proposal is bounded to three edits; each proposed file is bounded to 4,000 characters; replacement source is bounded to 8 KiB.
- Per-file replacement is atomic and ordinary errors are rolled back in-process. A multi-file edit set is not process-crash or power-loss atomic. An unexpected termination can leave some files applied and transaction data requiring manual recovery.
- Per-worktree serialization is in-process only. The application does not claim kernel-enforced protection against hostile code running as the same Windows user racing filesystem paths.
- Local builds and tests are not sandboxed. The separate explicit test runner can execute repository-defined MSBuild targets and tests; use only trusted repositories.
- GitHub pushes, pull-request creation, and workflow dispatch remain separate, independently approved capabilities.

## Protected checkpoint compatibility

Workspace-edit checkpoint schema version 2 includes the request-time original text for replacements. A schema-v1 workspace-edit request from a short-lived older build cannot be previewed or applied by the schema-v2 implementation; it must reach expiry/terminal cleanup and a new request must be created. This is intentionally fail-closed.

See SECURITY-REVIEW.md for the residual-risk review and WINDOWS-ACCEPTANCE.md for the interactive desktop acceptance procedure.
