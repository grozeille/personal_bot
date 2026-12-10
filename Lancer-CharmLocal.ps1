<#
.SYNOPSIS
  Lance l'environnement complet « Muse Charm » en local (127.0.0.1) en une seule commande.

.DESCRIPTION
  Démarre et coordonne :
  1. LocalVoiceServer (:8765 — voix temps réel + bus proactif /charm/events + REST /charm/*)
  2. CharmAvatarServer (Godot 4.4, TCP :9060 + streaming H.264 NVENC plein cadre sur UDP :9061)
  3. TabletApp (--charm 127.0.0.1 --face-size 1280x800, décodeur matériel D3D11VA + repli 2D)

  Raccourcis clavier dev dans TabletApp :
    F3  HUD Debug (FPS écran/vidéo, latence décode ms, D3D11VA, capteurs, TCP/WS)
    F6  Simuler secousse (shake -> dizzy)
    F7  Simuler retournement face contre table (flip -> veille 10 FPS)
    F8  Simuler branchement / débranchement chargeur
    F9  Déclencher un ping proactif (badge cloche + lecture au tap)
    D   Démarrer / arrêter la discussion vocale

.EXAMPLE
  .\Lancer-CharmLocal.ps1
  .\Lancer-CharmLocal.ps1 -StreamWidth 1280 -StreamHeight 800 -DebugHud
#>
[CmdletBinding()]
param(
  [int]$StreamWidth = 960,
  [int]$StreamHeight = 600,
  [int]$StreamFps = 60,
  [string]$FaceSize = '1280x800',
  [string]$GodotExe = 'C:\Users\mathias\bin\godot.exe',
  [switch]$NoVoiceServer,
  [switch]$NoAvatarServer,
  [switch]$DebugHud
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSCommandPath

$voiceProc = $null
$godotProc = $null

try {
  Write-Host '=== Muse Charm — Lancement Local (127.0.0.1) ===' -ForegroundColor Cyan

  if (-not $NoVoiceServer) {
    Write-Host '1/3 Compilation & démarrage de LocalVoiceServer (:8765)...' -ForegroundColor Yellow
    $voiceProj = Join-Path $repo 'src\LocalVoiceServer\LocalVoiceServer.csproj'
    dotnet build $voiceProj -c Debug --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Échec build LocalVoiceServer ($LASTEXITCODE)." }

    $voiceExe = Join-Path $repo 'src\LocalVoiceServer\bin\Debug\net8.0-windows\LocalVoiceServer.exe'
    $voicePsi = [System.Diagnostics.ProcessStartInfo]::new($voiceExe)
    $voicePsi.WorkingDirectory = Join-Path $repo 'src\LocalVoiceServer'
    $voicePsi.UseShellExecute = $false
    $voicePsi.Environment['Charm__AvatarControlHost'] = '127.0.0.1'
    $voicePsi.Environment['Charm__AvatarControlPort'] = '9060'
    $voiceProc = [System.Diagnostics.Process]::Start($voicePsi)
    Write-Host "    LocalVoiceServer démarré (PID $($voiceProc.Id))"
  }

  if (-not $NoAvatarServer) {
    if (-not (Test-Path $GodotExe)) {
      throw "Godot introuvable : $GodotExe (passe -GodotExe <chemin> ou -NoAvatarServer)."
    }
    Write-Host "2/3 Démarrage de CharmAvatarServer Godot 4.4 (TCP :9060, NVENC ${StreamWidth}x${StreamHeight}@${StreamFps} -> UDP :9061)..." -ForegroundColor Yellow
    $godotArgs = @(
      '--path', (Join-Path $repo 'src\CharmAvatarServer'),
      '--',
      '--tablet-ip=127.0.0.1',
      "--width=$StreamWidth",
      "--height=$StreamHeight",
      "--fps=$StreamFps"
    )
    $godotProc = Start-Process -FilePath $GodotExe -ArgumentList $godotArgs -PassThru
    Write-Host "    CharmAvatarServer démarré (PID $($godotProc.Id))"
  }

  Start-Sleep -Seconds 2

  Write-Host "3/3 Lancement de TabletApp (--charm 127.0.0.1 --face-size $FaceSize)..." -ForegroundColor Green
  $tabletProj = Join-Path $repo 'src\TabletApp\TabletApp.csproj'
  dotnet build $tabletProj -c Debug --nologo | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "Échec build TabletApp ($LASTEXITCODE)." }

  $tabletExe = Join-Path $repo 'src\TabletApp\bin\Debug\net8.0-windows10.0.19041.0\win-x86\TabletApp.exe'
  $tabletArgs = @('--charm', '127.0.0.1', '--face-size', $FaceSize)
  if ($DebugHud) { $tabletArgs += '--debug-hud' }

  $prevLive = $env:LIVE_ENDPOINT
  $env:LIVE_ENDPOINT = 'ws://127.0.0.1:8765'
  try {
    & $tabletExe @tabletArgs
  } finally {
    $env:LIVE_ENDPOINT = $prevLive
  }
} finally {
  Write-Host 'Arrêt des serveurs locaux Muse Charm...' -ForegroundColor DarkGray
  if ($godotProc -and -not $godotProc.HasExited) {
    Stop-Process -Id $godotProc.Id -Force -ErrorAction SilentlyContinue
  }
  if ($voiceProc -and -not $voiceProc.HasExited) {
    Stop-Process -Id $voiceProc.Id -Force -ErrorAction SilentlyContinue
  }
}
