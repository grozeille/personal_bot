<#
.SYNOPSIS
  Copie les scripts utilitaires de la tablette Patate, enregistre les taches
  planifiees et cree le raccourci de demarrage automatique MuseTablet.lnk.
.DESCRIPTION
  A executer SUR LA TABLETTE en PowerShell ADMINISTRATEUR :
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Install-TabletTasks.ps1
  Scripts copies :
    - wifi-watchdog.ps1  -> "$InstallDir\wifi-watchdog.ps1"  (tache MuseWifiWatchdog, SYSTEM, /2 min)
    - Hide-Intel.ps1     -> "C:\Hide-Intel.ps1"              (tache HideIntel, a la demande / admin)
    - screenshot.ps1     -> "$DataDir\screenshot.ps1"        (tache MuseTabletScreenshot, session interactive)
  Tache supplementaire :
    - MuseTabletResetAudio (SYSTEM, a la demande : MuseTablet.exe --reset-audio)
  Ne cree PAS l'ancienne tache RobotFace (obsolete, TabletApp.exe).
#>
[CmdletBinding()]
param(
    [string]$InstallDir = '',
    [string]$DataDir = '',
    [string]$UserName = ''
)

$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Relance ce script dans un PowerShell ADMINISTRATEUR."
    exit 1
}

$here = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
if ([string]::IsNullOrWhiteSpace($InstallDir)) { $InstallDir = Join-Path $env:USERPROFILE 'MuseTablet' }
if ([string]::IsNullOrWhiteSpace($DataDir)) { $DataDir = Join-Path $env:LOCALAPPDATA 'MuseTablet' }
if ([string]::IsNullOrWhiteSpace($UserName)) { $UserName = $env:USERNAME }

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null

Write-Host '== 1/5 : Copie des scripts =='
$watchdogDest = Join-Path $InstallDir 'wifi-watchdog.ps1'
$hideIntelDest = 'C:\Hide-Intel.ps1'
$screenshotDest = Join-Path $DataDir 'screenshot.ps1'
Copy-Item (Join-Path $here 'wifi-watchdog.ps1') $watchdogDest -Force
Copy-Item (Join-Path $here 'Hide-Intel.ps1') $hideIntelDest -Force
Copy-Item (Join-Path $here 'screenshot.ps1') $screenshotDest -Force
Write-Host "  wifi-watchdog.ps1 -> $watchdogDest"
Write-Host "  Hide-Intel.ps1    -> $hideIntelDest"
Write-Host "  screenshot.ps1    -> $screenshotDest"

Write-Host '== 2/5 : Tache MuseWifiWatchdog (SYSTEM, toutes les 2 min) =='
$wdAction = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$watchdogDest`""
$wdTrigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) `
    -RepetitionInterval (New-TimeSpan -Minutes 2)
$wdPrincipal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$wdSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 2)
Register-ScheduledTask -TaskName 'MuseWifiWatchdog' -Action $wdAction -Trigger $wdTrigger `
    -Principal $wdPrincipal -Settings $wdSettings -Force | Out-Null

Write-Host '== 3/5 : Tache HideIntel (masquage pilotes Intel Windows Update) =='
$hiAction = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$hideIntelDest`""
$hiPrincipal = New-ScheduledTaskPrincipal -UserId $UserName -LogonType Interactive -RunLevel Highest
$hiSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'HideIntel' -Action $hiAction `
    -Principal $hiPrincipal -Settings $hiSettings -Force | Out-Null

Write-Host '== 4/5 : Taches MuseTabletResetAudio & MuseTabletScreenshot =='
$exePath = Join-Path $InstallDir 'MuseTablet.exe'
$raAction = New-ScheduledTaskAction -Execute $exePath -Argument '--reset-audio'
$raPrincipal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$raSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'MuseTabletResetAudio' -Action $raAction `
    -Principal $raPrincipal -Settings $raSettings -Force | Out-Null

$scAction = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$screenshotDest`""
$scPrincipal = New-ScheduledTaskPrincipal -UserId $UserName -LogonType Interactive -RunLevel Limited
$scSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'MuseTabletScreenshot' -Action $scAction `
    -Principal $scPrincipal -Settings $scSettings -Force | Out-Null

Write-Host '== 5/5 : Raccourci de demarrage automatique MuseTablet.lnk =='
$startupDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup'
$lnkPath = Join-Path $startupDir 'MuseTablet.lnk'
$shell = New-Object -ComObject WScript.Shell
$sc = $shell.CreateShortcut($lnkPath)
$sc.TargetPath = $exePath
$sc.WorkingDirectory = $InstallDir
$sc.Arguments = ''
$sc.Save()
Write-Host "  $lnkPath -> $exePath"

Write-Host ''
Write-Host 'Taches enregistrees :'
Get-ScheduledTask -TaskName 'MuseWifiWatchdog', 'HideIntel', 'MuseTabletResetAudio', 'MuseTabletScreenshot' |
    Select-Object TaskName, State | Format-Table -AutoSize
