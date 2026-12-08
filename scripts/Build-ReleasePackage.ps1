<#
.SYNOPSIS
Essential for Windows を単一実行ファイル (.exe)、GitHub Releases 配布用 (.zip)、および SHA256SUMS.txt としてまとめるパッケージビルドスクリプト。
#>
param(
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_ROOT = if ($env:DOTNET_ROOT) { $env:DOTNET_ROOT } else { Join-Path $env:USERPROFILE ".dotnet" }
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"

$AppCsproj = Join-Path $Root "src\Essential.App\Essential.App.csproj"
$TestCsproj = Join-Path $Root "tests\Essential.Core.Tests\Essential.Core.Tests.csproj"
$SingleExeCsproj = Join-Path $Root "src\Essential.SingleExe\Essential.SingleExe.csproj"
$DistDir = Join-Path $Root "dist"
$DistAppDir = Join-Path $DistDir "Essential-win-x64"

[xml]$appXml = Get-Content -Path $AppCsproj -Encoding UTF8
$Version = ($appXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = "0.1.0" }
Write-Host "=== Essential for Windows v$Version パッケージング開始 ==="

if (-not $SkipTests) {
    Write-Host "1. 単体テスト実行中..."
    dotnet test $TestCsproj -c Release
    if ($LASTEXITCODE -ne 0) { throw "dotnet test が失敗しました" }
}

$StageRoot = Join-Path $env:TEMP ("essential_pkg_" + [Guid]::NewGuid().ToString("N"))
$AppStage = Join-Path $StageRoot "app"
$ZipStageRoot = Join-Path $StageRoot "zip_root"
$ZipFolder = Join-Path $ZipStageRoot "Essential-$Version-win-x64"
$SingleExeStage = Join-Path $StageRoot "single_out"
$PayloadDir = Join-Path $Root "src\Essential.SingleExe\obj\payload"

try {
    Write-Host "2. WinUI 3 アプリを自己完結 x64 発行中..."
    dotnet publish $AppCsproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishReadyToRun=true -o $AppStage
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish (Essential.App) が失敗しました" }

    # 既存の dist\Essential-win-x64 に tools\ など同梱ファイルがある場合は補助ツールも取り込む
    $distTools = Join-Path $DistAppDir "tools"
    if (Test-Path $distTools) {
        $stageTools = Join-Path $AppStage "tools"
        if (-not (Test-Path $stageTools)) { New-Item -ItemType Directory -Path $stageTools -Force | Out-Null }
        Get-ChildItem -Path $distTools -File | ForEach-Object {
            $dest = Join-Path $stageTools $_.Name
            if (-not (Test-Path $dest)) {
                Copy-Item $_.FullName $dest -Force
            }
        }
    }

    # Sparse MSIX (右クリックメニュー) をステージング出力へ同梱
    $msixScript = Join-Path $PSScriptRoot "Build-ContextMenuMsix.ps1"
    if (Test-Path $msixScript) {
        try {
            & $msixScript -TargetDir $AppStage
        } catch {
            Write-Warning "ContextMenu MSIX 生成をスキップしました: $_"
        }
    }

    Write-Host "3. dist フォルダの古い配布物・一時ファイルを整理中..."
    if (-not (Test-Path $DistDir)) { New-Item -ItemType Directory -Path $DistDir -Force | Out-Null }
    Get-ChildItem -Path $DistDir -File -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -like "*.tmp" -or
        $_.Name -like "Essential-*.zip" -or
        $_.Name -like "Essential-*.exe" -or
        $_.Name -eq "SHA256SUMS.txt"
    } | Remove-Item -Force -ErrorAction SilentlyContinue

    # 展開済みフォルダ dist\Essential-win-x64 も最新同期（Explorer ロック中の essential_gzip_shell.dll は維持）
    if (-not (Test-Path $DistAppDir)) { New-Item -ItemType Directory -Path $DistAppDir -Force | Out-Null }
    robocopy $AppStage $DistAppDir /E /XF essential_gzip_shell.dll /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy (Essential-win-x64) が失敗しました (exit=$LASTEXITCODE)" }

    Write-Host "4. 配布・GitHub自動更新用 ZIP を生成中..."
    New-Item -ItemType Directory -Path $ZipFolder -Force | Out-Null
    robocopy $AppStage $ZipFolder /E /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy (ZipFolder) が失敗しました (exit=$LASTEXITCODE)" }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $ZipOut = Join-Path $DistDir "Essential-$Version-win-x64.zip"
    if (Test-Path $ZipOut) { Remove-Item $ZipOut -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $ZipStageRoot,
        $ZipOut,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)

    Write-Host "5. 単一ファイル実行アプリ (.exe) 用埋め込みペイロードを生成中..."
    if (Test-Path $PayloadDir) { Remove-Item $PayloadDir -Recurse -Force }
    New-Item -ItemType Directory -Path $PayloadDir -Force | Out-Null
    $PayloadZip = Join-Path $PayloadDir "payload.zip"
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $AppStage,
        $PayloadZip,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)
    $payloadHash = (Get-FileHash -Path $PayloadZip -Algorithm SHA256).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText((Join-Path $PayloadDir "payload.sha256"), $payloadHash, [System.Text.UTF8Encoding]::new($false))

    Write-Host "6. 単一ファイル実行アプリ (Essential-$Version-win-x64.exe) を発行中..."
    dotnet publish $SingleExeCsproj -c Release -r win-x64 -p:Version=$Version -o $SingleExeStage
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish (Essential.SingleExe) が失敗しました" }

    $BuiltSingleExe = Join-Path $SingleExeStage "Essential.exe"
    $SingleExeOut = Join-Path $DistDir "Essential-$Version-win-x64.exe"
    Copy-Item $BuiltSingleExe $SingleExeOut -Force

    Write-Host "7. SHA256SUMS.txt を生成中..."
    $exeHash = (Get-FileHash -Path $SingleExeOut -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipHash = (Get-FileHash -Path $ZipOut -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumsText = "$exeHash  Essential-$Version-win-x64.exe`n$zipHash  Essential-$Version-win-x64.zip`n"
    [System.IO.File]::WriteAllText((Join-Path $DistDir "SHA256SUMS.txt"), $sumsText, [System.Text.UTF8Encoding]::new($false))

    Write-Host "=== 完了 ==="
    Write-Host "単一アプリ EXE : $SingleExeOut ($((Get-Item $SingleExeOut).Length) bytes)"
    Write-Host "配布・更新 ZIP : $ZipOut ($((Get-Item $ZipOut).Length) bytes)"
    Write-Host "チェックサム   : $(Join-Path $DistDir 'SHA256SUMS.txt')"
} finally {
    if (Test-Path $PayloadDir) { Remove-Item $PayloadDir -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $StageRoot) { Remove-Item $StageRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
