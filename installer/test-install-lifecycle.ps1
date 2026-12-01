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
$canaryPath = Join-Path $dataDirectory ('release-validation-' + [Guid]::NewGuid().ToString('N') + '.txt')
$createdDataDirectory = -not (Test-Path -LiteralPath $dataDirectory)
$uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$baseInstaller = Join-Path $installerDirectory 'AIOrchestrator-Setup-0.1.0.exe'
$upgradeInstaller = Join-Path $installerDirectory 'AIOrchestrator-Setup-0.1.1.exe'
$installerScript = Join-Path $PSScriptRoot 'AIOrchestrator.iss'
$installedByTest = $false
$uninstalledByTest = $false

function Get-ProductRegistration {
    if (-not (Test-Path -LiteralPath $uninstallRoot)) { return $null }
    foreach ($key in Get-ChildItem -LiteralPath $uninstallRoot -ErrorAction SilentlyContinue) {
        $entry = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
        if ($entry.DisplayName -eq 'AI Orchestrator') { return $entry }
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
    $expectedPattern = '^' + [Regex]::Escape($ExpectedVersion) + '(?:\.0)?
    param([Parameter(Mandatory = $true)][string] $Path, [string[]] $Arguments = @())
    $process = Start-Process -FilePath $Path -ArgumentList $Arguments -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "Installer process failed with exit code $($process.ExitCode): $Path"
    }
}

function Assert-Exists([string] $Path, [string] $Description) {
    if (-not (Test-Path -LiteralPath $Path)) { throw "$Description was not created: $Path" }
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

New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null
Set-Content -LiteralPath $canaryPath -Value 'must-survive-upgrade-and-uninstall' -Encoding ascii

try {
    Write-Host 'Installing version 0.1.0 per-user...'
    Invoke-Installer -Path $baseInstaller -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/TASKS=desktopicon'
    )
    $installedByTest = $true
    Assert-Exists (Join-Path $installDirectory 'AIOrchestrator.App.exe') 'Installed executable'
    Assert-Exists (Join-Path $installDirectory 'unins000.exe') 'Per-user uninstaller'
    Assert-Exists $startMenuShortcut 'Start Menu shortcut'
    Assert-Exists $desktopShortcut 'Optional desktop shortcut'
    Assert-RegisteredVersion '0.1.0'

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
    Write-Host 'Per-user install, in-place upgrade, uninstall, shortcut cleanup, and user-data preservation all passed.'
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
    if (Test-Path -LiteralPath $canaryPath) { Remove-Item -LiteralPath $canaryPath -Force }
    if ($createdDataDirectory -and (Test-Path -LiteralPath $dataDirectory) -and
        -not (Get-ChildItem -LiteralPath $dataDirectory -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $dataDirectory -Force
    }
    if (Test-Path -LiteralPath $upgradeInstaller) { Remove-Item -LiteralPath $upgradeInstaller -Force }
}

    if ($actualVersion -notmatch $expectedPattern) {
        throw "The per-user uninstall registration reported '$actualVersion'; expected '$ExpectedVersion' (optionally with a fourth zero component)."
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

New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null
Set-Content -LiteralPath $canaryPath -Value 'must-survive-upgrade-and-uninstall' -Encoding ascii

try {
    Write-Host 'Installing version 0.1.0 per-user...'
    Invoke-Installer -Path $baseInstaller -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/TASKS=desktopicon'
    )
    $installedByTest = $true
    Assert-Exists (Join-Path $installDirectory 'AIOrchestrator.App.exe') 'Installed executable'
    Assert-Exists (Join-Path $installDirectory 'unins000.exe') 'Per-user uninstaller'
    Assert-Exists $startMenuShortcut 'Start Menu shortcut'
    Assert-Exists $desktopShortcut 'Optional desktop shortcut'
    if ((Get-ProductRegistration).DisplayVersion -ne '0.1.0') {
        throw 'The per-user uninstall registration did not report version 0.1.0.'
    }

    Write-Host 'Compiling version 0.1.1 for the in-place upgrade check...'
    & $compiler '/DAppVersion=0.1.1' "/DPublishDir=$publishDirectory" $installerScript
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup upgrade compile failed with exit code $LASTEXITCODE." }
    Assert-Exists $upgradeInstaller 'Upgrade installer'

    Write-Host 'Upgrading in place to version 0.1.1...'
    Invoke-Installer -Path $upgradeInstaller -Arguments @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-'
    )
    Assert-Exists (Join-Path $installDirectory 'AIOrchestrator.App.exe') 'Upgraded executable'
    if ((Get-ProductRegistration).DisplayVersion -ne '0.1.1') {
        throw 'The in-place upgrade did not update the uninstall registration to version 0.1.1.'
    }
    Assert-Exists $canaryPath 'User data canary after in-place upgrade'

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
    Write-Host 'Per-user install, in-place upgrade, uninstall, shortcut cleanup, and user-data preservation all passed.'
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
    if (Test-Path -LiteralPath $canaryPath) { Remove-Item -LiteralPath $canaryPath -Force }
    if ($createdDataDirectory -and (Test-Path -LiteralPath $dataDirectory) -and
        -not (Get-ChildItem -LiteralPath $dataDirectory -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $dataDirectory -Force
    }
    if (Test-Path -LiteralPath $upgradeInstaller) { Remove-Item -LiteralPath $upgradeInstaller -Force }
}
