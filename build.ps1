<#
  FolderVault build helper.

  Usage:
    powershell -ExecutionPolicy Bypass -File .\build.ps1
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -Publish
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Dotnet D:\Develop\dotnet-sdk-10\dotnet.exe -Test
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -Publish -AllowDirty
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Publish -Installer
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -EnsureInno
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Publish -Sign -Thumbprint <证书SHA1>
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Publish -Sign -Pfx .\codesign.pfx -PfxPassword <密码>

  Requires .NET 10 SDK. The SDK baseline lives in global.json (10.0.100 + latestFeature),
  so any 10.0.1xx or newer feature band works.

  Note: a machine can have the .NET *runtime* on PATH but no SDK at all. That case is
  detected below; point -Dotnet at a real SDK installation if needed.

  Publish traceability: build.ps1 records the git commit and dirty state in
  dist\build-info.txt, cleans the output directory first, and warns if the published
  ProductVersion does not contain the current commit. Use -AllowDirty only for local
  verification builds; release builds should start from a clean tree.

  Code signing (A-09): -Sign requires either a PFX file (-Pfx, optional -PfxPassword or
  the FOLDERVAULT_PFX_PASSWORD environment variable so the password need not appear in
  shell history) or a certificate thumbprint (-Thumbprint) already imported into
  Cert:\CurrentUser\My. Signing happens before the SHA256 is computed, and the signature
  is re-verified with Get-AuthenticodeSignature; a build without a key is recorded as
  "Signed: no (unsigned)" rather than silently claiming otherwise.

  Installer (A-07): -Installer compiles installer\FolderVault.iss into
  dist\FolderVault-Setup-<version>.exe with ISCC.exe (Inno Setup 6.3+), and records the
  installer name plus its SHA256 in dist\build-info.txt. The installer is always
  unsigned; it installs per-user without administrator rights.

  Inno Setup prerequisite (Q22): -EnsureInno locates ISCC.exe, verifies the compiler
  engine is Inno Setup 6.3 or newer, and installs/upgrades it through Chocolatey only
  when missing or too old. CI and Release call this same step before building so a
  runner without Inno Setup fails (or self-heals) identically in both workflows.
  -Installer performs the same locate + version check but never installs anything.
  FOLDERVAULT_ISCC may point to an explicit ISCC.exe (no fallback to auto-install).
#>
param(
    [switch]$Test,
    [switch]$Publish,
    [switch]$Installer,
    [switch]$AllowDirty,
    [switch]$Sign,
    [switch]$EnsureInno,
    [string]$Pfx = "",
    [string]$PfxPassword = "",
    [string]$Thumbprint = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [string]$Output = "dist",
    [string]$Dotnet = ""
)

$ErrorActionPreference = "Stop"
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root "src\FolderVault\FolderVault.csproj"

# A-09：定位 signtool（Windows SDK Signing Tools）。找不到就返回 $null，由调用方决定是否报错。
function Find-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $bases = @(
        (Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"),
        (Join-Path $env:ProgramFiles "Windows Kits\10\bin")
    )
    foreach ($base in $bases) {
        if ([string]::IsNullOrEmpty($base) -or -not (Test-Path -LiteralPath $base)) { continue }
        $dirs = Get-ChildItem -LiteralPath $base -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending
        foreach ($d in $dirs) {
            $candidate = Join-Path $d.FullName "x64\signtool.exe"
            if (Test-Path -LiteralPath $candidate) { return $candidate }
        }
    }
    return $null
}

$script:MinInnoVersion = [version]"6.3.0"
$script:IsccVersionCache = @{}

# A-07 + Q22：定位 ISCC.exe（Inno Setup）。FOLDERVAULT_ISCC 可显式指定；否则先查
# PATH，再查 winget/choco 常用的每用户版与全机版目录。
function Find-Iscc {
    if (-not [string]::IsNullOrWhiteSpace($env:FOLDERVAULT_ISCC)) {
        $explicit = $env:FOLDERVAULT_ISCC.Trim().Trim('"')
        if (-not (Test-Path -LiteralPath $explicit -PathType Leaf)) {
            throw "FOLDERVAULT_ISCC 指向的文件不存在：$explicit。请修正该环境变量或移除它后重试。"
        }
        return $explicit
    }

    $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $bases = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6"),
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6"),
        (Join-Path $env:ProgramFiles "Inno Setup 6")
    )
    foreach ($base in $bases) {
        if ([string]::IsNullOrEmpty($base) -or -not (Test-Path -LiteralPath $base)) { continue }
        $candidate = Join-Path $base "ISCC.exe"
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $null
}

