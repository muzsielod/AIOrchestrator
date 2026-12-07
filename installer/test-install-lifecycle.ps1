[CmdletBinding()]
param(
    [string] $PublishDirectory = (Join-Path $PSScriptRoot '..\artifacts\publish'),
    [string] $InstallerDirectory = (Join-Path $PSScriptRoot '..\artifacts\installer')
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$publishDirectory = [IO.Path]::GetFullPath($PublishDirectory)
$installerDirectory = [IO.Path]::GetFullPath($InstallerDirectory)
$installDirectory = Join-Path $env:LOCALAPPDATA 'Programs\AIOrchestrator'
$startMenuShortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\AI Orchestrator.lnk'
$desktopShortcut = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)) 'AI Orchestrator.lnk'
$dataDirectory = Join-Path $env:LOCALAPPDATA 'AIOrchestrator'
$databasePath = Join-Path $dataDirectory 'orchestrator.db'
$setupDismissedMarkerPath = Join-Path $dataDirectory 'SetupWizardDismissed.v1'
$canaryPath = Join-Path $dataDirectory ('release-validation-' + [Guid]::NewGuid().ToString('N') + '.txt')
$createdDataDirectory = -not (Test-Path -LiteralPath $dataDirectory)
$createdSetupMarker = -not (Test-Path -LiteralPath $setupDismissedMarkerPath)
$credentialCanaryTarget = 'AIOrchestrator/' + [Guid]::NewGuid().ToString('N')
$credentialCanarySecret = 'installer-validation-' + [Guid]::NewGuid().ToString('N')
$credentialCanaryCreated = $false
$userDataSnapshotAfterLaunch = $null
$uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$baseInstaller = Join-Path $installerDirectory 'AIOrchestrator-Setup-0.1.0.exe'
$upgradeInstaller = Join-Path $installerDirectory 'AIOrchestrator-Setup-0.1.1.exe'
$installerScript = Join-Path $PSScriptRoot 'AIOrchestrator.iss'
$installedByTest = $false
$uninstalledByTest = $false

if (-not ('AIOrchestratorInstallerCredentialCanary' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class AIOrchestratorInstallerCredentialCanary
{
    private const uint GenericCredential = 1;
    private const uint PersistLocalMachine = 2;
    private const int NotFound = 1168;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
        public NativeFileTime LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);

    public static void Write(string target, string secret)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(secret);
        IntPtr blob = IntPtr.Zero;
        try
        {
            blob = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new NativeCredential
            {
                Type = GenericCredential,
                TargetName = target,
                Comment = "AI Orchestrator installer lifecycle preservation canary",
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = PersistLocalMachine,
                UserName = "installer-lifecycle-test"
            };
            if (!CredWrite(ref credential, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "Could not create the Windows Credential Manager preservation canary.");
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            if (blob != IntPtr.Zero)
            {
                for (int index = 0; index < bytes.Length; index++)
                    Marshal.WriteByte(blob, index, 0);
                Marshal.FreeHGlobal(blob);
            }
        }
    }

    public static bool Exists(string target)
    {
        if (!CredRead(target, GenericCredential, 0, out IntPtr credential))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound)
                return false;
            throw new Win32Exception(error,
                "Could not inspect the Windows Credential Manager preservation canary.");
        }

        CredFree(credential);
        return true;
    }

    public static void Delete(string target)
    {
        if (CredDelete(target, GenericCredential, 0))
            return;

        int error = Marshal.GetLastWin32Error();
        if (error != NotFound)
            throw new Win32Exception(error,
                "Could not remove the Windows Credential Manager preservation canary.");
    }
}
'@
}

function Get-ProductRegistration {
    if (-not (Test-Path -LiteralPath $uninstallRoot)) { return $null }
    foreach ($key in Get-ChildItem -LiteralPath $uninstallRoot -ErrorAction SilentlyContinue) {
        $entry = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
        if ($entry.DisplayName -like 'AI Orchestrator*') { return $entry }
    }
    return $null
}

function Assert-RegisteredVersion([string] $ExpectedVersion) {
    $registration = Get-ProductRegistration
    if (-not $registration) {
        throw 'The per-user uninstall registration was not created in HKCU.'
    }

    $actualVersion = [string] $registration.DisplayVersion
    Write-Host "Per-user uninstall registration: DisplayName='$($registration.DisplayName)'; DisplayVersion='$actualVersion'."
    $expectedPattern = '^' + [Regex]::Escape($ExpectedVersion) + '([.]0)?$'
    if ($actualVersion -notmatch $expectedPattern) {
        throw "The per-user uninstall registration reported '$actualVersion'; expected '$ExpectedVersion' (optionally with a fourth zero component)."
    }
}

