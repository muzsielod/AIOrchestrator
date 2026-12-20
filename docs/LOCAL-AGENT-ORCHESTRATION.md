# Local Ollama coding agent

## Overview

The Chat page is the primary coding workspace. Ollama is the controller: it receives the user's request and conversation, chooses from a host-defined tool catalogue, receives tool results and continues until it can report completion or a blocker. There is no mandatory planner-generated task-plan JSON and no separate Project work screen in the current navigation.

The current implementation uses one persistent conversation, a local agent controller selected from installed Ollama models, and one explicitly selected application-managed detached Git worktree. Additional verified-free text models can be consulted as specialists; they do not control the host tool loop or write files.

## Choosing a fast controller

The controller must support text input/output and report native tool-calling support in Ollama model metadata (the tools capability from /api/show). Models that do not report this capability are not offered as controllers.

Auto selection prefers:
1. Lowest reported parameter count.
2. Lowest Ollama model disk size.
3. A model reported as already loaded when earlier sizing metadata ties.
4. Model ID as a deterministic final tie-breaker.

This is a size-based latency heuristic, not a measured benchmark. Actual tokens/second depends on quantization, context length, CPU/GPU offload, memory bandwidth, prompt size, and whether the model is loaded. A deliberately selected alternative is permitted, but it must still advertise tool calling.

The provider's tool-call requests disable thinking (think:false) and use non-streaming tool turns so the host can validate and execute each complete function call. The model stays warm for 10 minutes after the last turn. The model output budget per turn is bounded.

If no installed model advertises tools, the app explains that a tool-capable Ollama model is required. Qwen 3 4B is an example of a compact model family to evaluate, not an automatic download or a guarantee of the fastest model on every machine. Model pull still requires the separate download confirmation in Setup.

## Host tool catalogue

The controller is given only these functions:

| Tool | Purpose | Authorization |
|---|---|---|
| list_files | List a bounded number of entries in one relative project directory | Selected registered worktree |
| read_file | Read one bounded UTF-8 text file | Selected registered worktree |
| search_text | Literal text search across bounded, non-sensitive text files | Selected registered worktree |
| write_file | Create or replace one text file inside the selected worktree | Initial per-worktree session authorization; per-task checkbox |
| git_status | Report the selected worktree identity, recorded HEAD and dirty flag | Selected registered worktree |
| run_build | Invoke the host-detected project build command | Separate per-task build/test authorization |
| run_tests | Invoke the host-detected project test command | Separate per-task build/test authorization |
| consult_free_models | Request up to three independent specialist reviews | Existing FreeOnly routing, eligibility, quota and session-consent gates |

The host never accepts a model-supplied executable, shell fragment, Git command, GitHub URL or arbitrary tool name. Tool arguments are parsed and validated against a fixed allowlist.

The model does not receive direct filesystem, shell or network access. The only cloud specialist tool is a host-mediated ChatTaskService call pinned to each candidate's exact provider/model pair and the existing FreeOnly policy. No source file is automatically attached to specialist prompts; only the question generated for that consultation is sent. Never ask a specialist to process secrets or credentials.

## Worktree isolation and file handling

The user must first select a registered, application-managed detached worktree. The tool executor resolves every path relative to that worktree root and rejects absolute paths, drive prefixes, traversal segments, protected/sensitive names, paths outside the root, and reparse points.

The executor also excludes .git, .ssh, .aws, .azure, .env files, credential/secret/token/password/API-key/private-key names and common certificate/key-store extensions. It rejects binary files and invalid UTF-8. File reads and writes have per-file size limits; search is bounded by recursion depth, number of inspected files and result count. Writes use a temporary file followed by an atomic move where supported.

File modification is disabled by default. The first time the user enables it for a worktree during an app session, the app shows a confirmation dialog describing the exact scope: create/replace files inside that worktree. That initial authorization is remembered for that worktree until the app closes. The checkbox remains a per-task switch so the user can disable writes for an individual task. A different worktree requires its own first-use confirmation. The controller cannot change Git metadata or remote repositories through the file tool.

A direct agent edit changes the local worktree immediately after task authorization. It is not a staged proposal and it does not automatically create a commit. Review the diff before any remote write. GitHub push, PR creation and workflow dispatch continue to require their own exact-action approval.

## Project-aware build and test commands

The host detects project manifests and selects one of its fixed command patterns:

| Project | Build | Test |
|---|---|---|
| .NET solution or project | dotnet build Release | dotnet test Release |
| Android Gradle wrapper plus settings file | gradlew assembleDebug | gradlew testDebugUnitTest |
| Node package.json with a build script | npm run build | npm run test, only when a test script exists |
| Python project indicator | python -m compileall -q . | python -m pytest -q |

A command is not offered when the required manifest/script is missing. The model cannot change the executable or arguments. Process timeout is at most 45 minutes and combined captured output is capped at 1 MiB. The runner kills the child process tree when the timeout elapses or the user cancels.

Build/test execution is disabled by default. It requires separate task authorization because MSBuild targets, Gradle plugins, npm scripts and Python tests execute repository-defined code. A repository's build/test scripts may access the network, restore packages or perform arbitrary operations allowed by the user account. This is not a sandbox. Run these commands only in repositories you trust.

Before starting a child process the host strips common environment-variable names associated with cloud, GitHub, API, package-feed, container, deployment and certificate credentials. This is defense in depth, not a substitute for a dedicated low-privilege Windows account or sandbox.

