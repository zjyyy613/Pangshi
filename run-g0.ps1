#requires -Version 5.1
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src\WTG0.SelectionProbe.csproj'
Write-Host '== Pangshi 2.2 Preview ==' -ForegroundColor Cyan
if (-not $IsWindows -and $PSVersionTable.PSVersion.Major -ge 6) { throw 'This probe runs on Windows only.' }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host 'Required: .NET 10 SDK (not only Desktop Runtime).' -ForegroundColor Yellow
    Write-Host 'Official installation: winget install Microsoft.DotNet.SDK.10'
    exit 1
}
$sdks = (& dotnet --list-sdks)
if (-not ($sdks | Select-String '^10\.')) {
    Write-Host 'Please install .NET 10 SDK: winget install Microsoft.DotNet.SDK.10' -ForegroundColor Yellow
    exit 1
}
Write-Host 'Building...' -ForegroundColor Cyan
& dotnet build $project -c Release --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host 'Starting the reading workspace (default Alt+Q). Exit from the tray menu.' -ForegroundColor Green
& dotnet run --no-build --project $project -c Release
exit $LASTEXITCODE
