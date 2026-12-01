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

The script only builds local artifacts. It does not create a GitHub Release, upload files, or invoke GitHub Actions. No network download or certificate creation is performed by the script. The current CI validates the application build but does not install Inno Setup or compile this installer script; the first local compile and install/uninstall test on Windows is still required before treating the installer as release-ready.

## Install, update, and uninstall

- The installer is per-user and targets %LOCALAPPDATA%\\Programs\\AIOrchestrator. It does not require elevation.
- To update, close AI Orchestrator and run the newer versioned installer. The stable Inno Setup AppId allows an in-place upgrade of the application files.
- User data remains outside the installation directory, under %LOCALAPPDATA%\\AIOrchestrator. Uninstalling the app does not intentionally delete this data directory. Use Backup & restore before reinstalling Windows or migrating the profile; provider credentials, Git workspaces, model files, logs, and session history are not part of the backup archive.
- Uninstall through Windows Settings > Apps > Installed apps, or the generated Start Menu uninstall entry.
- Back up important user data before upgrades or uninstall. Backup/export and automated recovery are a separate roadmap item.

## Distribution and signing

The local build is unsigned. Windows SmartScreen or other endpoint controls may warn about an unsigned installer. Do not distribute it as a trusted production installer without signing the installer with a trusted Authenticode code-signing certificate and timestamping the signature. The build script does not generate or store signing certificates and does not sign artifacts. Never commit a private signing key or PFX to the repository.

For a manual update, obtain the installer and its checksum from the same trusted GitHub Release, verify the SHA-256 value, then run the installer. A checksum detects accidental corruption but does not independently authenticate the publisher; Authenticode signing is the publisher-authentication mechanism.

## Update policy

There is no automatic updater, background download, telemetry, or silent install. Updates are user-initiated through a manually downloaded, versioned installer. This avoids background network activity and silent replacement of application binaries. A future update client would require signed release metadata, Authenticode verification, explicit rollback behavior, and a separate threat review.

## Runtime dependencies

The application is published self-contained for Windows x64, including its .NET and Windows App SDK runtime dependencies. Git and Ollama remain separate user-installed tools. GitHub App access and repository permissions are configured by the user in GitHub; the installer does not grant permissions or connect accounts.