function Test-InstalledApplicationLaunch([string] $ExecutablePath) {
    $startupLog = Join-Path $env:TEMP ('AIOrchestrator-startup-' + [Guid]::NewGuid().ToString('N') + '.log')
    $previousLogPath = $env:AIORCHESTRATOR_STARTUP_LOG
    $applicationProcess = $null

    try {
        if (Test-Path -LiteralPath $startupLog) {
            Remove-Item -LiteralPath $startupLog -Force
        }

        $env:AIORCHESTRATOR_STARTUP_LOG = $startupLog
        $applicationProcess = Start-Process -FilePath $ExecutablePath -WorkingDirectory (Split-Path -Parent $ExecutablePath) -PassThru
    }
    finally {
        if ($null -eq $previousLogPath) {
            Remove-Item Env:AIORCHESTRATOR_STARTUP_LOG -ErrorAction SilentlyContinue
        } else {
            $env:AIORCHESTRATOR_STARTUP_LOG = $previousLogPath
        }
    }

    try {
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
        $windowLoaded = $false

        while ([DateTimeOffset]::UtcNow -lt $deadline) {
            $applicationProcess.Refresh()
            if ($applicationProcess.HasExited) {
                $detail = if (Test-Path -LiteralPath $startupLog) {
                    Get-Content -LiteralPath $startupLog -Raw
                } else {
                    'No managed startup log was created; this may indicate a native runtime or loader failure.'
                }
                throw "Installed application exited before its main window loaded (exit code $($applicationProcess.ExitCode)). Startup details: $detail"
            }

            if (Test-Path -LiteralPath $startupLog) {
                $detail = Get-Content -LiteralPath $startupLog -Raw
                if ($detail.Contains('Window launch failed.') -or $detail.Contains('Application XAML initialization failed.')) {
                    throw "Installed application reported a startup failure: $detail"
                }
                if ($detail.Contains('NavigationView Loaded event received.')) {
                    $windowLoaded = $true
                    break
                }
            }

            Start-Sleep -Milliseconds 500
        }

        if (-not $windowLoaded) {
            $detail = if (Test-Path -LiteralPath $startupLog) {
                Get-Content -LiteralPath $startupLog -Raw
            } else {
                'No managed startup log was created.'
            }
            throw "Installed application did not reach the main-window Loaded event within 30 seconds. Startup details: $detail"
        }

        Start-Sleep -Seconds 2
        $applicationProcess.Refresh()
        if ($applicationProcess.HasExited) {
            throw "Installed application exited immediately after loading its main window (exit code $($applicationProcess.ExitCode))."
        }

        Write-Host 'Installed application launch smoke test passed: the main WinUI window loaded and the process remained alive.'
    }
    finally {
        if ($null -ne $applicationProcess) {
            $applicationProcess.Refresh()
            if (-not $applicationProcess.HasExited) {
                Stop-Process -Id $applicationProcess.Id -Force -ErrorAction SilentlyContinue
            }
        }
        if (Test-Path -LiteralPath $startupLog) {
            Remove-Item -LiteralPath $startupLog -Force
        }
    }
}

function Invoke-Installer {
    param([Parameter(Mandatory = $true)][string] $Path, [string[]] $Arguments = @())
    $process = Start-Process -FilePath $Path -ArgumentList $Arguments -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "Installer process failed with exit code $($process.ExitCode): $Path"
    }
}

function Assert-Exists([string] $Path, [string] $Description) {
    if (-not (Test-Path -LiteralPath $Path)) { throw "$Description was not created: $Path" }
}

function Assert-CredentialCanary([string] $Stage) {
    if (-not [AIOrchestratorInstallerCredentialCanary]::Exists($credentialCanaryTarget)) {
        throw "The Windows Credential Manager canary was lost during $Stage."
    }
    Write-Host "Windows Credential Manager canary survived $Stage."
}

function Get-UserDataSnapshot {
    if (-not (Test-Path -LiteralPath $dataDirectory)) {
        return ''
    }

    $records = @(
        Get-ChildItem -LiteralPath $dataDirectory -File -Recurse -Force |
            Sort-Object -Property FullName |
            ForEach-Object {
                $separators = [char[]]@(
                    [IO.Path]::DirectorySeparatorChar,
                    [IO.Path]::AltDirectorySeparatorChar
                )
                $relativePath = $_.FullName.Substring($dataDirectory.Length).TrimStart($separators)
                $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
                '{0}|{1}|{2}' -f $relativePath, $_.Length, $hash
            }
    )
    return $records -join "`n"
}

