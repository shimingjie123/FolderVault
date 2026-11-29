<#
  FolderVault build helper.

  Usage:
    powershell -ExecutionPolicy Bypass -File .\build.ps1
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -Publish

  Requires .NET 10 SDK. The SDK baseline lives in global.json (10.0.100 + latestFeature),
  so any 10.0.1xx or newer feature band works.
#>
param(
    [switch]$Test,
    [switch]$Publish,
    [string]$Output = "dist"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root "FolderVault.csproj"

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    throw "dotnet SDK not found. Install the .NET 10 SDK and re-run this script."
}

Write-Host ("[build] SDK " + (& dotnet --version)) -ForegroundColor Cyan

& dotnet build $project -c Release
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

if ($Test) {
    Write-Host "[test] core logic" -ForegroundColor Cyan
    & dotnet run -c Release --project (Join-Path $root "tests\VaultTests.csproj")
    if ($LASTEXITCODE -ne 0) { throw "Core tests failed." }

    Write-Host "[test] ui smoke" -ForegroundColor Cyan
    & dotnet run -c Release --project (Join-Path $root "tests\UiSmoke.csproj")
    if ($LASTEXITCODE -ne 0) { throw "UI smoke tests failed." }
}

if ($Publish) {
    $outDir = Join-Path $root $Output
    Write-Host ("[publish] " + $outDir) -ForegroundColor Cyan
    & dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    $exe = Join-Path $outDir "FolderVault.exe"
    if (-not (Test-Path $exe)) { throw "Published exe not found: $exe" }

    $hash = (Get-FileHash $exe -Algorithm SHA256).Hash
    Set-Content -Path (Join-Path $outDir "FolderVault.exe.sha256") `
        -Value ($hash + "  FolderVault.exe") -Encoding ASCII
    Write-Host ("[publish] SHA256 " + $hash) -ForegroundColor Green
}

Write-Host "[done]" -ForegroundColor Green
