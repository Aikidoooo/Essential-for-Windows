<#
.SYNOPSIS
Essential for Windows (Rust DLL + COM Shell Extension + C# / WinUI 3 + Sparse MSIX + xUnit テスト) のビルド・テスト実行スクリプト。
#>
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$SkipRust,
    [switch]$SkipTests,
    [switch]$Publish
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_ROOT = if ($env:DOTNET_ROOT) { $env:DOTNET_ROOT } else { Join-Path $env:USERPROFILE ".dotnet" }
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"

if (-not $SkipRust) {
    Write-Host "1. Rust ネイティブ DLL (essential_core.dll / essential-gzip.exe) をビルド中..."
    Push-Location (Join-Path $Root "native\essential-core-win")
    try {
        cargo test
        if ($LASTEXITCODE -ne 0) { throw "essential-core-win cargo test が失敗しました" }
        cargo build --release
        if ($LASTEXITCODE -ne 0) { throw "essential-core-win cargo build が失敗しました" }
    } finally {
        Pop-Location
    }

    Write-Host "1b. COM Shell Extension (essential_gzip_shell.dll) をビルド中..."
    Push-Location (Join-Path $Root "native\essential-gzip-shell")
    try {
        cargo test
        if ($LASTEXITCODE -ne 0) { throw "essential-gzip-shell cargo test が失敗しました" }
        cargo build --release
        if ($LASTEXITCODE -ne 0) { throw "essential-gzip-shell cargo build が失敗しました" }
    } finally {
        Pop-Location
    }
}

if (-not $SkipTests) {
    Write-Host "2. 単体テスト (Essential.Core.Tests) を実行中..."
    dotnet test (Join-Path $Root "tests\Essential.Core.Tests\Essential.Core.Tests.csproj") -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "dotnet test が失敗しました" }
}

Write-Host "3. WinUI 3 アプリ (Essential.App) をビルド中..."
dotnet build (Join-Path $Root "src\Essential.App\Essential.App.csproj") -c $Configuration -p:Platform=x64
if ($LASTEXITCODE -ne 0) { throw "dotnet build が失敗しました" }

$BinDir = Join-Path $Root "src\Essential.App\bin\x64\$Configuration\net8.0-windows10.0.22621.0"
$ExePath = Join-Path $BinDir "Essential.exe"
& (Join-Path $Root "scripts\Build-ContextMenuMsix.ps1") -TargetDir $BinDir
Write-Host "ビルド完了: $ExePath"

if ($Publish) {
    $DistDir = Join-Path $Root "dist\Essential-win-x64"
    $runningFromDist = Get-Process -Name "Essential" -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($DistDir, [System.StringComparison]::OrdinalIgnoreCase) }
    if ($runningFromDist) {
        throw "dist\Essential-win-x64\Essential.exe が実行中のため発行できません。アプリを閉じてから再実行してください。"
    }
    if (Test-Path $DistDir) { Remove-Item $DistDir -Recurse -Force }
    Write-Host "4. Self-Contained 配布用 exe を発行中: $DistDir"
    dotnet publish (Join-Path $Root "src\Essential.App\Essential.App.csproj") `
        -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishReadyToRun=true -o $DistDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish が失敗しました" }
    & (Join-Path $Root "scripts\Build-ContextMenuMsix.ps1") -TargetDir $DistDir
    Write-Host "発行完了: $(Join-Path $DistDir 'Essential.exe')"
}
