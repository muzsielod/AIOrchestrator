# Security and permission review

**Review date:** 2026-12-03  
**Scope:** Current main implementation through PR #62, including approval-gated workspace file application and the protected before/after review snapshot. This is a focused source/configuration review, not a penetration test, independent audit, or production-readiness certification.

## Findings and changes

### Git subprocess output was buffered without an in-flight cap

GitCommandRunner previously read stdout and stderr fully into strings, then checked the 1 MiB limit. A noisy or hostile repository operation could therefore allocate unbounded memory before the check.

**Change in PR #36:** both streams are now drained concurrently into bounded 1 MiB buffers. Once a stream reaches its cap, remaining characters are drained without retention so Git cannot block on a full pipe. The operation fails with InvalidDataException after process completion if either stream exceeded its cap. Reader buffers are cleared after use. A regression test creates a local Git config that emits more than the cap.

### GitHub permissions and remote-write boundaries

| Capability | GitHub App permission | Application boundary |
|---|---|---|
| Installation/repository discovery | Metadata: read | Read-only; fresh user-token validation before each page |
| Browser/local HTTPS clone | Contents: read | Read-only; transient token handling |
| Pull-request creation | Pull requests: write | 15-minute exact approval; one POST; consumed before write |
| Local commit push | Contents: write | 15-minute exact approval; clean managed detached worktree; one ref; no force |
| Workflow dispatch | Actions: write | 15-minute exact approval; one workflow/ref; no inputs; explicit cost warning |

The application never changes GitHub App permissions, grants repository access, or requests administration/secrets permissions. Pull-request merge, issue writes, deployments, and workflow inputs are not implemented.

### Cost and execution boundaries

- AI inference remains local Ollama through FreeOnly. No cloud AI inference, paid API fallback, or Copilot inference is enabled.
- Per-task/monthly AI spending budgets are not implemented. The generic paid-call request UI creates a short-lived approval record only; neither creating nor approving the record executes inference, changes billing settings, or enables paid/unknown-cost routes. Existing provider execution remains governed by each separately reviewed one-use inference service and its last-mile checks.
- Workflow dispatch can consume GitHub Actions minutes or invoke paid downstream services. The app cannot verify the account's plan, remaining minutes, spending limits, workflow contents, or downstream charges. Each dispatch requires an explicit confirmation that discloses this limitation; the user must check billing before approving.
- The .NET test runner is not a sandbox. It runs repository-defined MSBuild targets and tests, which may execute arbitrary local code or access the network. It requires explicit confirmation, a fixed command, NuGet.org-only restore configuration, a timeout, and bounded output. Test only trusted repositories.
- Collaborative roles are non-executing prompt roles on one verified-free local model. The Implementer can return only a strict, bounded JSON create/replace proposal; the host rejects malformed/unsafe proposals and displays valid ones without applying them. Roles cannot edit files, call tools, execute tests, or perform GitHub writes. PR #57 adds read-only preflight against the selected managed detached worktree: it requires a clean worktree and exact HEAD, rejects sensitive/traversal/reparse-point paths, verifies replacement hashes against strict UTF-8 files within the 8 KiB source limit, and confirms create targets are absent with existing parent directories. PR #58 stores exact proposal contents only in the DPAPI CurrentUser-protected checkpoint store and creates a metadata-only `ModifyWorkspaceFiles` approval record whose fingerprint binds repository/worktree/commit/checkpoint identity, target paths, original hashes/absence, and proposed-content hashes. PR #59 validates that exact fingerprint, reloads and verifies the checkpoint, repeats read-only preflight, and atomically consumes the exact approval before returning an immutable in-memory plan. PR #60 adds an apply service that accepts only that one-shot plan, serializes in-process transactions per managed worktree, repeats clean-worktree/HEAD/hash validation after staging durable transaction files outside the worktree, then creates new files with no-overwrite atomic moves and replaces existing files atomically with backups. If any edit fails, completed edits are rolled back in reverse order; rollback first captures the current target atomically and verifies it still contains the transaction's proposed content so an intervening user edit is preserved rather than deleted or overwritten. A failed rollback or incomplete transaction-file cleanup retains its recovery directory and reports affected paths. PR #61 wires the flow into WinUI: a proposal card can create a short-lived DPAPI-backed approval request for the currently selected detached worktree; the approval inbox lists pending requests separately from approved-but-not-applied workspace edits; approving only records consent, while a second explicit Apply action and confirmation invokes one-use consumption and the file-apply service. The UI never applies a proposal merely because it was approved. SQLite, JSON, and in-memory approval stores expose an approved-workspace query and a terminal-state query. Rejected, expired, and consumed workspace approvals cause their protected checkpoint payloads to be deleted on inbox refresh; cleanup failures are surfaced. Applying still does not stage, commit, push, create a PR, dispatch a workflow, or run tests/commands. PR #62 adds a bounded original-file text snapshot to the DPAPI CurrentUser checkpoint. The approval and apply confirmation dialogs load and verify the same protected before/after snapshot against the approval fingerprint and content hashes; previewing does not consume approval or perform a live read/write. The snapshot is explicitly labeled as request-time data, and the final one-use consumer plus apply service repeat worktree, HEAD and file-hash validation before mutation.

