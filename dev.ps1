# Runs the project with the .NET SDK from setup.ps1 (repo-local .dotnet\ if present, else PATH).
#
#   .\dev.ps1 db                 start MySQL (docker compose)
#   .\dev.ps1 test               run all tests (Docker must be running)
#   .\dev.ps1 aggregator         run the aggregator on :5080
#   .\dev.ps1 mock-b [--MockProviderB:AutoAdvanceSeconds=5]
#   .\dev.ps1 mock-a [--scenario all --delay-ms 1000]
#   .\dev.ps1 reset              stop MySQL and delete its data
#
# If scripts are blocked: powershell -ExecutionPolicy Bypass -File .\dev.ps1 test

param([string]$Command = 'help', [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest = @())

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$local = Join-Path $PSScriptRoot '.dotnet'
if (Test-Path (Join-Path $local 'dotnet.exe')) {
    # Apps and the test host find the runtime through DOTNET_ROOT when it is not installed globally.
    $env:DOTNET_ROOT = $local
    $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    $env:PATH = "$local;$env:PATH"
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'No .NET SDK found. Run .\setup.ps1 first.'
}

switch ($Command) {
    'db'         { docker compose up -d --wait }
    'reset'      { docker compose down -v }
    'test'       { dotnet test @Rest }
    'aggregator' { dotnet run --project src/Aggregator -- @Rest }
    'mock-b'     { dotnet run --project src/MockProviderB -- @Rest }
    'mock-a'     { dotnet run --project src/MockProviderA -- @Rest }
    default      { Get-Content $PSCommandPath -TotalCount 9 | Select-Object -Skip 1 }
}
exit $LASTEXITCODE
