<#
.SYNOPSIS
    Compile MuseTablet (win-x86, dossier auto-contenu sans single-file), lance les tests
    et deploie en mode incremental rapide sur la tablette Dell via SSH.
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
.PARAMETER FullSync
    Force le renvoi de tous les fichiers (meme inchanges).
.PARAMETER BandwidthLimitKbps
    Limite de bande passante SCP en kbit/s (defaut : 32000 = ~4 Mo/s).
#>
[CmdletBinding()]
param(
    [string]$TabletHost = "192.168.0.52",
    [string]$TabletUser = "mathi",
    [string]$SshKey = (Join-Path $HOME ".ssh\id_robot_ed25519"),
    [switch]$ConfigureAutostart,
    [switch]$SkipTests,
    [switch]$FullSync,
    [int]$BandwidthLimitKbps = 32000
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$sshOpts = @(
    "-i", $SshKey,
    "-o", "StrictHostKeyChecking=no",
    "-o", "ConnectTimeout=8",
    "-o", "ServerAliveInterval=10",
    "-o", "ServerAliveCountMax=6"
)
$remoteRoot = "C:\Users\${TabletUser}\MuseTablet"
$remoteRootPosix = "C:/Users/${TabletUser}/MuseTablet"
$publishDir = Join-Path $repoRoot "publish-musetablet"
$tmpArchive = Join-Path ([IO.Path]::GetTempPath()) ("musetablet-sync-" + [Guid]::NewGuid().ToString("N") + ".tar.gz")
$tmpFileList = Join-Path ([IO.Path]::GetTempPath()) ("musetablet-list-" + [Guid]::NewGuid().ToString("N") + ".txt")

Push-Location $repoRoot
try {
    if (-not $SkipTests) {
        Write-Host "==> 1/5 Tests unitaires MuseTablet..." -ForegroundColor Cyan
        dotnet test tests\MuseTablet.Tests\MuseTablet.Tests.csproj -c Release
        if ($LASTEXITCODE -ne 0) { throw "Les tests unitaires ont echoue." }
    }

    Write-Host "==> 2/5 Publication win-x86 self-contained (dossier, sans single-file)..." -ForegroundColor Cyan
    if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
    dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "La publication win-x86 a echoue." }

    $exePath = Join-Path $publishDir "MuseTablet.exe"
    if (-not (Test-Path $exePath)) { throw "Binaire introuvable : $exePath" }

    Write-Host "==> 3/5 Calcul du diff incremental avec ${TabletUser}@${TabletHost}..." -ForegroundColor Cyan
    $remoteSizes = @{}
    if (-not $FullSync) {
        $listCmd = @"
`$root = '$remoteRoot'
if (Test-Path `$root) {
    Get-ChildItem -Path `$root -File -Recurse | ForEach-Object {
        `$rel = `$_.FullName.Substring(`$root.Length).TrimStart('\','/').Replace('\','/')
        if (-not `$rel.StartsWith('.staging/', [StringComparison]::OrdinalIgnoreCase)) {
            Write-Output "`$rel|`$(`$_.Length)"
        }
    }
}
"@
        $listEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($listCmd))
        $rawList = & ssh @sshOpts "${TabletUser}@${TabletHost}" "powershell -NoProfile -NonInteractive -EncodedCommand $listEncoded"
        if ($LASTEXITCODE -ne 0) { throw "Impossible de lister les fichiers distants." }
        foreach ($line in $rawList) {
            if ($line -match '^(.+)\|(\d+)$') {
                $remoteSizes[$Matches[1].ToLowerInvariant()] = [int64]$Matches[2]
            }
        }
    }

    $alwaysSendPrefixes = @("musetablet.exe", "musetablet.dll", "musetablet.pdb", "musetablet.deps.json", "musetablet.runtimeconfig.json")
    $toSend = New-Object System.Collections.Generic.List[string]
    $totalBytes = [int64]0
    $localFiles = Get-ChildItem -Path $publishDir -File -Recurse
    foreach ($f in $localFiles) {
        $rel = $f.FullName.Substring($publishDir.Length).TrimStart('\','/').Replace('\','/')
        $key = $rel.ToLowerInvariant()
        $force = $FullSync -or ($alwaysSendPrefixes -contains $key)
        $sameSize = $remoteSizes.ContainsKey($key) -and ($remoteSizes[$key] -eq $f.Length)
        if ($force -or -not $sameSize) {
            $toSend.Add($rel)
            $totalBytes += $f.Length
        }
    }

    $rawMb = [Math]::Round($totalBytes / 1MB, 2)
    Write-Host ("    Fichiers a envoyer : {0} / {1} ({2} Mo avant compression)" -f $toSend.Count, $localFiles.Count, $rawMb) -ForegroundColor DarkCyan

    Write-Host "==> 4/5 Compression et transfert vers ${TabletUser}@${TabletHost}..." -ForegroundColor Cyan
    [IO.File]::WriteAllLines($tmpFileList, $toSend, (New-Object System.Text.UTF8Encoding($false)))
    & tar -C $publishDir -czf $tmpArchive -T $tmpFileList
    if ($LASTEXITCODE -ne 0) { throw "Echec de la creation de l'archive tar.gz." }
    $archMb = [Math]::Round((Get-Item $tmpArchive).Length / 1MB, 2)
    Write-Host ("    Archive : {0} Mo (limite SCP : {1} kbit/s)" -f $archMb, $BandwidthLimitKbps) -ForegroundColor DarkCyan

    $scpOpts = @("-l", "$BandwidthLimitKbps") + $sshOpts
    & scp @scpOpts $tmpArchive "${TabletUser}@${TabletHost}:${remoteRootPosix}/musetablet-sync.tar.gz"
    if ($LASTEXITCODE -ne 0) { throw "Echec du transfert SCP (tablette en veille ?)." }

    Write-Host "==> 5/5 Extraction, regeneration guide.md et redemarrage sur la tablette..." -ForegroundColor Cyan
    $autoFlag = if ($ConfigureAutostart) { '$true' } else { '$false' }
    $remote = @"
`$ProgressPreference = 'SilentlyContinue'
`$ErrorActionPreference = 'Continue'
`$root = '$remoteRoot'
`$archive = Join-Path `$root 'musetablet-sync.tar.gz'
`$staging = Join-Path `$root '.staging'
if (Test-Path `$staging) { Remove-Item -Recurse -Force `$staging }
New-Item -ItemType Directory -Path `$staging -Force | Out-Null
& tar -xzf `$archive -C `$staging
if (`$LASTEXITCODE -ne 0) { Write-Error "tar extract failed (`$LASTEXITCODE)"; exit 1 }
Remove-Item -Force -ErrorAction SilentlyContinue `$archive

`$procs = Get-Process -Name MuseTablet -ErrorAction SilentlyContinue
if (`$procs) {
    foreach (`$p in `$procs) { `$null = `$p.CloseMainWindow() }
    Start-Sleep -Seconds 2
    Get-Process -Name MuseTablet -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

Copy-Item -Path (Join-Path `$staging '*') -Destination `$root -Recurse -Force
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue `$staging

`$exe = Join-Path `$root 'MuseTablet.exe'
`$dataDir = Join-Path `$env:LOCALAPPDATA 'MuseTablet'
Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path `$dataDir 'guide.md')
`$logFile = Join-Path `$dataDir 'muse.log'
if (Test-Path `$logFile) { Move-Item -Force `$logFile (Join-Path `$dataDir 'muse.prev.log') }

