<#
.SYNOPSIS
Windows 11 エクスプローラー 右クリックメニュー第1階層へ「Essential Gzip」を登録・解除する。
#>
param(
    [switch]$Unregister,
    [switch]$CertOnly
)

$ErrorActionPreference = "Stop"
$Dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Msix = Join-Path $Dir "Essential.Gzip.ContextMenu.msix"
$Cer = Join-Path $Dir "Essential.Gzip.ContextMenu.cer"

if ($Unregister) {
    Get-AppxPackage -Name "Essential.Gzip.ContextMenu" -ErrorAction SilentlyContinue | Remove-AppxPackage -ErrorAction SilentlyContinue
    Write-Output "Essential Gzip 右クリックメニューを解除しました。"
    exit 0
}

function Install-ContextMenuCertificate {
    param([string]$CerPath)
    Import-Certificate -FilePath $CerPath -CertStoreLocation "Cert:\LocalMachine\TrustedPeople" | Out-Null
    Import-Certificate -FilePath $CerPath -CertStoreLocation "Cert:\LocalMachine\Root" | Out-Null
}

if ($CertOnly) {
    if (-not (Test-Path $Cer)) { throw "証明書ファイルが見つかりません: $Cer" }
    Install-ContextMenuCertificate -CerPath $Cer
    exit 0
}

if (-not (Test-Path $Msix)) {
    throw "Essential.Gzip.ContextMenu.msix が見つかりません: $Msix"
}

try {
    Add-AppxPackage -Path $Msix -ExternalLocation $Dir -ForceUpdateFromAnyVersion
    Write-Output "Windows 11 右クリックメニューへの登録が完了しました。"
}
catch {
    if (Test-Path $Cer) {
        $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator
        )
        if ($isAdmin) {
            Install-ContextMenuCertificate -CerPath $Cer
        }
        else {
            Start-Process powershell.exe -Verb RunAs -Wait -ArgumentList @(
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"", "-CertOnly"
            )
        }
        # 証明書信頼後、現在のユーザーセッションで Sparse Package を登録する
        Add-AppxPackage -Path $Msix -ExternalLocation $Dir -ForceUpdateFromAnyVersion
        Write-Output "証明書信頼および Windows 11 右クリックメニューへの登録が完了しました。"
    }
    else {
        throw
    }
}
