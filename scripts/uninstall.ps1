#Requires -RunAsAdministrator
<#
.SYNOPSIS  Removes KvmLink. Keeps %ProgramData%\KvmLink (config + logs) unless -RemoveData is given.
#>
param([switch]$RemoveData)
$ErrorActionPreference = "Stop"
$svc = "KvmLink"
$dest = Join-Path $env:ProgramFiles "KvmLink"

if (Get-Service $svc -ErrorAction SilentlyContinue) {
    Stop-Service $svc -Force
    sc.exe delete $svc | Out-Null
}
$running = Get-Process KvmLink.Agent, KvmLink.Tray, KvmLink.Service -ErrorAction SilentlyContinue
if ($running) { $running | Stop-Process -Force; $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue }
Remove-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" -Name KvmLinkTray -ErrorAction SilentlyContinue
Get-NetFirewallRule -DisplayName "KvmLink Agent" -ErrorAction SilentlyContinue | Remove-NetFirewallRule

Set-Location $env:SystemRoot   # in case this script was started from the folder it removes
if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
$data = Join-Path $env:ProgramData "KvmLink"
if ($RemoveData -and (Test-Path $data)) { Remove-Item $data -Recurse -Force }

Write-Host "KvmLink removed." -ForegroundColor Green
Write-Host "Note: the SoftwareSASGeneration policy was left as is (HKLM\...\Policies\System), because other programs may use it."
