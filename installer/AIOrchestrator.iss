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
DefaultDirName={localappdata}\Programs\AIOrchestrator
DefaultGroupName=AI Orchestrator
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
DisableProgramGroupPage=yes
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

[Icons]
Name: "{autoprograms}\AI Orchestrator"; Filename: "{app}\AIOrchestrator.App.exe"
Name: "{autodesktop}\AI Orchestrator"; Filename: "{app}\AIOrchestrator.App.exe"; Tasks: desktopicon
