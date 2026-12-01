# GitHub App account connection and token lifecycle

The desktop app authenticates a GitHub App user account through GitHub's official OAuth 2.0 Device Authorization Grant. It discovers installations, persists one explicitly selected repository, supports a bounded read-only directory/file browser, and can create a local bare clone with disposable detached worktrees. It never writes to the remote repository.

## GitHub App setup

1. Create a GitHub App in your GitHub account or organization.
2. Enable **Device Flow** in the GitHub App settings.
3. Copy the GitHub App **Client ID** (not the App ID or Client Secret) into the Providers page.
4. Configure **Metadata: read** for installation/repository discovery and **Contents: read** for file preview and local HTTPS clone. No write permissions are required or used.
5. Connect from AI Orchestrator and enter the one-time verification code at GitHub's official device verification page.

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

This feature does not create commits, switch branches, push, open pull requests, manage issues, trigger workflows, or invoke any AI provider. Local source files remain in the managed clone/worktree directories; they are not copied into SQLite.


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

## Explicit limitations

## Installation and repository discovery

The Providers page now exposes an explicitly user-triggered, read-only discovery flow:

1. Validate the user access token through the token-lifecycle service and GET `/user`.
2. Call GET `/user/installations` to enumerate installations the authenticated user can access.
3. The user chooses one installation.
4. For each repository-list page, validate the user identity again, then call GET `/user/installations/{installation_id}/repositories`.
5. The user explicitly chooses a repository from the returned list.

GitHub documents that the repository-list endpoint accepts GitHub App user access tokens and requires the app's repository **Metadata: read** permission. The returned repository set is limited to repositories accessible to both the user and that installation. The app does not create an installation access token and does not request Contents permission for this discovery phase.

Repository metadata is displayed (name, visibility, description/default branch where available) and the explicitly selected repository is persisted in SQLite without credentials. The read-only browser lists one directory at a time and previews UTF-8 text files up to 256 KiB. Each GitHub API repository request is preceded by a fresh GET `/user` token-lifecycle validation. Git clone uses the separately documented HTTPS flow below; no commits, branches, pushes, pull requests, issues, or workflow operations are performed.

A 401 blocks discovery pending token validation/reconnection; 403 is reported as an access/permission restriction, not as proof that the user authorization was revoked. Pagination is bounded to 2,000 items per discovery operation, and duplicate or malformed records fail closed.

- No remote write, push, pull request, issue, or workflow API is called by this milestone. The local clone uses only Git's HTTPS read operation.
- Validation is performed immediately before each read-only repository API request; no background polling is performed.
- A GitHub App must be installed on the account or organization and granted access to the selected repositories before its user access token can reach those repositories.
- Disconnect deletes the locally stored token bundle and account metadata. It does not revoke the authorization or uninstall the GitHub App; revoke it in GitHub Settings → Applications. Local clones and worktrees are retained and are not deleted by disconnect or by clearing repository selection.
- No GitHub Copilot inference or AI credits are involved.

## Security boundary

The Client ID is public application metadata; no GitHub App Client Secret is requested or stored in this native desktop flow. Device codes and tokens are never written to operational logs or SQLite, and the one-time user code is shown only while authorization is in progress. Token bundles stay in Windows Credential Manager. Provider-account entitlement and billing remain Unknown and cannot authorize AI inference.
