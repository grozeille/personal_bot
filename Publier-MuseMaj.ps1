<#
.SYNOPSIS
  Publie une mise à jour MuseTablet sur le NAS via Velopack.

.DESCRIPTION
  1. dotnet test MuseTablet (sauf -SkipTests),
  2. dotnet publish de MuseTablet (win-x86 auto-contenu),
  3. vpk pack (nupkg + releases.win.json),
  4. copie vers le dossier source surveillé par la tablette (P:\MuseMaj).

  La tablette détecte la maj sous 5 min (ou touche le bouton MAJ du panneau
  Paramètres) et l'installe au tap avec redémarrage auto.
  Première install : lancer P:\MuseMaj\Setup.exe une fois sur la tablette,
  puis repointer le raccourci de démarrage vers %LOCALAPPDATA%\MuseTablet\MuseTablet.exe.

.EXAMPLE
  .\Publier-MuseMaj.ps1 -Version 1.0.0
#>
[CmdletBinding()]
param(
  # Version Velopack (doit augmenter à chaque publication, ex. 1.0.1).
  [Parameter(Mandatory)]
  [string]$Version,

  # Dossier source Velopack sur le NAS (même chemin sur PC et tablette).
  [string]$Source = 'P:\MuseMaj',

  # Identifiant applicatif Velopack (stable dans le temps).
  [string]$AppId = 'MuseTablet',

  # Ignore dotnet test avant la publication.
  [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'

$vpk = Get-Command vpk -ErrorAction SilentlyContinue
if (-not $vpk) {
  Write-Host 'Outil vpk introuvable, installation via dotnet tool...'
  dotnet tool install -g vpk
  $vpk = Get-Command vpk -ErrorAction Stop
}

$repo = Split-Path -Parent $PSCommandPath
$publishDir = Join-Path ([IO.Path]::GetTempPath()) "muse-publish\$Version"
$releasesDir = Join-Path ([IO.Path]::GetTempPath()) "muse-releases\$Version"
Remove-Item $publishDir, $releasesDir -Recurse -Force -ErrorAction SilentlyContinue

if (-not $SkipTests) {
  Write-Host '0/3 tests MuseTablet...'
  dotnet test (Join-Path $repo 'tests\MuseTablet.Tests\MuseTablet.Tests.csproj') -c Release
  if ($LASTEXITCODE -ne 0) { throw "dotnet test a échoué ($LASTEXITCODE)." }
}

Write-Host "1/3 publish $Version..."
dotnet publish (Join-Path $repo 'src\MuseTablet\MuseTablet.csproj') `
  -c Release -r win-x86 --self-contained -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish a échoué ($LASTEXITCODE)." }

Write-Host '2/3 vpk pack...'
& $vpk.Source pack -u $AppId -v $Version -p $publishDir -e MuseTablet.exe -o $releasesDir
if ($LASTEXITCODE -ne 0) { throw "vpk pack a échoué ($LASTEXITCODE)." }

Write-Host "3/3 copie vers $Source..."
New-Item -ItemType Directory $Source -Force | Out-Null
Copy-Item (Join-Path $releasesDir '*') $Source -Force

$index = Join-Path $Source 'releases.win.json'
if (-not (Test-Path $index)) { throw "Index introuvable après copie : $index" }
Write-Host "OK : $Version publiée. Index : $index"
Write-Host 'Sur la tablette : panneau Paramètres (engrenage) sous 5 min, bouton MAJ pour installer.'
