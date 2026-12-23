<#
  D01：发布后更新源验证（兼容 Windows PowerShell 5.1 与 pwsh 7）。
  检查三件事：
    1) 本地 update.json 的版本/文件名/SHA256 与本地安装包一致；
    2) 本次 tag 资产下的 update.json 已存在且版本正确（证明本次 tag 资产已上传）；
    3) latest 下的 update.json 版本等于本次版本、签名与本次签名一致、安装包文件名正确，
       并且从 latest 实际下载的安装包 SHA256 与本地构建逐字节一致。
  传播延迟（latest 仍是旧版本/文件尚未同步）按 Retryable 重试；内容不对应或本地产物错误直接失败。
  离线测试可传 -OfflineTagDir / -OfflineLatestDir 使用本地夹具目录，不发网络请求。
#>
param(
    [string]$ExpectedVersion = "",
    [string]$LocalManifestPath = "",
    [string]$LocalSignaturePath = "",
    [string]$LocalInstallerPath = "",
    [string]$Repository = "shimingjie123/FolderVault",
    [int]$MaxAttempts = 10,
    [int]$DelaySeconds = 5,
    [string]$OfflineTagDir = "",
    [string]$OfflineLatestDir = ""
)

$ErrorActionPreference = "Stop"

function Get-FileSha256Hex([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return "" }
    return ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash).ToUpperInvariant()
}

