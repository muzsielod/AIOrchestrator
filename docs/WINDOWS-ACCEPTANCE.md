# Windows 11 interactive acceptance test

## Purpose and limits

CI verifies the .NET build and test suites, WinUI compilation, self-contained publication, Inno Setup compilation, and per-user install/upgrade/uninstall lifecycle. It does not validate the interactive first-run setup wizard or prove that a person can complete the workspace-edit flow. This procedure covers those checks on a real Windows 11 x64 desktop.

Use a disposable local workspace and a temporary GitHub test repository. Do not use a production repository, valuable files, production credentials, or secrets. The installer is currently unsigned; checksum verification detects accidental corruption but is not a digital signature or proof of publisher identity.

## Obtain and verify the CI installer

1. Open the successful .NET Core workflow run for the commit being tested.
2. Download the artifact named AIOrchestrator-Windows-Installer-<run-number>-<commit-sha>.
3. Extract the ZIP. It should contain AIOrchestrator-Setup-0.1.0.exe and its .sha256 file.
4. In PowerShell, read the first whitespace-separated token from the checksum file and compare it with the lowercase SHA-256 reported by Get-FileHash -Algorithm SHA256. Stop if they differ.
5. Confirm the workflow run belongs to the exact commit you intend to test. Review the source and unsigned-installer warning before running it.

## Install and launch

- Install per-user; no administrator elevation should be requested.
- Launch AI Orchestrator from the Start Menu.
- Confirm the main window opens, navigation renders, and the Providers, Chat & tasks, and Approval Center pages can be opened.
- Confirm the app can create/open its local data store and that the application does not report a startup or DPAPI error.
- Record the app version, tested commit, Windows edition/build, and any error text. Do not include tokens, API keys, or private repository content in screenshots.

## First-run setup wizard

Perform these checks before the workspace-edit scenarios.

1. On a fresh Windows profile, launch AI Orchestrator for the first time and confirm the Setup page is selected automatically. Existing installations should also see the page once after upgrading unless they have already dismissed it.
2. **Git detection:** confirm the page reports the installed Git version when Git for Windows is present. If it is absent, confirm it is reported as not detected and the button opens the official Git for Windows website. Do not run an installer as part of this test. Refresh after a manual install and restart of AI Orchestrator.
3. **Ollama executable detection:** confirm the executable status is reported separately from service health. The standard per-user install location is checked in addition to PATH; custom installations outside those locations may need to be on PATH to be detected.
4. **Ollama service state:** with Ollama installed, quit its tray application and refresh. The wizard should still detect the executable but report the local service as not responding. Start Ollama manually from Windows, refresh, and confirm the service is reported as running. The wizard must not start the service itself.
5. **Installed models:** when Ollama is running, confirm the local model list matches `ollama list` and that no cloud provider or model catalogue is substituted for local models.
6. **Model download consent:** enter an exact model ID only after checking its publisher, licence, approximate download size, and available disk space. Choose Cancel in the confirmation dialog first and verify the model was not pulled. Then, only if you choose to test a real download, confirm the exact model ID and observe progress. Confirm the Cancel download button stops the request. This operation contacts only the configured local Ollama daemon; do not use a model ID whose size or licence you have not reviewed.
7. **GitHub hand-off:** confirm the page reports saved GitHub App account metadata without starting device authorization automatically. Open GitHub connection settings and use the existing Providers device flow. Refresh Setup and confirm the saved account state is reflected. App installation, installation discovery, and repository selection must still be explicit user actions.
8. **Dismissal:** choose Continue to AI Orchestrator, close the app, and reopen it. The wizard should not take over first launch again, but the Setup navigation item must remain available and Refresh checks must still work.

The readiness summary is informational. A connected account does not prove that the GitHub App is installed on the intended account, and local checks do not replace per-operation identity validation, repository access checks, clean-worktree checks, or explicit approvals.

## Prepare a disposable repository

Create a temporary repository accessible to the configured GitHub App. Add and commit one small UTF-8 text file named smoke-before.txt with exactly this content:

    before: original content

