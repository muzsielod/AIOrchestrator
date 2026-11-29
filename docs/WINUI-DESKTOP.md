# WinUI desktop shell

The Windows desktop project is `src/AIOrchestrator.App`. It uses WinUI 3 and the stable Windows App SDK 2.7.0, targets Windows 10 build 19041 or later, and is intentionally kept out of the cross-platform solution so Linux core CI remains portable.

## Build

On Windows with the .NET 10 SDK and the Windows App SDK prerequisites installed:

```powershell
dotnet restore src/AIOrchestrator.App/AIOrchestrator.App.csproj -p:Platform=x64
dotnet build src/AIOrchestrator.App/AIOrchestrator.App.csproj -c Release -p:Platform=x64 --no-restore
```

The project is currently unpackaged and self-contained for the Windows App SDK runtime. Packaging, signing, installer creation, and update delivery are separate release-hardening work.

## Current UI scope

- Dark WinUI 3 navigation shell with Overview, Approval Center, and Providers sections.
- Approval Center reads pending records from the existing durable approval inbox.
- Each record shows action kind, summary, target, and expiry. It deliberately does not show prompts, source payloads, or credentials.
- Approve and Reject require a confirmation dialog and persist the decision through the application service.
- Decisions apply to the exact persisted action ID/fingerprint; the UI does not create or execute actions itself.
- Providers view explicitly reports that only the local Ollama adapter is registered. It does not claim that Ollama is installed or healthy.
- No cloud provider, API key, OAuth flow, paid route, or billing integration is enabled by this project.
