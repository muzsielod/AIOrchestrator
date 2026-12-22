# AI Orchestrator

AI Orchestrator is a local-first Windows 11 multi-agent development workspace. The main interface is a list of persistent chats. Each chat can be associated with its own GitHub or local Git worktree. A local Ollama model acts as the central coordinator; connected specialist agents can take independent work packages, return findings in parallel, and be reconciled by the coordinator.

The host—not an LLM—owns repository access, file-change approval, build/test execution, provider eligibility and GitHub remote-write permissions.

## Product principles

- **One coordinator, multiple specialists.** Ollama (or another installed tool-capable local controller in a future provider implementation) is the central tool-using agent. Specialists receive bounded tasks and return untrusted results; they do not get direct file-write or project-command tools.
- **Multiple independent chats.** Create, switch, rename and delete conversations. Transcripts, run checkpoints and selected worktree IDs are stored separately per chat. The original conversation from the former single-chat design is migrated instead of discarded.
- **GitHub or local Git.** Select an accessible GitHub repository or an existing local Git working-tree root. Both sources use application-managed detached worktrees. The agent does not edit the original local checkout.
- **The traffic-light gate controls every file change.** Agents propose complete changes. The coordinator re-reads the exact target and reviews the proposal. The host checks a SHA-256 baseline again immediately before applying the exact proposed text atomically. GREEN changes may proceed after coordinator approval; YELLOW changes pause for explicit user approval; RED changes are blocked.
- **Account login is not API billing.** ChatGPT/Codex and GitHub Copilot use their official CLI OAuth account routes without an API key. Copilot is a read-only specialist and requires a positive chat allowance, session-only Copilot Free/$0-overage attestation and separate Chat consent. Gemini consumer CLI OAuth is not used; Gemini Developer API requests remain one-use approved.
- **Privacy by default.** Provider credentials are held by OS-protected stores. Conversation snapshots and active run state are protected with Windows DPAPI CurrentUser. SQLite contains non-secret metadata and opaque checkpoint references.
- **No silent remote writes.** File changes remain in the local detached worktree. Git push, PR creation and workflow dispatch are separate approval-controlled operations.

## Main interface

The primary navigation is deliberately small:

- **Chats:** multi-conversation workspace, repository/worktree selection, model selection, permissions, agent activity and a pinned composer.
- **Settings:** GitHub and AI connections, Local Git repository selection, setup, approvals, activity queue, usage, audit and backup.

Each conversation retains its own selected Git worktree. Switching chats restores that chat's project/worktree selection rather than silently carrying the previous chat's project into the new conversation.

## Agent workflow

1. Create a chat and select a GitHub or Local Git worktree.
2. Describe the request and attach bounded text files when needed.
3. The Ollama coordinator inspects the project and decomposes multi-part work into up to three independent specialist assignments.
4. Eligible specialists work in parallel. The current automatic specialists are:
   - **ChatGPT / Codex:** connected through the official Codex CLI ChatGPT sign-in, and invoked in read-only, ephemeral mode when session consent is enabled.
   - **GitHub Copilot:** official CLI OAuth account; bounded, tool-less specialist after quota, Free/$0-overage attestation and session-consent checks.
   - **Verified-free provider models:** selected through the existing FreeOnly routing, with provider/model pinning, health, cost, credential, session-consent and live-quota checks.
5. The coordinator reconciles specialist findings, checks disagreements and decides what to change.
6. For each file change, an agent submits a proposal. It must re-read the target after proposing. The host validates the path, protected-file rules, original hash and exact proposal. YELLOW proposals show the original and proposed text in an approval dialog. A rejected or stale proposal writes nothing.
7. Project build/test commands are separately authorized for each task. Results and agent progress are returned to the same conversation.

Specialist answers are untrusted advice, not instructions. The coordinator must verify claims against the selected worktree. Specialists cannot write files, execute arbitrary shell commands, push commits or modify GitHub remotely.

## ChatGPT account connection (no API key)

Settings → Connections includes **ChatGPT plan · Codex CLI**:

1. Install the official Codex CLI if it is not already available on the PC.
2. Click **Connect with ChatGPT** and complete the official browser sign-in.
3. The app verifies that the dedicated Codex profile is authenticated using ChatGPT OAuth, not an API key or another credential type.
4. In a chat, enable the ChatGPT / Codex read-only specialist consent when you want it included in delegated tasks.

AI Orchestrator uses a separate Codex profile under LocalAppData, requires OS keyring credential storage, disables Codex history/memories in that profile and removes ambient OpenAI API-key variables from Codex child processes. Individual reviews use Codex's read-only sandbox and ephemeral execution. The files Codex reads are sent to OpenAI under your ChatGPT account and are subject to your ChatGPT plan's limits and data terms.

This is **not** a bridge to your existing ChatGPT.com conversations, history or memories. It is an official ChatGPT-account-authenticated Codex agent that exchanges requests and responses automatically with AI Orchestrator. It does not use a separate OpenAI API key or API billing account.

## GitHub and Local Git

- **GitHub:** connect through GitHub App Device Flow, discover an installation, list accessible repositories and select one. The GitHub App must be installed with access to the selected repository. GitHub token refresh runs while the app is open.
- **Local Git:** choose the root folder of an existing, non-bare Git working tree. AI Orchestrator validates it with Git and stores the selected root. The agent receives only a detached worktree created under the application's LocalAppData workspace. The original checkout is not the agent's writable directory.
- Both sources feed a unified, application-managed detached-worktree catalog. The UI shows source, repository name, short worktree ID and clean/modified state.
- Modified local worktrees cannot be removed. The original selected repository cannot be cleared or switched while application-managed worktrees remain.

