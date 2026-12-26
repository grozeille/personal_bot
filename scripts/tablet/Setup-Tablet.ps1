<#
.SYNOPSIS
  Script tout-en-un pour reconfigurer une tablette Dell Venue 8 Pro fraichement
  formatee pour Patate (MuseTablet).
.DESCRIPTION
  A executer SUR LA TABLETTE en PowerShell ADMINISTRATEUR :
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Setup-Tablet.ps1
  Etapes executees :
    1. SSH OpenSSH Server (si Install-TabletSsh.ps1 + id_robot_ed25519.pub sont presents)
    2. Allegement Windows (Copilot, OneDrive, services, exclusions Defender, powercfg)
    3. Copie des scripts utilitaires, taches planifiees & raccourci MuseTablet.lnk
  Ne lance PAS Hide-Intel.ps1 automatiquement (a lancer manuellement si Windows Update
  propose des pilotes Intel optionnels : voir docs/tablette-panne-2026-11-23.md).
#>
[CmdletBinding()]
param(
    [switch]$SkipSsh,
    [switch]$SkipOptimize,
    [switch]$SkipTasks,
    [string]$SshKeyPath = ''
)

$ErrorActionPreference = 'Stop'
$here = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Relance ce script dans un PowerShell ADMINISTRATEUR."
    exit 1
}

if (-not $SkipSsh) {
    $sshScript = Join-Path $here '..\..\Install-TabletSsh.ps1'
    if (-not (Test-Path $sshScript)) {
        $sshScript = Join-Path $here 'Install-TabletSsh.ps1'
    }
    if (Test-Path $sshScript) {
        Write-Host '=== ETAPE 1/3 : OpenSSH Server ==='
        $keyArg = $SshKeyPath
        if ([string]::IsNullOrWhiteSpace($keyArg)) {
            $candidate = Join-Path $here 'id_robot_ed25519.pub'
            if (Test-Path $candidate) { $keyArg = $candidate }
        }
        if (-not [string]::IsNullOrWhiteSpace($keyArg) -and (Test-Path $keyArg)) {
            & $sshScript -KeyPath $keyArg
        } else {
            Write-Warning "Cle publique id_robot_ed25519.pub introuvable a cote du script -> etape SSH ignoree (passe -SshKeyPath)."
        }
    } else {
        Write-Warning "Install-TabletSsh.ps1 introuvable -> etape SSH ignoree."
    }
}

if (-not $SkipOptimize) {
    Write-Host '=== ETAPE 2/3 : Allegement Windows & Defender & alimentation ==='
    & (Join-Path $here 'Optimize-TabletWindows.ps1')
}

if (-not $SkipTasks) {
    Write-Host '=== ETAPE 3/3 : Scripts utilitaires, taches planifiees & autostart ==='
    & (Join-Path $here 'Install-TabletTasks.ps1')
}

Write-Host ''
Write-Host 'Setup tablette termine !'
Write-Host 'Etapes suivantes :'
Write-Host '  1. Depuis le PC : .\Deploy-MuseTablet.ps1 -TabletHost <IP>'
Write-Host '  2. Ne JAMAIS installer les pilotes Intel optionnels dans Windows Update (lancer C:\Hide-Intel.ps1 si besoin).'
Write-Host '  3. Appairer MuseTablet au premier lancement (NE PAS copier un vieux pairing.json du PC).'
