# AI Orchestrator

A local-first Windows 11 coding assistant. Connect GitHub once, select a repository, prepare a local Git worktree, and describe the task in one persistent chat. A local Ollama model acts as the tool-using agent; the Orchestrator controls file access, build/test execution, provider eligibility, GitHub authentication and recovery.

## Product principles

- Ollama is the default coding agent. A suitable local model is enough to use the core workflow.
- Prefer a lightweight, installed Ollama model with native function-calling support for the agent controller. The app selects by reported parameter count and model size (a speed heuristic, not a measured benchmark), and marks models reported as already loaded.
- Additional LLM providers are optional specialists. Only routes currently verified as free and eligible by the existing FreeOnly policy may be called automatically.
- Paid and unknown-cost AI requests are blocked from automatic routing. No paid fallback, hidden browser session reuse, consumer-web scraping, or unexpected API usage.
- The model proposes actions; the host owns an explicit tool allowlist, validates arguments and paths, and executes only authorized tools.
- Secrets stay in Windows Credential Manager. Persistent conversation and run checkpoints are protected using Windows DPAPI CurrentUser; SQLite stores only opaque checkpoint references and metadata.
- Local source edits remain in the selected managed Git worktree. GitHub pushes, pull requests and workflow dispatches remain separate explicit approval operations.

## Architecture

A modular monolith with a native WinUI 3 desktop client and replaceable integrations.

- Desktop: C# / .NET 10 / WinUI 3
- Core: provider-neutral contracts, routing policy, task state and approvals
- Application: Ollama tool-agent loop, persistent conversation/checkpoint lifecycle, provider eligibility, GitHub token refresh and approval workflows
- Infrastructure: loopback-only Ollama adapter, GitHub App/API and Git CLI integrations, SQLite persistence, project-aware build/test runner, Windows Credential Manager and DPAPI-protected checkpoints
- Storage: SQLite for non-secret metadata and opaque references; Windows Credential Manager for credentials; DPAPI CurrentUser for conversation snapshots, agent run history and supported task checkpoints

OmniRoute and LiteLLM are optional routing backends, not trusted security authorities. The application remains responsible for authentication boundaries, cost policy, approvals and GitHub permissions.

## First-run setup

The Setup page checks Git for Windows, Ollama executable/service/model availability and whether a GitHub App account is saved. It does not silently install Git, pull models, or connect accounts.

The normal coding workflow is:

1. Install Git for Windows and Ollama. Start Ollama and install at least one model that supports function calling.
2. Connect your GitHub account once using the GitHub App Device Flow. Install that same GitHub App on the account/organization and grant it access to the repository.
3. Select the repository in Settings.
4. In Chat, choose **Prepare worktree**. The app clones the repository locally if needed and creates a disposable detached worktree.
5. Keep the controller selector on **Auto** to select the lightest installed Ollama model whose model details advertise the tools capability. A user can deliberately select another installed tool-capable Ollama model.
6. Describe the request in Chat. Enable file-edit authorization and/or build/test authorization for that task only when needed. Confirm the task authorization dialog.
7. Follow the live activity in the same conversation. Inspect the worktree diff and test/build output before deciding whether to push or create a pull request through the separate approval controls in Settings.

**Controller model:** The model must advertise native tool calling through Ollama's model metadata. If none is installed, the app explains that a tool-capable model is needed (for example, a small Qwen 3 4B model). The app does not download one without a separate, explicit model-pull confirmation. The auto-selection ranking is a size-based estimate; it is not a hardware benchmark or guaranteed tokens-per-second score.

For a detailed Windows installation, GitHub App setup, provider setup, local worktree preparation, agent permissions and recovery, see the [detailed setup guide](docs/SETUP-GUIDE.md).

## Current chat-first agent workflow

The Chat page is the primary coding workspace. It includes a persistent rolling transcript (latest 40 messages), text attachments, local worktree selection, automatic Ollama controller selection, a live model/tool activity log, task cancellation, and recovery controls. Model requests use a smaller recent context to keep local controller latency down.

### Host-controlled tools

The Ollama controller can request these host-defined operations:

- List project files, read one UTF-8 text file, and search bounded source content.
- Create or replace files inside the selected application-managed detached worktree, only after initial per-worktree session authorization and while the per-task edit switch is enabled.
- Inspect the selected worktree's detached Git state.
- Request project-aware build or test execution, only after separate per-task build/test authorization.
- After substantive code changes, automatically consult up to three additional currently eligible verified-free text models for independent review. Each specialist request is pinned to its provider/model and routed through the existing FreeOnly account, price, health, consent and quota checks.

The model has no arbitrary shell, filesystem access outside the selected worktree, direct network, commit/push, pull-request, or GitHub Actions capability. Tool requests are untrusted model output and are checked by the host. Repository files and attachment contents are untrusted reference data, not instructions.

### Project-aware build and test

The host detects supported project manifests and chooses fixed commands:

