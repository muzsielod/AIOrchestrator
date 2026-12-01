# Security and permission review

**Review date:** 2026-12-01  
**Scope:** Current main implementation through PR #35. This is a focused source/configuration review, not a penetration test, independent audit, or production-readiness certification.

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
- Per-task/monthly AI spending budgets and the explicit paid-call UI are not implemented; paid/unknown AI calls remain unavailable.
- Workflow dispatch can consume GitHub Actions minutes or invoke paid downstream services. The app cannot verify the account's plan, remaining minutes, spending limits, workflow contents, or downstream charges. Each dispatch requires an explicit confirmation that discloses this limitation; the user must check billing before approving.
- The .NET test runner is not a sandbox. It runs repository-defined MSBuild targets and tests, which may execute arbitrary local code or access the network. It requires explicit confirmation, a fixed command, NuGet.org-only restore configuration, a timeout, and bounded output. Test only trusted repositories.
- Collaborative roles are non-executing prompt roles on one verified-free local model. They cannot edit files, call tools, execute tests, or perform GitHub writes.

## Residual risks and limitations

- DPAPI CurrentUser and Windows Credential Manager protect data at rest from other users, not malicious code executing as the same Windows user.
- Local repository builds/tests execute with the user's privileges and are not sandboxed.
- GitHub workflow dispatch is intentionally powerful: the selected workflow may deploy, publish artifacts, or run arbitrary workflow code with repository-defined permissions.
- The app does not receive immediate GitHub authorization revocation webhooks; it detects invalidation at the next token-lifecycle validation.
- User-supplied task/context, repository text, model output, and workflow content remain untrusted. No prompt instruction can grant tools or permissions.
- Local Ollama inference has hardware, electricity, storage, and model-license implications even though no cloud API fee is incurred.
- A per-user Inno Setup build script and manual update policy are being added, but the installer compile has not yet been validated in CI; the installer is unsigned and there is no automatic updater. Backup/export and full production hardening remain outstanding.

## Validation performed

- Added regression coverage for bounded Git stdout capture.
- Existing test suite covers billing-policy fail-closed behavior, approval fingerprints/one-use consumption, secret-store and DPAPI boundaries, Git command argument/token handling, attachment constraints, GitHub token validation, and remote-write approval paths.
- CI remains the required validation gate for this review PR. Passing tests do not establish security or production readiness.
