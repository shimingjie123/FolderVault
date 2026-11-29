<#
  FolderVault build helper.

  Usage:
    powershell -ExecutionPolicy Bypass -File .\build.ps1
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -Publish
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Dotnet D:\Develop\dotnet-sdk-10\dotnet.exe -Test

  Requires .NET 10 SDK. The SDK baseline lives in global.json (10.0.100 + latestFeature),
  so any 10.0.1xx or newer feature band works.

  Note: a machine can have the .NET *runtime* on PATH but no SDK at all. That case is
  detected below; point -Dotnet at a real SDK installation if needed.
#>
param(
    [switch]$Test,
    [switch]$Publish,
    [string]$Output = "dist",
    [string]$Dotnet = ""
)

$ErrorActionPreference = "Stop"
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root "FolderVault.csproj"

if ($Dotnet -ne "") {
    $dotnetExe = $Dotnet
} else {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $cmd) {
        throw "dotnet not found. Install the .NET 10 SDK or pass -Dotnet <path to dotnet.exe>."
    }
    $dotnetExe = $cmd.Source
}

if (-not (Test-Path $dotnetExe)) { throw "dotnet executable not found: $dotnetExe" }

$sdks = & $dotnetExe --list-sdks
if (-not $sdks) {
    throw ("No .NET SDK found at " + $dotnetExe + ". " +
           "A runtime-only install cannot build. Install the .NET 10 SDK " +
           "or pass -Dotnet <path to a real SDK dotnet.exe>.")
}

Write-Host ("[build] " + $dotnetExe) -ForegroundColor Cyan
Write-Host ("[build] SDK " + (& $dotnetExe --version)) -ForegroundColor Cyan

& $dotnetExe build $project -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

if ($Test) {
    Write-Host "[test] core logic" -ForegroundColor Cyan
    & $dotnetExe run -c Release --project (Join-Path $root "tests\VaultTests.csproj")
    if ($LASTEXITCODE -ne 0) { throw "Core tests failed." }

    Write-Host "[test] ui smoke" -ForegroundColor Cyan
    & $dotnetExe run -c Release --project (Join-Path $root "tests\UiSmoke.csproj")
    if ($LASTEXITCODE -ne 0) { throw "UI smoke tests failed." }
}

if ($Publish) {
    $outDir = Join-Path $root $Output
    Write-Host ("[publish] " + $outDir) -ForegroundColor Cyan
    & $dotnetExe publish $project -c Release -r win-x64 --self-contained true `
        --nologo -v q `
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
