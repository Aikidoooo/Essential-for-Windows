<#
.SYNOPSIS
Essential Gzip の Windows 11 右クリックメニュー (Sparse MSIX + 自己署名証明書) を生成して対象フォルダへ配置する。
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$TargetDir
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$SparseSrc = Join-Path $Root "packaging\GzipContextMenu"
$Staging = Join-Path $Root "obj\GzipContextMenuStage"

if (Test-Path $Staging) { Remove-Item $Staging -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $Staging "Assets\themes") -Force | Out-Null

$iconSrc = Join-Path $Root "src\Essential.App\Assets\themes\essential_icon.png"
Copy-Item (Join-Path $SparseSrc "AppxManifest.xml") (Join-Path $Staging "AppxManifest.xml") -Force
Copy-Item $iconSrc (Join-Path $Staging "Assets\themes\essential_icon.png") -Force

$targetIconDir = Join-Path $TargetDir "Assets\themes"
if (-not (Test-Path (Join-Path $targetIconDir "essential_icon.png"))) {
    New-Item -ItemType Directory -Path $targetIconDir -Force | Out-Null
    Copy-Item $iconSrc (Join-Path $targetIconDir "essential_icon.png") -Force
}

$kitBin = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty DirectoryName
if (-not $kitBin) {
    throw "Windows SDK (makeappx.exe / signtool.exe) が見つかりません。"
}

$makeappx = Join-Path $kitBin "makeappx.exe"
$signtool = Join-Path $kitBin "signtool.exe"
$msixPath = Join-Path $TargetDir "Essential.Gzip.ContextMenu.msix"
$cerPath = Join-Path $TargetDir "Essential.Gzip.ContextMenu.cer"

if (Test-Path $msixPath) { Remove-Item $msixPath -Force }
& $makeappx pack /d $Staging /p $msixPath /nv /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makeappx による Sparse MSIX 作成に失敗しました。" }

# CN=Essential のコード署名証明書をユーザーストアから再利用または新規作成する
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object {
    $_.Subject -eq "CN=Essential" -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30)
} | Select-Object -First 1

if (-not $cert) {
    $cert = New-SelfSignedCertificate `
        -Type Custom `
        -Subject "CN=Essential" `
        -KeyUsage DigitalSignature `
        -FriendlyName "Essential Windows App Signing" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
}

Export-Certificate -Cert $cert -FilePath $cerPath -Force | Out-Null
& $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $msixPath | Out-Null
if ($LASTEXITCODE -ne 0) { throw "signtool による MSIX 署名に失敗しました。" }

Write-Output "MSIX生成＆署名完了: $msixPath"