Connect a verified-free local Ollama model and the GitHub App in AI Orchestrator. Select the temporary repository, clone it locally, and create a clean application-managed detached worktree. Confirm the selected worktree is clean and its HEAD matches the committed baseline.

## Main approval-to-apply path

1. Run the collaborative Planner → Implementer → Reviewer → Tester flow with this bounded task:

   > In the selected worktree, replace the complete contents of smoke-before.txt with exactly “after: approved content” and create smoke-created.txt containing exactly “created only after apply”. Do not modify any other file.

2. Inspect the proposal card. Confirm that there is one replacement and one create, the paths are relative and correct, and no unrelated files are included.
3. Choose Request approval to apply. Inspect the confirmation. It must identify the repository, worktree, base commit, paths, and exact before/after hashes.
4. In the Approval Center, open the pending request and inspect the protected review snapshot:
   - smoke-before.txt shows the original text under BEFORE and proposed text under PROPOSED.
   - smoke-created.txt is clearly identified as a new file whose target was absent.
   - Repository, worktree, commit, and hashes match the proposal.
5. Approve the request. Before taking any Apply action, verify in Explorer or a text editor that smoke-before.txt still contains the original text and smoke-created.txt does not exist. Approval alone must not write files.
6. Choose Apply approved edits. Inspect the second before/after confirmation and choose Apply.
7. Verify smoke-before.txt now contains exactly after: approved content and smoke-created.txt contains exactly created only after apply.
8. Inspect the worktree status. Only the two approved paths should be modified/untracked. No files should be staged, committed, pushed, or sent to GitHub. The remote repository's branch and commit history must remain unchanged.

## Fail-closed and cancellation checks

Use a fresh clean managed worktree for each scenario so one test does not contaminate another.

| Scenario | Procedure | Expected result |
|---|---|---|
| Cancel approval dialog | Open a pending workspace-edit request and choose Cancel | Request remains pending; no file changes |
| Reject | Reject a pending workspace-edit request | It is not shown as approved-to-apply; no file changes |
| Cancel Apply | Approve a request, open the second confirmation, then choose Cancel | Request remains approved; no file changes |
| Stale replacement | Request and approve a replacement, then edit the target externally before Apply | Apply fails closed; the external content is preserved |
| Create-target conflict | Request and approve a create, then create that path externally before Apply | Apply fails closed; the externally created file is preserved |
| Expired approval | Allow a request to pass its 10-minute expiry before attempting review/apply | The request is not executable; no file changes |

For stale-target and create-conflict checks, record the resulting UI message and exact file contents. A failed preflight must not overwrite the concurrent change. The worktree will be dirty after these deliberate conflict tests; discard the temporary test worktree and create a new clean one rather than trying to reuse it.

## Recovery and completion

- Confirm the UI reports successful apply, rollback completion, or a recovery directory accurately; do not treat an error dialog alone as proof that no files changed.
- If a recovery directory is reported, preserve it and the temporary repository for inspection. Do not delete it until the failure has been understood.
- Close the app normally and reopen it once to check startup and approval-queue refresh.
- Uninstall only after the functional checks are complete. The CI lifecycle test already verifies per-user installation, in-place upgrade, uninstall cleanup, and preservation of a data-directory canary.
- Remove the temporary repository and any disposable local clone/worktrees after recording results.

## Acceptance record

Record these fields:

- Tested commit and Actions run URL
- Installer SHA-256
- Windows edition/build and app version
- Install and first-launch result
- Git executable detection result
- Ollama executable/service/model detection result
- Model download cancel/confirm result (or skipped, with reason)
- GitHub account hand-off result
- Setup dismissal/reopen result
- Approval preview result
- Approval-only-no-write result
- Successful apply result and exact changed paths
- Cancel/reject/stale-file/create-conflict/expiry results
- Any recovery directory or unexpected side effect

Passing this manual procedure is a practical smoke test, not a security audit or production-readiness certification.
