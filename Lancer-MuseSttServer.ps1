param(
    [int]$Port = 8766
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# Ouvre le port TCP LAN sur le profil Privé (sans erreur si non-admin / déjà présent)
try {
    $rule = Get-NetFirewallRule -DisplayName "MuseSttServer (TCP $Port)" -ErrorAction SilentlyContinue
    if (-not $rule) {
        New-NetFirewallRule -DisplayName "MuseSttServer (TCP $Port)" -Direction Inbound -Protocol TCP -LocalPort $Port -Profile Private -Action Allow -ErrorAction Stop | Out-Null
        Write-Host "Regle pare-feu creee pour TCP $Port (reseau prive)." -ForegroundColor Green
    }
} catch {
    Write-Host "Note pare-feu : execute une fois en administrateur si la tablette ne peut pas joindre le port $Port." -ForegroundColor Yellow
}

Write-Host "Demarrage de MuseSttServer (.NET 8 CUDA) sur le port $Port..." -ForegroundColor Cyan
dotnet run --project src\MuseSttServer\MuseSttServer.csproj -c Release -- --port $Port
