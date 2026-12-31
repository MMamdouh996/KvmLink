#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs or updates KvmLink on this PC: files, Windows service (LocalSystem), firewall rule, tray autostart,
  and the policy that lets a service generate Ctrl+Alt+Del.
.DESCRIPTION
  Without -Secret a new installation gets a strong random secret, which is shown at the end.
  Use that same secret on every other PC. An update keeps the existing settings.
.EXAMPLE
  .\install.ps1 -Role Master
  .\install.ps1 -Role Slave -Secret "the secret shown on the master"
#>
param(
    [string]$Source,
    [ValidateSet("Master", "Slave")][string]$Role,
    [string]$Secret,
    [ValidateRange(0, 65535)][int]$Port = 0
)
$ErrorActionPreference = "Stop"

if ($Secret -and ($Secret.Length -lt 8 -or $Secret -eq "change-me-please")) { throw "The secret must have at least 8 characters." }
if (-not $Source) {
    $Source = if (Test-Path "$PSScriptRoot\KvmLink.Agent.exe") { $PSScriptRoot }
              else { Join-Path (Split-Path -Parent $PSScriptRoot) "publish\KvmLink" }
}
if (-not (Test-Path "$Source\KvmLink.Agent.exe")) { throw "KvmLink.Agent.exe not found in '$Source'. Run scripts\build.ps1 first." }

$dest = Join-Path $env:ProgramFiles "KvmLink"
$data = Join-Path $env:ProgramData "KvmLink"
$logs = Join-Path $data "logs"
$svc  = "KvmLink"

Write-Host "Stopping running instances..." -ForegroundColor Cyan
if (Get-Service $svc -ErrorAction SilentlyContinue) { Stop-Service $svc -Force }
$running = Get-Process KvmLink.Agent, KvmLink.Tray -ErrorAction SilentlyContinue
if ($running) { $running | Stop-Process -Force; $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue }

Write-Host "Copying files to $dest" -ForegroundColor Cyan
New-Item -ItemType Directory -Force $dest, $data, $logs | Out-Null
if ((Resolve-Path $Source).Path.TrimEnd('\') -ne $dest) { Copy-Item "$Source\*" $dest -Recurse -Force }

# ---- Permissions (SIDs, because group names are translated) ----
# Settings: logged-on users may edit them (the tray app writes them). S-1-5-32-545 = Users
icacls $data /grant "*S-1-5-32-545:(OI)(CI)M" /Q | Out-Null
if ($LASTEXITCODE) { throw "Setting permissions on $data failed" }
# Logs: read-only for users. The service writes them as SYSTEM, so nobody else may redirect that folder.
# Taking ownership matters when a -console run by a normal user created the folder: an owner can always change permissions.
icacls $logs /setowner "*S-1-5-32-544" /T /Q | Out-Null
if ($LASTEXITCODE) { throw "Taking ownership of $logs failed" }
icacls $logs /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX" /Q | Out-Null
if ($LASTEXITCODE) { throw "Setting permissions on $logs failed" }

# ---- Configuration (written by the agent itself, so defaults live in one place) ----
$cfgPath = Join-Path $data "config.json"
$isNew = -not (Test-Path $cfgPath)
if ($isNew -or $Role -or $Secret -or $Port) {
    $agentArgs = @("-configure")
    if ($Role) { $agentArgs += "-role", $Role }
    if ($Port) { $agentArgs += "-port", $Port }
    $env:KVMLINK_SECRET = $Secret
    try { $p = Start-Process (Join-Path $dest "KvmLink.Agent.exe") -ArgumentList $agentArgs -Wait -PassThru -WindowStyle Hidden }
    finally { Remove-Item Env:KVMLINK_SECRET -ErrorAction SilentlyContinue }
    if ($p.ExitCode -ne 0) { throw "Writing $cfgPath failed. See $logs\configure.log" }
}
$cfg = Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
Write-Host "Config: $cfgPath (role = $($cfg.Role), port = $($cfg.Port))"

# ---- Allow services to generate Ctrl+Alt+Del (needed for 'Send Ctrl+Alt+Del to slave') ----
$pol = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"
$old = (Get-ItemProperty $pol -Name SoftwareSASGeneration -ErrorAction SilentlyContinue).SoftwareSASGeneration
if ($old -ne 1 -and $old -ne 3) {
    New-ItemProperty $pol -Name SoftwareSASGeneration -PropertyType DWord -Value 1 -Force | Out-Null
    Write-Host "Policy: services may generate Ctrl+Alt+Del."
}

# ---- Firewall (slave: TCP and UDP from the master; all: discovery) ----
Get-NetFirewallRule -DisplayName "KvmLink Agent" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName "KvmLink Agent" -Direction Inbound -Action Allow `
    -Program (Join-Path $dest "KvmLink.Agent.exe") -Profile Private, Domain | Out-Null
Write-Host "Firewall: inbound allowed on Private/Domain networks."
if (Get-NetConnectionProfile -ErrorAction SilentlyContinue | Where-Object NetworkCategory -eq "Public") {
    Write-Warning "This PC is on a network marked Public, where KvmLink stays blocked. Mark your own LAN as Private in Settings > Network."
}

# ---- Service ----
$bin = "`"$(Join-Path $dest 'KvmLink.Service.exe')`""
if (-not (Get-Service $svc -ErrorAction SilentlyContinue)) {
    New-Service -Name $svc -BinaryPathName $bin -DisplayName "KvmLink KVM" -StartupType Automatic `
        -Description "Shares one keyboard and mouse across PCs (KvmLink). Runs the agent as SYSTEM so it works on the lock screen and UAC prompts." | Out-Null
} else {
    # Not 'sc.exe config': Windows PowerShell drops the quotes around a path with spaces.
    Set-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$svc" -Name ImagePath -Value $bin
    Set-Service $svc -StartupType Automatic
}
sc.exe failure $svc reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
Start-Service $svc
Write-Host "Service '$svc' started." -ForegroundColor Green

# ---- Tray app for every user at logon ----
$tray = Join-Path $dest "KvmLink.Tray.exe"
New-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" -Name KvmLinkTray -Value "`"$tray`"" -PropertyType String -Force | Out-Null
Start-Process explorer.exe "`"$tray`""   # start it un-elevated for the current user

Write-Host "`nKvmLink installed. Open the tray icon > Settings to configure." -ForegroundColor Green
if ($isNew -and -not $Secret) {
    Write-Host "`nShared secret (use the same one on every PC):" -ForegroundColor Yellow
    Write-Host "  $($cfg.SharedSecret)"
}