## Progress, bounds and failure behavior

The local loop is bounded to 24 model turns and 64 tool calls per run. It reports model turns and tool activity to the Chat page. Each tool's output is capped before it is added to the next model prompt. The controller is asked to read relevant files before replacing them and to report checks only when a host tool returned evidence.

A tool failure is returned to the model as a bounded tool error so it can adapt or explain the blocker. A malformed Ollama response, unsupported tool call, missing controller model, invalid worktree, or exhausted loop limit stops the run. The app does not silently substitute a paid or unknown-cost provider.

After a substantive code change, the controller is instructed to request independent reviews automatically. The host can run up to three other currently eligible free text models in parallel. The specialist results are untrusted suggestions; Ollama remains responsible for deciding how to continue and whether to apply a suggestion. A provider failure is reported as an unavailable review and does not change the controller model. If the optional cloud consent is disabled or a model no longer passes live FreeOnly checks, that candidate is not invoked. No specialist is asked to read local source files automatically; Ollama sends a bounded review question summarizing changed files, design decisions and actual checks.

## Persistent chat and checkpoint recovery

Conversation snapshots include the persistent visible transcript and, while a run is active, the complete agent message history, controller ID, worktree ID, per-task permissions, turn/tool counters, last stage, and pending tool call metadata.

The serialized snapshot is stored through the protected task checkpoint store using Windows DPAPI CurrentUser. SQLite contains one row with an opaque checkpoint reference and update timestamp; it does not contain prompts, source files, tool arguments or credentials. A new protected checkpoint is saved before the SQLite reference changes; the previous checkpoint is deleted only after the new reference is committed.

The agent checkpoints:
- before the first model invocation;
- after each model response, including the complete queue of tool calls returned by that response;
- immediately before a tool is executed, including its name and arguments;
- after each tool result, advancing the persisted queue to the next pending operation;
- after final completion, when the active run is cleared.

When the app reopens, it loads the saved transcript and shows the interrupted run's last stage. The user can resume or discard it. The entire outstanding tool-call queue is stored before the first tool runs, so a crash between calls does not lose later calls. A pending read can be repeated automatically. If any queued operation is a file write, build/test command or cloud specialist request, the app requires explicit confirmation before replaying the pending queue because an operation may already have taken effect or consumed free quota. If a run had file-edit permission, the user must authorize file editing again for that worktree in the new app session before resuming it. Discarding continuation data does not revert files already modified in the worktree.

A cloud specialist request may have been dispatched when a crash occurs. The host cannot prove whether an ambiguous provider request completed. Resuming a pending specialist request therefore requires explicit confirmation because replay may send the same question again and consume free quota.

## Overnight operation

Agent runs execute in the AI Orchestrator desktop process. The app prevents the main window from closing while an agent run is active; the user can minimize the window and let the task continue while Windows remains powered on and awake.

This is not a Windows service or independent background daemon. Shutting down Windows, putting the machine to sleep, killing the process, or forcibly terminating the app stops active inference. The latest durable checkpoint remains available for manual recovery after the next launch, but the application cannot guarantee uninterrupted execution after shutdown or power loss.

For long-running work:
- keep the computer connected to power;
- configure Windows power settings so it does not sleep during the task;
- leave AI Orchestrator open and minimized, not closed;
- make sure Ollama and any local model files remain available;
- review the saved run and the actual worktree diff after restarting before resuming.

## GitHub authentication and long tasks

The 15-minute GitHub Device Flow user code is only the one-time initial authorization code. It is not the lifetime of the connected account.

The app requests the expiring GitHub App user access token with offline refresh access. It stores the complete access/refresh token pair in Windows Credential Manager. GitHub access tokens expire after a limited lifetime; refresh tokens can rotate. The existing token lifecycle service checks identity and refreshes near expiry, saving the complete replacement pair before further use.

A background token worker starts with runtime initialization, validates the saved identity, refreshes when needed, checks periodically while the app runs and uses exponential backoff for transient failures. It does not start a new interactive login automatically. Revoked or expired refresh authorization is surfaced separately from temporary network failures and repository permission restrictions.

The exact token lifetime is controlled by GitHub. It cannot safely be changed to one day by AI Orchestrator. A long local coding task normally makes no GitHub request for each model turn; GitHub credentials are only needed for relevant repository operations and are refreshed before use.

## Current limitations

- One persistent conversation snapshot is implemented; there is not yet a multi-conversation chat history, named projects list, or conversation switcher.
- The agent run executes in the desktop process. It checkpoints and resumes manually after restart; it is not an autonomous Windows service.
- The local Ollama controller is a single model at a time. Other free models can provide parallel, independent reviews but do not get host tools or direct edit access.
- Auto controller selection ranks by Ollama-reported sizing metadata, not measured benchmark speed. The user should compare small supported models on their hardware.
- The project-aware runner is manifest-based and intentionally supports only the listed .NET, Android Gradle, Node and Python command patterns.
- Build/test commands are not sandboxed. The runner does not create an isolated low-privilege OS account or virtual machine.
- The agent currently does not make commits, push, create PRs, merge, or dispatch GitHub Actions.
- A real local test against the user's installed Ollama model and selected GitHub App worktree is still required; CI compilation cannot prove model-specific tool-call behavior or actual tokens per second.
