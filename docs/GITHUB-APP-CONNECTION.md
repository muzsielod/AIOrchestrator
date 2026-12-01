# GitHub App account connection and token lifecycle

The desktop app authenticates a GitHub App user account through GitHub's official OAuth 2.0 Device Authorization Grant. It discovers installations, persists one explicitly selected repository, supports a bounded read-only directory/file browser, and can create a local bare clone with disposable detached worktrees. The remote writes implemented are approval-controlled pull-request creation, push of one existing local commit to one explicitly selected branch, and Actions workflow dispatch. Issue management and pull-request merge are not enabled.

## GitHub App setup

1. Create a GitHub App in your GitHub account or organization.
2. Enable **Device Flow** in the GitHub App settings.
3. Copy the GitHub App **Client ID** (not the App ID or Client Secret) into the Providers page.
4. Configure **Metadata: read** for installation/repository discovery and **Contents: read** for file preview and local HTTPS clone.
5. To enable pull-request creation, configure **Pull requests: write** and approve the installation permission change in GitHub.
6. To enable local commit push, configure **Contents: write** and approve the installation permission change in GitHub.
7. To enable Actions workflow dispatch, configure **Actions: write** and approve the installation permission change in GitHub. This is optional and can permit workflows that incur GitHub Actions or downstream service charges.
8. Connect from AI Orchestrator and enter the one-time verification code at GitHub's official device verification page.

AI Orchestrator never modifies GitHub App permissions or approves installation permission changes. The user must make those changes directly in GitHub.

GitHub specifically recommends device flow for desktop applications. GitHub App permissions are configured on the app registration; the `offline_access` value requests expiring user tokens and does not grant repository permissions. A user access token can access only resources both the user and the GitHub App can access.

