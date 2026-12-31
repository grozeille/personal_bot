# Tablette : connexion, déploiement, auto-update (MuseTablet)

> Réaligné sur **MuseTablet (« Patate »)** le 24 déc. 2026. L'ancienne
> version décrite ici (`TabletApp`, `P:\RobotMaj`, IP `.34`) est archivée
> sur la branche `old_version`. Référence complète :
> [architecture et suivi](muse-tablet-architecture-et-suivi.md),
> [guide d'utilisation](muse-tablet-guide-utilisation.md).

Dell Venue 8 Pro 5830 (`DESKTOP-T1C6RA8`, Win10 Home 22H2 32-bit, `win-x86`),
IP par défaut **192.168.0.52** (DHCP : peut changer, cf. `Deploy-MuseTablet.ps1`
param `TabletHost`), app en kiosque plein écran. Sortie sans clavier :
double-tap `×` en haut à gauche (confirmation, évite les fermetures accidentelles).

## Connexion SSH

- `ssh -i ~/.ssh/id_robot_ed25519 mathi@192.168.0.52`
- Installation (une fois, sur la tablette, PowerShell **admin**) :
  `powershell -ExecutionPolicy Bypass -File P:\MuseMaj\Install-TabletSsh.ps1`
  (ou [Install-TabletSsh.ps1](../Install-TabletSsh.ps1) depuis le dépôt) —
  installe OpenSSH Server, ouvre le port 22, pose la clé publique.
- À distance : PowerShell 5.1, guillemets simples, pas de `&&` (détails et
  pièges dans [tablette-ssh.md](tablette-ssh.md)).
- Le jeton SSH est filtré (pas d'admin distant) : les actions admin se
  font à la main sur la tablette. **Ne JAMAIS installer les pilotes Intel
  optionnels via Windows Update** (brick tactile/boutons du 2026-11-22,
  voir [tablette-panne-2026-11-23.md](tablette-panne-2026-11-23.md)).

## Déployer (depuis le PC)

```powershell
.\Deploy-MuseTablet.ps1   # tests + publish win-x86 + copie SSH + redémarrage
```

Le script lance `dotnet test` d'abord et **échoue si la suite est rouge**
(suite verte 104/104 depuis le correctif guide/test du 24 déc. 2026, voir
§6.1 du doc de suivi) ; `-SkipTests` pour passer outre en connaissance de
cause. Déploiement direct dans
`C:\Users\mathi\MuseTablet\MuseTablet.exe` + autostart (`MuseTablet.lnk`).

## Auto-update (Velopack)

```powershell
.\Publier-MuseMaj.ps1 -Version 1.0.X   # version strictement croissante
```

1. `dotnet test` (sauf `-SkipTests`), 2. `dotnet publish` win-x86 auto-contenu,
   3. `vpk pack`, 4. copie vers `P:\MuseMaj` (= `\\nas\data\Personal_Bot\MuseMaj`,
   même chemin sur PC et tablette côté app, onglet Paramètres → Audio → MAJ).
- Première installation : lancer une fois `P:\MuseMaj\Setup.exe` sur la
  tablette, puis repointer le raccourci vers
  `%LOCALAPPDATA%\MuseTablet\MuseTablet.exe`, ensuite tout est autonome.
- Vérification silencieuse toutes les 5 min (`MuseUpdater`) ; NAS hors-ligne
  = silencieux, paquet corrompu = refusé. Ne pas confondre avec
  `P:\RobotMaj` (flux de l'ancienne `TabletApp`, abandonné).

## État local de l'app (tablette)

`%LOCALAPPDATA%\MuseTablet\` : `pairing.json` / `identity.json` / `sdk_token`
(**secrets**), `guide.md`, `audio-prefs.json`, `spotify.json` (**secret**),
`routines.json`, `inbox.json`, `muse.log`, `muse-agent-trace.log`.
Ne jamais lancer une copie du `pairing.json` de la tablette sur le PC
(`refresh_token` Muse à usage unique).
