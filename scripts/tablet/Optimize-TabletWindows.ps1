<#
.SYNOPSIS
  Allege Windows 10 sur la tablette Dell Venue 8 Pro (2 Go RAM, Atom Z3745D)
  dediee a Patate (MuseTablet). 100 % reversible.
.DESCRIPTION
  A executer SUR LA TABLETTE en PowerShell ADMINISTRATEUR :
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Optimize-TabletWindows.ps1
  Parametres optionnels :
    -InstallDir  (defaut : "$env:USERPROFILE\MuseTablet")
    -DataDir     (defaut : "$env:LOCALAPPDATA\MuseTablet")
    -KeepPower   (ne modifie pas les reglages powercfg veille / ecran)
#>
[CmdletBinding()]
param(
    [string]$InstallDir = '',
    [string]$DataDir = '',
    [switch]$KeepPower
)

$ErrorActionPreference = 'Continue'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Relance ce script dans un PowerShell ADMINISTRATEUR."
    exit 1
}

if ([string]::IsNullOrWhiteSpace($InstallDir)) { $InstallDir = Join-Path $env:USERPROFILE 'MuseTablet' }
if ([string]::IsNullOrWhiteSpace($DataDir)) { $DataDir = Join-Path $env:LOCALAPPDATA 'MuseTablet' }

function Get-FreeRamMB {
    $os = Get-CimInstance Win32_OperatingSystem
    [math]::Round($os.FreePhysicalMemory / 1024, 1)
}

Write-Host "RAM libre avant : $(Get-FreeRamMB) Mo"

# 1. Copilot + Edge background boost
Write-Host '== 1/5 : Copilot & Edge background =='
foreach ($k in @(
    'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot',
    'HKCU:\SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot'
)) {
    if (-not (Test-Path $k)) { New-Item -Path $k -Force | Out-Null }
    Set-ItemProperty -Path $k -Name 'TurnOffWindowsCopilot' -Type DWord -Value 1
}
$edgePol = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge'
if (-not (Test-Path $edgePol)) { New-Item -Path $edgePol -Force | Out-Null }
Set-ItemProperty -Path $edgePol -Name 'StartupBoostEnabled' -Type DWord -Value 0
Set-ItemProperty -Path $edgePol -Name 'BackgroundModeEnabled' -Type DWord -Value 0
Set-ItemProperty -Path $edgePol -Name 'HubsSidebarEnabled' -Type DWord -Value 0

$copPol = 'HKLM:\SOFTWARE\Policies\Microsoft\Copilot'
if (-not (Test-Path $copPol)) { New-Item -Path $copPol -Force | Out-Null }
Set-ItemProperty -Path $copPol -Name 'StartupBoostEnabled' -Type DWord -Value 0
Set-ItemProperty -Path $copPol -Name 'BackgroundModeEnabled' -Type DWord -Value 0

$hkcuRun = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$copilotRunProps = (Get-ItemProperty $hkcuRun -ErrorAction SilentlyContinue).PSObject.Properties |
    Where-Object { $_.Name -match 'Copilot' }
foreach ($p in $copilotRunProps) {
    Remove-ItemProperty -Path $hkcuRun -Name $p.Name -ErrorAction SilentlyContinue
}
Set-Service -Name 'MicrosoftCopilotElevationService' -StartupType Disabled -ErrorAction SilentlyContinue
Get-Process -Name 'copilotapp' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

# 2. OneDrive
Write-Host '== 2/5 : OneDrive =='
if (Get-ItemProperty -Path $hkcuRun -Name 'OneDrive' -ErrorAction SilentlyContinue) {
    Remove-ItemProperty -Path $hkcuRun -Name 'OneDrive' -ErrorAction SilentlyContinue
}
Get-ScheduledTask | Where-Object { $_.TaskName -like 'OneDrive *' } | ForEach-Object {
    Disable-ScheduledTask -TaskPath $_.TaskPath -TaskName $_.TaskName | Out-Null
    Write-Host "  Tache desactivee : $($_.TaskName)"
}
Get-Process -Name 'OneDrive', 'OneDrive.Sync.Service' -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

# 3. Services Windows non essentiels sur tablette dediee
Write-Host '== 3/5 : Services Windows =='
foreach ($svc in @('DiagTrack', 'SysMain', 'WSearch', 'MapsBroker')) {
    if (Get-Service -Name $svc -ErrorAction SilentlyContinue) {
        Set-Service -Name $svc -StartupType Disabled -ErrorAction SilentlyContinue
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        $s = Get-Service -Name $svc
        Write-Host "  ${svc} : $($s.Status) / $($s.StartType)"
    }
}
if (Get-Service -Name 'DoSvc' -ErrorAction SilentlyContinue) {
    Set-Service -Name 'DoSvc' -StartupType Manual -ErrorAction SilentlyContinue
    Stop-Service -Name 'DoSvc' -Force -ErrorAction SilentlyContinue
    $s = Get-Service -Name 'DoSvc'
    Write-Host "  DoSvc : $($s.Status) / $($s.StartType) (note : Windows protege parfois Automatic)"
}
if (Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Services\OneSyncSvc') {
    Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\OneSyncSvc' -Name 'Start' -Value 3 -ErrorAction SilentlyContinue
}
Get-Service -Name 'OneSyncSvc_*' -ErrorAction SilentlyContinue | ForEach-Object {
    Stop-Service -Name $_.Name -Force -ErrorAction SilentlyContinue
    Write-Host "  $($_.Name) arrete (template -> Manual)"
}

# 4. Exclusions Windows Defender (Defender reste ACTIF)
Write-Host '== 4/5 : Exclusions Windows Defender =='
foreach ($ep in @($DataDir, $InstallDir)) {
    Add-MpPreference -ExclusionPath $ep -ErrorAction SilentlyContinue
    Write-Host "  ExclusionPath : $ep"
}
$exePath = Join-Path $InstallDir 'MuseTablet.exe'
Add-MpPreference -ExclusionProcess $exePath -ErrorAction SilentlyContinue
Write-Host "  ExclusionProcess : $exePath"

# 5. Alimentation : jamais de veille ni d'extinction auto d'ecran (AC & DC)
if (-not $KeepPower) {
    Write-Host '== 5/5 : Alimentation (no sleep / no screen off) =='
    powercfg /change standby-timeout-ac 0
    powercfg /change standby-timeout-dc 0
    powercfg /change monitor-timeout-ac 0
    powercfg /change monitor-timeout-dc 0
} else {
    Write-Host '== 5/5 : Alimentation ignoree (-KeepPower) =='
}

Start-Sleep -Seconds 2
$os = Get-CimInstance Win32_OperatingSystem
$totalMB = [math]::Round($os.TotalVisibleMemorySize / 1024, 1)
$freeMB = [math]::Round($os.FreePhysicalMemory / 1024, 1)
Write-Host "RAM libre apres : $freeMB / $totalMB Mo ($([math]::Round((($totalMB - $freeMB)/$totalMB)*100,1))% utilise)"
Write-Host 'Termine.'
