# Security Model

## Threat model

AI Orchestrator handles private source code, provider credentials, GitHub access tokens, local files and project build/test commands. Treat provider responses, repository files, issues, pull-request descriptions, workflow logs, attachments and all model output as untrusted data.

## Credentials and account connections

- Prefer OAuth/device authorization only where the provider officially supports third-party desktop applications. Otherwise use the provider's documented API route.
- Never request consumer passwords, scrape login pages or copy browser cookies.
- Store API secrets and refresh tokens in Windows Credential Manager. Conversation/run snapshots use Windows DPAPI CurrentUser protection. SQLite stores opaque secret/checkpoint references and non-secret metadata.
- Never send GitHub tokens, provider credentials, private keys or environment files to an LLM specialist.
- Copilot uses the official Copilot CLI account and SDK. Ambient COPILOT_GITHUB_TOKEN, GH_TOKEN and GITHUB_TOKEN overrides block specialist dispatch so a different identity is not silently selected.
- Gemini consumer CLI OAuth is not used. Gemini generation uses the Gemini Developer API key route behind one-use approval; Google Cloud OAuth is read-only project/billing diagnostics, not inference authentication.
- Forgetting a provider account reference in AI Orchestrator is not the same as signing out or revoking the provider's OAuth grant.

## Cost controls

- Default automatic routing is FreeOnly.
- Paid and unknown-cost providers are not silently selected as specialists or automatic fallbacks.
- OpenRouter cloud specialist consent is session-only and still requires exact :free model pricing, account eligibility, provider health and current positive quota.
- Copilot specialist dispatch requires known positive chat quota, a session-only user attestation that the account is Copilot Free with additional usage disabled/$0, and a distinct Chat consent. The quota RPC does not verify plan or additional-usage budget. The attestation is not provider verification.
- Gemini/OpenAI API inference is separate from consumer subscriptions and requires an exact one-use approval. Unknown entitlement, billing state or quota is not treated as free.
- The application does not implement a global monthly spending cap or change provider billing settings.

## Local worktree isolation

- The agent works only in a registered, application-managed detached Git worktree.
- Local Git's original checkout is not the agent working directory. Work happens in an app-managed detached worktree under LocalAppData.
- File tools reject absolute paths, traversal, protected/sensitive names, secret files, binaries, invalid UTF-8 and reparse points.
- The model cannot supply an executable, shell fragment, Git command, GitHub URL or arbitrary tool name.
- Build/test commands are host-selected from known project manifests, require separate per-task authorization, have time/output bounds and run with common credential environment variables removed.
- This is not a sandbox. MSBuild, Gradle plugins, npm scripts and tests execute repository-defined code and may access the network or other resources available to the Windows account. Run commands only in trusted repositories.

## Traffic-light file-change gate

There is no direct write_file model tool and no separate approval-then-Apply path for agent file edits.

1. An agent submits exact proposed content with propose_file_change. The host records the current content/hash and scopes the proposal to the conversation, run and worktree. No file is written.
2. The coordinator must re-read the exact path after proposing.
3. GREEN source/document/test changes may be approved by the coordinator after re-read. The host verifies proposal scope and rechecks the current SHA-256 before atomically applying the exact proposed bytes.
4. YELLOW elevated-risk files (such as manifests, dependency surfaces, scripts, project configuration and CI/workflow definitions) pause for explicit user approval. The dialog shows the target, reason, current content and proposed content. Reject is the default; the host checks the hash again immediately before writing.
5. RED protected/sensitive/invalid paths and cross-chat/run/worktree proposals are blocked.
6. If the file changes between proposal and application, the proposal is stale and no write occurs.

Old persisted ModifyWorkspaceFiles approval records are retained only for backward-compatible display and rejection. They cannot be approved or applied; create a new proposal in Chats instead.

## GitHub remote actions

GitHub PR creation, one-ref non-force commit push and workflow dispatch are separate one-use approved operations. The exact action is revalidated immediately before execution. Repository read access does not imply write permission; the GitHub App needs the relevant least-privilege permission. Workflow dispatch may consume Actions minutes or trigger third-party charges that the app cannot verify.

## Conversation privacy and recovery

- Each chat has a separate transcript, selected worktree ID and active-run checkpoint.
- Snapshot content is DPAPI CurrentUser protected. SQLite holds opaque checkpoint references, not source contents or provider tokens.
- Recovery requires confirmation before replaying a pending side-effecting tool call because it may already have been dispatched before shutdown.
- The app process must remain running and Windows awake during active inference. Recovery checkpoints do not make the desktop app a background service.
- Backups are not encrypted as a whole; provider secrets and local worktrees are excluded. Protect exported archives accordingly.

## Security acceptance tests

- GREEN cannot apply without a coordinator reread of the exact target.
- YELLOW waits for explicit user approval and leaves files unchanged on rejection.
- A last-moment file hash change invalidates a YELLOW proposal.
- A proposal cannot be approved from another conversation/run/worktree.
- A model-supplied direct write tool and path traversal are blocked.
- Copilot requests require all independent consent/attestation/quota conditions.
- Missing protected checkpoints fail closed instead of returning empty chat history.
- FreeOnly rejects paid/unknown-priced provider calls and never silently falls back to paid inference.
- GitHub writes fail without the matching one-use approval.
