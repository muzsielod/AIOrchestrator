# Installer and update strategy

## Current packaging model

AI Orchestrator is currently an unpackaged WinUI 3 desktop application. The release script publishes a self-contained win-x64 build and wraps the publish directory in a per-user Inno Setup installer. It does not install a system-wide service, request administrator rights, or install Git/Ollama for the user.

## Build a local installer

Requirements:

- Windows 11 x64
- .NET 10 SDK
- Inno Setup 6 (the compiler is normally ISCC.exe)

From the repository root, run PowerShell:

```powershell
.\installer\build-release.ps1 -Version 0.1.0
```

If ISCC.exe is not on PATH, set INNO_SETUP_COMPILER to its full path. The script runs dotnet publish for win-x64 with self-contained Windows App SDK deployment, verifies AIOrchestrator.App.exe exists, compiles the installer, and emits a SHA-256 checksum beside it:

- artifacts/installer/AIOrchestrator-Setup-0.1.0.exe
- artifacts/installer/AIOrchestrator-Setup-0.1.0.exe.sha256

The script only builds local artifacts. It does not create a GitHub Release, upload files, or invoke GitHub Actions. No network download or certificate creation is performed by the script. Windows CI installs Inno Setup 6, runs the self-contained publish script, compiles the installer, and exercises a disposable per-user install, in-place upgrade, and uninstall. After that lifecycle test passes, the workflow uploads the versioned installer and its SHA-256 checksum as an Actions artifact named `AIOrchestrator-Windows-Installer-<run-number>-<commit-sha>`, retained for 14 days. This is a test artifact, not a GitHub Release or signed public distribution. Dotnet build/publish commands retry up to three times only when the Copilot SDK checksum download returns GitHub's exact transient `618 (jwt:expired)` response; each attempt runs the normal MSBuild target and checksum verification. The lifecycle test verifies that uninstall removes application files and shortcuts without removing a canary file from the separate user-data directory.

For an interactive local lifecycle check on a clean Windows profile, run:

```powershell
.\installer\test-install-lifecycle.ps1
```

The test refuses to overwrite an existing installation. It temporarily creates one uniquely named canary file under the application data directory and removes only that canary afterward. Run it on a disposable Windows profile or CI runner; it is not intended to uninstall an existing personal installation.

The CI lifecycle test does not launch the WinUI application interactively and does not validate SmartScreen behavior. Complete a manual launch/smoke test on Windows 11 before public distribution.

## Install, update, and uninstall

- The installer is per-user and targets %LOCALAPPDATA%\\Programs\\AIOrchestrator. It does not require elevation.
- To update, close AI Orchestrator and run the newer versioned installer. The stable Inno Setup AppId allows an in-place upgrade of the application files.
- User data remains outside the installation directory, under %LOCALAPPDATA%\\AIOrchestrator. Uninstalling the app does not intentionally delete this data directory. Use Backup & restore before reinstalling Windows or migrating the profile; provider credentials, Git workspaces, model files, logs, and session history are not part of the backup archive.
- Uninstall through Windows Settings > Apps > Installed apps, or the generated Start Menu uninstall entry.
- Back up important user data before upgrades or uninstall. Backup/export and automated recovery are a separate roadmap item.

## Distribution and signing

The local build is unsigned. Windows SmartScreen or other endpoint controls may warn about an unsigned installer. Do not distribute it as a trusted production installer without signing the installer with a trusted Authenticode code-signing certificate and timestamping the signature. The build script does not generate or store signing certificates and does not sign artifacts. Never commit a private signing key or PFX to the repository.

For a test build, obtain the installer and checksum from the Actions artifact attached to the successful workflow run for the exact commit, verify the SHA-256 value, and follow `WINDOWS-ACCEPTANCE.md` before using it. The artifact expires after 14 days and is not a public release. A checksum detects accidental corruption but does not independently authenticate the publisher; Authenticode signing is the publisher-authentication mechanism. For a manual production update, use a trusted signed GitHub Release only after signing and release review have been completed.

## Update policy

There is no automatic updater, background download, telemetry, or silent install. Updates are user-initiated through a manually downloaded, versioned installer. This avoids background network activity and silent replacement of application binaries. A future update client would require signed release metadata, Authenticode verification, explicit rollback behavior, and a separate threat review.

## Runtime dependencies

The application is published self-contained for Windows x64, including its .NET and Windows App SDK runtime dependencies. Git and Ollama remain separate user-installed tools. GitHub App access and repository permissions are configured by the user in GitHub; the installer does not grant permissions or connect accounts.
