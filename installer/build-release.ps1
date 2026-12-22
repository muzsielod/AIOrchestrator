[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:\.\d+)?$')]
    [string] $Version
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repositoryRoot 'src\AIOrchestrator.App\AIOrchestrator.App.csproj'
$publishDirectory = Join-Path $repositoryRoot 'artifacts\publish'
$installerDirectory = Join-Path $repositoryRoot 'artifacts\installer'
$installerScript = Join-Path $PSScriptRoot 'AIOrchestrator.iss'

if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    throw "Application project not found: $project"
}
if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) {
    throw '.NET 10 SDK is required. Install it and reopen PowerShell.'
}

if (Test-Path -LiteralPath $publishDirectory) {
    Remove-Item -LiteralPath $publishDirectory -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $installerDirectory -Force | Out-Null

Write-Host "Publishing self-contained win-x64 application version $Version..."
$retryScript = Join-Path $PSScriptRoot '..\eng\Invoke-DotnetWithTransientCopilotDownloadRetry.ps1'
$publishArguments = @(
    'publish', $project,
    '--configuration', 'Release',
    '--runtime', 'win-x64',
    '--self-contained', 'true',
    '--output', $publishDirectory,
    '-p:WindowsAppSDKSelfContained=true'
)
$publishExitCode = & $retryScript -Arguments $publishArguments
if ($publishExitCode -ne 0) {
    throw "dotnet publish failed with exit code $publishExitCode after transient-download retry handling."
}

$applicationExecutable = Join-Path $publishDirectory 'AIOrchestrator.App.exe'
if (-not (Test-Path -LiteralPath $applicationExecutable -PathType Leaf)) {
    throw "Published application executable was not found: $applicationExecutable"
}

# Publish the optional Browser Bridge native host beside the desktop app. The extension
# remains a separate unpacked Chromium component and is copied without browser credentials.
$bridgePublishDirectory = Join-Path $publishDirectory 'BrowserBridge'
$nativeHostPublishDirectory = Join-Path $bridgePublishDirectory 'NativeHost'
$nativeHostProject = Join-Path $repositoryRoot 'components\AIOrchestrator.BrowserBridge\native-host\AIOrchestrator.BrowserBridge.NativeHost.csproj'
$extensionSourceDirectory = Join-Path $repositoryRoot 'components\AIOrchestrator.BrowserBridge\browser-extension'
$extensionPublishDirectory = Join-Path $bridgePublishDirectory 'Extension'

if (-not (Test-Path -LiteralPath $nativeHostProject -PathType Leaf)) {
    throw "Browser Bridge native host project not found: $nativeHostProject"
}
if (-not (Test-Path -LiteralPath (Join-Path $extensionSourceDirectory 'manifest.json') -PathType Leaf)) {
    throw "Browser Bridge extension manifest not found: $extensionSourceDirectory"
}

New-Item -ItemType Directory -Path $nativeHostPublishDirectory -Force | Out-Null
$nativeHostArguments = @(
    'publish', $nativeHostProject,
    '--configuration', 'Release',
    '--runtime', 'win-x64',
    '--self-contained', 'true',
    '--output', $nativeHostPublishDirectory
)
$nativeHostExitCode = & $retryScript -Arguments $nativeHostArguments
if ($nativeHostExitCode -ne 0) {
    throw "Browser Bridge native host publish failed with exit code $nativeHostExitCode."
}
$nativeHostExecutable = Join-Path $nativeHostPublishDirectory 'AIOrchestrator.BrowserBridge.NativeHost.exe'
if (-not (Test-Path -LiteralPath $nativeHostExecutable -PathType Leaf)) {
    throw "Browser Bridge native host executable was not published: $nativeHostExecutable"
}

if (Test-Path -LiteralPath $extensionPublishDirectory) {
    Remove-Item -LiteralPath $extensionPublishDirectory -Recurse -Force
}
New-Item -ItemType Directory -Path $extensionPublishDirectory -Force | Out-Null
Get-ChildItem -LiteralPath $extensionSourceDirectory -Force |
    Copy-Item -Destination $extensionPublishDirectory -Recurse -Force
Write-Host "Browser Bridge native host and extension copied to $bridgePublishDirectory"

# WinUI's compiled XAML needs the PRI resource index beside the unpackaged executable.
$publishedPriFiles = @(Get-ChildItem -LiteralPath $publishDirectory -File -Filter '*.pri')
if ($publishedPriFiles.Count -eq 0) {
    $intermediatePriRoot = Join-Path $repositoryRoot 'src\AIOrchestrator.App\obj\Release'
    $intermediatePriFiles = if (Test-Path -LiteralPath $intermediatePriRoot) {
        @(Get-ChildItem -LiteralPath $intermediatePriRoot -Recurse -File -Filter '*.pri' -ErrorAction SilentlyContinue)
    } else {
        @()
    }
    $intermediatePriSummary = if ($intermediatePriFiles.Count -gt 0) {
        ($intermediatePriFiles | ForEach-Object { $_.FullName }) -join '; '
    } else {
        'none found'
    }
    throw "Published WinUI output is missing its PRI resource index. Intermediate PRI files: $intermediatePriSummary"
}
Write-Host ("Published WinUI PRI resource index(es): " + (($publishedPriFiles | ForEach-Object { $_.Name }) -join ', '))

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

Write-Host 'Building per-user installer...'
& $compiler "/DAppVersion=$Version" "/DPublishDir=$publishDirectory" $installerScript
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
}

$installer = Join-Path $installerDirectory "AIOrchestrator-Setup-$Version.exe"
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) {
    throw "Installer output was not created: $installer"
}
$hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
$checksum = "$hash  $(Split-Path -Leaf $installer)"
Set-Content -LiteralPath "$installer.sha256" -Value $checksum -Encoding ascii

Write-Host "Installer: $installer"
Write-Host "SHA-256:   $checksum"
Write-Host 'The installer is unsigned. Sign it with a trusted Authenticode certificate before public distribution.'
