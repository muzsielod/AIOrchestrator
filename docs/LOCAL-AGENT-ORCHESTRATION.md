# Local Ollama coding agent

## Overview

The **Chats** page is the coding workspace. It supports multiple persistent conversations. Each conversation has its own transcript, active-run checkpoint and selected application-managed detached Git worktree. The local Ollama model is the only tool-using coordinator: it inspects the selected worktree, decomposes multi-part work, delegates bounded analysis to eligible specialists in parallel, reconciles their untrusted findings, and controls each proposed file change.

The primary navigation contains only **Chats** and **Settings**. Provider connections, GitHub repository access, local Git selection, approvals, activity queue, usage, audit history and backups are in Settings.

## Controller and worktree

The controller must support text input/output and report native tool-calling support in Ollama model metadata. Auto selection prefers the lightest eligible installed model by reported parameter count and model size, then loaded-state metadata and model ID as deterministic tie-breakers. This is a sizing heuristic, not a measured benchmark.

Each conversation selects an application-managed detached worktree. GitHub App repositories and local Git repositories are exposed through a unified host catalog. The original local checkout remains outside the agent's writable root; local Git work happens in a detached worktree under the AI Orchestrator LocalAppData workspace.

## Host tool catalogue

The controller receives a fixed set of bounded tools:

| Tool | Purpose | Authorization |
|---|---|---|
| list_files | List entries in a relative project directory | Selected registered worktree |
| read_file | Read bounded UTF-8 text | Selected registered worktree |
| search_text | Literal text search across bounded non-sensitive files | Selected registered worktree |
| propose_file_change | Submit complete proposed contents for review; does not write | Per-task file-change permission |
| approve_file_change | Ask the host to apply one reviewed GREEN proposal | Exact coordinator reread, proposal scope and hash checks; YELLOW additionally requires user approval |
| git_status | Report detached worktree identity, recorded HEAD and dirty state | Selected registered worktree |
| run_build / run_tests | Invoke host-detected project command | Separate per-task build/test authorization |
| delegate_specialist_tasks | Dispatch up to three distinct read-only analysis tasks concurrently | Provider eligibility and explicit session-consent rules |
| consult_free_models | Request additional independent review | FreeOnly routing, live quota and session consent |

There is no direct write_file tool. A worker cannot bypass the change gate with an arbitrary shell, filesystem, Git, GitHub or network tool. The host resolves every path inside the selected detached worktree and rejects traversal, absolute paths, protected names, sensitive files, binaries, invalid UTF-8 and reparse points.

## Traffic-light file-change gate

Every file modification follows one host-enforced workflow:

1. The coordinator submits the complete proposed content with propose_file_change. The host records the original content (when present), baseline SHA-256, path, reason, conversation ID, run ID and worktree ID. Nothing is written.
2. The coordinator must call read_file again for that exact path. The host marks the proposal as reviewed only when the reread matches the recorded baseline.
3. The host classifies the change:
   - **GREEN** — ordinary source, documentation and test changes. After the reread, the coordinator may request approval. The host verifies the proposal belongs to that exact conversation/run/worktree, rechecks the current hash and atomically applies only the proposed bytes.
   - **YELLOW** — elevated-risk project configuration, manifests, dependency files, scripts and CI/workflow definitions. The task pauses for a user dialog showing the target, reason, original contents and proposed replacement. Reject is the default. After approval, the host rechecks the baseline immediately before writing.
   - **RED** — protected/sensitive paths, invalid paths, binary/reparse-point targets, missing task authorization, cross-conversation proposals and other policy violations. The host refuses the change.
4. A stale proposal is discarded. An external edit made while the user is reviewing causes a new hash mismatch and no write.

The host applies the exact proposed bytes atomically. No worker has a direct write capability. Git push, PR creation and workflow dispatch are separate, one-use approval-controlled actions.

## Specialist providers

The Ollama coordinator may assign up to three distinct, bounded tasks concurrently. Provider/model selection is pinned and independently checked. Specialist responses are untrusted task data; Ollama verifies claims against the actual worktree and remains responsible for all changes.

- **ChatGPT / Codex** — the official Codex CLI ChatGPT OAuth route. A Chat session switch enables read-only Codex review in a sandbox. Codex may inspect the selected worktree but cannot write, build or test. Requests consume the user's ChatGPT plan allowance. ChatGPT web conversations, history and memories are not imported.
- **GitHub Copilot** — the official Copilot CLI browser OAuth route and Copilot SDK. The CLI owns its Windows Credential Manager credential; AI Orchestrator stores only non-secret connection metadata. Copilot receives only the bounded assignment question and has no repository, file, shell, build/test or other tools. Dispatch requires positive known chat allowance, a session-only user attestation that the account is Copilot Free with additional usage disabled or set to $0, and a separate Chat session consent. The quota RPC does not expose the plan or additional-usage budget, so the attestation is not provider verification. Ambient COPILOT_GITHUB_TOKEN, GH_TOKEN or GITHUB_TOKEN overrides block the route to prevent silently using a different credential.
- **OpenRouter Free** — optional specialist candidates only when the account, exact :free model, price, health and current positive quota pass existing FreeOnly checks and session consent is enabled. Questions are sent to OpenRouter and its upstream provider; source files are not attached automatically.
- **Gemini** — no consumer Google-account OAuth adapter is provided. Google ended the Gemini Code Assist consumer Login-with-Google route for Gemini CLI on June 18, 2026, and the Gemini CLI terms prohibit third-party use of that consumer OAuth. The Gemini Developer API key integration is a separate explicit one-use approval route; model catalog access does not prove free entitlement or remaining quota. Google Cloud OAuth in Settings is a separate read-only project/billing diagnostic. Vertex AI is a separate supported API route, not a consumer CLI login.

No API-key or unknown-cost provider enters the automatic specialist route. The app does not silently fall back to a paid provider.

## Multi-chat persistence and recovery

Each conversation stores its visible transcript and, while a task is active, the bounded controller history, model, selected worktree, per-task permissions, turn/tool counts, stage and pending tool-call metadata. The serialized snapshot is protected using Windows DPAPI CurrentUser. SQLite stores only conversation metadata and an opaque checkpoint reference; prompts, source files, tool arguments and provider credentials are not stored in ordinary SQLite rows.

The app checkpoints before model/tool dispatch and after tool completion. On restart, an interrupted conversation can be resumed or explicitly discarded. Replaying a pending side-effecting operation requires separate confirmation because the external operation may already have taken effect before shutdown. A conversation with an active/interrupted run cannot be deleted or assigned a different worktree until the run is resumed or discarded.

The app process must remain running and Windows must remain awake for active inference. Checkpoints support manual recovery after restart; they do not turn the desktop app into a Windows service or guarantee unattended completion after shutdown.

## Build and test commands

The host detects only fixed patterns for .NET solutions/projects, Android Gradle wrappers, Node projects with explicit build/test scripts, and Python projects. The model cannot provide an executable or arbitrary shell. Build/test authorization is separate from file-change authorization.

Build files and test suites are repository-defined executable code. They may restore packages, access the network and perform other operations available to the Windows account. The process has time/output limits and common credentials are removed from its environment, but this is not a security sandbox. Run commands only in repositories you trust.