function Read-ManifestSafe([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    try {
        $raw = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
        if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
        return ($raw | ConvertFrom-Json)
    } catch { return $null }
}

function Test-ReleaseSnapshot {
    param(
        [string]$ExpectedVersion,
        [string]$LocalManifestPath,
        [string]$LocalSignaturePath,
        [string]$LocalInstallerPath,
        [string]$TagDir,
        [string]$LatestDir
    )

    $setupName = "FolderVault-Setup-$ExpectedVersion.exe"
    $localSha = Get-FileSha256Hex $LocalInstallerPath
    if ($localSha -eq "") {
        return [pscustomobject]@{ Ok = $false; Retryable = $false; Reason = "本地安装包不存在：$LocalInstallerPath" }
    }
    $localM = Read-ManifestSafe $LocalManifestPath
    if ($null -eq $localM) {
        return [pscustomobject]@{ Ok = $false; Retryable = $false; Reason = "本地 update.json 缺失或无法解析。" }
    }
    if ($localM.version -ne $ExpectedVersion -or ([string]$localM.sha256).ToUpperInvariant() -ne $localSha) {
        return [pscustomobject]@{ Ok = $false; Retryable = $false; Reason = "本地 update.json 的版本或 SHA256 与本地安装包不一致（构建错误）。" }
    }

    # 1) tag 专属资产必须已存在且对应本次版本
    $tagM = Read-ManifestSafe (Join-Path $TagDir "update.json")
    if ($null -eq $tagM -or $tagM.version -ne $ExpectedVersion) {
        $tagVer = if ($null -ne $tagM) { $tagM.version } else { "未上传" }
        return [pscustomobject]@{ Ok = $false; Retryable = $true; Reason = "本次 tag 资产 update.json 尚未就绪（tag 侧版本 $tagVer，期望 $ExpectedVersion）。" }
    }

    # 2) latest 清单
    $latestManifestPath = Join-Path $LatestDir "update.json"
    $latestSigPath = Join-Path $LatestDir "update.json.sig"
    $latestM = Read-ManifestSafe $latestManifestPath
    if ($null -eq $latestM) {
        return [pscustomobject]@{ Ok = $false; Retryable = $true; Reason = "latest/update.json 暂不可读，等待 CDN 传播。" }
    }
    if ($latestM.version -ne $ExpectedVersion) {
        return [pscustomobject]@{ Ok = $false; Retryable = $true; Reason = "latest 仍是旧版本（$($latestM.version)，期望 $ExpectedVersion），属于 CDN 传播延迟。" }
    }

    $localSig = if (Test-Path -LiteralPath $LocalSignaturePath) { [System.IO.File]::ReadAllBytes($LocalSignaturePath) } else { @() }
    $remoteSig = if (Test-Path -LiteralPath $latestSigPath) { [System.IO.File]::ReadAllBytes($latestSigPath) } else { @() }
    if ($localSig.Length -eq 0 -or $remoteSig.Length -ne $localSig.Length) {
        return [pscustomobject]@{ Ok = $false; Retryable = $true; Reason = "latest 签名长度与本次发布签名不一致。" }
    }
    for ($i = 0; $i -lt $localSig.Length; $i++) {
        if ($localSig[$i] -ne $remoteSig[$i]) {
            return [pscustomobject]@{ Ok = $false; Retryable = $true; Reason = "latest 签名与本次签名不一致（可能仍缓存旧版清单）。" }
        }
    }

    if (([string]$latestM.sha256).ToUpperInvariant() -ne $localSha) {
        return [pscustomobject]@{ Ok = $false; Retryable = $false; Reason = "latest 清单声明的 SHA256 与本地构建安装包不一致（内容错误）。" }
    }
    $expectedUrlSuffix = "/" + $setupName
    if (-not ([string]$latestM.url).EndsWith($expectedUrlSuffix, [System.StringComparison]::Ordinal)) {
        return [pscustomobject]@{ Ok = $false; Retryable = $false; Reason = "latest 清单的下载地址文件名不是本次安装包：$($latestM.url)" }
    }

    $latestExe = Join-Path $LatestDir $setupName
    if (-not (Test-Path -LiteralPath $latestExe -PathType Leaf)) {
        return [pscustomobject]@{ Ok = $false; Retryable = $true; Reason = "latest 安装包尚未下载完成或不可达。" }
    }
    $remoteExeSha = Get-FileSha256Hex $latestExe
    if ($remoteExeSha -ne $localSha) {
        return [pscustomobject]@{ Ok = $false; Retryable = $false; Reason = "latest 实际下载的安装包 SHA256 与本地构建不一致（内容不对应）。" }
    }

    return [pscustomobject]@{ Ok = $true; Retryable = $false; Reason = "验证通过：版本 $ExpectedVersion，签名一致，latest 安装包与本地构建 SHA256 完全一致。" }
}

function Invoke-HttpDownloadIfNeeded([string]$Url, [string]$Dest) {
    try {
        Invoke-WebRequest -Uri $Url -OutFile $Dest -UseBasicParsing -TimeoutSec 30 | Out-Null
        return $true
    } catch {
        return $false
    }
}

# ---------- 离线夹具模式（本地测试直接验证真实脚本分支） ----------
if ($OfflineTagDir -ne "" -or $OfflineLatestDir -ne "") {
    $r = Test-ReleaseSnapshot -ExpectedVersion $ExpectedVersion `
        -LocalManifestPath $LocalManifestPath -LocalSignaturePath $LocalSignaturePath `
        -LocalInstallerPath $LocalInstallerPath -TagDir $OfflineTagDir -LatestDir $OfflineLatestDir
    Write-Host ("[verify-release] Ok=" + $r.Ok + " Retryable=" + $r.Retryable + " Reason=" + $r.Reason)
    if ($r.Ok) { exit 0 } else { exit 1 }
}

if ([string]::IsNullOrWhiteSpace($ExpectedVersion) -or [string]::IsNullOrWhiteSpace($LocalInstallerPath) -or
    [string]::IsNullOrWhiteSpace($LocalManifestPath)) {
    throw "在线模式必须提供 -ExpectedVersion、-LocalManifestPath、-LocalSignaturePath、-LocalInstallerPath。"
}

$tagBase = "https://github.com/$Repository/releases/download/v$ExpectedVersion"
$latestBase = "https://github.com/$Repository/releases/latest/download"
$setupName = "FolderVault-Setup-$ExpectedVersion.exe"
$lastReason = ""

for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
    $tmp = Join-Path $env:TEMP ("fv-relcheck-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
    $tagDir = Join-Path $tmp "tag"
    $latestDir = Join-Path $tmp "latest"
    New-Item -ItemType Directory -Path $tagDir, $latestDir -Force | Out-Null
    try {
        Invoke-HttpDownloadIfNeeded "$tagBase/update.json" (Join-Path $tagDir "update.json") | Out-Null

        # 先查 latest 版本；只有版本号对了才去拉较大的安装包，避免旧版期间反复下载几十 MB
        Invoke-HttpDownloadIfNeeded "$latestBase/update.json" (Join-Path $latestDir "update.json") | Out-Null
        $lm = Read-ManifestSafe (Join-Path $latestDir "update.json")
        if ($null -ne $lm -and $lm.version -eq $ExpectedVersion) {
            Invoke-HttpDownloadIfNeeded "$latestBase/update.json.sig" (Join-Path $latestDir "update.json.sig") | Out-Null
            Invoke-HttpDownloadIfNeeded "$latestBase/$setupName" (Join-Path $latestDir $setupName) | Out-Null
        }

        $r = Test-ReleaseSnapshot -ExpectedVersion $ExpectedVersion `
            -LocalManifestPath $LocalManifestPath -LocalSignaturePath $LocalSignaturePath `
            -LocalInstallerPath $LocalInstallerPath -TagDir $tagDir -LatestDir $latestDir
        $lastReason = $r.Reason
        Write-Host ("[verify-release] 第 $attempt/$MaxAttempts 次：" + $r.Reason)
        if ($r.Ok) { exit 0 }
        if (-not $r.Retryable) {
            Write-Error ("发布验证发现非传播类内容错误，立即终止：" + $r.Reason)
            exit 1
        }
    } finally {
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    }
    if ($attempt -lt $MaxAttempts) { Start-Sleep -Seconds $DelaySeconds }
}

Write-Error "发布后在 $MaxAttempts 次检查内仍未通过（最后状态：$lastReason）。请区分 CDN 传播延迟与上传资产内容后重查。"
exit 2
