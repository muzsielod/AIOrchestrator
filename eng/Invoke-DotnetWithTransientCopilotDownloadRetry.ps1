[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string[]] $Arguments,

    [ValidateRange(1, 5)]
    [int] $MaxAttempts = 3
)

$ErrorActionPreference = 'Stop'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET SDK command was not found on PATH.'
}

for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
    Write-Host "Running dotnet $($Arguments -join ' ') (attempt $attempt of $MaxAttempts)..."
    $output = @(& dotnet @Arguments 2>&1)
    $exitCode = $LASTEXITCODE

    foreach ($line in $output) {
        Write-Host ([string] $line)
    }

    if ($exitCode -eq 0) {
        return 0
    }

    $combinedOutput = ($output | ForEach-Object { [string] $_ }) -join [Environment]::NewLine
    $expiredReleaseUrl = $combinedOutput -match '618\s*\(jwt:expired\)'
    if (-not $expiredReleaseUrl -or $attempt -ge $MaxAttempts) {
        return $exitCode
    }

    $delaySeconds = [int] [Math]::Pow(2, $attempt - 1)
    Write-Warning "GitHub returned 618 (jwt:expired) for the Copilot CLI checksum download. Retrying the normal, checksum-verifying dotnet command in $delaySeconds second(s)."
    Start-Sleep -Seconds $delaySeconds
}

return 1
