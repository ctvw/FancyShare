<#
  Installs (or updates) FancyShare from the latest GitHub release.

    irm https://raw.githubusercontent.com/ctvw/FancyShare/main/install.ps1 | iex

  Uninstall:
    & ([scriptblock]::Create((irm https://raw.githubusercontent.com/ctvw/FancyShare/main/install.ps1))) -Uninstall
#>
param([switch]$Uninstall)

$ErrorActionPreference = 'Stop'
$repo = 'ctvw/FancyShare'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{1538C4EC-727D-4A8E-8B63-C8B72550F62F}_is1'

if ($Uninstall) {
    $entry = Get-ItemProperty $uninstallKey -ErrorAction SilentlyContinue
    if (-not $entry) { Write-Host 'FancyShare is not installed.'; return }
    $exe = $entry.UninstallString.Trim('"')
    Write-Host 'Uninstalling FancyShare...'
    Start-Process $exe -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
    Write-Host 'Done. Your settings remain in' (Join-Path $env:APPDATA 'FancyShare')
    return
}

# Windows PowerShell 5.1 may default to TLS 1.0, which GitHub refuses.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

Write-Host 'Finding the latest FancyShare release...'
$release = Invoke-RestMethod "https://api.github.com/repos/$repo/releases/latest" -Headers @{ 'User-Agent' = 'FancyShare-installer' }
$asset = $release.assets | Where-Object { $_.name -like 'FancyShare-Setup-*.exe' } | Select-Object -First 1
if (-not $asset) { throw "No installer found in release $($release.tag_name)." }

$setup = Join-Path $env:TEMP $asset.name
Write-Host "Downloading $($asset.name)..."
Invoke-WebRequest $asset.browser_download_url -OutFile $setup -UseBasicParsing

Write-Host "Installing FancyShare $($release.tag_name)..."
$proc = Start-Process $setup -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
Remove-Item $setup -ErrorAction SilentlyContinue
if ($proc.ExitCode -ne 0) { throw "Installer exited with code $($proc.ExitCode)." }

$installed = Join-Path $env:LOCALAPPDATA 'Programs\FancyShare\FancyShare.exe'
if (Test-Path $installed) {
    Start-Process $installed
    Write-Host 'FancyShare is installed and running. Find it in the Start menu or the system tray.'
} else {
    Write-Host 'FancyShare is installed. Find it in the Start menu.'
}
