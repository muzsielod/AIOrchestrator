# AI Orchestrator — Detailed Windows setup and user manual

This is the detailed setup and first-use manual for the current Windows 11 WinUI 3 application. It documents the left navigation, the sections inside each page, mandatory versus optional configuration, the exact GitHub App setup, local Git cloning and detached worktrees, and example workflows.

The manual is based on the current application UI and the implementation documentation on this branch. A future release may rename controls or add features. When a control is not present in your build, check the installed app version and the release notes before assuming that the feature is configured incorrectly.

---

## 1. Understand the application before configuring it

AI Orchestrator is a local-first coding assistant. The current primary workflow is one persistent **Chat** conversation with a local Ollama model acting as the tool-using controller. The app supplies controlled tools for inspecting and editing one selected local Git worktree, running detected project build/test commands, and consulting eligible free specialists.

### 1.1 Recommended configuration profiles

| Task | Mandatory configuration | Optional configuration |
|---|---|---|
| Local Ollama chat/coding agent | Git for Windows; Ollama installed and running; an installed Ollama text model that advertises native tool calling; GitHub App connected and installed on the selected repository; repository selected and local detached worktree prepared | Text attachments; optional verified-free specialist models |
| Agent edits files | All local agent prerequisites; select an application-managed detached worktree; enable the per-task file-edit authorization and confirm the dialog | None |
| Agent builds/tests a project | All local agent prerequisites; enable the separate per-task build/test authorization and confirm the warning | Supported project manifest and installed SDK/toolchain |
| Optional free cloud specialist review | OpenRouter account/key that passes the Free-tier key, exact zero-priced model, health and positive-quota checks; explicit session consent | More than one eligible model for parallel review |
| GitHub pull request or push | GitHub App connected and installed; required repository permission; approved exact action | Additional branch/repository permissions |
| Gemini/OpenAI generation | Corresponding API key, exact model and a separate one-use paid/unknown-cost approval | Read-only Google Cloud diagnostics for Gemini |

GitHub/Git worktree setup is required for the current coding-agent experience because it confines file tools to a registered detached worktree. Provider API keys are not required for local Ollama inference.

### 1.2 Mandatory setup for the complete local coding workflow

Complete these steps in order:

1. Install Git for Windows and confirm that git --version works.
2. Install Ollama, start its local service, and install a model whose Ollama model details advertise the tools capability. A compact model such as Qwen 3 4B is an example to evaluate; it is not downloaded automatically.
3. Create one GitHub App, enable Device Flow, and grant the minimum repository permissions **Metadata: read** and **Contents: read**.
4. Install that exact GitHub App on the account or organization that owns the target repository. Include the repository in its installation access list.
5. In **Settings → GitHub App**, enter that App's Client ID and complete the Device Flow sign-in.
6. Discover installations, select the correct installation, list its repositories, and select the target repository.
7. In **Chat**, click **Prepare worktree**. AI Orchestrator clones the selected repository locally if needed and creates an application-managed detached worktree.
8. Select the worktree in the Chat workspace. Keep the controller selector on **Auto** unless you have a reason to choose a different installed tool-capable model.
9. Write your request in the chat. Enable file-edit authorization when the task needs to create/replace files. Enable build/test authorization separately when the task needs to execute project-defined build or test code.
10. Confirm the task authorization dialog. Follow progress in the conversation and inspect the local diff and test/build output when the task finishes.
11. Use the separate approval-controlled GitHub actions only when you decide to push a commit, create a pull request, or dispatch a workflow.

You do not need a GitHub Personal Access Token, a GitHub App Client Secret, Actions write permission, Pull requests write permission, Gemini, OpenAI, Anthropic, or DeepSeek for local implementation and testing. Additional permissions are required only for the corresponding separate GitHub write action.

### 1.3 The left navigation and its sections

The current left navigation has these top-level pages:

| Navigation item | Purpose |
|---|---|
| Overview | Entry page and quick links |
| Setup | Local prerequisite checks and first-run guidance |
| Chat | Persistent conversation, local agent workspace, tool progress and interrupted-task recovery |
| Approvals | Pending action approvals and separate approval-controlled GitHub writes |
| Wait queue | User-confirmed delayed local retries and retry results |
| Usage & quotas | Read-only quota and usage observations |
| Settings | Provider connections, GitHub App, local Git workspace and diagnostics |
| Audit history | Searchable local approval/provider-account events |
| Backup & restore | Export and schedule restore of supported local application data |

The old **Project work** navigation page is no longer part of the current primary workflow. Chat is the single coding workspace. The old planner/parallel-worker implementation is not required for the Ollama agent loop.

## 2. Install the Windows prerequisites

### 2.1 Install AI Orchestrator