function Assert-UserDataSnapshot([string] $ExpectedSnapshot, [string] $Stage) {
    $actualSnapshot = Get-UserDataSnapshot
    if ($actualSnapshot -cne $ExpectedSnapshot) {
        $expectedLines = @($ExpectedSnapshot -split "`n" | Where-Object { $_ })
        $actualLines = @($actualSnapshot -split "`n" | Where-Object { $_ })
        $differences = @(Compare-Object -ReferenceObject $expectedLines -DifferenceObject $actualLines)
        $detail = ($differences | Select-Object -First 10 | Out-String).Trim()
        throw "The application data directory changed during $Stage. Difference: $detail"
    }
    Write-Host "SQLite database, setup marker, and all application data files survived $Stage unchanged."
}

if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory 'AIOrchestrator.App.exe') -PathType Leaf)) {
    throw "Published application executable is missing: $publishDirectory"
}
if (-not (Test-Path -LiteralPath $baseInstaller -PathType Leaf)) {
    throw "Base installer is missing: $baseInstaller"
}
if (Test-Path -LiteralPath $installDirectory) {
    throw "Refusing to overwrite an existing installation: $installDirectory"
}
if (Get-ProductRegistration) {
    throw 'Refusing to run lifecycle validation while an AI Orchestrator uninstall registration already exists.'
}

