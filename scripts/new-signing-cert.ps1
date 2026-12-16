<#
.SYNOPSIS
    AIBlogGarden 専用の更新署名用 RSA 証明書を Windows 証明書ストア (CurrentUser\My) に新規作成します。
.DESCRIPTION
    HandpickerStudio など他アプリの鍵は流用せず、AIBlogGarden 専用の RSA-3072 鍵ペアを生成します。
    正式リリース用と更新試験用は別々の証明書を作成して使い分けてください。
    秘密鍵や PFX ファイルはリポジトリ内に保存しないでください。
#>
[CmdletBinding()]
param(
    [switch]$Test,
    [int]$ValidYears = 10,
    [string]$BackupPfxPath,
    [securestring]$BackupPfxPassword
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path.TrimEnd('\') + '\'
if ($BackupPfxPath) {
    $resolvedBackup = [IO.Path]::GetFullPath($BackupPfxPath)
    if ($resolvedBackup.StartsWith($repoRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'バックアップ用 PFX ファイルはリポジトリ外の安全な場所へ保存してください。'
    }
    if (-not $BackupPfxPassword) {
        throw '-BackupPfxPath を指定する場合は -BackupPfxPassword も指定してください。'
    }
}

$subject = if ($Test) { 'CN=AIBlogGarden Update Signing (Test)' } else { 'CN=AIBlogGarden Update Signing' }
$friendlyName = if ($Test) { 'AIBlogGarden Update Signing (Test)' } else { 'AIBlogGarden Update Signing' }
$keyExportPolicy = if ($BackupPfxPath) { 'Exportable' } else { 'NonExportable' }

$cert = New-SelfSignedCertificate `
    -Type Custom `
    -Subject $subject `
    -FriendlyName $friendlyName `
    -KeyAlgorithm RSA `
    -KeyLength 3072 `
    -HashAlgorithm SHA256 `
    -KeyUsage DigitalSignature `
    -KeyExportPolicy $keyExportPolicy `
    -NotAfter (Get-Date).AddYears($ValidYears) `
    -CertStoreLocation 'Cert:\CurrentUser\My'

try {
    if ($BackupPfxPath) {
        $parent = Split-Path -Parent $resolvedBackup
        if ($parent) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        Export-PfxCertificate -Cert $cert -FilePath $resolvedBackup -Password $BackupPfxPassword | Out-Null
        Write-Host "暗号化PFXバックアップを出力しました: $resolvedBackup" -ForegroundColor Yellow
        Write-Host "※ オフライン保管後、運用環境には原則 NonExportable での登録を推奨します。" -ForegroundColor Yellow
    }

    Write-Host "`n=== AIBlogGarden 専用署名証明書を作成しました ===" -ForegroundColor Cyan
    Write-Host "Subject     : $($cert.Subject)"
    Write-Host "Thumbprint  : $($cert.Thumbprint)"
    Write-Host "Valid Until : $($cert.NotAfter.ToString('yyyy-MM-dd'))"
    Write-Host "Store       : Cert:\CurrentUser\My"
    if ($Test) {
        Write-Host "`n試験ビルド例:" -ForegroundColor Green
        Write-Host "  .\build.ps1 -Distribution Test -TestRepository <owner/test-repo> -TestVersion 0.0.0 -SigningCertificate $($cert.Thumbprint)"
    } else {
        Write-Host "`n正式リリースビルド例:" -ForegroundColor Green
        Write-Host "  .\build.ps1 -Distribution Release -SigningCertificate $($cert.Thumbprint)"
    }
}
finally {
    $cert.Dispose()
}