Official documentation:
- [Generating a user access token for a GitHub App](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-a-user-access-token-for-a-github-app)
- [Refreshing user access tokens](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/refreshing-user-access-tokens)
- [Token expiration and revocation](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/token-expiration-and-revocation)
- [Choosing permissions for a GitHub App](https://docs.github.com/en/apps/creating-github-apps/setting-up-a-github-app/choosing-permissions-for-a-github-app)

## Initial authorization

- POST `https://github.com/login/device/code` requests a device code with `offline_access`.
- The UI displays the returned one-time user code and links to the HTTPS GitHub verification URI.
- Polling follows GitHub's returned interval and adds five seconds after `slow_down`.
- Authorization denial, expired device codes, malformed responses, and unexpected errors fail closed.
- The resulting access token is used only for GET `https://api.github.com/user` to validate the authenticated identity.
- The credential bundle contains the public Client ID, GitHub user ID/login, access token, refresh token, and expiry timestamps. The complete bundle is stored in Windows Credential Manager. SQLite stores only the opaque secret reference and non-secret account metadata.

## Token refresh and validation

GitHub documents an eight-hour lifetime for expiring user access tokens and a six-month lifetime for refresh tokens. Refresh is a rotation: using a refresh token issues a new access token and a new refresh token, and the previous pair stops working.

The Providers page exposes **Validate / refresh now**. This explicit action:

1. Reads the token bundle from Windows Credential Manager.
2. Refreshes the token pair when the access token is within two minutes of expiry.
3. Calls only GET `/user` to validate the current identity.
4. If GET `/user` returns `401`, attempts one refresh and retries GET `/user` once.
5. On successful rotation, replaces the stored Windows Credential Manager value at the same opaque reference before making another request. This preserves the SQLite reference and prevents reuse of the single-use old refresh token.
6. Compares the returned GitHub numeric user ID with the identity captured at authorization and updates the last-validated timestamp.

No GitHub App Client Secret is sent: GitHub's refresh documentation says it is not required for tokens generated through device flow. The refresh request uses the Client ID, `grant_type=refresh_token`, and the refresh token in an HTTPS form body.

## Failure handling

- `bad_refresh_token`, a rejected identity after refresh, a missing/corrupt credential, or a changed GitHub user ID marks the account invalid/expired and requires a fresh device authorization.
- An expired refresh-token timestamp requires reauthorization without sending the stale token to GitHub.
- HTTP 403, rate limits, 5xx responses, timeouts, and network failures are not interpreted as proof of revocation. They leave the account temporarily unavailable and keep repository operations blocked until validation succeeds.
- Token strings and response bodies are not included in operational logs or UI status text.

A revoked GitHub App authorization can produce a `401 Bad Credentials` response; GitHub also documents the `github_app_authorization` webhook for server-side applications. This is a native desktop client and has no public webhook receiver, so it detects revocation lazily through its explicit identity check and the refresh endpoint's `bad_refresh_token` response. Future repository API calls must invoke this validation gate immediately before use and must stop on any non-valid result. There is no claim of instantaneous revocation notification.


## Local clone and disposable worktrees

The Providers page can clone the explicitly selected repository into a local bare Git repository. This requires **Contents: read** on the GitHub App. **No write permission is required**: the clone is an HTTPS read of the selected repository's default branch at the time the clone is made.

- Git for Windows must be installed and available on PATH (or in the standard Program Files location).
- The bare repository is stored under the user's local AI Orchestrator data directory at Workspaces/GitHub/<repository-id>/repository.git.
- The bare clone is a local snapshot. This milestone does not fetch updates or perform background synchronization.
- The app creates disposable working directories with `git worktree add --detach`, each based on the bare clone's current HEAD. Each receives a unique GUID directory under the repository's worktrees folder.
- Worktree removal is offered only for application-managed, detached worktrees that have no modified, untracked, or ignored files. The app rechecks status immediately before removal and never uses `git worktree remove --force`.
- Clearing the selected repository or disconnecting the GitHub account does not delete the bare clone or existing worktrees. The user can continue working locally without a GitHub connection.

For the clone only, the app performs a fresh token-lifecycle validation and obtains the current expiring GitHub App user access token. Git receives a Basic HTTP Authorization header through its transient child-process environment configuration. The token is not placed in process arguments, the remote URL, an on-disk Git configuration file, SQLite, or operational logs. The Git runner disables inherited system/global Git configuration, credential helpers, prompting, hooks, and Git trace output for the operation. The configured origin remains the canonical credential-free HTTPS GitHub URL.

The local clone/worktree feature does not create commits, switch branches, push, manage issues, trigger workflows, or invoke any AI provider. Pull-request creation is a separate, approval-controlled operation described below. Local source files remain in the managed clone/worktree directories; they are not copied into SQLite.


## Local diff preview and test execution

For a selected detached worktree, the Providers page can display a local diff against that worktree's current HEAD. Tracked changes come from `git diff HEAD`; supported untracked files are added to the preview separately.

- The patch display is capped at 512 KiB.
- Untracked previews are limited to 100 files, 64 KiB per file, and 256 KiB combined.
- Only valid UTF-8 text files are included. Binary, oversized, invalid-text, symbolic-link, and out-of-worktree paths are omitted.
- Preview is read-only. It does not stage files, update the index, or modify the worktree.

The **Run tests** action always displays a confirmation dialog. After confirmation, it executes only this fixed command in the selected, application-managed detached worktree:

```powershell
dotnet test AIOrchestrator.sln --configuration Release --verbosity minimal --nologo --property:RestoreSources=https://api.nuget.org/v3/index.json
```

The runner:
- does not invoke a shell and does not accept arbitrary commands or arguments;
- requires the repository's `AIOrchestrator.sln` file;
- restores packages only from the public NuGet.org v3 feed configured by the fixed command; it does not use arbitrary private package feeds;
- removes inherited environment variables whose names suggest credentials, tokens, secrets, passwords, API keys, feed credentials, or authorization values;
- stops the process tree after 15 minutes and caps combined captured output at 512 KiB.

**Important execution boundary:** building and testing a repository executes its MSBuild targets and test code. This application does not sandbox that code. Package restoration contacts NuGet.org for public dependencies. Building the Copilot SDK may also download its pinned CLI runtime from GitHub Releases. Test code may itself access the network. Only run tests from repositories you trust. The action does not log in to Copilot, send an AI prompt, invoke an AI provider, spend provider credits, commit changes, or write to GitHub.

## Approval-controlled pull-request creation

The Providers page can prepare a request to create a pull request from a source branch that is **already pushed to GitHub**. Preparing the request performs no remote write. It records a durable approval containing only the selected repository, a title, source branch, base branch, expiry, and an action fingerprint; it never stores the access token or an HTTP authorization header.

- Approval lifetime is 15 minutes.
- The Approval center displays the decoded title and source/base branch and asks for an explicit confirmation.
- The decision is bound to the exact proposal fingerprint and selected repository. A changed repository, altered descriptor, expired decision, or already-consumed decision blocks the write.
- On approval, the app atomically consumes the approval for one attempt, validates the GitHub App identity again through GET `/user`, rechecks the selected repository, then sends one POST to `/repos/{owner}/{repo}/pulls`.
- The request body contains only `title`, `head`, and `base`. The source branch must already exist remotely; this feature does not push a local branch.
- The GitHub App requires **Pull requests: write** for this endpoint, and the authenticated user must have write access to the source repository/branch. A permission failure is reported; the application does not change the App's permissions.
- [GitHub REST API: create a pull request](https://docs.github.com/en/rest/pulls/pulls#create-a-pull-request) documents the endpoint, token support, request fields, and permission requirement.
- The returned pull-request number, URL, title, source branch, and base branch are validated against the approved request before success is shown.

**One-use failure semantics:** the approval is consumed before identity validation and before the remote POST. If validation fails, no write is sent and a new approval is required after reconnecting. If the POST times out, is canceled, or returns an ambiguous server/network error, inspect the repository's Pull requests in GitHub before asking for another approval; the server may have completed the request even if the client did not receive a valid response. This prevents blind automatic retries and duplicate PR creation.

The pull-request milestone does not itself push a branch; local commit push is a separate Contents: write action with its own one-use approval, described below. Issue creation, pull-request review submission, and pull-request merge remain unimplemented. No AI provider or AI credits are involved.

## Explicit limitations

## Installation and repository discovery

The Providers page now exposes an explicitly user-triggered, read-only discovery flow:

1. Validate the user access token through the token-lifecycle service and GET `/user`.
2. Call GET `/user/installations` to enumerate installations the authenticated user can access.
3. The user chooses one installation.
4. For each repository-list page, validate the user identity again, then call GET `/user/installations/{installation_id}/repositories`.
5. The user explicitly chooses a repository from the returned list.

GitHub documents that the repository-list endpoint accepts GitHub App user access tokens and requires the app's repository **Metadata: read** permission. The returned repository set is limited to repositories accessible to both the user and that installation. The app does not create an installation access token and does not request Contents permission for this discovery phase.

Repository metadata is displayed (name, visibility, description/default branch where available) and the explicitly selected repository is persisted in SQLite without credentials. The read-only browser lists one directory at a time and previews UTF-8 text files up to 256 KiB. Each GitHub API repository request and each remote write are preceded by a fresh GET `/user` token-lifecycle validation. Git clone uses the separately documented HTTPS flow above; clone itself does not create commits, switch branches, push, manage issues, trigger workflows, or merge pull requests.

A 401 blocks discovery pending token validation/reconnection; 403 is reported as an access/permission restriction, not as proof that the user authorization was revoked. Pagination is bounded to 2,000 items per discovery operation, and duplicate or malformed records fail closed.

- The remote writes are limited to explicitly approved pull-request creation, the fixed one-branch non-force local commit push, and the workflow dispatch described below. No issue, review, or merge write is performed. The local clone uses only Git's HTTPS read operation.
- Validation is performed immediately before each read-only repository API request; no background polling is performed.
- A GitHub App must be installed on the account or organization and granted access to the selected repositories before its user access token can reach those repositories.
- Disconnect deletes the locally stored token bundle and account metadata. It does not revoke the authorization or uninstall the GitHub App; revoke it in GitHub Settings → Applications. Local clones and worktrees are retained and are not deleted by disconnect or by clearing repository selection.
- No GitHub Copilot inference or AI credits are involved.

## Security boundary

The Client ID is public application metadata; no GitHub App Client Secret is requested or stored in this native desktop flow. Device codes and tokens are never written to operational logs or SQLite, and the one-time user code is shown only while authorization is in progress. Token bundles stay in Windows Credential Manager. Provider-account entitlement and billing remain Unknown and cannot authorize AI inference.


## Approval-controlled local commit push

The Providers page can prepare a push proposal from a local commit in an application-managed detached worktree. This is a separate write capability from pull-request creation and requires **Contents: write** on the GitHub App. The user must configure that permission in GitHub and approve the installation permission change; the application never changes App permissions itself.

- The worktree must be registered under the selected repository, detached, and clean (no tracked modifications, untracked files, or ignored files).
- The commit already exists locally. This feature does not create commits, stage files, amend commits, switch branches, or modify the index.
- The user specifies exactly one destination branch. Branch names are validated before any remote operation.
- Preparation performs a fresh GitHub token-lifecycle/identity validation, verifies that both origin fetch and push URLs exactly match the canonical selected GitHub repository, reads the current local commit and subject, and reads the destination branch tip with git ls-remote.
- The approval summary binds the repository, worktree ID, commit SHA and subject, destination branch, canonical remote URL, and observed remote branch SHA. Approval expires after 15 minutes.
- The Approval Center requires an explicit confirmation. The app atomically consumes the exact approval before revalidating the GitHub identity and selected repository.
- Immediately before pushing, the app repeats the preflight and refuses to write if the worktree state, HEAD, repository, remote URL, or observed destination branch tip changed.
- The only write command is a fixed Git push to HEAD:refs/heads/BRANCH, with per-command configuration forcing remote.origin.mirror=false, push.followTags=false, and push.recurseSubmodules=no, plus --porcelain and --no-verify. It targets one branch and contains no force option, branch wildcard, tag push, mirror, delete, or user-supplied command. Git's normal fast-forward rules reject non-fast-forward updates.
- The GitHub App user token is passed to the Git runner through transient process environment configuration, never as an argument, remote URL, persisted Git config, SQLite value, or log entry.
- After a successful push exit code, the app performs a read-only ls-remote check. If that follow-up check is unavailable, the result reports that the push was accepted but the remote tip could not be verified.
- A failed, canceled, or ambiguous push consumes the approval and is never automatically retried. Inspect the remote branch in GitHub before preparing another approval.

The app does not create a commit, push more than one ref, force-update a branch, push tags, create a pull request, dispatch a workflow, or spend AI/provider credits as part of this action. The GitHub App requires repository **Contents: write**, and the authenticated user must have write access to the repository and permission to update the selected branch. Branch protection and repository rules still apply.

- [Git smart HTTP protocol](https://git-scm.com/docs/gitprotocol-http)
- [git-push](https://git-scm.com/docs/git-push)


## Approval-controlled Actions workflow dispatch

The Providers page can prepare a one-use request to dispatch one workflow file on one branch or tag in the explicitly selected repository. This requires the GitHub App repository permission **Actions: write**, configured by the user in GitHub; the app never changes App permissions or installation grants.

- Specify a workflow file directly under .github/workflows/ (for example .github/workflows/ci.yml) and one branch or tag ref.
- The API request is a single POST to /repos/{owner}/{repo}/actions/workflows/{workflow_id}/dispatches with only the ref field. The workflow must declare the workflow_dispatch event and be available on the selected ref.
- Workflow inputs are intentionally not supported in this first implementation. No arbitrary JSON, secrets, environment variables, or user-supplied request body is stored in the approval ledger or sent.
- The 15-minute approval binds the selected repository, workflow file, ref, and exact action fingerprint. The Approval Center requires a second, explicit confirmation before the approval is durably consumed and a fresh GitHub identity validation is performed.
- One dispatch attempt is sent. A timeout, cancellation, rate limit, or ambiguous server response consumes the approval and is not retried automatically. Inspect the repository's Actions tab before requesting another dispatch.
- The app reports that GitHub accepted the dispatch request; this does not mean the workflow run has started, succeeded, or completed. Check Actions for the actual run.

**Cost and execution warning:** dispatch can start GitHub-hosted runners and consume GitHub Actions minutes, trigger paid third-party services, publish artifacts, deploy software, or run arbitrary workflow code with the permissions defined by the repository. AI Orchestrator cannot inspect the repository's Actions billing plan, remaining minutes, spending limits, workflow contents, or downstream service charges. It therefore cannot certify that a dispatch is free. The approval dialog explicitly warns about this and requires the user to confirm they have checked the applicable billing and repository settings and accept any resulting charges. No dispatch occurs automatically, and the app does not dispatch workflows as part of tests, PR creation, or commit push.

- [GitHub REST API: create a workflow dispatch event](https://docs.github.com/en/rest/actions/workflows#create-a-workflow-dispatch-event)
- [GitHub Actions billing](https://docs.github.com/en/billing/managing-billing-for-github-actions/about-billing-for-github-actions)
