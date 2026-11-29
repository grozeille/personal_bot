# Régénère docs/wiki/wiki-data.js à partir de tous les fichiers Markdown/texte du wiki
# pour que docs/wiki/viewer.html fonctionne 100 % offline en file:/// sans CORS.
$ErrorActionPreference = 'Stop'
$wikiDir = Split-Path -Parent $MyInvocation.MyCommand.Path

$orderedFiles = @(
    @{ id = 'INDEX.md';                     title = 'Accueil';                       group = 'Général' },
    @{ id = '00-architecture-globale.md';   title = '00 — Architecture globale';     group = 'Architecture' },
    @{ id = '01-ecoute-et-stt.md';          title = '01 — Écoute & STT (Ears)';      group = 'Serveur vocal' },
    @{ id = '02-cerveau-llm-et-tools.md';   title = '02 — Cerveau, LLM & Tools';     group = 'Serveur vocal' },
    @{ id = '03-voix-et-tts.md';            title = '03 — Voix & TTS (Mouth)';       group = 'Serveur vocal' },
    @{ id = '04-tablet-app.md';             title = '04 — TabletApp';                group = 'Tablette & Jeux' },
    @{ id = '05-jeu-uno.md';                title = '05 — Moteur de jeu Uno';        group = 'Tablette & Jeux' },
    @{ id = '06-mouvements-et-simulateur.md'; title = '06 — Mouvements & Simulateur'; group = 'Matériel & 3D' },
    @{ id = '07-config-tests-debug.md';     title = '07 — Config, Tests & Debug';    group = 'Opérations' },
    @{ id = 'llms.txt';                     title = 'llms.txt (Index IA)';           group = 'Général' }
)

$pages = @()
foreach ($entry in $orderedFiles) {
    $fullPath = Join-Path $wikiDir $entry.id
    if (Test-Path $fullPath) {
        $content = [System.IO.File]::ReadAllText($fullPath, [System.Text.UTF8Encoding]::new($false))
        $pages += [PSCustomObject]@{
            id      = [string]$entry.id
            title   = [string]$entry.title
            group   = [string]$entry.group
            content = [string]$content
        }
    }
}

$json = $pages | ConvertTo-Json -Depth 4
$outPath = Join-Path $wikiDir 'wiki-data.js'
$banner = "// Généré automatiquement par build-viewer-data.ps1 ($(Get-Date -Format 'yyyy-MM-dd HH:mm'))`nwindow.WIKI_PAGES = "
[System.IO.File]::WriteAllText($outPath, $banner + $json + ";`n", [System.Text.UTF8Encoding]::new($false))
Write-Host "wiki-data.js généré ($($pages.Count) pages) -> $outPath"
