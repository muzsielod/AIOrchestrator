# GitHub App account connection and token lifecycle

The desktop app authenticates a GitHub App user account through GitHub's official OAuth 2.0 Device Authorization Grant. It discovers installations, persists one explicitly selected repository, and supports a bounded read-only directory/file browser. It never writes to the remote repository.

## GitHub App setup

1. Create a GitHub App in your GitHub account or organization.
2. Enable **Device Flow** in the GitHub App settings.
3. Copy the GitHub App **Client ID** (not the App ID or Client Secret) into the Providers page.
4. Configure **Metadata: read** for installation/repository discovery. Add repository **Contents: read** only if you want to preview files. No write permissions are required or used.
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

## Explicit limitations

## Installation and repository discovery

The Providers page now exposes an explicitly user-triggered, read-only discovery flow:

1. Validate the user access token through the token-lifecycle service and GET `/user`.
2. Call GET `/user/installations` to enumerate installations the authenticated user can access.
3. The user chooses one installation.
4. For each repository-list page, validate the user identity again, then call GET `/user/installations/{installation_id}/repositories`.
5. The user explicitly chooses a repository from the returned list.

GitHub documents that the repository-list endpoint accepts GitHub App user access tokens and requires the app's repository **Metadata: read** permission. The returned repository set is limited to repositories accessible to both the user and that installation. The app does not create an installation access token and does not request Contents permission for this discovery phase.

Repository metadata is displayed (name, visibility, description/default branch where available) and the explicitly selected repository is persisted in SQLite without credentials. The read-only browser lists one directory at a time and previews UTF-8 text files up to 256 KiB. Each repository request is preceded by a fresh GET `/user` token-lifecycle validation. No commits, branches, clone, push, pull request, issue, or workflow endpoints are called.

A 401 blocks discovery pending token validation/reconnection; 403 is reported as an access/permission restriction, not as proof that the user authorization was revoked. Pagination is bounded to 2,000 items per discovery operation, and duplicate or malformed records fail closed.

- No remote write, clone, push, pull request, issue, or workflow API is called by this milestone.
- Validation is performed immediately before each read-only repository API request; no background polling is performed.
- A GitHub App must be installed on the account or organization and granted access to the selected repositories before its user access token can reach those repositories.
- Disconnect deletes the locally stored token bundle and account metadata. It does not revoke the authorization or uninstall the GitHub App; revoke it in GitHub Settings → Applications.
- No GitHub Copilot inference or AI credits are involved.

## Security boundary

The Client ID is public application metadata; no GitHub App Client Secret is requested or stored in this native desktop flow. Device codes and tokens are never written to operational logs or SQLite, and the one-time user code is shown only while authorization is in progress. Token bundles stay in Windows Credential Manager. Provider-account entitlement and billing remain Unknown and cannot authorize AI inference.