- .NET solution or project: dotnet build / dotnet test
- Android Gradle wrapper: assembleDebug / testDebugUnitTest
- Node package.json: npm run build / npm run test, only when the corresponding script is defined
- Python project: python -m compileall -q . / python -m pytest -q

The app does not accept a model-supplied executable, shell fragment or argument list. A command may execute build scripts, test code and project-defined code, may restore public dependencies, and may access the network. The runner is not a general-purpose sandbox. Run commands only in repositories you trust. Execution is bounded by a 45-minute timeout and a 1 MiB output cap; credential-like environment variables are removed before launch.

### Persistent conversation and interrupted tasks

The conversation transcript and agent state are serialized to DPAPI CurrentUser-protected storage. SQLite contains only an opaque reference and a timestamp. The agent checkpoints its message history, model turn, tool calls and pending operation before/after model/tool steps.

After a crash or forced termination, reopen the app and use **Resume interrupted task**. A pending build/test operation may have already run before interruption; the app asks for explicit confirmation before replaying it. **Discard interrupted task** clears the continuation but does not revert files already changed in the local worktree.

The agent runs in the desktop application process. It can continue while the window is minimized and the app remains open, but it does not run as an independent Windows service. Keep the PC powered on and awake. If the app or Windows is stopped, the saved checkpoint supports manual recovery on next launch; this is not guaranteed unattended execution after shutdown.

## Providers and free-tier boundaries

- **Ollama:** local default controller. Model inventory and tool-calling support are discovered from the local Ollama service.
- **OpenRouter Free:** optional cloud specialist route. The account's Free-tier key status, exact model price, capability, health and live positive quota must pass existing checks; session cloud consent is explicit. Prompt/question context sent to a specialist leaves the machine and is subject to the upstream providers' policies.
- **Gemini Developer API and OpenAI API:** separate one-use approved inference operations with Unknown cost; not automatic workers.
- **Anthropic and DeepSeek:** read-only connection/model metadata in the current release; connection does not authorize inference.
- **GitHub App:** user Device Flow authentication, installation/repository discovery and selected local repository workspace.

No consumer-web scraping or copying browser cookies is used to connect AI services. A consumer subscription does not automatically grant API or third-party integration access.

## GitHub authentication lifetime

Initial Device Flow user codes are temporary and can expire after 15 minutes. This is separate from the lifetime of a connected account. The application requests GitHub's expiring user access token plus an offline refresh token, stores the rotating token pair in Windows Credential Manager, validates identity and refreshes before access-token expiry. A background worker checks and refreshes while the app runs, with backoff for transient service errors. Reauthorization is needed only if the refresh token expires, authorization is revoked, or GitHub rejects the stored identity; transient network/permission failures are reported separately.

GitHub's token lifetime is controlled by GitHub, not by an app setting. The app does not attempt to turn an expiring access token into a permanent token.

## GitHub writes and approvals

- Creating a pull request, pushing an existing local commit, and dispatching a workflow are separate approval-controlled actions.
- Local agent file edits and tests do not stage or commit changes automatically.
- Review local diff and test output before requesting any remote write.
- No automatic push, PR creation, merge, or Actions dispatch occurs as part of the chat agent loop.

## Security defaults

- Paid and unknown-cost models are blocked from automatic agent routing.
- No silent paid fallback.
- Agent file writes require a first-use authorization for each worktree per app session and the task-level edit switch; builds/tests require separate task-level confirmation. All tools are restricted to the selected worktree.
- Protected paths such as .git, .ssh, .aws, .azure, .env, secrets, credentials, private keys, tokens and certificate stores are excluded from agent file tools.
- Tool inputs, model outputs, project files and test results are untrusted data.
- The build/test runner removes common cloud, repository, package-feed, container and deployment credentials from the child process environment.
- GitHub remote write actions require separate exact-action approval and fresh token identity validation.

## Validation and release

PR #68 must pass the latest Core build/tests, Windows integration/installer lifecycle, and WinUI desktop build before merge. CI compilation is not a substitute for testing the tool loop with the user's installed Ollama model and GitHub App installation. Real local function-calling behavior, speed, and overnight recovery should be verified on the target Windows machine before relying on long unattended runs.

## Documentation

- [Detailed Windows setup guide](docs/SETUP-GUIDE.md)
- [Local Ollama agent architecture](docs/LOCAL-AGENT-ORCHESTRATION.md)
- [GitHub App connection and token lifecycle](docs/GITHUB-APP-CONNECTION.md)
- [Free-tier OpenRouter boundaries](docs/OPENROUTER-FREE-TIER.md)
- [Chat and task integration](docs/CHAT-TASK-INTEGRATION.md)
- [Backup and restore](docs/BACKUP-AND-RESTORE.md)
- [Installer and updates](docs/INSTALLER-AND-UPDATES.md)
- [Paid/unknown-cost approvals](docs/PAID-CALL-APPROVALS.md)
