# Tablette Dell Venue 8 Pro — accès SSH (MuseTablet)

> Réaligné sur **MuseTablet** le 24 déc. 2026 (l'ancienne fiche visait
> `TabletApp` en `192.168.0.34` ; l'app actuelle est MuseTablet).

- Hôte : **192.168.0.52** par défaut (DHCP, peut changer — hostname `DESKTOP-T1C6RA8`), user : `mathi`
- Clé : `C:\Users\mathias\.ssh\id_robot_ed25519` (Ed25519, sans passphrase), publique installée côté tablette
- Base : `ssh -o BatchMode=yes -o ConnectTimeout=10 -i C:\Users\mathias\.ssh\id_robot_ed25519 mathi@192.168.0.52 '<commande>'`
- Shell distant : PowerShell 5.1 (sshd en démarrage auto, configuré par `Install-TabletSsh.ps1`)

## Règles SSH (pièges constatés, toujours valides)

- Jamais de guillemets doubles dans la commande **transmise** (mangés en transit). En bash local,
  envelopper avec des doubles et ne mettre que des simples à l'intérieur :
  `ssh ... "Get-HotFix -Id 'KB890830'"`.
- Pas de `&&` (PS 5.1). Commandes simples, une par connexion.
- `query`/`qwinsta` absents → sessions via `(Get-Process X).SessionId`.
- `P:` n'existe pas en session SSH ; NAS en UNC `\\nas\data\Personal_Bot` (flux Muse : `MuseMaj`).
- `Get-HotFix` ne voit ni KB2267602 (Defender) ni KB890830 (MSRT) : vérifier via
  `(New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher().Search('IsInstalled=0').Updates`.
- **Ne jamais installer les pilotes Intel optionnels via Windows Update**
  (brick tactile/boutons du 2026-11-22, voir [tablette-panne-2026-11-23.md](tablette-panne-2026-11-23.md)).

## Repères MuseTablet

- App déployée en SSH : `C:\Users\mathi\MuseTablet\MuseTablet.exe` ; cible Velopack : `%LOCALAPPDATA%\MuseTablet\MuseTablet.exe` (via `P:\MuseMaj\Setup.exe`)
- État/conf locale : `%LOCALAPPDATA%\MuseTablet\` (`pairing.json`, `identity.json`, `sdk_token`, `guide.md`, `audio-prefs.json`, `spotify.json`, `routines.json`, `inbox.json`) — **secrets à ne jamais commiter ni copier sur le PC**
- Logs : `%LOCALAPPDATA%\MuseTablet\muse.log` (principal) et `muse-agent-trace.log` (événements agent) ; tampon wake word dans `wake-debug\`
- Déployer : `.\Deploy-MuseTablet.ps1` depuis le PC (tests + publish + copie SSH) ; publier une MAJ : `.\Publier-MuseMaj.ps1 -Version x.y.z`
- Builds : `win-x86` single-file. Règles : jamais commit/push/deploy/merge sans ordre explicite.