## GitHub Copilot account connection

Settings → Connections includes GitHub Copilot account connection through the official Copilot CLI browser OAuth flow. The CLI owns its credential; AI Orchestrator stores only non-secret account metadata. The coordinator may send Copilot a bounded specialist question only when the current chat quota is positive, you attest the account is Copilot Free with additional usage disabled/$0, and you separately enable Copilot for the chat session. The quota API does not independently verify the plan or budget. Copilot receives no local source tree or tools and cannot edit files.

Gemini uses the supported Google AI Studio Developer API key route, not consumer Gemini CLI OAuth. The separate Google Cloud OAuth connection is a read-only project/billing diagnostic. Gemini generation requires a one-use approval and is not an automatic free specialist.

## Traffic-light file-change policy

| State | Meaning | Host behavior |
|---|---|---|
| GREEN | Ordinary, in-scope source/document change | The coordinator must re-read the target and approve the proposal. The host rechecks the original hash immediately before the atomic write. |
| YELLOW | Dependency manifests, project/solution configuration, build scripts, CI workflows and other higher-impact files | The coordinator re-reads the target, then the app pauses for explicit user approval of the exact old and proposed contents. Rejection means no write. |
| RED | Protected paths, secrets, unsafe paths, binary/reparse-point targets, stale/invalid proposals or unauthorized actions | Blocked. No agent or coordinator can override host path protections. |

There is no direct `write_file` tool. The available tools are `propose_file_change` and `approve_file_change`. Each pending proposal is scoped to its conversation, agent run and worktree. The target file is re-hashed before applying, so an edit made by an IDE or another process during the review window invalidates the proposal.

## Project-aware build and test

The host detects supported project manifests and selects fixed commands:

- .NET solution or project: `dotnet build` / `dotnet test`
- Android Gradle wrapper: `assembleDebug` / `testDebugUnitTest`
- Node `package.json`: `npm run build` / `npm run test`, only when the corresponding script exists
- Python: `python -m compileall -q .` / `python -m pytest -q`

The model cannot supply an executable, shell fragment or arbitrary argument list. Build/test processes can execute repository code, restore packages and access the network; this is a bounded runner, not a general-purpose sandbox. Use it only with trusted repositories. Each task needs separate build/test authorization.

## Persistence and recovery

- Each conversation transcript, selected worktree and active-run checkpoint is separate.
- Run snapshots are protected using Windows DPAPI CurrentUser. SQLite stores only metadata and an opaque checkpoint reference.
- Active runs checkpoint model/tool history, current stage, permissions and pending operations.
- Resume after interruption is a manual action. Replaying a pending file approval, build/test or specialist call requires confirmation because it may already have taken effect or consumed quota.
- The agent runs inside the desktop process. It continues while the app is open/minimized and Windows is awake; shutdown or forced termination stops active inference. Checkpoints support recovery after restart but are not an unattended Windows service.

## Provider status and limitations

- **Ollama:** local controller. Requires the local Ollama service and an installed model that advertises native tool-calling capability. Automatic selection ranks installed models by reported size; this is a latency heuristic, not a measured benchmark.
- **ChatGPT / Codex:** automatic read-only specialist using ChatGPT OAuth through the official Codex CLI; no API key.
- **OpenRouter Free:** optional cloud specialist route. Only exact verified-free models with a connected eligible Free account, current positive quota, healthy route and explicit session consent are included.
- **Gemini Developer API:** separate API-key connection. It is not the same as signing into a personal Gemini web account.
- **OpenAI API, Anthropic, DeepSeek and other API connectors:** their API connections or metadata integrations are separate from consumer subscriptions. They are not automatically treated as free.
- **GitHub Copilot:** an official CLI account connection and read-only parallel specialist adapter are implemented. Automatic use is disabled until the user completes the quota, Free-plan attestation and session-consent gates.
- Gemini personal-account browser/CLI sign-in is not advertised as a supported automatic integration.

No consumer-web scraping, browser-cookie extraction or automated reading of private website sessions is used.

## Validation

The PR must pass Core build/tests, WinUI desktop compilation and Windows installer lifecycle/integration tests on the exact latest branch head. CI compilation does not prove a real model's function-calling behavior, ChatGPT OAuth availability, plan quota or desktop UI experience. Test the latest Windows installer on the target PC before relying on the new multi-chat, Codex and Local Git paths.

## Optional Browser Workspace

The Browser Workspace extension arranges real consumer AI chat websites in separate browser windows and provides a shared prompt composer. It copies prompts only after a user action; provider-page interaction and response handling remain manual. See [Browser Workspace setup](docs/BROWSER-WORKSPACE-SETUP.md).

## Documentation

- [Detailed Windows setup guide](docs/SETUP-GUIDE.md)
- [Local agent and multi-agent architecture](docs/LOCAL-AGENT-ORCHESTRATION.md)
- [GitHub App connection and token lifecycle](docs/GITHUB-APP-CONNECTION.md)
- [OpenRouter Free-tier boundaries](docs/OPENROUTER-FREE-TIER.md)
- [Chat and task integration](docs/CHAT-TASK-INTEGRATION.md)
- [Backup and restore](docs/BACKUP-AND-RESTORE.md)
- [Installer and updates](docs/INSTALLER-AND-UPDATES.md)
- [Paid/unknown-cost approvals](docs/PAID-CALL-APPROVALS.md)