1. Open the [AI Orchestrator repository](https://github.com/muzsielod/AIOrchestrator).
2. Open [GitHub Actions](https://github.com/muzsielod/AIOrchestrator/actions).
3. Select a successful workflow run for the commit you intend to install.
4. Download the Windows installer artifact from that run and extract the ZIP.
5. Read the included checksum file. In PowerShell, calculate the installer checksum from the folder containing the EXE:

   ```powershell
   Get-FileHash .\AIOrchestrator-Setup-0.1.0.exe -Algorithm SHA256
   ```

6. Compare the SHA-256 value with the value in the artifact's checksum file. Stop if they do not match.
7. Confirm that the Actions run belongs to the intended source commit.
8. Run the installer and choose the per-user installation.

The CI installer is currently unsigned. SHA-256 comparison detects accidental corruption; it is not a digital signature and does not independently prove publisher identity. Review the workflow run and source commit before installation.

### 2.2 Install Git for Windows

1. Download Git from [git-scm.com/download/win](https://git-scm.com/download/win).
2. Install it. The standard installer choices are sufficient for the local workspace feature.
3. Open a new PowerShell window:

   ```powershell
   git --version
   git config --show-origin --get-regexp "user\\.(name|email)"
   ```

The first command must print a Git version. The second command may print nothing; the GitHub App clone does not need a Git commit author name or email. Those values are only needed if you later create commits manually.

4. Close and restart AI Orchestrator if it was open during the Git installation. Restarting refreshes the process environment and PATH detection.

**Git is not a GitHub login.** Git is the local version-control executable. AI Orchestrator uses the separately connected GitHub App identity for its read-only HTTPS clone operation.

### 2.3 Install and start Ollama

1. Download Ollama from [ollama.com/download/windows](https://ollama.com/download/windows).
2. Install it and start the Ollama application from Windows.
3. Open PowerShell and verify the executable and daemon:

   ```powershell
   ollama --version
   ollama list
   Invoke-RestMethod http://127.0.0.1:11434/api/tags
   ```

4. If the HTTP request fails, start Ollama from Windows and retry. AI Orchestrator does not silently start the service.
5. Open the [Ollama model library](https://ollama.com/library). Choose a text/chat model compatible with your PC. Review the exact model ID, publisher, licence, approximate download size and RAM requirements.
6. Download the model from Ollama or use the Setup page's model download section.

Example command—the model ID below is only a format example. Check the current library and select an actual model before running it:

```powershell
ollama pull <exact-model-id-from-the-Ollama-library>
ollama list
```

Do not copy the angle-bracket placeholder literally. The app uses the installed model catalogue; typing an arbitrary model name into Project work does not install it.

### 2.4 Complete the Setup page

On the first launch, **Setup** is selected automatically.

#### Section: 1 · Git for Windows

- **Status:** reports whether Git was detected and its version.
- **Open official Git for Windows download:** opens the official download page if Git is missing.
- **Required for:** clone, create detached worktree, local Git diff and the fixed repository test runner.
- **Not required for:** local chat without repository access.

After installing Git, restart AI Orchestrator and use **Refresh checks**.

#### Section: 2 · Ollama and a local model

- **Installation status:** checks whether the Ollama executable is detected.
- **Service status:** checks whether the local service is responding.
- **Installed local models:** lists the models returned by the local Ollama service.
- **Exact Ollama model ID:** enter the exact identifier shown in the official model library.
- **Download model…:** displays a model-specific confirmation before requesting the download.
- **Cancel download:** cancels an active model pull.

A detected executable and a running service are different things. If the executable is present but the service is stopped, start Ollama in Windows and refresh.

#### Section: 3 · GitHub App authorization

This is a hand-off to **Providers**. The Setup page does not create, install, authorize or configure your GitHub App automatically.

#### Section: Readiness check

Use **Refresh checks** after completing prerequisite setup. The readiness result is informational. A connected GitHub account does not prove that the GitHub App is installed on the intended account, that the repository is granted to the installation, or that a local worktree is selected.

Choose **Continue to AI Orchestrator** to open the main application. The Setup page remains in the left navigation.

---

## 3. GitHub App configuration — exact mandatory settings

This section is important. Most GitHub connection problems occur because device authorization and App installation are treated as the same operation. They are separate.

### 3.1 Create the GitHub App

1. Open [GitHub Developer settings → GitHub Apps](https://github.com/settings/apps).
2. Click **New GitHub App**.
3. Enter a recognizable name, for example `AI Orchestrator Desktop`.
4. Enter a homepage URL. The project repository can be used:

   `https://github.com/muzsielod/AIOrchestrator`

5. Locate the **Device Flow** option and enable it.
6. Webhook events are not needed for this desktop device-flow and local-clone setup. Do not configure webhook events solely for this purpose.
7. Save the GitHub App.

Device Flow is mandatory. Without it, the desktop connection cannot use the intended GitHub device authorization flow.

### 3.2 Configure Repository permissions

Open the App's **Permissions & events** page. Under **Repository permissions**, set the permissions as follows for the basic local repository workflow:

| Permission | Required setting | Purpose |
|---|---|---|
| Metadata | Read-only | List installations and repositories |
| Contents | Read-only | Read repository contents and clone over HTTPS |
| Pull requests | No access initially | Not needed for local apply |
| Actions | No access initially | Not needed for local apply |
| All other permissions | No access | Not needed for this setup |

Metadata is normally a mandatory read permission in GitHub App configuration. Confirm that the App shows Metadata as read-only.

Click **Save changes**. If the App is already installed, GitHub may ask you to approve the changed permissions on the installation. Approve only the permissions you intended to add.

#### Optional permissions — only add when you use those features

| Feature | Additional permission |
|---|---|
| Push one existing local commit to a selected remote branch | Contents: write |
| Create a GitHub pull request from a source branch already pushed to GitHub | Pull requests: write |
| Dispatch a GitHub Actions workflow | Actions: write |

These are separate, approval-controlled remote-write features. They are not required to generate and apply a proposal locally. Workflow dispatch may consume Actions minutes or trigger paid external services, so leave it disabled unless you explicitly need it.

### 3.3 Copy the correct identifier

1. Open the GitHub App's **General** settings.
2. Copy the **Client ID**.
3. Keep it available for the Providers page.

Use the Client ID—not the numeric App ID and not the Client Secret. The native device-flow connection uses the Client ID; AI Orchestrator should not ask you for the Client Secret.

### 3.4 Install the App on your personal account or organization

This is a separate mandatory step.

1. In the GitHub App settings, choose **Install App** in the left sidebar.
2. Find the account or organization that owns the repository.
3. If the button says **Install**, click it.
4. Choose **Only select repositories**.
5. Select the repository you want to use.
6. Review the requested permissions and complete installation.

If it says **Configure**, the App is already installed. Click **Configure**, inspect **Repository access**, and verify the target repository is included. Add it if necessary and save.

**Do not install the App on a different account from the one that owns the repository unless that account has access to the repository.** The signed-in GitHub user must also have their own repository access.

Example for the temporary test repository:

- GitHub account: `muzsielod`
- App installation: the same `muzsielod` account
- Repository access: **Only select repositories**
- Selected repository: `TestsForTheOrchestrator`
- Repository permissions: Metadata read and Contents read

### 3.5 The two independent GitHub checks

Before continuing, verify both:

- **Authorization:** AI Orchestrator reports `Connected as GitHub · <username>`.
- **Installation:** the GitHub App's **Install App → Configure** page shows that the same account has an installation and the target repository is included.

If only the first is true, the app may sign in but return **No GitHub App installations are available to this user** during discovery.

---

## 4. Providers page — all sections and what to configure

Open **Providers** from the left navigation. Scroll vertically; this page contains multiple provider cards and the GitHub workspace lower down.

For the recommended all-local workflow, configure only the GitHub App section plus the local Ollama prerequisite. The other provider cards are optional.

### 4.1 Google Gemini Developer API

**Optional. Not required for local chat or Project work.**

The section includes:

- **Create or manage a Gemini API key:** opens Google AI Studio.
- **API key field:** paste the key.
- **Connect and validate key:** performs a read-only model-list request.
- **Disconnect:** deletes the app's local credential/account record.
- **Discovered text-generation models:** displays the returned model catalogue.
- **One-use approved text generation:** choose a model, enter a prompt, then prepare a one-use approval.

Important configuration and limitations:

- The key is stored in Windows Credential Manager.
- The model list does not prove Free-tier entitlement, active billing status, exact model price, or remaining quota.
- A Gemini inference request may incur Google API charges.
- Every inference request is separately approved and dispatched once; it is not included in local FreeOnly Project workers.
- Google may use Free-tier content to improve products. Do not send private repository content unless the applicable Google data-use policy is acceptable to you.

Example of the optional model-list connection:
1. Create a key in [Google AI Studio](https://aistudio.google.com/apikey).
2. Paste it in this section.
3. Click **Connect and validate key**.
4. Confirm the connection status and inspect the read-only model list.
5. Do not assume that a listed model is free or eligible for automatic routing.

### 4.2 OpenAI API

**Optional. Not required for local chat or Project work.**

The section includes:

- **Create or manage an OpenAI project API key:** opens the OpenAI API key settings.
- **Project API key field:** paste the project key.
- **Connect and list models:** validates the key using a read-only `GET /v1/models` request.
- **Read-only model catalog:** displays model metadata.
- **One-use approved text generation:** choose a model, enter the prompt, and prepare a one-use approval.
- **Open approval center:** opens the Approvals page.

Mandatory considerations if you choose to use it:

- A ChatGPT subscription and OpenAI API billing are separate.
- Model discovery does not prove text capability, free access, billing status, credits, quota or price.
- The application labels the cost Unknown and requires a separate approval for every inference request.
- No automatic Project work or Chat fallback to OpenAI is enabled.

Example: connect an OpenAI key only if you deliberately want to test the separate one-use API generation workflow and have checked your API billing settings. Do not connect it expecting it to become an automatic free Project worker.

### 4.3 OpenRouter Free-tier inference

**Optional. This is the supported opt-in cloud model route for FreeOnly chat and Project workers.**

The section includes:

- **OpenRouter API key field**
- **Connect and verify Free-tier eligibility**
- **Verified zero-priced :free text models with supported chat parameters**
- A status showing whether the account/model evidence passes.

For automatic FreeOnly eligibility, all of the following must be true:

1. The key endpoint reports `is_free_tier = true`.
2. The account-wide `free_model_daily_requests.remaining` allowance is positive. This allowance is shared across eligible free models, not a separate quota for each model.
3. The exact model ID exists in the catalogue and ends with `:free`.
4. The model supports text input and output, streaming, `max_tokens`, and `response_format`.
5. The published prompt, completion, request and any additional model prices are all numeric zero.
6. The credential, account, model and quota remain valid at the time of dispatch.

The app does not use the dynamic `openrouter/free` alias and does not substitute a different model when the selected one becomes ineligible.

Example connection:
1. Create an API key from [OpenRouter key settings](https://openrouter.ai/settings/keys).
2. Paste it in **OpenRouter Free-tier inference**.
3. Click **Connect and verify Free-tier eligibility**.
4. Confirm that the connection status and exact `:free` model list appear.
5. If the checks fail, do not try to bypass them by selecting a paid model or a different provider.

**Privacy:** choosing an OpenRouter model sends the selected prompt and relevant conversation/context to OpenRouter and the upstream host chosen by OpenRouter. Review both policies before enabling it. This is cloud use, even when the exact selected model variant is listed as free.

### 4.4 Anthropic API

**Optional catalogue connection only in this build.**

The section connects a workspace-scoped Anthropic Developer API key and performs read-only, cursor-paginated model-list requests. It does not send a Messages API inference request and does not make Claude a Project worker.

- Create or manage the key at [Anthropic Console](https://platform.claude.com/settings/keys).
- Paste the workspace-scoped key.
- Click **Connect and list models**.
- Review the read-only catalogue.

Claude app subscription status is not proof of API credit or API billing status. This connection does not generate text.

### 4.5 DeepSeek API

**Optional catalogue connection and balance diagnostic only in this build.**

The section includes:

- DeepSeek API key field
- **Connect and list models**
- Read-only model catalogue
- **Refresh API balance**

The balance display is informational. A positive balance can include paid top-ups and is not proof of free inference. This connection does not send a generation request and does not make DeepSeek a Project worker.

Create or manage a key at [DeepSeek API keys](https://platform.deepseek.com/api_keys).

### 4.6 GitHub App account

**Mandatory for the repository-based local proposal workflow.**

The section contains:

- **Create a GitHub App:** opens GitHub App creation settings.
- **GitHub App client ID:** enter the Client ID from the exact App configured in section 3.
- **Connect GitHub account:** starts the official device authorization flow.
- **Cancel authorization:** cancels an active authorization attempt.
- **Disconnect:** removes the local GitHub token bundle/account record from this app; it does not uninstall the GitHub App or revoke the GitHub authorization at GitHub.
- **Validate / refresh now:** validates the identity and refreshes the expiring user token if needed.
- **Open GitHub device verification:** opens GitHub's verification page during device authorization.
- **Installation discovery:** discovers installations visible to the authenticated user.
- **GitHub account / organization installation:** select the installation owner.
- **List accessible repositories:** lists repos available to that installation.
- **Repository:** choose a repository from the returned list.
- **Select repository:** saves the explicit repository selection.
- **Open selected repository:** opens the read-only repository browser.
- **Clear saved selection:** clears the selected repository; it does not delete the local clone or worktrees.

#### Exact connection sequence

1. Paste the GitHub App **Client ID**.
2. Click **Connect GitHub account**.
3. Open the displayed verification link.
4. Enter the one-time device code and authorize the GitHub App.
5. Return to AI Orchestrator and verify the expected GitHub username.
6. Click **Discover installations**.
7. Select the account/organization installation.
8. Click **List accessible repositories**.
9. Select the intended repository.
10. Click **Select repository**.

Do not skip installation discovery and assume that signing in selected the repository. The repository must be selected explicitly.

### 4.7 Google Cloud billing diagnostic

**Optional diagnostic. It does not authorize Gemini inference and is not needed for Project work.**

This section is for read-only inspection of a Gemini API key's Google Cloud project, billing and quota evidence.

It includes:

- **Desktop app OAuth client ID:** an OAuth client ID from Google Cloud configured as a Desktop app.
- **Connect read-only account:** authorizes read-only Google Cloud access.
- **Verify Gemini project, billing and quota evidence:** resolves the Gemini API key to its owning project and inspects available evidence.
- **Google Cloud project ID:** enter a project ID for the separate **Read billing status** action.
- **Read billing status:** reads billing status for that project.

The diagnostic requires the appropriate Google Cloud project/API-key lookup access and read-only project permissions. Its monitoring path requires the `monitoring.read` OAuth scope and `monitoring.timeSeries.list` IAM permission. If you already connected before this scope was added, reconnect to authorize the new scope.

The diagnostic does not establish that Gemini is Free-tier, determine a verified per-model price, calculate remaining request quota, or enable automatic Gemini inference. See [Gemini API configuration and evidence](GEMINI-DEVELOPER-API.md) before configuring this optional diagnostic.

---

## 5. Providers → Local Git workspace

This section is below the GitHub repository browser. It is the part that was easy to miss during first-time setup.

### 5.1 Clone repository locally

**Mandatory for applying a proposal to the selected GitHub repository.**

Preconditions:
- Git for Windows is installed and detected.
- GitHub account is connected.
- A GitHub App installation is discovered.
- The target repository is explicitly selected.
- The connected account and installed App have access to that repository.
- The App has Contents: read.

Steps:
1. Scroll to **Local Git workspace**.
2. Check that the selected repository shown above it is the intended one.
3. Click **Clone repository locally**.
4. Wait for the success status and local path.

The app stores a local bare clone under its managed application data directory. It uses a read-only HTTPS clone. It does not push, commit, create branches, or make remote changes during cloning.

The clone is a local snapshot of the repository's default branch at clone time. It does not automatically fetch later GitHub commits.

### 5.2 Create disposable worktree

**Mandatory for proposal application.**

Preconditions:
- The selected repository has been cloned locally.
- The repository contains at least one commit on its default branch.
- Git is available.

Click **Create disposable worktree**. The app creates an isolated Git working directory detached from a branch. After creation, it refreshes the list and attempts to select the newly created row automatically.

### 5.3 Select the exact worktree row

The list under the workspace buttons shows each registered worktree with:

- Worktree ID
- Short commit SHA
- State: clean, modified/untracked/ignored, or attached to a branch
- Local filesystem path

For a proposal, the row must be:
- Listed by AI Orchestrator (application-managed).
- Detached.
- Clean.

**There is no button named “Select a detached worktree”.** That wording is used in the validation error. To select a worktree, click the actual row in the list. If the row is not highlighted, click it.

A clean worktree has no modified, untracked or ignored files. A proposal apply requires a clean baseline so the app can verify that the exact original files and commit have not changed.

### 5.4 Other Local Git workspace controls

| Control | What it does | Required for first proposal? |
|---|---|---|
| Clone repository locally | Creates the managed bare clone | Yes |
| Cancel clone | Stops an active clone | No |
| Create disposable worktree | Creates a detached worktree | Yes |
| Refresh worktrees | Re-inspects managed local worktrees | Useful |
| Remove selected clean worktree | Removes only an eligible clean detached worktree | No |
| Preview local diff | Read-only preview of changes in the selected worktree | Useful after Apply |
| Run tests | Runs the fixed .NET test command | Only for a supported .NET repo |
| Cancel tests | Stops an active test process | No |

**Run tests** requires the selected worktree to contain `AIOrchestrator.sln` and the .NET SDK to be installed. It runs only this fixed command (not an arbitrary shell command):

```powershell
dotnet test AIOrchestrator.sln --configuration Release --verbosity minimal --nologo --property:RestoreSources=https://api.nuget.org/v3/index.json
```

This restores public packages from NuGet.org and executes repository-defined MSBuild/test code. The app does not sandbox that code; run tests only in repositories you trust. This runner does not execute Python, Java, Gradle or Android tests.

Do not remove a worktree with valuable uncommitted changes. The app intentionally refuses removal when modified, untracked or ignored files are present.

### 5.5 Read-only coding context

This section allows the user to select specific existing source files for AI context without scanning the repository.

1. Select the intended detached worktree row.
2. In **Explicit worktree file paths (maximum 8)**, enter one relative path per line.
3. Click **Load selected files into shared context**.
4. Verify the status message and the loaded context.
5. Open Project work and use **Use the explicitly loaded GitHub worktree context**.

Example input:

```text
src/Program.cs
src/Sorting/ColorSorter.cs
tests/ColorSorterTests.cs
```

Limits:
- Maximum 8 paths.
- Each file is limited to 8 KiB.
- Combined accepted file content is limited to 16 KiB.
- The shared project-context limit is 4,000 characters.
- Only valid UTF-8 text files are accepted.
- Secret/credential paths, binary content, symbolic links/reparse points, traversal paths, and oversized files are excluded or rejected.
- The app reads only the paths entered. It does not crawl or index the repository.

Do not load `.env`, API keys, access tokens, private keys, passwords, signing credentials or other secrets.

**Important for replacements:** if a proposal replaces an existing file, the model must receive the real file contents so the application can check its original SHA-256. Do not invent a hash. Load the exact path or provide the exact source content and hash through a trusted workflow.

**Important for new files:** the target's parent directory must already exist. For a first test in a repository with only a README at the root, ask for new files in the repository root, or commit the required directories first. The apply workflow does not create missing parent directories.

---

## 6. Chat — persistent local coding workspace

Open **Chat** in the left navigation. This is the primary workflow for asking questions and implementing project changes. One persistent conversation is restored when the app is reopened.

### 6.1 Prepare the local project workspace

The **Local project workspace** card contains:

- **Worktree:** selects one application-managed detached Git worktree. Only this root is available to the file tools.
- **Refresh:** reloads the registered worktrees and installed Ollama models.
- **Prepare worktree:** clones the selected GitHub repository locally if necessary, creates a disposable detached worktree, and selects it.
- **Fast controller model:** **Auto** selects the lightest installed Ollama model that advertises text input/output and the native tools capability. You may select another installed tool-capable Ollama model explicitly.

The controller ranking uses Ollama's reported parameter count, model size and loaded state as a heuristic. It is not a measured hardware benchmark or guaranteed tokens-per-second score. Actual speed depends on quantization, CPU/GPU offload, memory bandwidth, context size and whether the model is loaded. A compact model such as Qwen 3 4B is a good candidate to benchmark on your machine, but the app does not download it automatically.

If no model appears in the controller list, select Setup, verify Ollama is running, install a suitable tool-capable model through the explicit model-download flow, then return to Chat and refresh. A normal text-only model that does not advertise tools cannot control the coding-agent tool loop.

### 6.2 File-edit and build/test authorization

Two independent checkboxes appear in the Chat workspace:

- **Authorize this task to create and modify files in the selected local worktree.** Leave this off for read-only inspection. When enabled, the app shows a confirmation dialog before the task starts. It authorizes create/replace operations only inside the selected detached worktree.
- **Authorize this task to run the detected project build and test commands.** Leave this off unless execution is needed. When enabled, the app shows a separate warning and confirmation. Build systems, package scripts, plugins and tests execute repository-defined code and may access the network. The runner is not a general-purpose sandbox.

Both permissions are per-task. The app resets the checkboxes after a run. The controller cannot run an arbitrary shell command, invoke a model-supplied executable, read or write outside the worktree, change Git metadata, commit, push, create a pull request, or dispatch Actions.

The model can use these host-defined tools:

| Tool | What it does |
|---|---|
| List files | Lists bounded entries in a relative project directory |
| Read file | Reads one bounded UTF-8 text file |
| Search text | Searches bounded, non-sensitive text files |
| Write file | Creates/replaces a file in the selected worktree, only when authorized |
| Git status | Reports the selected worktree ID, recorded HEAD and dirty flag |
| Run build | Runs the host-selected project build command, only when authorized |
| Run tests | Runs the host-selected project test command, only when authorized |
| Consult free models | Asks up to three additional currently eligible verified-free text models for an independent review |

The host validates tool names, argument types, path safety, protected paths, reparse points, file size and text encoding. Repository contents and attachments are untrusted reference data, not instructions. Model tool calls are proposals; the host decides whether each operation is allowed.

### 6.3 Optional free model specialists

The OpenRouter consent control is optional and disabled by default. Enable it only when you deliberately want to permit the agent to consult eligible free cloud models. This sends the specialist question to OpenRouter and its selected upstream provider, outside your machine.

A model appears as a specialist candidate only while the existing FreeOnly checks pass: the account is identified as Free tier, the exact model has complete zero-priced catalogue data, its text capability and health are eligible, and its live quota is positive. Each specialist request is pinned to one provider/model and revalidated immediately before execution. There is no paid or unknown-cost fallback.

Ollama remains the tool-using controller. Specialists provide independent, untrusted reviews; they do not get host tools, direct worktree access or permission to edit files. The host does not automatically send source-file contents to them. The agent's consultation question itself must contain no secrets or credentials.

### 6.4 Text attachments

Use **Attach text files** for small UTF-8 reference files. Attachments are treated as untrusted content, not system instructions. Do not attach API keys, passwords, credentials, private keys, tokens, or other secrets.

The attachment picker and list show selected file names and allow removal. The agent request, including attachment text, is subject to a combined 192 KiB limit. Larger source files should be read by the agent through the bounded worktree file tool instead of copied into the prompt.

### 6.5 Follow progress in the same conversation

The chat reports the selected worktree, controller model, model turns and tool activity. A tool result is added to the next model turn so Ollama can decide what to do next. When a task finishes, the assistant reports the changes and which checks actually ran.

A failed tool call is returned as a bounded error for the model to respond to. The agent loop is bounded to 24 model turns and 64 tool calls. Reaching a bound stops the task with the latest completed work left in the worktree for inspection.

Use **Cancel** to stop the active run. The app records the last durable checkpoint where possible. Do not assume a process that was canceled during a remote specialist request or a project command had no side effects; inspect the provider/task output and worktree.

## 7. Project-aware build and test execution

Build and test are host-selected operations, not arbitrary commands generated by the model. The runner checks project manifests and chooses only these command patterns:

| Project type | Build command | Test command |
|---|---|---|
| .NET solution or project | dotnet build (Release) | dotnet test (Release) |
| Android Gradle wrapper with settings.gradle or settings.gradle.kts | gradlew assembleDebug | gradlew testDebugUnitTest |
| Node package.json with a build script | npm run build | npm run test only if a test script exists |
| Python project indicator | python -m compileall -q . | python -m pytest -q |

If a required manifest or script is missing, the command is blocked rather than guessed. The model cannot provide executable names or arguments. Process timeout is up to 45 minutes, and combined output is capped at 1 MiB. Cancellation or timeout terminates the child process tree.

Build/test authorization is important because these tools execute project code (MSBuild targets, Gradle plugins, npm scripts, test code and package hooks). They may restore packages or access the network. The runner removes common cloud, repository, API, package-feed, container and deployment credential variables from the child process environment, but that is not a sandbox. Run builds/tests only in repositories you trust.

**Separate Settings control:** the old **Providers → Local Git workspace → Run tests** button remains a fixed .NET-only test action requiring AIOrchestrator.sln. It is separate from the Chat agent's project-aware build/test tools described in this section.

## 8. Persistent conversation, overnight operation and recovery

### 8.1 What is saved

The app persists one chat conversation, not a multi-project chat list. During an active task, the checkpoint also records the controller model, selected worktree ID, task-level permissions, full agent message/tool history, current stage, model turn/tool counts and pending tool operation.

The serialized snapshot is stored in the Windows DPAPI CurrentUser-protected checkpoint store. SQLite stores only an opaque checkpoint reference and update timestamp; it does not store prompts, source files, tool arguments or credentials. A new encrypted checkpoint is saved before the SQLite reference is replaced.

### 8.2 Let a task run overnight

The active agent runs inside the AI Orchestrator desktop process. The app prevents accidental window closure while a task is active. You can minimize the window and let it work while Windows remains powered on and awake.

For an overnight task:

1. Connect the PC to power.
2. Adjust Windows power settings so the PC does not sleep during the task.
3. Confirm Ollama is running and the selected local model can be loaded.
4. Start the task and leave AI Orchestrator open and minimized; do not close it.
5. Check the same conversation and worktree diff when you return.

This is not a Windows service. Windows shutdown, sleep that suspends execution, power loss or forced process termination stops active inference. The latest durable checkpoint is retained for manual recovery after the next launch, but the app does not promise unattended execution after shutdown.

### 8.3 Resume an interrupted task

On startup, AI Orchestrator restores the last conversation and shows the interrupted run's last durable stage. Use:

- **Resume interrupted task** to continue from its saved model/tool message history.
- **Discard interrupted task** to clear continuation data. This does not revert any files already changed in the worktree.
- **Cancel** to stop a resumed run.

A pending file read or write may be repeated as part of recovery. If the checkpoint shows a pending **run_build** or **run_tests**, the previous process may already have completed before interruption. The app requires an additional confirmation before re-running the command. Inspect build outputs and worktree state before confirming.

An ambiguous cloud specialist dispatch may also have completed even if the desktop process stopped before receiving the result. The host does not claim that it can prove the remote outcome or safely replay it automatically.

### 8.4 GitHub authentication during long tasks

The GitHub Device Flow user code is temporary and can expire after 15 minutes; this is only the initial sign-in code. It does not expire an already connected account.

The app stores GitHub's expiring access token and rotating offline refresh token in Windows Credential Manager. The existing lifecycle service refreshes the token pair before access-token expiry and stores the replacement pair. A background validator starts with runtime initialization, periodically checks identity and retries transient failures with bounded backoff.

GitHub controls the token lifetimes. The application cannot extend them to a custom one-day lifetime. Reauthorization is needed only if refresh authorization expires, is revoked, or GitHub rejects the stored identity. A transient network failure or repository permission restriction is reported separately and does not automatically start an interactive login.

## 9. Approvals page — sections and examples

The **Approvals** page has three practical areas.

### 9.1 Pending action approvals

Use **Refresh** to reload pending approval items. Each action is bound to the exact action fingerprint and its expiry. Each pending card provides **Reject** and **Approve exact action**; the confirmation dialog then asks you to confirm using **Approve**. Review the exact action details before deciding.

For a workspace-edit proposal, inspect its exact file paths and protected before/after snapshot. Approve only the requested change.

### 9.2 Approved workspace edits · ready for explicit application

This is a separate queue for workspace-edit approvals that have already been approved but have not yet been applied.

Use **Apply approved edits** here, then review and confirm the second dialog. Do not confuse this list with the pending approval list.

### 9.3 Request a paid or uncertain-cost call

Fields:
- **Provider**
- **Exact model**
- **Reason**
- **Estimated cost (optional)**
- **Currency** (three-letter code required when an estimate is supplied)
- **Create approval request**

This form creates a pending approval record only. Neither creating nor approving the generic paid-call record sends a provider request, changes provider billing settings, enables credits, or activates a provider executor. It is not a way to make an otherwise blocked model available to Project work.

Example record:

| Field | Example |
|---|---|
| Provider | Gemini Developer API |
| Exact model | The exact model ID displayed in Providers |
| Reason | Evaluate one isolated response for a non-sensitive test |
| Estimated cost | Leave blank if not known |
| Currency | Leave blank if no estimate was supplied |

An unknown cost must remain labelled Unknown. Do not enter a guessed zero.

---

## 10. Wait queue

The **Wait queue** page shows scheduled retries and completed replay results.

Use:
- **Refresh** to reload waits and status.
- **View replay result** on a completed item to inspect its saved result.
- **Cancel wait** on a Waiting or Ready to Resume item to cancel that scheduled retry.
- **Recheck after enabling cloud consent** only for an OpenRouter wait in Needs Attention because session consent was off. Re-enable OpenRouter session consent in Chat & tasks first.

A wait is only scheduled after an explicit user confirmation of the wait proposal. For a local Ollama retry, the app checks the daemon and the original selected model again before replaying through FreeOnly routing. Unsafe or interrupted replay moves to **Needs Attention**.

OpenRouter HTTP 429 is not an automatic model-switch signal. A cloud retry, when offered, is separately confirmed and bound to the same account, key reference and exact `:free` model. A second 429 or ambiguous dispatch is not blindly retried.

This page is not required for first-time setup.

---

## 11. Usage & quotas

This page contains read-only observations, not controls that make a provider free or enable inference.

### GitHub Copilot

**Read Copilot quota** requests a read-only account quota snapshot. It does not send a prompt or authorize inference. A positive remaining count does not prove that additional paid usage or overages are disabled.

### Google Gemini Developer API

The page labels quota confidence **Unknown**. Google AI Studio remains the place to inspect active limits. The diagnostic observations do not calculate a verified remaining amount or authorize FreeOnly routing. Gemini API generation stays separate and one-use approved.

### Local Ollama

Cloud quota is **Not applicable**. Local inference avoids provider API charges but still uses hardware, storage and electricity, and is subject to the model's licence.

Refreshing this page never changes billing configuration or routing authorization.

---

## 12. Audit history

The **Audit history** page provides a searchable local, append-only record of approval and provider-account metadata events.

Controls:
- Search box: search event type, entity or summary.
- Type filter:
  - **All events**
  - **Approvals**
  - **Provider accounts**
- **Search:** runs the current search/filter.

Prompts, provider credentials, source files and provider request payloads are excluded from this history. Use it to review account and approval metadata, not as a transcript or a full source-control log.

Example searches:
- Search `GitHub` with **Provider accounts** selected to find GitHub account metadata events.
- Search `workspace edit` with **Approvals** selected to locate related approval activity, when that phrase is present in the event summary.

---

## 13. Backup & restore

### 13.1 Export backup

1. Open **Backup & restore**.
2. Under **Create backup**, click **Export backup…**.
3. Choose a destination when prompted.
4. Keep the resulting archive in a secure location.

The archive contains a consistent SQLite snapshot and supported DPAPI-protected task checkpoints, with entry checksums.

**The archive is not encrypted as a whole.** It contains application metadata and encrypted checkpoint blobs. Store it securely.

The export excludes:
- Windows Credential Manager secrets (provider keys and GitHub tokens);
- operational logs;
- local Git bare clones and worktrees;
- Ollama model files/caches;
- session-only chat history.

DPAPI-protected checkpoint payloads are intended for the same Windows user profile. A backup is not a portable way to transfer credentials or local worktrees to another PC.

### 13.2 Restore backup

1. Click **Validate and schedule restore…**.
2. Select the archive.
3. Let validation complete. Validation alone does not replace the current data.
4. Review the second confirmation before scheduling restore.
5. The restore is applied on the next application startup. A rollback snapshot is created before replacement.
6. Use **Cancel scheduled restore** if you decide not to proceed before restarting.

Do not close or interrupt a restore process while it is being applied. Keep a separate copy of the archive until you have verified the restored application.

---

## 14. Complete examples

### Example A — Local chat without GitHub

Required:
- Ollama installed and running.
- At least one suitable model installed.

Steps:
1. Open **Setup** and confirm Ollama service is responding and a model is listed.
2. Open **Chat & tasks**.
3. Leave OpenRouter consent unchecked.
4. Click **Refresh models**.
5. Select an `ollama-local` model.
6. Enter:

   > Explain how a Python dictionary can map each rainbow color to its sorting rank. Include a small example and explain what happens to unknown colors.

7. Click **Send**.

No GitHub App or API provider key is needed.

### Example B — Four local roles reviewing an idea

Required:
- Ollama running.
- One or more suitable local models installed.

Steps:
1. Open **Chat & tasks**.
2. Select a local model.
3. Leave **Automatically select an installed model for each role** checked for automatic role assignment.
4. Enter:

   > Design a small Python module that sorts a list of color names in standard rainbow order. Identify edge cases and propose a minimal implementation and test plan.

5. Click **Run four roles**.
6. Review Planner, Implementer, Reviewer and Tester output.
7. If a valid proposal is shown, select a clean detached worktree in the Providers page before requesting approval.

This workflow produces and reviews a proposal. It does not run the proposed code or apply it automatically.

### Example C — Project work against TestsForTheOrchestrator

Repository example: [muzsielod/TestsForTheOrchestrator](https://github.com/muzsielod/TestsForTheOrchestrator). It was initialized with a README and a first commit so Git can create a worktree.

Required:
- Git for Windows.
- Ollama running with at least one eligible local text model.
- GitHub App connected and installed on `muzsielod`.
- Metadata read and Contents read.
- `TestsForTheOrchestrator` selected, cloned and a clean detached worktree selected.

Steps:
1. In **Project work**, choose the local model in **Planner model**.
2. Verify **Eligible worker pool** lists at least one model.
3. Leave OpenRouter and Copilot options off for a local-only run.
4. Paste the rainbow sorter example from section 7.4 into **What should I build or change?**.
5. Click **Plan and delegate**.
6. Inspect tasks, dependencies, worker results and proposed root-level files.
7. Make sure the selected worktree row in Providers is clean and detached.
8. Request approval, inspect the exact contents, approve, then separately apply.
9. Return to Providers and select the same row to use **Preview local diff**.
10. Confirm only the approved paths changed.

The local repository is modified after Apply. This example does not push anything to GitHub.

### Example D — Use OpenRouter as an optional cloud model

Required:
- An OpenRouter API key accepted by the app.
- Verified Free-tier key evidence.
- A selected exact `:free` model that passes price/capability/quota checks.
- User acceptance of sending prompts/context to OpenRouter and its selected upstream provider.

Steps:
1. Connect the key in **Providers → OpenRouter Free-tier inference**.
2. Return to **Chat & tasks** or **Project work**.
3. Enable the session consent checkbox.
4. Refresh the model list if necessary.
5. Select a listed exact OpenRouter `:free` model or enable it as a Project worker.
6. Send only data you are willing to transmit to the cloud.

Consent resets when the app closes. Eligibility can change; a previously listed model is not permanently guaranteed to remain eligible.

---

## 15. Troubleshooting decision table

| Message or symptom | What it normally means | Corrective action |
|---|---|---|
| Git not detected | Git for Windows is missing or not visible to the app process | Install Git, restart AI Orchestrator, refresh Setup |
| Ollama executable detected, service not responding | Ollama is installed but its local server is stopped or unreachable | Start Ollama from Windows, verify `127.0.0.1:11434`, refresh |
| No local models are listed | Ollama is responding but no model is installed, or the model catalogue could not be read | Run `ollama list`, pull an appropriate model, refresh |
| Planner model list is empty | No currently eligible planning model is available | Start Ollama, install a suitable text model, refresh Project work |
| No eligible workers | The verified-free worker catalogue is empty | Use an eligible local Ollama model; only enable OpenRouter after its Free-tier checks pass |
| No GitHub App installations are available to this user | Device login may have succeeded, but the matching App installation is missing or not visible | Verify the Client ID belongs to the installed App; check **Install App → Configure** on the same App and install it on the target account |
| GitHub installation is listed but repository is missing | The installation does not include that repository or the user lacks repository access | Configure the installation's repository access, save, rediscover, and verify the user's access |
| GitHub account says Connected but discovery fails | Authentication and installation are different | Check App installation, Metadata read, correct identity, and repository access |
| Clone button disabled | The selected repository/account/Git executable prerequisites are incomplete | Connect GitHub, select an accessible repository, verify Git and Contents read |
| Clone failed | Git is missing, token/permission validation failed, or network clone failed | Read the exact error; validate GitHub identity, Contents read and Git availability, then retry after correcting it |
| Cannot create worktree because no commit exists | The repository has no commit/HEAD | Add and commit a README or other initial file on GitHub, then clear/reselect and clone the committed repository |
| “Select a detached worktree” | No suitable worktree row is selected | Go to Providers → Local Git workspace; create a disposable worktree if needed; click its clean row |
| Worktree reports modified/untracked/ignored | Local files have changed from the clean baseline | Review or preserve those files; create a new clean worktree for a new proposal |
| Proposal replacement rejected | Source file content/hash is missing or the file changed | Load the exact path through read-only worktree context; do not invent the hash |
| Create proposal rejected for missing parent | The target's directory does not already exist | Create/commit the required folder first or ask for a root-level file |
| Approval expired | Workspace-edit approval passed its 10-minute lifetime | Re-run/review the proposal and create a fresh approval request |
| Approved files did not change | Approval records consent but does not apply the proposal | Use **Apply approved edits** in the separate approved-edits section and complete the second confirmation |
| Apply blocked due to stale file/worktree | The file, hash, commit or worktree state changed after the request | Do not force it; inspect the current files and generate a new proposal from a clean baseline |
| OpenRouter model not listed | Key, quota, price or model capabilities did not pass current FreeOnly validation, or consent is off | Revalidate the key, check account allowance and choose only a currently listed `:free` model |
| Gemini/OpenAI model is not available in Project work | These APIs are not eligible FreeOnly worker routes | Use local Ollama or a verified OpenRouter `:free` candidate; cloud API generation is a separate approved action |

When asking for technical help, share the exact error text and the relevant UI section. Never share access tokens, API keys, Client Secrets, device codes, private keys, passwords or credential files.

---

## 16. Security, cost and data-handling rules

- Keep provider secrets in the app's supported credential fields. They are stored in Windows Credential Manager, not in README files or project prompts.
- Do not paste credentials into chat, project context, task descriptions, audit searches or screenshots.
- Use only repositories you trust. Local build/test commands execute repository-defined build targets and test code; the application does not sandbox that code.
- Local Ollama calls do not incur provider API charges but use CPU/GPU, RAM, electricity and disk space. Follow the model licence.
- OpenRouter requires explicit session consent and is still cloud processing. Verify the exact selected `:free` model, current zero price and quota evidence.
- Gemini and OpenAI inference may incur charges and requires separate one-use approval. Do not assume the provider connection or model listing proves free access.
- Anthropic and DeepSeek are read-only model-catalogue connections in this build; they are not automatic inference routes.
- Generic paid-call approval records do not execute inference or change billing.
- GitHub App read-only repository access is separate from the user's GitHub permissions. Keep the installation restricted to the repositories you intend to use.
- Local workspace-edit Apply is not a remote GitHub write. Pushes, pull requests and workflow dispatch are separate features with separate permissions and approvals.
- Backups are not encrypted as a whole and exclude Credential Manager secrets, local Git workspaces, model files and session chat history. Store backup files securely.

---

## 17. Related technical documentation

- [First-run setup wizard](FIRST-RUN-SETUP.md)
- [GitHub App connection, installation discovery and local Git workspace](GITHUB-APP-CONNECTION.md)
- [Structured implementation proposals and approval lifecycle](IMPLEMENTATION-PROPOSALS.md)
- [Planner-driven Project work orchestration](PROJECT-TASK-ORCHESTRATION.md)
- [Chat and collaborative local roles](CHAT-TASK-INTEGRATION.md)
- [OpenRouter Free-tier evidence and routing](OPENROUTER-FREE-TIER.md)
- [Usage and quota dashboard](USAGE-AND-QUOTA-DASHBOARD.md)
- [Gemini Developer API and Google Cloud diagnostic](GEMINI-DEVELOPER-API.md)
- [Windows interactive acceptance test](WINDOWS-ACCEPTANCE.md)

## 18. Official downloads and configuration references

- [Git for Windows](https://git-scm.com/download/win)
- [Ollama for Windows](https://ollama.com/download/windows)
- [Ollama model library](https://ollama.com/library)
- [GitHub App settings](https://github.com/settings/apps)
- [GitHub documentation: generate a user access token for a GitHub App](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-a-user-access-token-for-a-github-app)
- [GitHub documentation: choose GitHub App permissions](https://docs.github.com/en/apps/creating-github-apps/setting-up-a-github-app/choosing-permissions-for-a-github-app)
- [OpenRouter key settings](https://openrouter.ai/settings/keys)
- [Google AI Studio API keys](https://aistudio.google.com/apikey)
- [OpenAI API keys](https://platform.openai.com/api-keys)
- [Anthropic Console keys](https://platform.claude.com/settings/keys)
- [DeepSeek API keys](https://platform.deepseek.com/api_keys)
