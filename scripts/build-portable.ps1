<#
.SYNOPSIS
    AIBlogGarden (.NET 10 / WPF) Windows x64 ポータブル配布用ビルド・ZIP作成スクリプト
.DESCRIPTION
    1. ユニットテストの実行（-SkipTests で省略可）
    2. フレームワーク依存（ランタイム非同梱）の win-x64 Release パブリッシュ
    3. 配布用ディレクトリへの README 同梱・不要な開発データ除外
    4. 配布用 ZIP と SHA256 チェックサムの生成 (dist/AIBlogGarden-1.0.0-win-x64-portable.zip)
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "1.0.0",
    [switch]$SelfContained,
    [switch]$SkipTests,
    [switch]$NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$AppProject = Join-Path $RepoRoot "AIBlogGarden\AIBlogGarden.csproj"
$TestProject = Join-Path $RepoRoot "AIBlogGarden.Tests\AIBlogGarden.Tests.csproj"
$DistRoot = Join-Path $RepoRoot "dist"
$StageDir = Join-Path $DistRoot "AIBlogGarden-$Version-$Runtime-portable"
$ZipStageRoot = Join-Path $DistRoot "_zip_stage"
$ZipStageDir = Join-Path $ZipStageRoot "AIBlogGarden-$Version-$Runtime-portable"
$ZipPath = Join-Path $DistRoot "AIBlogGarden-$Version-$Runtime-portable.zip"
$HashPath = "$ZipPath.sha256.txt"

$SelfContainedFlag = if ($SelfContained) { "true" } else { "false" }
$DeployModeLabel = if ($SelfContained) { "self-contained (.NET 10 ランタイム同梱)" } else { "framework-dependent (ランタイム非同梱)" }

Write-Host "=== AIBlogGarden Portable Build ===" -ForegroundColor Cyan
Write-Host "RepoRoot : $RepoRoot"
Write-Host "Runtime  : $Runtime ($DeployModeLabel)"
Write-Host "Output   : $ZipPath"

# 1. Run unit tests
if (-not $SkipTests) {
    Write-Host "`n[1/4] ユニットテストを実行中..." -ForegroundColor Green
    $testArgs = @("test", $TestProject, "-c", $Configuration)
    if ($NoRestore) { $testArgs += "--no-restore" }
    & dotnet @testArgs
    if ($LASTEXITCODE -ne 0) {
        throw "ユニットテストが失敗しました (ExitCode: $LASTEXITCODE)"
    }
} else {
    Write-Host "`n[1/4] ユニットテストをスキップしました (-SkipTests)" -ForegroundColor Yellow
}

# 2. Clean zip staging & outputs (preserve any existing local data/ inside $StageDir!)
Write-Host "`n[2/4] 出力ディレクトリを初期化中..." -ForegroundColor Green
if (Test-Path $ZipStageRoot) { Remove-Item -Recurse -Force $ZipStageRoot }
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
if (Test-Path $HashPath) { Remove-Item -Force $HashPath }
New-Item -ItemType Directory -Path $ZipStageDir -Force | Out-Null
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null

# 3. Portable win-x64 publish into clean zip staging folder
Write-Host "`n[3/4] Windows x64 ポータブルビルドを作成中 ($DeployModeLabel)..." -ForegroundColor Green
$publishArgs = @(
    "publish", $AppProject,
    "-c", $Configuration,
    "-r", $Runtime,
    "--self-contained", $SelfContainedFlag,
    "-p:PublishSingleFile=false",
    "-p:PublishReadyToRun=false",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-o", $ZipStageDir
)
if ($NoRestore) { $publishArgs += "--no-restore" }

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish が失敗しました (ExitCode: $LASTEXITCODE)"
}

# Ensure no local user data/ or secrets leak into distribution package
$StagedDataDir = Join-Path $ZipStageDir "data"
if (Test-Path $StagedDataDir) {
    Remove-Item -Recurse -Force $StagedDataDir
}

# Copy README and LICENSE into portable package root
foreach ($doc in @("README.md", "LICENSE")) {
    $src = Join-Path $RepoRoot $doc
    if (Test-Path $src) {
        Copy-Item $src (Join-Path $ZipStageDir $doc) -Force
    }
}

# Verify expected executable exists
$ExePath = Join-Path $ZipStageDir "AIBlogGarden.exe"
if (-not (Test-Path $ExePath)) {
    throw "AIBlogGarden.exe が生成されませんでした: $ExePath"
}

# Update $StageDir binaries in-place while preserving any existing user data/ folder
Get-ChildItem -Path $ZipStageDir | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination $StageDir -Recurse -Force
}

# 4. Create distributable ZIP and SHA256 checksum
Write-Host "`n[4/4] 配布用ZIPアーカイブを作成中..." -ForegroundColor Green
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $ZipStageDir,
    $ZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true
)
Remove-Item -Recurse -Force $ZipStageRoot

$hash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash
"$hash  $(Split-Path $ZipPath -Leaf)" | Set-Content -Path $HashPath -Encoding UTF8

$zipSizeMB = [Math]::Round((Get-Item $ZipPath).Length / 1MB, 2)
Write-Host "`n=== ビルド完了 ===" -ForegroundColor Cyan
Write-Host "ポータブルフォルダ : $StageDir"
Write-Host "配布用ZIP          : $ZipPath ($zipSizeMB MB)"
Write-Host "SHA256             : $hash"
