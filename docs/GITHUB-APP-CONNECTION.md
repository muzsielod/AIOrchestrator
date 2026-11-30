# GitHub App account connection

The desktop app can authenticate a GitHub App user account through GitHub's official OAuth 2.0 Device Authorization Grant. This is an identity and credential-storage milestone only.

## GitHub App setup

1. Create a GitHub App in your GitHub account or organization.
2. Enable **Device Flow** in the GitHub App settings.
3. Copy the GitHub App **Client ID** (not the App ID or Client Secret) into the Providers page.
4. Configure only the permissions the app will need. For future repository browsing, start with read-only **Contents** and **Metadata** repository permissions. Do not enable write permissions until a separate reviewed milestone requires them.
5. Connect from AI Orchestrator and enter the one-time verification code at GitHub's official device verification page.

GitHub's documentation specifically supports device flow for desktop applications. GitHub App permissions are configured on the app registration; unlike OAuth Apps, GitHub Apps do not request repository scopes during this authorization flow. A user access token can access only resources both the user and the GitHub App can access.

Official documentation:
- [Generating a user access token for a GitHub App](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-a-user-access-token-for-a-github-app)
- [Choosing permissions for a GitHub App](https://docs.github.com/en/apps/creating-github-apps/setting-up-a-github-app/choosing-permissions-for-a-github-app)

## Implemented flow

- POST https://github.com/login/device/code requests a device code with offline_access.
- The UI displays the returned one-time user code and links to the HTTPS GitHub verification URI.
- Polling follows GitHub's returned interval and adds five seconds after slow_down.
- Authorization denial, expired device codes, malformed responses, and unexpected errors fail closed.
- The resulting access token is used only for GET https://api.github.com/user to validate the authenticated identity.
- Access and refresh tokens plus expiry timestamps are serialized as a credential bundle and stored in Windows Credential Manager. SQLite stores only the opaque secret reference and non-secret account metadata.
- A successful identity check does not imply repository access, installation, entitlement, or billing status.

## Explicit limitations

- No repository listing, installation discovery, file reads, clone, push, pull request, issue, or workflow API is called by this milestone.
- The app does not yet refresh expiring GitHub user access tokens or handle revocation/refresh failure. GitHub user access tokens expire after eight hours by default and refresh tokens after six months. Implement token refresh before enabling repository API operations.
- A GitHub App must be installed on the account or organization and granted access to the selected repositories before its user access token can reach those repositories. Installation discovery and explicit repository selection are separate upcoming work.
- Disconnect deletes the locally stored token bundle and account metadata. It does not revoke the authorization or uninstall the GitHub App; revoke it in GitHub Settings → Applications.
- No GitHub Copilot inference or AI credits are involved.

## Security boundary

The client ID is public application metadata; no GitHub App Client Secret is requested or stored in this native desktop flow. Device codes and tokens are never written to operational logs, SQLite, or the UI beyond the short-lived user code required for the user to authorize the device. Provider-account entitlement and billing remain Unknown and cannot authorize AI inference.
