<#
  A-09：更新通道工具（发布方用）。

  三个动作：
    # 1) 一次性生成密钥对（私钥务必离线保存，别提交进仓库）
    pwsh -File tools\update-sign.ps1 -Init -OutDir .\update-keys

    # 2) 用已发布的 exe 生成清单并签名（update.json + update.json.sig）
    pwsh -File tools\update-sign.ps1 -Version 2.10.0 -Exe .\dist\FolderVault.exe `
         -Url https://example.com/FolderVault-2.10.0.exe `
         -Key .\update-keys\update-private.pem -OutDir .\feed

    # 3) 只校验已有清单（发布前自查）
    pwsh -File tools\update-sign.ps1 -Verify -Manifest .\feed\update.json -Pub .\update-keys\update.pub

  清单格式（客户端严格校验 product / https / 64 位 SHA256 / 版本号）：
    { "product":"FolderVault", "version":"2.10.0", "url":"https://…/FolderVault.exe",
      "sha256":"<64 hex>", "published":"<ISO8601>", "notes":["…"] }

  签名是对 update.json 的**原始字节**做 ECDSA P-256 / SHA-256，格式 IEEE P1363（r||s，64 字节），
  以 Base64 写入 update.json.sig，与程序内 UpdateCheck 的验签口径一致。
#>
param(
    [switch]$Init,
    [switch]$Verify,
    [string]$Version = "",
    [string]$Exe = "",
    [string]$Url = "",
    [string[]]$Notes = @(),
    [string]$Key = "",
    [string]$Pub = "",
    [string]$Manifest = "",
    [string]$OutDir = "update-keys"
)

$ErrorActionPreference = "Stop"
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

function New-KeyPair([string]$dir) {
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create(
        [System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $privPath = Join-Path $dir "update-private.pem"
        $pubPath = Join-Path $dir "update.pub"
        [System.IO.File]::WriteAllText($privPath, $ecdsa.ExportPkcs8PrivateKeyPem())
        [System.IO.File]::WriteAllText($pubPath, $ecdsa.ExportSubjectPublicKeyInfoPem())
        Write-Host ("[init] 私钥 " + $privPath + "（离线保管，不要提交）") -ForegroundColor Yellow
        Write-Host ("[init] 公钥 " + $pubPath + "（随发布包分发 / 内嵌进程序）") -ForegroundColor Green
    }
    finally { $ecdsa.Dispose() }
}

function Get-PublicFromPrivate([string]$pem) {
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $ecdsa.ImportFromPem($pem)
        return $ecdsa.ExportSubjectPublicKeyInfoPem()
    }
    finally { $ecdsa.Dispose() }
}

if ($Init) {
    New-KeyPair $OutDir
    exit 0
}

if ($Verify) {
    if (-not (Test-Path -LiteralPath $Manifest)) { throw "找不到清单：$Manifest" }
    if (-not (Test-Path -LiteralPath $Pub)) { throw "找不到公钥：$Pub" }

    $sigPath = "$Manifest.sig"
    if (-not (Test-Path -LiteralPath $sigPath)) { throw "找不到签名：$sigPath" }

    $bytes = [System.IO.File]::ReadAllBytes($Manifest)
    $sig = [Convert]::FromBase64String((Get-Content -LiteralPath $sigPath -Raw).Trim())

    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $ecdsa.ImportFromPem((Get-Content -LiteralPath $Pub -Raw))
        $ok = $ecdsa.VerifyData($bytes, $sig,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    }
    finally { $ecdsa.Dispose() }

    if (-not $ok) { throw "验签失败：清单与签名不匹配。" }
    Write-Host "[verify] 签名校验通过" -ForegroundColor Green
    exit 0
}

if ([string]::IsNullOrWhiteSpace($Version)) { throw "缺少 -Version（例如 -Version 2.10.0）。" }
if (-not (Test-Path -LiteralPath $Exe)) { throw "找不到 exe：$Exe" }
if (-not (Test-Path -LiteralPath $Key)) { throw "找不到私钥：$Key" }

if (-not ($Url -match '^https://')) { throw "下载地址必须是 https（客户端会拒绝 http）。" }

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$hash = (Get-FileHash -LiteralPath $Exe -Algorithm SHA256).Hash
$manifestPath = Join-Path $OutDir "update.json"

$payload = [ordered]@{
    product   = "FolderVault"
    version   = $Version.TrimStart('v', 'V')
    url       = $Url
    sha256    = $hash
    published = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    notes     = @($Notes)
}
$json = $payload | ConvertTo-Json -Depth 5 -Compress
[System.IO.File]::WriteAllText($manifestPath, $json, (New-Object System.Text.UTF8Encoding($false)))

# 对写盘后的**原始字节**签名，避免序列化差异导致客户端验签失败
$bytes = [System.IO.File]::ReadAllBytes($manifestPath)
$ecdsa = [System.Security.Cryptography.ECDsa]::Create()
try {
    $ecdsa.ImportFromPem((Get-Content -LiteralPath $Key -Raw))
    $sig = $ecdsa.SignData($bytes,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)

    $sigPath = "$manifestPath.sig"
    [System.IO.File]::WriteAllText($sigPath, [Convert]::ToBase64String($sig))
    Write-Host ("[sign] " + $manifestPath) -ForegroundColor Green
    Write-Host ("[sign] " + $sigPath) -ForegroundColor Green
    Write-Host ("[sign] SHA256 " + $hash) -ForegroundColor Cyan
}
finally { $ecdsa.Dispose() }

Write-Host @"

下一步：
1. 把 update.json 与 update.json.sig 放到 HTTPS 目录（清单地址 + /update.json）。
2. 把 update.pub 放到发布包同目录，或构建前复制到工程目录 src\FolderVault\ 以便内嵌。
3. 客户端「帮助 → 检查更新」或数据目录 update-feed.txt 指向该地址即可。
"@ -ForegroundColor Cyan
