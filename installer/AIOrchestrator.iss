#define AppName "AI Orchestrator"
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "publish"
#endif

[Setup]
AppId={{B56CBE6B-9C3E-4E7A-A1C7-77A4E02A7F2B}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=AI Orchestrator
; Keep this AppId stable across releases so Inno Setup recognizes the existing installation.
; Keep the install directory stable; upgrades must replace application files in place.
DefaultDirName={localappdata}\Programs\AIOrchestrator
DefaultGroupName=AI Orchestrator
UsePreviousAppDir=yes
UsePreviousGroup=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
DisableProgramGroupPage=yes
; User state is deliberately outside {app}: %LOCALAPPDATA%\AIOrchestrator and Windows Credential Manager.
; Do not add [UninstallDelete] entries for the user-data directory or Credential Manager targets.
Uninstallable=yes
CloseApplications=yes
RestartApplications=no
OutputDir=..\artifacts\installer
OutputBaseFilename=AIOrchestrator-Setup-{#AppVersion}
UninstallDisplayIcon={app}\AIOrchestrator.App.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional icons:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; Remove the obsolete Browser Bridge binaries when upgrading to Browser Workspace.
Type: filesandordirs; Name: "{app}\BrowserBridge"


[Icons]
Name: "{autoprograms}\AI Orchestrator"; Filename: "{app}\AIOrchestrator.App.exe"
Name: "{autodesktop}\AI Orchestrator"; Filename: "{app}\AIOrchestrator.App.exe"; Tasks: desktopicon

[Code]
procedure RemoveLegacyBrowserBridgeRegistration;
begin
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER,
    'Software\Google\Chrome\NativeMessagingHosts\com.muzsielod.aiorchestrator_browser_bridge');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER,
    'Software\Microsoft\Edge\NativeMessagingHosts\com.muzsielod.aiorchestrator_browser_bridge');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    RemoveLegacyBrowserBridgeRegistration;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RemoveLegacyBrowserBridgeRegistration;
end;

