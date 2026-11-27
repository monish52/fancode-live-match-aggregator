# Makes sure a .NET 10 SDK is available (Windows).
# If none is installed, downloads Microsoft's official install script and installs the SDK into
# .dotnet\ inside this repository. No admin rights needed, nothing is installed system-wide;
# delete the .dotnet folder to remove it.
#
#   powershell -ExecutionPolicy Bypass -File .\setup.ps1

$ErrorActionPreference = 'Stop'
$local = Join-Path $PSScriptRoot '.dotnet'
$localDotnet = Join-Path $local 'dotnet.exe'
$marker = Join-Path $local '.install-complete'   # written only after a successful install

function Test-Sdk10([string]$dotnet) {
    try { return [bool]((& $dotnet --list-sdks 2>$null) -match '^10\.') } catch { return $false }
}

if ((Get-Command dotnet -ErrorAction SilentlyContinue) -and (Test-Sdk10 'dotnet')) {
    Write-Host '.NET 10 SDK found on PATH. Nothing to install.'
    exit 0
}
if ((Test-Path $localDotnet) -and (Test-Path $marker) -and (Test-Sdk10 $localDotnet)) {
    Write-Host ".NET 10 SDK already installed in $local"
    exit 0
}

# Anything else in .dotnet is a partial install (e.g. an interrupted download): start clean.
if (Test-Path $local) { Remove-Item -Recurse -Force $local }
New-Item -ItemType Directory -Force $local | Out-Null
$installer = Join-Path $local 'dotnet-install.ps1'
try {
    Write-Host 'Downloading the official installer from https://dot.net/v1/dotnet-install.ps1'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer -UseBasicParsing

    Write-Host "Installing the .NET 10 SDK into $local"
    & $installer -Channel 10.0 -InstallDir $local -NoPath
    if (-not (Test-Sdk10 $localDotnet)) { throw 'the SDK is not usable after installing' }
}
catch {
    Remove-Item -Recurse -Force $local -ErrorAction SilentlyContinue
    Write-Host ".NET 10 SDK install failed: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'Removed the partial install; run .\setup.ps1 again.' -ForegroundColor Red
    exit 1
}

New-Item -ItemType File -Force $marker | Out-Null
Write-Host 'Done. Use .\dev.ps1 to build, test and run with it.'