# Q22：ISCC.exe 的文件版本资源是 0.0.0.0，无法用 FileVersion 判断；改为编译一个最小探针
# 脚本，从编译器横幅 "Compiler engine version: Inno Setup x.y.z" 读取真实引擎版本。
function Get-IsccVersion {
    param([Parameter(Mandatory = $true)][string]$IsccPath)
    if ($script:IsccVersionCache.ContainsKey($IsccPath)) {
        return $script:IsccVersionCache[$IsccPath]
    }

    $probeRoot = Join-Path ([IO.Path]::GetTempPath()) ("fv-iscc-probe-" + [Guid]::NewGuid().ToString("N"))
    $probeIss = Join-Path $probeRoot "probe.iss"
    $probeOut = Join-Path $probeRoot "out"
    try {
        New-Item -ItemType Directory -Path $probeOut -Force | Out-Null
        $probeText = @"
[Setup]
AppName=FolderVaultIsccProbe
AppVersion=1.0
DefaultDirName={tmp}\FolderVaultIsccProbe
OutputDir="$probeOut"
OutputBaseFilename=probe
[Files]
"@
        Set-Content -LiteralPath $probeIss -Value $probeText -Encoding ASCII
        $probeOutput = & $IsccPath $probeIss 2>&1 | Out-String
        $probeExit = $LASTEXITCODE
        $m = [regex]::Match($probeOutput, 'Compiler engine version:\s*Inno Setup\s+(\d+(?:\.\d+){1,3})', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if ($probeExit -eq 0 -and $m.Success) {
            $parsed = [version]$m.Groups[1].Value
            $script:IsccVersionCache[$IsccPath] = $parsed
            return $parsed
        }
        $hint = ($probeOutput -split "`r?`n" | Where-Object { $_.Trim().Length -gt 0 } | Select-Object -First 3) -join " | "
        throw "无法确认 ISCC.exe 版本（退出码 $probeExit）：$IsccPath。输出：$hint"
    } finally {
        Remove-Item -LiteralPath $probeRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# Q22：缺失或版本不符时给出可预测失败；-AllowInstall 仅由 -EnsureInno 使用，通过
# Chocolatey 安装/升级后再校验一次。显式 FOLDERVAULT_ISCC 不做自动覆盖。
function Resolve-Iscc {
    param([switch]$AllowInstall)
    $allowInstall = $AllowInstall.IsPresent
    $explicitSet = -not [string]::IsNullOrWhiteSpace($env:FOLDERVAULT_ISCC)
    $iscc = Find-Iscc
    $failure = ""

    if ($iscc) {
        try {
            $ver = Get-IsccVersion -IsccPath $iscc
            if ($ver -ge $script:MinInnoVersion) {
                Write-Host ("[installer] ISCC: " + $iscc + " (Inno Setup " + $ver + ")") -ForegroundColor Cyan
                return $iscc
            }
            $failure = ("Inno Setup 版本过低：" + $ver + "（" + $iscc + "）。需要 " +
                        $script:MinInnoVersion + " 或更新版本（安装包脚本使用 x64compatible、{userpf} 等 6.3 指令）；" +
                        "请升级后重试（winget upgrade --id JRSoftware.InnoSetup -e）。")
        } catch {
            $failure = $_.Exception.Message
        }
    } else {
        $failure = ("找不到 ISCC.exe。请安装 Inno Setup " + $script:MinInnoVersion + " 或更新版本" +
                    "（winget install --id JRSoftware.InnoSetup -e），或把 ISCC.exe 所在目录加入 PATH，" +
                    "或设置 FOLDERVAULT_ISCC 指向 ISCC.exe。")
    }

    if ($allowInstall -and -not $explicitSet) {
        $choco = Get-Command choco.exe -ErrorAction SilentlyContinue
        if (-not $choco) {
            throw ($failure + " 当前环境也未找到 choco.exe，无法自动安装/升级 Inno Setup。")
        }
        if ($iscc) {
            Write-Host ("[installer] Inno Setup 不符合要求，尝试 choco upgrade innosetup：$failure") -ForegroundColor Yellow
            & $choco.Source upgrade innosetup -y --no-progress
        } else {
            Write-Host "[installer] 未找到 ISCC，尝试 choco install innosetup" -ForegroundColor Yellow
            & $choco.Source install innosetup -y --no-progress
        }
        if ($LASTEXITCODE -ne 0) {
            throw ("Chocolatey 安装/升级 Inno Setup 失败（退出码 " + $LASTEXITCODE + "）。" + $failure)
        }
        $iscc = Find-Iscc
        if (-not $iscc) {
            throw ("Chocolatey 执行成功，但仍找不到 ISCC.exe。" + $failure)
        }
        $ver = Get-IsccVersion -IsccPath $iscc
        if ($ver -lt $script:MinInnoVersion) {
            throw ("自动升级后 Inno Setup 仍为 " + $ver + "，需要 " + $script:MinInnoVersion + " 或更新版本：" + $iscc)
        }
        Write-Host ("[installer] ISCC: " + $iscc + " (Inno Setup " + $ver + ")") -ForegroundColor Cyan
        return $iscc
    }

    throw $failure
}

if ($EnsureInno) {
    $resolvedIscc = Resolve-Iscc -AllowInstall
    Write-Host ("[installer] Inno Setup 前置检查通过：" + $resolvedIscc) -ForegroundColor Green
    exit 0
}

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

if ($Sign -and -not $Publish) {
    throw "-Sign 只对 -Publish 的产物生效，请同时传 -Publish。"
}

if ($Installer -and -not $Publish) {
    throw "-Installer 只对 -Publish 的产物生效，请同时传 -Publish。"
}

$sdks = & $dotnetExe --list-sdks
if (-not $sdks) {
    throw ("No .NET SDK found at " + $dotnetExe + ". " +
           "A runtime-only install cannot build. Install the .NET 10 SDK " +
           "or pass -Dotnet <path to a real SDK dotnet.exe>.")
}

$commit = "unknown"
$dirty = $false
$git = Get-Command git -ErrorAction SilentlyContinue
if ($git) {
    try {
        $commit = (& git -C $root rev-parse HEAD 2>$null | Select-Object -First 1).Trim()
        $status = & git -C $root status --porcelain 2>$null
        $dirty = (@($status | Where-Object { $_ -ne $null -and $_.Trim() -ne "" }).Count -gt 0)
    } catch {
        $commit = "unknown"
        $dirty = $false
    }
}
# D03：只有发布产物（-Publish）才强制要求干净工作区；本地编译与 -Test 在开发改动中应可直接运行。
if ($Publish -and $dirty -and -not $AllowDirty) {
    throw ("Working tree is dirty. Commit your changes first before publishing, or pass -AllowDirty " +
           "for a local verification build (never for a formal release).")
}
if ($dirty) { Write-Host "[build] WARNING: building from a dirty working tree (commit $commit)" -ForegroundColor Yellow }

Write-Host ("[build] " + $dotnetExe) -ForegroundColor Cyan
Write-Host ("[build] SDK " + (& $dotnetExe --version)) -ForegroundColor Cyan
Write-Host ("[build] commit " + $commit + " dirty=" + $dirty) -ForegroundColor Cyan

& $dotnetExe build $project -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

if ($Test) {
    Write-Host "[test] unit (xUnit)" -ForegroundColor Cyan
    & $dotnetExe test (Join-Path $root "tests\UnitTests\FolderVault.UnitTests.csproj") `
        -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "xUnit tests failed." }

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
    if (Test-Path $outDir) {
        Remove-Item -LiteralPath $outDir -Recurse -Force
    }

    & $dotnetExe publish $project -c Release -r win-x64 --self-contained true `
        --nologo -v q `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    $exe = Join-Path $outDir "FolderVault.exe"
    if (-not (Test-Path $exe)) { throw "Published exe not found: $exe" }

    # A-09：Authenticode 代码签名（可选）。没有私钥的构建（CI / 本地验证）明确记为未签名，
    # 绝不伪造"已签名"状态；签名必须在算 SHA256 之前完成，否则哈希对不上发布包。
    $signState = "no (unsigned)"
    if ($Sign) {
        $signtool = Find-SignTool
        if (-not $signtool) {
            throw ("找不到 signtool.exe。请安装 Windows SDK（Signing Tools），" +
                   "或把 signtool 所在目录加入 PATH 后再试。")
        }

        $pwd = $PfxPassword
        if ([string]::IsNullOrEmpty($pwd)) { $pwd = $env:FOLDERVAULT_PFX_PASSWORD }

        if ($Pfx -ne "") {
            if (-not (Test-Path -LiteralPath $Pfx)) { throw "找不到 PFX 证书：$Pfx" }
            $signArgs = @("sign", "/fd", "SHA256", "/f", $Pfx)
            if (-not [string]::IsNullOrEmpty($pwd)) { $signArgs += @("/p", $pwd) }
        } elseif ($Thumbprint -ne "") {
            $signArgs = @("sign", "/fd", "SHA256", "/sha1", $Thumbprint, "/s", "My")
        } else {
            throw "-Sign 需要 -Pfx <证书路径> 或 -Thumbprint <证书 SHA1>。本机没有证书时请不要加 -Sign。"
        }

        $signArgs += @("/tr", $TimestampUrl, "/td", "SHA256", $exe)
        Write-Host ("[sign] " + $signtool) -ForegroundColor Cyan
        & $signtool @signArgs
        if ($LASTEXITCODE -ne 0) { throw "signtool 签名失败（退出码 $LASTEXITCODE）。" }

        $sig = Get-AuthenticodeSignature -LiteralPath $exe
        if ($sig.Status -ne "Valid") {
            throw ("签名后校验未通过：" + $sig.Status + " " + $sig.StatusMessage +
                   "。请检查时间戳服务是否可达、证书链是否完整。")
        }
        $signState = "yes (" + $sig.SignerCertificate.Subject + ")"
        Write-Host ("[sign] " + $signState) -ForegroundColor Green
    }

    $hash = (Get-FileHash $exe -Algorithm SHA256).Hash
    Set-Content -Path (Join-Path $outDir "FolderVault.exe.sha256") `
        -Value ($hash + "  FolderVault.exe") -Encoding ASCII

    $product = (Get-Item $exe).VersionInfo.ProductVersion
    Write-Host ("[publish] SHA256 " + $hash) -ForegroundColor Green
    Write-Host ("[publish] ProductVersion " + $product) -ForegroundColor Green
    if ($commit -ne "unknown" -and $commit.Length -ge 7 -and (-not $product.Contains($commit.Substring(0, 7)))) {
        Write-Warning ("Published ProductVersion does not contain commit " + $commit.Substring(0, 7) + ".")
    }

    # A-07：安装器（Inno Setup）。安装器本身不做签名——个人自用没有代码签名证书，
    # build-info.txt 里如实记为未签名，不跟着 -Sign 假装已签。
    $installerLines = @()
    if ($Installer) {
        $iss = Join-Path $root "installer\FolderVault.iss"
        if (-not (Test-Path -LiteralPath $iss)) { throw "找不到安装器脚本：$iss" }

        # Q22：安装器与 -EnsureInno 共用同一套“定位 + 版本校验”逻辑；-Installer 不自动安装。
        $iscc = Resolve-Iscc

        $versionMatch = [regex]::Match((Get-Content -LiteralPath $project -Raw), '<Version>([^<]+)</Version>')
        if (-not $versionMatch.Success) { throw "无法从 FolderVault.csproj 读取 <Version>。" }
        $appVersion = $versionMatch.Groups[1].Value.Trim()

        Write-Host ("[installer] " + $iscc) -ForegroundColor Cyan
        $isccOutput = & $iscc "/DMyAppVersion=$appVersion" "/DSourceDir=$outDir" "/O$outDir" $iss 2>&1
        $isccExit = $LASTEXITCODE
        $isccOutput | ForEach-Object { Write-Host $_ }
        if ($isccExit -ne 0) {
            throw ("安装器编译失败（退出码 " + $isccExit + "）。前置版本校验已通过（Inno Setup 6.3+），" +
                   "请查看上方 ISCC 输出定位脚本或随包文件问题。")
        }

        $setup = Join-Path $outDir ("FolderVault-Setup-" + $appVersion + ".exe")
        if (-not (Test-Path -LiteralPath $setup)) { throw "安装器产物缺失：$setup" }

        $setupHash = (Get-FileHash $setup -Algorithm SHA256).Hash
        $setupName = Split-Path -Leaf $setup
        Set-Content -Path ($setup + ".sha256") `
            -Value ($setupHash + "  " + $setupName) -Encoding ASCII
        Write-Host ("[installer] SHA256 " + $setupHash) -ForegroundColor Green

        $installerLines = @(
            "Installer: $setupName"
            "InstallerSHA256: $setupHash"
            "InstallerSigned: no (unsigned)"
        )
    }

    $builtAt = Get-Date -Format o
    $sdkVersion = (& $dotnetExe --version | Select-Object -First 1)
    $info = @(
        "Commit: $commit"
        "Dirty: $dirty"
        "BuiltAt: $builtAt"
        "SDK: $sdkVersion"
        "SHA256: $hash"
        "ProductVersion: $product"
        "Signed: $signState"
    ) + $installerLines
    Set-Content -Path (Join-Path $outDir "build-info.txt") -Value $info -Encoding UTF8
}

Write-Host "[done]" -ForegroundColor Green
