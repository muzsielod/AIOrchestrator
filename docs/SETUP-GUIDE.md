# AI Orchestrator setup guide

This guide walks through a first-time Windows setup, including local Git, Ollama, GitHub App registration and installation, repository selection, local cloning, disposable worktrees, and the Project work approval/apply workflow.

The instructions describe the current WinUI 3 desktop interface. Button names may change in later builds; use the linked feature documents for implementation details.

## 1. What you need

Before starting, prepare:

- A Windows 11 x64 PC.
- AI Orchestrator installed for your Windows user.
- Git for Windows. It is required for repository cloning and worktree creation.
- Ollama for Windows, running locally, and at least one suitable text model.
- A GitHub account that can access the repository you want to use.
- A GitHub App that you own or can administer, installed on the account or organization that owns the target repository.

The GitHub setup has two distinct parts:

1. **Authorize your GitHub identity** in AI Orchestrator using the GitHub App Client ID.
2. **Install that same GitHub App** on the GitHub account or organization and grant it access to the target repository.

A successful sign-in does not install the App and does not, by itself, grant repository access.

## 2. Install and start the local tools

### 2.1 Install AI Orchestrator

Use the installer published for the build you intend to run. For a CI build:

1. Open the [AI Orchestrator GitHub Actions page](https://github.com/muzsielod/AIOrchestrator/actions).
2. Open a successful Windows installer workflow run for the commit you want.
3. Download its Windows installer artifact and extract the ZIP.
4. Read the included `.sha256` file and compare it with the installer hash calculated on your PC. In PowerShell, run:

   ```powershell
   Get-FileHash .\\AIOrchestrator-Setup-0.1.0.exe -Algorithm SHA256
   ```

5. Run the installer and choose the per-user installation.

The CI installer is currently unsigned. A matching SHA-256 detects accidental file corruption; it is not a digital signature and does not independently prove who published the installer. Review the workflow run and source commit before installing.

### 2.2 Install Git for Windows

1. Download Git from [git-scm.com/download/win](https://git-scm.com/download/win).
2. Run the installer. The normal defaults are sufficient for AI Orchestrator.
3. Open PowerShell and verify Git is available:

   ```powershell
   git --version
   ```

4. If Git was installed while AI Orchestrator was already open, close and restart AI Orchestrator. The app detects Git from its process environment and standard installation locations.

Git is used for local repository operations. The GitHub App does not replace the Git installation.

### 2.3 Install and start Ollama

1. Download Ollama from [ollama.com/download/windows](https://ollama.com/download/windows).
2. Install it and start the Ollama application from Windows.
3. Verify that the command is available:

   ```powershell
   ollama --version
   ollama list
   ```

4. Confirm the local Ollama service responds at `127.0.0.1:11434`. AI Orchestrator uses this loopback service; it does not start Ollama for you.
5. Find a suitable text model in the [Ollama library](https://ollama.com/library). Check its publisher, licence, hardware requirements, and download size before choosing it.
6. In AI Orchestrator's **Setup** page, enter the exact model ID and choose **Download model…**. Review the confirmation before allowing the download. You can also download a model using Ollama's own tools.

A model being installed does not guarantee that it is eligible for every workflow. Project work displays the planner models and worker models that pass its current capability and FreeOnly checks.

### 2.4 Complete the Setup page

On first launch, AI Orchestrator opens **Setup**. The page checks Git, the Ollama executable, the Ollama service, installed local models, and whether a GitHub App account is saved.

- If Git is missing, install Git and restart the app.
- If Ollama is installed but the service is not responding, start Ollama from Windows and refresh the check.
- If no model is listed, install one and refresh.
- GitHub authorization and repository selection are completed separately in **Providers**.

Choose **Continue to AI Orchestrator** when ready. The **Setup** page remains in the left navigation so you can return to it later.

## 3. Create and configure a GitHub App

Use a GitHub App rather than a personal access token. AI Orchestrator's desktop connection uses GitHub's official device authorization flow.

### 3.1 Create the App

1. Open [GitHub Developer settings — GitHub Apps](https://github.com/settings/apps).
2. Choose **New GitHub App**.
3. Give the App a recognizable name, such as `AI Orchestrator Desktop`.
4. Complete any required homepage fields. The project page can be used as the homepage: [AI Orchestrator](https://github.com/muzsielod/AIOrchestrator).
5. Enable **Device Flow** in the App's settings. This is required for the desktop sign-in flow.
6. Webhooks are not required for the current desktop setup. Do not configure webhook events just for repository discovery or cloning.

### 3.2 Set the minimum repository permissions

Under **Repository permissions**, configure:

| Permission | Setting | Why it is needed |
|---|---|---|
| Metadata | Read-only | Discover the installation and list its repositories. |
| Contents | Read-only | Browse repository files and clone the selected repository locally. |
| Pull requests | No access initially | Optional; only needed for the separate GitHub pull-request creation feature. |
| Actions | No access initially | Optional; workflow dispatch is not needed for local Project work. |

Leave other permissions at **No access** unless you deliberately enable a separate feature that requires them.

For the local proposal approval/apply workflow, **Metadata: read** and **Contents: read** are sufficient. Applying approved edits writes only to the local worktree; it does not push to GitHub.

Optional permissions for later features:

- **Contents: write** is needed for the separate approval-controlled push of an existing local commit to one remote branch.
- **Pull requests: write** is needed for the separate approval-controlled creation of a pull request.
- **Actions: write** is needed only for GitHub Actions workflow dispatch. Dispatching a workflow can consume GitHub Actions minutes or trigger paid downstream services; leave this disabled unless you explicitly need it.

Save the App settings. If you change permissions after installing the App, open its installation configuration and approve the permission update when GitHub asks.

### 3.3 Copy the correct Client ID

1. In the GitHub App settings, open **General**.
2. Copy the **Client ID**.
3. Do not copy the numeric App ID.
4. Do not enter or share the Client Secret. AI Orchestrator's native device-flow setup uses the Client ID and does not ask for a Client Secret.

Keep track of which GitHub App this Client ID belongs to. The App you install in the next step must be the same App whose Client ID you enter in AI Orchestrator.

## 4. Install the GitHub App on the target account

This is separate from signing in.

1. In the GitHub App settings, open **Install App** in the left sidebar.
2. Find the personal account or organization that owns the repository.
3. If GitHub shows **Install**, click it.
4. Choose **Only select repositories** when prompted.
5. Select the repository AI Orchestrator should access, then complete installation.
6. If GitHub shows **Configure** instead, the App is already installed. Open **Configure** and check the repository access list. Add the target repository if it is missing, then save.
7. Confirm that the installed App has Metadata read and Contents read access.

For example, to use the test repository, the installation must include `muzsielod/TestsForTheOrchestrator`.

The GitHub user who signs in to AI Orchestrator must also have access to the selected repository. Installing an App does not grant the signed-in user permissions they do not already have.

## 5. Connect GitHub in AI Orchestrator

1. Open **Providers** from the left navigation.
2. Scroll to **GitHub App account**.
3. Paste the GitHub App **Client ID** into the field labelled **GitHub App client ID**.
4. Click **Connect GitHub account**.
5. AI Orchestrator displays a one-time device code and a GitHub verification link.
6. Open **Open GitHub device verification** (or the displayed link), sign in to the intended GitHub account, enter the one-time code, and authorize the App.
7. Return to AI Orchestrator and confirm that the connection status shows the expected GitHub username.

The status **Connected as GitHub · username** confirms user authorization. It does **not** prove that the GitHub App is installed on that account or that the target repository is included in the installation.

If you entered the wrong Client ID, disconnect and repeat this step using the Client ID from the correct GitHub App.

## 6. Discover the installation and select a repository

Remain on the **Providers** page.

1. Under **Installation discovery**, click **Discover installations**.
2. In **GitHub account / organization installation**, select the account or organization where you installed the App.
3. Click **List accessible repositories**.
4. In the **Repository** dropdown, select the target repository.
5. Click **Select repository**.
6. Confirm that the status shows the intended repository as selected.
7. Optionally click **Open selected repository** to browse the repository. The browser is read-only; opening it is not required before cloning.

If the installation list is empty, do not keep retrying without checking the setup. Verify that:
- The Client ID in AI Orchestrator belongs to the exact GitHub App you installed.
- That App is installed on the account or organization you expect.
- The installation includes the target repository.
- Metadata permission is set to read.
- The connected GitHub identity is the account that should access the repository.

If the repository is absent from the repository dropdown, open the GitHub App's **Install App → Configure** page, add the repository to the installation, save, then return to AI Orchestrator and run **Discover installations** again.

## 7. Clone the repository and create a disposable worktree

This is the local Git setup required before AI Orchestrator can apply a Project work proposal.

### 7.1 Clone locally

1. Stay on **Providers** and locate **Local Git workspace** below the repository browser.
2. Confirm that the intended repository is still selected.
3. Click **Clone repository locally**.
4. Wait for the clone operation to finish and read the status message.

AI Orchestrator stores a local bare Git clone in its managed workspace directory. The clone is a snapshot of the selected repository's default branch at the time of cloning. This feature does not continuously fetch new GitHub changes or synchronize the local clone in the background.

Cloning requires Git for Windows, a connected GitHub App account, a selected repository, and Contents read permission.

### 7.2 Create the detached worktree

1. When the local clone is ready, click **Create disposable worktree**.
2. Wait for creation to finish.
3. Look at the worktree list immediately below the workspace buttons.
4. Find the new row. It displays a worktree ID, a short commit SHA, a status such as **clean**, and its local path.
5. **Click the worktree row itself.** The selected row should become highlighted.

There is no separate button named **Select a detached worktree**. That wording appears in error messages and instructions; the actual selection is made by clicking a row in the worktree list.

For Project work, select a row that is:
- Application-managed (it appears in this list).
- Detached (created by **Create disposable worktree**).
- Clean (no modified, untracked, or ignored files).

A repository must contain at least one commit before Git can create a worktree. If the repository is empty, create and commit an initial file on GitHub (for example, a README), then clone it again.

### 7.3 Optional: load explicit source-file context

Project work does not scan the repository. For a change to existing files, provide the exact file contents and paths:

1. Select the clean detached worktree row.
2. In **Read-only coding context**, enter only the relative file paths you want AI Orchestrator to read, one per line (up to eight).
3. Click **Load selected files into shared context**.
4. Open **Project work** and click **Use the explicitly loaded GitHub worktree context**.

Only the paths you enter are read. The feature does not perform a repository-wide scan. Do not include passwords, API keys, tokens, private keys, or other secrets.

New-file proposals may not need existing-file context. Replacing an existing file requires the exact source content and its SHA-256 so the application can check that the target has not changed.

## 8. Run a Project work request

1. Open **Project work** in the left navigation.
2. In **Planner and worker pool**, choose a model from **Planner model**. Choose a locally installed Ollama text model that appears as eligible.
3. Check **Project worker pool** and confirm that at least one eligible worker model is available.
4. Leave the OpenRouter consent box unchecked for a fully local run. Enabling it allows the request, project context, and worker prompts to be sent to OpenRouter and its selected upstream model provider. That consent is session-only and resets when the app closes.
5. Enter the complete outcome you want in **What should I build or change?** Include expected filenames, behavior, input/output examples, constraints, and acceptance criteria where useful.
6. Add context only when necessary. Do not paste credentials or secret values.
7. Click **Plan and delegate**.
8. Review the generated task plan, worker results, and combined proposal.

The planner divides the request into tasks. Eligible workers implement independent tasks, with up to three tasks running in parallel. Worker availability is based on the verified-free catalogue and current eligibility checks. Copilot, if separately enabled, is used for one planning request only; it is not an implementation worker.

The combined proposal is untrusted model output. At this stage, no files have been written.

## 9. Request approval, approve, and apply

Keep the clean detached worktree selected in the **Local Git workspace** list. If you navigate between pages, return to **Providers** and check that the intended row is still highlighted.

1. On the combined proposal card, click **Request approval for the combined proposal…**.
2. If you see **Select a detached worktree**, close the message and return to **Providers → Local Git workspace**. Create a worktree if the list is empty, then click its clean row. Return to Project work and try again.
3. Review the confirmation dialog. Check the repository, worktree, summary, operation, and exact file paths. Confirm only if the proposal is what you intended.
4. The app creates a short-lived approval request (10 minutes). This stores the proposal in a protected local checkpoint; it does not write the proposed files.
5. Open **Approvals** in the left navigation.
6. Open the pending workspace-edit request. Inspect the repository, worktree, base commit, paths, hashes, and the protected **BEFORE** and **PROPOSED** contents.
7. Choose **Approve** only when the exact changes are acceptable. Approval records consent; it still does not change any files.
8. Find the approved request's separate **Apply approved edits** action.
9. Review the second before/after confirmation and choose Apply only when the displayed changes are correct.
10. Verify the resulting files in the local worktree.

Applying a proposal changes only the selected local worktree. It does not stage files, create a Git commit, push to GitHub, create a pull request, dispatch a workflow, or run tests. GitHub write permissions are not required for this local apply operation.

The worktree becomes dirty after files are applied. A later proposal requires a clean detached worktree. Do not try to reuse a worktree containing changes unless you have deliberately reviewed and cleaned it.

## 10. Run tests and understand current limits

The **Run tests** button in the Local Git workspace is a fixed .NET test action. It runs:

```powershell
dotnet test AIOrchestrator.sln --configuration Release --verbosity minimal --nologo --property:RestoreSources=https://api.nuget.org/v3/index.json
```

It requires a repository containing `AIOrchestrator.sln` and an installed .NET SDK. It is not a general command runner and does not run arbitrary Python, Java, Gradle, Android, or shell tests. For other project types, run the appropriate tests using your normal development tools and inspect the local diff in AI Orchestrator.

Other important boundaries:

- The local Git clone is a snapshot and does not automatically fetch new remote commits.
- Project plans and worker outputs are session-only.
- Proposal application is separate from Git commits and remote GitHub operations.
- Local tests execute repository build/test code and are not sandboxed. Run them only for repositories you trust.
- Pull-request creation, pushing an existing local commit, and Actions workflow dispatch are separate features with their own permissions and approvals.

## 11. Troubleshooting

| Symptom | What to check |
|---|---|
| **No GitHub App installations are available to this user.** | The signed-in identity is authorized, but the App may not be installed. Verify the Client ID, open that exact App's **Install App** page, and install it on the target account. |
| The installation exists but the repository is missing. | Open **Install App → Configure**, add the repository to the selected-repository list, save, and rediscover installations. Check that the signed-in user also has repository access. |
| **Connected as GitHub · username** appears, but repository discovery fails. | Connection and installation are different. Check the installed App, Metadata read permission, repository selection, and account identity. |
| **Clone repository locally** is disabled. | Confirm Git is installed and detected, the GitHub account is connected, and a repository is selected. Confirm Contents read permission and restart AI Orchestrator after installing Git. |
| **Create disposable worktree** is disabled or fails. | Confirm the repository has been cloned and its default branch contains at least one commit. |
| **Select a detached worktree** appears when requesting approval. | It is an error message, not a button. Go to **Providers → Local Git workspace** and click a clean row in the worktree list. |
| The selected worktree is not clean. | The worktree contains modified, untracked, or ignored files. Review the files and use a new clean disposable worktree for a new proposal. |
| The planner dropdown is empty or no workers are available. | Confirm Ollama is running, at least one suitable local text model is installed, and refresh/reopen the page. Check the model eligibility information shown by the app. |
| A replacement proposal is rejected because source content or hashes are missing. | Load the exact existing file paths through **Read-only coding context**. Do not guess or manually invent a SHA-256 value. |
| Approval succeeded but files did not change. | Approval alone does not write files. Locate the separate **Apply approved edits** action in **Approvals** and complete its second confirmation. |

## Related documentation

- [First-run setup wizard](FIRST-RUN-SETUP.md)
- [GitHub App connection and local workspace details](GITHUB-APP-CONNECTION.md)
- [Structured implementation proposals and approval lifecycle](IMPLEMENTATION-PROPOSALS.md)
- [Project work orchestration](PROJECT-TASK-ORCHESTRATION.md)
- [Windows interactive acceptance test](WINDOWS-ACCEPTANCE.md)

## Official downloads and references

- [Git for Windows](https://git-scm.com/download/win)
- [Ollama for Windows](https://ollama.com/download/windows)
- [Ollama model library](https://ollama.com/library)
- [GitHub App settings](https://github.com/settings/apps)
- [GitHub documentation: authenticating as a GitHub App user](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-a-user-access-token-for-a-github-app)
- [GitHub documentation: choosing GitHub App permissions](https://docs.github.com/en/apps/creating-github-apps/setting-up-a-github-app/choosing-permissions-for-a-github-app)