if ($autoFlag) {
    `$wsh = New-Object -ComObject WScript.Shell
    `$startupDir = [Environment]::GetFolderPath('Startup')
    `$desktopDir = [Environment]::GetFolderPath('Desktop')
    Get-ChildItem -Path `$startupDir -Filter '*TabletApp*' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'TabletApp' -ErrorAction SilentlyContinue
    foreach (`$lnkPath in @((Join-Path `$startupDir 'MuseTablet.lnk'), (Join-Path `$desktopDir 'Patate (MuseTablet).lnk'))) {
        `$sc = `$wsh.CreateShortcut(`$lnkPath)
        `$sc.TargetPath = `$exe
        `$sc.WorkingDirectory = `$root
        `$sc.Description = 'Patate — MuseTablet'
        `$sc.Save()
    }
    Write-Output "AUTOSTART=CONFIGURED"
}

`$action = New-ScheduledTaskAction -Execute `$exe -WorkingDirectory `$root
`$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'MuseTabletLaunchOnce' -Action `$action -Settings `$settings -User '${TabletUser}' -Force | Out-Null
Start-ScheduledTask -TaskName 'MuseTabletLaunchOnce'
Start-Sleep -Seconds 16
Unregister-ScheduledTask -TaskName 'MuseTabletLaunchOnce' -Confirm:`$false -ErrorAction SilentlyContinue

`$running = Get-Process -Name MuseTablet -ErrorAction SilentlyContinue
if (`$running) { Write-Output "STATUS=RUNNING PID=`$(`$running[0].Id)" } else { Write-Output "STATUS=NOT_RUNNING" }
`$g = Get-Item (Join-Path `$dataDir 'guide.md') -ErrorAction SilentlyContinue
if (`$g) { Write-Output "GUIDE_BYTES=`$(`$g.Length)" }
`$log = Join-Path `$dataDir 'muse.log'
if (Test-Path `$log) { Get-Content `$log -Tail 15 }
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($remote))
    & ssh @sshOpts "${TabletUser}@${TabletHost}" "powershell -NoProfile -NonInteractive -EncodedCommand $encoded"
    if ($LASTEXITCODE -ne 0) { throw "Erreur SSH lors du redemarrage sur la tablette." }

    Write-Host "Deploiement incremental termine !" -ForegroundColor Green
}
finally {
    Remove-Item -Force -ErrorAction SilentlyContinue $tmpArchive, $tmpFileList
    Pop-Location
}
