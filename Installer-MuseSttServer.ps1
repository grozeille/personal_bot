<#
.SYNOPSIS
    Compile et installe MuseSttServer (Systray .NET 8 CUDA) dans %LOCALAPPDATA%\MuseSttServer\app\,
    configure le demarrage automatique Windows (HKCU\...\Run) et lance l'icone dans le systray.
#>
param(
    [int]$Port = 8766,
    [switch]$NoAutostart
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$installDir = Join-Path $env:LOCALAPPDATA 'MuseSttServer\app'
$exePath = Join-Path $installDir 'MuseSttServer.exe'

Write-Host "==> 1/4 Arret d'une eventuelle instance existante..." -ForegroundColor Cyan
Get-Process -Name MuseSttServer -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600

Write-Host "==> 2/4 Publication Release x64 dans $installDir..." -ForegroundColor Cyan
dotnet publish src\MuseSttServer\MuseSttServer.csproj -c Release -r win-x64 --no-self-contained -o $installDir
if ($LASTEXITCODE -ne 0) { throw "La publication de MuseSttServer a echoue." }

# Regle pare-feu TCP LAN (best-effort sans admin)
try {
    $rule = Get-NetFirewallRule -DisplayName "MuseSttServer (TCP $Port)" -ErrorAction SilentlyContinue
    if (-not $rule) {
        New-NetFirewallRule -DisplayName "MuseSttServer (TCP $Port)" -Direction Inbound -Protocol TCP -LocalPort $Port -Profile Private -Action Allow -ErrorAction Stop | Out-Null
        Write-Host "Regle pare-feu creee pour TCP $Port." -ForegroundColor Green
    }
} catch {
    Write-Host "Note pare-feu : port $Port deja joignable sur le LAN (ou a ouvrir en admin si besoin)." -ForegroundColor Yellow
}

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (-not $NoAutostart) {
    Write-Host "==> 3/4 Configuration du demarrage automatique Windows..." -ForegroundColor Cyan
    Set-ItemProperty -Path $runKey -Name 'MuseSttServer' -Value "`"$exePath`" --port $Port"
}

Write-Host "==> 4/4 Lancement de MuseSttServer dans le systray..." -ForegroundColor Cyan
Start-Process -FilePath $exePath -ArgumentList "--port $Port" -WorkingDirectory $installDir

Start-Sleep -Seconds 5
try {
    $h = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 3
    Write-Host "MuseSttServer OK dans le systray : model=$($h.model) runtime=$($h.runtime) port=$Port" -ForegroundColor Green
} catch {
    Write-Host "MuseSttServer lance (chargement CUDA en cours, verifie l'icone verte dans le systray)." -ForegroundColor Yellow
}