## Residual risks and limitations

- DPAPI CurrentUser and Windows Credential Manager protect data at rest from other users, not malicious code executing as the same Windows user.
- Local repository builds/tests execute with the user's privileges and are not sandboxed.
- GitHub workflow dispatch is intentionally powerful: the selected workflow may deploy, publish artifacts, or run arbitrary workflow code with repository-defined permissions.
- The app does not receive immediate GitHub authorization revocation webhooks; it detects invalidation at the next token-lifecycle validation.
- Workspace edit replacement is atomic per file, with in-process rollback for ordinary failures; a multi-file edit set is not power-loss/process-crash atomic. An unexpected process termination between file operations can leave a transaction directory or partially applied worktree for manual recovery. Path/hash checks are repeated immediately before mutation, but the application does not claim kernel-enforced protection against hostile code running as the same Windows user racing filesystem paths.
- User-supplied task/context, repository text, model output, and workflow content remain untrusted. No prompt instruction can grant tools or permissions.
- Local Ollama inference has hardware, electricity, storage, and model-license implications even though no cloud API fee is incurred.
- Windows CI validates the self-contained release, Inno Setup compilation, and per-user install/in-place-upgrade/uninstall lifecycle. PR #63 publishes the validated installer and SHA-256 checksum as a short-lived Actions artifact so the interactive Windows 11 acceptance procedure can be performed. The installer remains unsigned: its checksum detects corruption but is not a signature or publisher-authenticity proof. Interactive launch and end-to-end UI behavior still require human validation on a Windows 11 desktop, and there is no automatic updater. Backup/export is implemented in PR #38 with an unencrypted archive, current-user DPAPI constraint, staged restore and rollback journal; it is not an authenticated or cross-machine migration format. Full production hardening remains outstanding.

## Validation performed

- Added regression coverage for bounded Git stdout capture.
- Existing test suite covers billing-policy fail-closed behavior, approval fingerprints/one-use consumption, secret-store and DPAPI boundaries, Git command argument/token handling, attachment constraints, GitHub token validation, and remote-write approval paths.
- CI remains the required validation gate for this review PR. Passing tests do not establish security or production readiness.


## Backup and restore review (PR #38)

- SQLite is exported using the online backup API rather than copying the live database/WAL files.
- The archive uses a versioned manifest, bounded entry counts/sizes, SHA-256 per-file digests, strict entry-name allowlisting, streaming extraction, SQLite integrity/schema validation, and database-to-checkpoint reference checks.
- On Windows, checkpoint DPAPI ciphertext is decrypted only for validation under the current user; plaintext is zeroed and never added to the archive.
- Restore is a staged next-startup action. A per-user data-directory process lock prevents another AI Orchestrator process from opening the same data root. A durable journal, explicit RolledBack marker before cleanup, and pre-restore rollback snapshot handle interrupted replacement. Users can cancel a scheduled restore before restart.
- Residual limitation: the archive is not encrypted or authenticated. Checksums do not prove who created it. Credential Manager secrets, local Git data, Ollama model files, logs, and session-only chat are excluded. DPAPI checkpoint restore is supported only under the same Windows user profile/installation.
- The Actions artifact contains the unsigned installer and its SHA-256 checksum only after CI has passed the Inno Setup compile and per-user install/upgrade/uninstall lifecycle. It is a short-lived test artifact, not a signed release. Interactive launch and end-to-end UI behavior still require manual Windows 11 acceptance.
