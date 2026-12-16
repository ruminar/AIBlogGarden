<#
.SYNOPSIS
    AIBlogGarden (.NET 10 / WPF) Windows x64 ポータブル配布ビルド・署名・ZIP作成スクリプト
.DESCRIPTION
    HandpickerStudio と同等のポータブル自動アップデート構成（起動窓口 + app/versions/<ver>/）で
    Framework-dependent（.NETランタイム非同梱）の Windows x64 ポータブルZIPを作成・検証します。

    -Distribution Local   : 通常ローカルビルド（未署名ZIP + 展開済みフォルダ更新、既存 data/ は保持）
    -Distribution Release : 正式配布ビルド（AIBlogGarden専用RSA鍵でマニフェスト署名・三点セット出力）
    -Distribution Test    : 更新試験ビルド（別リポジトリ・試験用接頭辞・試験用鍵で三点セット出力）
#>
[CmdletBinding()]
param(
    [ValidateSet('Local', 'Release', 'Test')]
    [string]$Distribution = 'Local',
    [string[]]$SigningCertificate,
    [string[]]$TrustedCertificate,
    [string]$TestRepository,
    [string]$TestVersion,
    [string]$TestPfx,
    [securestring]$TestPfxPassword,
    [string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$AppProject = Join-Path $RepoRoot 'AIBlogGarden\AIBlogGarden.csproj'
$LauncherProject = Join-Path $RepoRoot 'AIBlogGarden.Launcher\AIBlogGarden.Launcher.csproj'
$TestProjects = @(
    (Join-Path $RepoRoot 'AIBlogGarden.Tests\AIBlogGarden.Tests.csproj'),
    (Join-Path $RepoRoot 'AIBlogGarden.Update.Tests\AIBlogGarden.Update.Tests.csproj')
)
$Runtime = 'win-x64'

# Read version from AIBlogGarden.csproj
[xml]$csprojXml = Get-Content -LiteralPath $AppProject -Raw
$versionNode = $csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1
if (-not $versionNode) {
    throw 'AIBlogGarden.csproj から Version を読み取れませんでした。'
}
$Version = $versionNode.Trim()

$Repository = 'ruminar/AIBlogGarden'
$AssetPrefix = 'AIBlogGarden'

if ($Distribution -eq 'Test') {
    if (-not $TestRepository -or $TestRepository -notmatch '\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z' -or $TestRepository -eq $Repository) {
        throw '更新試験モード (-Distribution Test) では公式リポジトリとは別の GitHub リポジトリを -TestRepository で指定してください。'
    }
    $Repository = $TestRepository
    $AssetPrefix = 'AIBlogGarden-UpdateTest'
    if ($TestVersion) {
        $Version = $TestVersion
    }
}
elseif ($TestRepository -or $TestVersion -or $TestPfx -or $TestPfxPassword) {
    throw 'テスト用パラメータ (-TestRepository / -TestVersion / -TestPfx) は -Distribution Test でのみ指定できます。'
}

if ($Version -notmatch '\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z') {
    throw "バージョンは 3 要素の数値 (例: 0.1.0) である必要があります: $Version"
}

$DistRoot = Join-Path $RepoRoot 'dist'
if (-not (Test-Path -LiteralPath $DistRoot)) {
    New-Item -Path $DistRoot -ItemType Directory -Force | Out-Null
}
$distItem = Get-Item -LiteralPath $DistRoot -Force
if (-not $distItem.PSIsContainer -or ($distItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'dist パスは通常のディレクトリである必要があります。'
}

$ZipName = "$AssetPrefix-$Version-$Runtime.zip"
Write-Host "=== AIBlogGarden Portable Build ($Distribution) ===" -ForegroundColor Cyan
Write-Host "RepoRoot   : $RepoRoot"
Write-Host "Version    : $Version"
Write-Host "Runtime    : $Runtime (Framework-dependent / ランタイム非同梱)"
Write-Host "Repository : $Repository"

# 1. Run unit tests
if (-not $SkipTests) {
    Write-Host "`n[1/4] ユニットテストを実行中..." -ForegroundColor Green
    foreach ($tp in $TestProjects) {
        $testArgs = @('test', $tp, '-c', $Configuration, '-m:1')
        if ($NoRestore) { $testArgs += '--no-restore' }
        & dotnet @testArgs
        if ($LASTEXITCODE -ne 0) {
            throw "ユニットテストが失敗しました ($tp, ExitCode: $LASTEXITCODE)"
        }
    }
}
else {
    Write-Host "`n[1/4] ユニットテストをスキップしました (-SkipTests)" -ForegroundColor Yellow
}

$StagingRoot = New-Item -Path (Join-Path $DistRoot ('.build-' + [guid]::NewGuid().ToString('N'))) -ItemType Directory
$signing = $null

try {
    $PublishRoot = Join-Path $StagingRoot.FullName 'publish'
    $AppPublishPath = Join-Path $PublishRoot "app\versions\$Version"
    $LauncherPublishPath = Join-Path $StagingRoot.FullName 'launcher'
    $StagedZip = Join-Path $StagingRoot.FullName 'package.zip'
    New-Item -ItemType Directory -Path $AppPublishPath -Force | Out-Null
    New-Item -ItemType Directory -Path $LauncherPublishPath -Force | Out-Null

    $publishCommon = @(
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'false',
        '-m:1',
        "-p:Version=$Version",
        '-p:DebugType=none',
        '-p:DebugSymbols=false'
    )
    if ($NoRestore) {
        $publishCommon += '--no-restore'
    }

    $profilePath = $null
    if ($Distribution -ne 'Local') {
        . (Join-Path $PSScriptRoot 'build-signing.ps1')
        $signing = Get-UpdateSigning `
            -Signers $SigningCertificate `
            -AdditionalKeys $TrustedCertificate `
            -Pfx $TestPfx `
            -PfxPassword $TestPfxPassword `
            -Workspace $RepoRoot

        $profile = [ordered]@{
            repository  = $Repository
            assetPrefix = $AssetPrefix
            test        = ($Distribution -eq 'Test')
            publicKeys  = $signing.PublicKeys
        }
        $profilePath = Join-Path $StagingRoot.FullName 'update-profile.json'
        Write-UpdateJson $profilePath $profile
        $publishCommon += "-p:UpdateProfileFile=$profilePath"
    }

    Write-Host "`n[2/4] 本体 (app/versions/$Version) と起動窓口 (AIBlogGarden.exe) をパブリッシュ中..." -ForegroundColor Green
    $appArgs = @('publish', $AppProject) + $publishCommon + @('-p:PublishSingleFile=false', '-p:PublishReadyToRun=false', '-o', $AppPublishPath)
    & dotnet @appArgs
    if ($LASTEXITCODE -ne 0) {
        throw "本体パブリッシュが失敗しました (ExitCode: $LASTEXITCODE)"
    }

    $launcherArgs = @('publish', $LauncherProject) + $publishCommon + @('-p:PublishSingleFile=true', '-p:EnableSingleFileAnalyzer=false', '-o', $LauncherPublishPath)
    & dotnet @launcherArgs
    if ($LASTEXITCODE -ne 0) {
        throw "起動窓口パブリッシュが失敗しました (ExitCode: $LASTEXITCODE)"
    }

    $launcherFiles = @(Get-ChildItem -LiteralPath $LauncherPublishPath -Force)
    if ($launcherFiles.Count -ne 1 -or $launcherFiles[0].Name -ne 'AIBlogGarden.exe') {
        throw '起動窓口 (AIBlogGarden.Launcher) は単一の AIBlogGarden.exe として出力される必要があります。'
    }

    Copy-Item -LiteralPath $launcherFiles[0].FullName -Destination (Join-Path $PublishRoot 'AIBlogGarden.exe') -Force
    foreach ($doc in @('README.md', 'LICENSE')) {
        $srcDoc = Join-Path $RepoRoot $doc
        if (Test-Path -LiteralPath $srcDoc) {
            Copy-Item -LiteralPath $srcDoc -Destination (Join-Path $PublishRoot $doc) -Force
        }
    }

    # Ensure no dev data/ leaks into publish tree
    foreach ($leakDir in @((Join-Path $PublishRoot 'data'), (Join-Path $AppPublishPath 'data'))) {
        if (Test-Path -LiteralPath $leakDir) {
            Remove-Item -LiteralPath $leakDir -Recurse -Force
        }
    }

    # Verify Framework-dependent (.NET 10 Desktop Runtime) and write .package-files.json inventory
    $runtimeConfigPath = Join-Path $AppPublishPath 'AIBlogGarden.runtimeconfig.json'
    $runtimeOptions = (Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json).runtimeOptions
    $desktopRuntime = @($runtimeOptions.frameworks | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App' -and $_.version -like '10.*' })
    $hasIncluded = ($runtimeOptions.PSObject.Properties.Name -contains 'includedFrameworks') -and $runtimeOptions.includedFrameworks
    if ($desktopRuntime.Count -eq 0 -or $hasIncluded) {
        throw '出力されたアプリは .NET 10 Windows Desktop Runtime 依存（ランタイム非同梱）である必要があります。'
    }

    $inventory = @(Get-ChildItem -LiteralPath $AppPublishPath -File -Recurse | ForEach-Object {
        $_.FullName.Substring($AppPublishPath.Length + 1).Replace('\', '/')
    })
    [IO.File]::WriteAllText(
        (Join-Path $AppPublishPath '.package-files.json'),
        (ConvertTo-Json -InputObject $inventory -Compress),
        [Text.UTF8Encoding]::new($false))

    # 3. Create & validate ZIP (explicitly using '/' entry separators for PS 5.1 & .NET 10 compatibility)
    Write-Host "`n[3/4] 配布用ZIPを生成・内容検証中..." -ForegroundColor Green
    $newZip = [System.IO.Compression.ZipFile]::Open($StagedZip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in (Get-ChildItem -LiteralPath $PublishRoot -File -Recurse)) {
            $entryName = $file.FullName.Substring($PublishRoot.Length + 1).Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $newZip,
                $file.FullName,
                $entryName,
                [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
    finally {
        $newZip.Dispose()
    }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($StagedZip)
    try {
        $requiredAppFiles = @(
            'AIBlogGarden.exe',
            'AIBlogGarden.dll',
            'AIBlogGarden.deps.json',
            'AIBlogGarden.runtimeconfig.json',
            'AIBlogGarden.Update.dll',
            'Markdig.dll',
            '.package-files.json'
        )
        $requiredEntries = @('AIBlogGarden.exe', 'README.md', 'LICENSE') +
            @($requiredAppFiles | ForEach-Object { "app/versions/$Version/$_" })
        foreach ($entry in $requiredEntries) {
            if ($null -eq $archive.GetEntry($entry)) {
                throw "ZIPパッケージに必要なファイルが不足しています: $entry"
            }
        }

        $runtimeBinaries = @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll')
        $bundledRuntime = @($archive.Entries | Where-Object { $_.Name -in $runtimeBinaries })
        if ($bundledRuntime.Count -gt 0) {
            throw 'ZIPパッケージに .NET ランタイムバイナリが混入しています。'
        }

        $userDataEntries = @($archive.Entries | Where-Object { $_.FullName -like 'data/*' -or $_.FullName -like '*/data/*' })
        if ($userDataEntries.Count -gt 0) {
            throw 'ZIPパッケージにユーザーデータ (data/) が混入しています。'
        }
    }
    finally {
        $archive.Dispose()
    }

    # 4. Finalize distribution artifacts
    Write-Host "`n[4/4] 配布成果物を配置中..." -ForegroundColor Green
    if ($Distribution -ne 'Local') {
        $releaseParent = Join-Path $DistRoot $Distribution.ToLowerInvariant()
        $releaseFolder = Join-Path $releaseParent $Version
        New-Item -ItemType Directory -Path $releaseParent -Force | Out-Null
        if ((Get-Item -LiteralPath $releaseParent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'リリース出力先親フォルダにリンクは指定できません。'
        }

        $releaseStaging = (New-Item -ItemType Directory -Path (Join-Path $StagingRoot.FullName 'release')).FullName
        $releaseZip = Join-Path $releaseStaging $ZipName
        [IO.File]::Move($StagedZip, $releaseZip)

        Write-SignedUpdate `
            -Destination $releaseStaging `
            -Zip $releaseZip `
            -Version $Version `
            -ProfilePath $profilePath `
            -Signing $signing `
            -VerificationAssembly (Join-Path $AppPublishPath 'AIBlogGarden.Update.dll')

        $hash = (Get-FileHash -LiteralPath $releaseZip -Algorithm SHA256).Hash
        "$hash  $ZipName" | Set-Content -Path "$releaseZip.sha256.txt" -Encoding UTF8

        if (Test-Path -LiteralPath $releaseFolder) {
            Remove-Item -LiteralPath $releaseFolder -Recurse -Force
        }
        [IO.Directory]::Move($releaseStaging, $releaseFolder)
        $finalZip = Join-Path $releaseFolder $ZipName
        $zipSizeMB = [Math]::Round((Get-Item -LiteralPath $finalZip).Length / 1MB, 2)

        Write-Host "`n=== 署名付きビルド完了 ($Distribution) ===" -ForegroundColor Cyan
        Write-Host "配布フォルダ : $releaseFolder"
        Write-Host "配布用ZIP    : $finalZip ($zipSizeMB MB)"
        Write-Host "マニフェスト : $(Join-Path $releaseFolder 'update-manifest.json')"
        Write-Host "署名ファイル : $(Join-Path $releaseFolder 'update-signatures.json')"
        Write-Host "SHA256       : $hash"
    }
    else {
        $finalZip = Join-Path $DistRoot $ZipName
        if (Test-Path -LiteralPath $finalZip) {
            $existing = Get-Item -LiteralPath $finalZip -Force
            if ($existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw '出力先ZIPパスは通常ファイルである必要があります。'
            }
            [IO.File]::Replace($StagedZip, $finalZip, [NullString]::Value)
        }
        else {
            [IO.File]::Move($StagedZip, $finalZip)
        }

        $hash = (Get-FileHash -LiteralPath $finalZip -Algorithm SHA256).Hash
        "$hash  $ZipName" | Set-Content -Path "$finalZip.sha256.txt" -Encoding UTF8

        # Also update the ready-to-run local portable folder while preserving any existing data/!
        $portableFolder = Join-Path $DistRoot "$AssetPrefix-$Version-$Runtime"
        New-Item -ItemType Directory -Path $portableFolder -Force | Out-Null

        # Guard against partially cleaning a running portable instance (which locks app/update/run.lock).
        $runLock = Join-Path $portableFolder 'app\update\run.lock'
        if (Test-Path -LiteralPath $runLock) {
            try {
                $lockStream = [IO.File]::Open($runLock, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                $lockStream.Dispose()
            }
            catch [IO.IOException] {
                throw "展開済みフォルダ ($portableFolder) の AIBlogGarden が起動中のため更新できません。アプリを終了してから再実行してください。"
            }
        }

        # Clean old non-data items (e.g. legacy flat root DLLs) without touching data/
        Get-ChildItem -LiteralPath $portableFolder -Force | Where-Object { $_.Name -ne 'data' } | ForEach-Object {
            Remove-Item -LiteralPath $_.FullName -Recurse -Force
        }
        Get-ChildItem -LiteralPath $PublishRoot -Force | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $portableFolder -Recurse -Force
        }

        $zipSizeMB = [Math]::Round((Get-Item -LiteralPath $finalZip).Length / 1MB, 2)
        Write-Host "`n=== ローカルポータブルビルド完了 ===" -ForegroundColor Cyan
        Write-Host "展開済みフォルダ : $portableFolder (既存の data/ は保持)"
        Write-Host "配布用ZIP        : $finalZip ($zipSizeMB MB)"
        Write-Host "SHA256           : $hash"
    }
}
finally {
    if ($signing) {
        $signing.Keys | ForEach-Object { $_.Rsa.Dispose() }
        $signing.Certificates | ForEach-Object { $_.Dispose() }
    }
    $cleanup = Get-Item -LiteralPath $StagingRoot.FullName -Force -ErrorAction SilentlyContinue
    if ($cleanup -and $cleanup.Parent.FullName -eq $DistRoot -and
        $cleanup.FullName -eq $StagingRoot.FullName -and
        -not ($cleanup.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $cleanup.FullName -Recurse -Force -ErrorAction Continue
    }
}
