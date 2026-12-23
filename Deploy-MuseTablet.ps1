<#
.SYNOPSIS
    Compile MuseTablet (win-x86), lance les tests unitaires et deploie en un clic sur la tablette Dell via SSH.
.PARAMETER TabletHost
    Adresse IP ou nom d'hote de la tablette Dell (defaut : 192.168.0.52).
.PARAMETER TabletUser
    Utilisateur SSH sur la tablette (defaut : mathi).
.PARAMETER SshKey
    Cle privee SSH (defaut : $HOME\.ssh\id_robot_ed25519).
.PARAMETER ConfigureAutostart
    Installe aussi le raccourci Bureau + demarrage automatique Windows pour MuseTablet.exe
    (et desactive l'ancien autostart TabletApp s'il existe).
.PARAMETER SkipTests
    Ignore dotnet test avant la compilation.
#>
[CmdletBinding()]
param(
    [string]$TabletHost = "192.168.0.52",
    [string]$TabletUser = "mathi",
    [string]$SshKey = (Join-Path $HOME ".ssh\id_robot_ed25519"),
    [switch]$ConfigureAutostart,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $repoRoot

try {
    if (-not $SkipTests) {
        Write-Host "==> 1/4 Tests unitaires MuseTablet..." -ForegroundColor Cyan
        dotnet test tests\MuseTablet.Tests\MuseTablet.Tests.csproj -c Release
        if ($LASTEXITCODE -ne 0) { throw "Les tests unitaires ont echoue." }
    }

    Write-Host "==> 2/4 Publication win-x86 self-contained..." -ForegroundColor Cyan
    dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o .\publish-musetablet
    if ($LASTEXITCODE -ne 0) { throw "La publication win-x86 a echoue." }

    $exePath = Join-Path $repoRoot "publish-musetablet\MuseTablet.exe"
    if (-not (Test-Path $exePath)) { throw "Binaire introuvable : $exePath" }

    Write-Host "==> 3/4 Copie de MuseTablet.exe vers ${TabletUser}@${TabletHost}..." -ForegroundColor Cyan
    scp -l 12000 -i $SshKey -o StrictHostKeyChecking=no -o ConnectTimeout=6 -o ServerAliveInterval=5 -o ServerAliveCountMax=3 $exePath "${TabletUser}@${TabletHost}:C:/Users/${TabletUser}/MuseTablet/MuseTablet.new.exe"
    if ($LASTEXITCODE -ne 0) { throw "Echec du transfert SCP (tablette en veille ?)." }

    Write-Host "==> 4/4 Remplacement, regeneration guide.md et redemarrage sur la tablette..." -ForegroundColor Cyan
    $autoFlag = if ($ConfigureAutostart) { '$true' } else { '$false' }
    $remote = @"
`$ProgressPreference = 'SilentlyContinue'
`$ErrorActionPreference = 'Continue'
`$procs = Get-Process -Name MuseTablet -ErrorAction SilentlyContinue
if (`$procs) {
    foreach (`$p in `$procs) { `$null = `$p.CloseMainWindow() }
    Start-Sleep -Seconds 2
    Get-Process -Name MuseTablet -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}
`$exe = 'C:\Users\${TabletUser}\MuseTablet\MuseTablet.exe'
Move-Item -Force 'C:\Users\${TabletUser}\MuseTablet\MuseTablet.new.exe' `$exe
`$dataDir = Join-Path `$env:LOCALAPPDATA 'MuseTablet'
Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path `$dataDir 'guide.md')
`$logFile = Join-Path `$dataDir 'muse.log'
if (Test-Path `$logFile) { Move-Item -Force `$logFile (Join-Path `$dataDir 'muse.prev.log') }

if ($autoFlag) {
    `$wsh = New-Object -ComObject WScript.Shell
    `$startupDir = [Environment]::GetFolderPath('Startup')
    `$desktopDir = [Environment]::GetFolderPath('Desktop')
    # Retire d'eventuels anciens raccourcis TabletApp du dossier Demarrage
    Get-ChildItem -Path `$startupDir -Filter '*TabletApp*' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'TabletApp' -ErrorAction SilentlyContinue
    foreach (`$lnkPath in @((Join-Path `$startupDir 'MuseTablet.lnk'), (Join-Path `$desktopDir 'Patate (MuseTablet).lnk'))) {
        `$sc = `$wsh.CreateShortcut(`$lnkPath)
        `$sc.TargetPath = `$exe
        `$sc.WorkingDirectory = 'C:\Users\${TabletUser}\MuseTablet'
        `$sc.Description = 'Patate — MuseTablet'
        `$sc.Save()
    }
    Write-Output "AUTOSTART=CONFIGURED"
}

`$action = New-ScheduledTaskAction -Execute `$exe -WorkingDirectory 'C:\Users\${TabletUser}\MuseTablet'
`$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'MuseTabletLaunchOnce' -Action `$action -Settings `$settings -User '${TabletUser}' -Force | Out-Null
Start-ScheduledTask -TaskName 'MuseTabletLaunchOnce'
Start-Sleep -Seconds 24
Unregister-ScheduledTask -TaskName 'MuseTabletLaunchOnce' -Confirm:`$false -ErrorAction SilentlyContinue

`$running = Get-Process -Name MuseTablet -ErrorAction SilentlyContinue
if (`$running) { Write-Output "STATUS=RUNNING PID=`$(`$running[0].Id)" } else { Write-Output "STATUS=NOT_RUNNING" }
`$g = Get-Item (Join-Path `$dataDir 'guide.md') -ErrorAction SilentlyContinue
if (`$g) { Write-Output "GUIDE_BYTES=`$(`$g.Length)" }
`$log = Join-Path `$dataDir 'muse.log'
if (Test-Path `$log) { Get-Content `$log -Tail 20 }
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($remote))
    ssh -i $SshKey -o StrictHostKeyChecking=no -o ConnectTimeout=6 -o ServerAliveInterval=5 -o ServerAliveCountMax=3 "${TabletUser}@${TabletHost}" "powershell -NoProfile -NonInteractive -EncodedCommand $encoded"
    if ($LASTEXITCODE -ne 0) { throw "Erreur SSH lors du redemarrage sur la tablette." }

    Write-Host "Deploiement termine !" -ForegroundColor Green
}
finally {
    Pop-Location
}
