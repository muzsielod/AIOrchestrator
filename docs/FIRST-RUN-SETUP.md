# First-run setup wizard

## Purpose

The first-run page checks the local prerequisites needed for the development workflow and guides the user through the existing connection flows. It does not silently change the machine or grant repository permissions.

## Git for Windows

The wizard runs only `git --version` through the application's existing shell-free Git command runner, with no token and an empty temporary working directory. It does not invoke Git in a repository or modify Git configuration. If Git is missing, the button opens the official Git for Windows download page. The user must install it and restart AI Orchestrator so the process sees the updated PATH.

## Ollama

The wizard independently checks for `ollama.exe` on the current process PATH and in the standard Windows per-user install location `%LOCALAPPDATA%\\Programs\\Ollama` (plus the Program Files location). It then checks the configured loopback service at `127.0.0.1:11434` and lists models returned by the local `/api/tags` endpoint. This distinguishes an executable that is not detected from an executable that is present while the local service is not responding. Custom executable locations outside PATH and the standard install locations may be reported as not detected; a responding local endpoint is still reported separately. The wizard never starts the service.

The official Windows download page opens in the browser. The user installs and starts Ollama manually. To download a model from the wizard, the user must enter an exact model ID and confirm the named download in a separate dialog. The app then sends a single `POST /api/pull` request to its already validated loopback-only Ollama endpoint, streams bounded progress records, and offers cancellation. No prompt, chat transcript, GitHub token, or repository content is included in the pull request. Model size, download time, publisher, and licence depend on the selected model; the user should review those details first.

## GitHub

The wizard reads the saved GitHub App account metadata. It does not perform device authorization, access the GitHub API, install the App, or select a repository automatically. The button navigates to the existing Providers page, where the user can enter the GitHub App client ID and complete the existing device authorization. The user must then discover installations and explicitly select a repository. Repository operations continue to use their existing identity validation, repository selection, worktree, and approval gates.

## Readiness

The readiness summary requires:
- Git to respond to the version check.
- Ollama's local health endpoint to respond.
- At least one local model to be installed.
- A connected GitHub App account.

Passing this local checklist does not mean the GitHub App is installed on the intended account or that a repository/worktree is selected. Those remain explicit later steps, and the application's existing per-operation checks remain authoritative.

The page appears on first launch until the user chooses **Continue to AI Orchestrator**. It remains available through the Setup navigation item so the checks can be run again at any time.

## User-control boundaries

- No winget, package-manager, installer, service-start, or environment-variable changes are run.
- Git detection is read-only and local.
- Ollama executable detection checks PATH and standard install paths without launching the executable; health/model-list checks use loopback GET requests only.
- Model downloads are a user-initiated network operation through Ollama and require explicit model-specific confirmation.
- GitHub authorization remains an explicit browser/device-flow action.