$compiler = $env:INNO_SETUP_COMPILER
if ([string]::IsNullOrWhiteSpace($compiler)) {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($command) {
        $compiler = $command.Source
    } else {
        $programFilesX86 = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
        $programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
        $candidates = @(
            (Join-Path $programFilesX86 'Inno Setup 6\ISCC.exe'),
            (Join-Path $programFiles 'Inno Setup 6\ISCC.exe')
        )
        $compiler = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}
if ([string]::IsNullOrWhiteSpace($compiler) -or -not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'Inno Setup 6 compiler not found. Install it or set INNO_SETUP_COMPILER to the full ISCC.exe path.'
}

try {
    New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null
    Set-Content -LiteralPath $canaryPath -Value 'must-survive-upgrade-and-uninstall' -Encoding ascii
    if ($createdSetupMarker) {
        Set-Content -LiteralPath $setupDismissedMarkerPath -Value 'installer-upgrade-validation' -Encoding ascii
    }

    [AIOrchestratorInstallerCredentialCanary]::Write($credentialCanaryTarget, $credentialCanarySecret)
    $credentialCanaryCreated = $true

    Write-Host 'Installing version 0.1.0 per-user...'
    $installedByTest = $true
    Invoke-Installer -Path $baseInstaller -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/TASKS=desktopicon'
    )
    Assert-Exists (Join-Path $installDirectory 'AIOrchestrator.App.exe') 'Installed executable'
    Assert-Exists (Join-Path $installDirectory 'unins000.exe') 'Per-user uninstaller'
    $publishedPriFiles = @(Get-ChildItem -LiteralPath $publishDirectory -File -Filter '*.pri')
    foreach ($priFile in $publishedPriFiles) {
        Assert-Exists (Join-Path $installDirectory $priFile.Name) "Installed WinUI resource index ($($priFile.Name))"
    }
    if ($publishedPriFiles.Count -eq 0) {
        throw 'Published WinUI output contained no PRI resource index; refusing to validate an installer without compiled XAML resources.'
    }
    Assert-Exists $startMenuShortcut 'Start Menu shortcut'
    Assert-Exists $desktopShortcut 'Optional desktop shortcut'
    Assert-RegisteredVersion '0.1.0'
    Assert-CredentialCanary 'initial installation'
    Assert-Exists $setupDismissedMarkerPath 'Persisted setup-completion marker'
    Test-InstalledApplicationLaunch (Join-Path $installDirectory 'AIOrchestrator.App.exe')
    Assert-Exists $databasePath 'SQLite application database after first launch'
    $userDataSnapshotAfterLaunch = Get-UserDataSnapshot

    Write-Host 'Compiling version 0.1.1 for the in-place upgrade check...'
    & $compiler '/DAppVersion=0.1.1' "/DPublishDir=$publishDirectory" $installerScript
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup upgrade compile failed with exit code $LASTEXITCODE." }
    Assert-Exists $upgradeInstaller 'Upgrade installer'

    Write-Host 'Upgrading in place to version 0.1.1...'
    Invoke-Installer -Path $upgradeInstaller -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-'
    )
    Assert-Exists (Join-Path $installDirectory 'AIOrchestrator.App.exe') 'Upgraded executable'
    Assert-RegisteredVersion '0.1.1'
    Assert-Exists $canaryPath 'User data canary after in-place upgrade'
    Assert-Exists $databasePath 'SQLite application database after in-place upgrade'
    Assert-Exists $setupDismissedMarkerPath 'Persisted setup-completion marker after in-place upgrade'
    Assert-UserDataSnapshot -ExpectedSnapshot $userDataSnapshotAfterLaunch -Stage 'the in-place upgrade'
    Assert-CredentialCanary 'the in-place upgrade'

    Write-Host 'Uninstalling the upgraded per-user installation...'
    Invoke-Installer -Path (Join-Path $installDirectory 'unins000.exe') -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
    )
    $uninstalledByTest = $true
    if (Test-Path -LiteralPath (Join-Path $installDirectory 'AIOrchestrator.App.exe')) {
        throw 'The application executable remained after uninstall.'
    }
    if (Get-ProductRegistration) {
        throw 'The per-user uninstall registration remained after uninstall.'
    }
    if (Test-Path -LiteralPath $startMenuShortcut) {
        throw 'The Start Menu shortcut remained after uninstall.'
    }
    if (Test-Path -LiteralPath $desktopShortcut) {
        throw 'The desktop shortcut remained after uninstall.'
    }
    Assert-Exists $canaryPath 'User data canary after uninstall'
    Assert-Exists $databasePath 'SQLite application database after uninstall'
    Assert-Exists $setupDismissedMarkerPath 'Persisted setup-completion marker after uninstall'
    Assert-UserDataSnapshot -ExpectedSnapshot $userDataSnapshotAfterLaunch -Stage 'uninstall'
    Assert-CredentialCanary 'uninstall'

    Write-Host 'Reinstalling version 0.1.1 over the preserved user profile...'
    Invoke-Installer -Path $upgradeInstaller -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-'
    )
    $installedByTest = $true
    $uninstalledByTest = $false
    Assert-Exists (Join-Path $installDirectory 'AIOrchestrator.App.exe') 'Reinstalled executable'
    Assert-RegisteredVersion '0.1.1'
    Assert-Exists $databasePath 'SQLite application database after reinstall'
    Assert-Exists $setupDismissedMarkerPath 'Persisted setup-completion marker after reinstall'
    Assert-UserDataSnapshot -ExpectedSnapshot $userDataSnapshotAfterLaunch -Stage 'reinstall'
    Assert-CredentialCanary 'reinstall'

    Write-Host 'Removing the reinstalled application files while retaining the user profile...'
    Invoke-Installer -Path (Join-Path $installDirectory 'unins000.exe') -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
    )
    $uninstalledByTest = $true
    if (Test-Path -LiteralPath (Join-Path $installDirectory 'AIOrchestrator.App.exe')) {
        throw 'The reinstalled application executable remained after uninstall.'
    }
    Assert-Exists $databasePath 'SQLite application database after final uninstall'
    Assert-Exists $setupDismissedMarkerPath 'Persisted setup-completion marker after final uninstall'
    Assert-UserDataSnapshot -ExpectedSnapshot $userDataSnapshotAfterLaunch -Stage 'final uninstall'
    Assert-CredentialCanary 'final uninstall'

    Write-Host 'Per-user install, in-place upgrade, uninstall, reinstall, shortcut cleanup, SQLite data preservation, and Credential Manager preservation all passed.'
}
finally {
    if ($installedByTest -and -not $uninstalledByTest) {
        $uninstaller = Join-Path $installDirectory 'unins000.exe'
        if (Test-Path -LiteralPath $uninstaller) {
            try {
                Invoke-Installer -Path $uninstaller -Arguments @(
                    '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
                )
            } catch {
                Write-Warning "Best-effort cleanup could not uninstall the test installation: $_"
            }
        }
    }
    if ($credentialCanaryCreated) {
        try {
            [AIOrchestratorInstallerCredentialCanary]::Delete($credentialCanaryTarget)
        } catch {
            Write-Warning "Best-effort cleanup could not remove the Credential Manager test canary: $_"
        }
    }
    if ($createdSetupMarker -and (Test-Path -LiteralPath $setupDismissedMarkerPath)) {
        Remove-Item -LiteralPath $setupDismissedMarkerPath -Force
    }
    if (Test-Path -LiteralPath $canaryPath) { Remove-Item -LiteralPath $canaryPath -Force }
    if ($createdDataDirectory -and (Test-Path -LiteralPath $dataDirectory) -and
        -not (Get-ChildItem -LiteralPath $dataDirectory -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $dataDirectory -Force
    }
    if (Test-Path -LiteralPath $upgradeInstaller) { Remove-Item -LiteralPath $upgradeInstaller -Force }
}
