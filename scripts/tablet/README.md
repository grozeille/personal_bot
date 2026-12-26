# Scripts de configuration & récupération — Tablette Patate (Dell Venue 8 Pro)

Ce dossier regroupe **tous** les scripts à réexécuter sur la tablette (Windows 10 Home 22H2 32-bit, 2 Go RAM, Atom Z3745D) après un formatage.

> [!CAUTION]
> **Ne JAMAIS installer les pilotes Intel optionnels via Windows Update** (risque de brick tactile/boutons constaté le 2026-11-22 — voir [tablette-panne-2026-11-23.md](../../docs/tablette-panne-2026-11-23.md)). Utiliser `Hide-Intel.ps1` si Windows Update en propose.

## Contenu

| Fichier | Rôle | Destination sur la tablette | Tâche planifiée |
|---|---|---|---|
| [Setup-Tablet.ps1](Setup-Tablet.ps1) | Orchestrateur tout-en-un (SSH + optimisation Windows + tâches + autostart) | Exécuté une fois | — |
| [Optimize-TabletWindows.ps1](Optimize-TabletWindows.ps1) | Désactive Copilot (9 procs), OneDrive (2 procs + 3 tâches), `DiagTrack`, `SysMain`, `WSearch`, `MapsBroker`, `OneSyncSvc`, `DoSvc` ; ajoute les exclusions Defender sur `MuseTablet` ; désactive la veille / extinction écran (`powercfg`) | Exécuté une fois (réversible) | — |
| [Install-TabletTasks.ps1](Install-TabletTasks.ps1) | Copie les 3 scripts ci-dessous, enregistre les 4 tâches planifiées et crée `MuseTablet.lnk` dans le dossier Démarrage | Exécuté une fois | — |
| [wifi-watchdog.ps1](wifi-watchdog.ps1) | Ping la passerelle (`192.168.0.1`) et redémarre l'adaptateur `Wi-Fi` (`Restart-NetAdapter`, puis repli `netsh`) si hors ligne. Log : `%LOCALAPPDATA%\MuseTablet\wifi-watchdog.log` | `C:\Users\mathi\MuseTablet\wifi-watchdog.ps1` | `MuseWifiWatchdog` (`SYSTEM`, toutes les 2 min) |
| [Hide-Intel.ps1](Hide-Intel.ps1) | Masque les mises à jour `Intel*` proposées par Windows Update (log : `C:\Users\mathi\hide-result.txt`) | `C:\Hide-Intel.ps1` | `HideIntel` (admin, à la demande) |
| [screenshot.ps1](screenshot.ps1) | Capture d'écran interactive (DPI-aware) vers `%LOCALAPPDATA%\MuseTablet\screenshot.png` | `%LOCALAPPDATA%\MuseTablet\screenshot.ps1` | `MuseTabletScreenshot` (session interactive, à la demande) |
| *(à la racine)* [Install-TabletSsh.ps1](../../Install-TabletSsh.ps1) | Installe OpenSSH Server, force PowerShell par défaut, ouvre le port 22 et installe la clé publique `id_robot_ed25519.pub` | Exécuté une fois | Service `sshd` (`Automatic`) |

> Note : l'ancienne tâche `RobotFace` (`TabletApp.exe`) est obsolète et n'est volontairement **plus** recréée.

## Procédure complète après formatage

1. **Copier** le dossier `scripts/tablet/` (ainsi que `Install-TabletSsh.ps1` et la clé publique `id_robot_ed25519.pub` depuis le PC `~/.ssh/id_robot_ed25519.pub`) sur la tablette (ex. via clé USB ou `P:\RobotSetup`).
2. **Ouvrir PowerShell en ADMINISTRATEUR sur la tablette** et exécuter :
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\Setup-Tablet.ps1 -SshKeyPath .\id_robot_ed25519.pub
   ```
   *(Options utiles : `-SkipSsh`, `-SkipOptimize`, `-SkipTasks`.)*
3. **Déployer `MuseTablet` depuis le PC** :
   ```powershell
   .\Deploy-MuseTablet.ps1 -TabletHost <IP_DE_LA_TABLETTE>
   ```
   Voir [docs/tablette.md](../../docs/tablette.md) et [docs/tablette-ssh.md](../../docs/tablette-ssh.md).
4. **Masquer les pilotes Intel** si Windows Update en propose :
   ```powershell
   Start-ScheduledTask -TaskName HideIntel
   ```
5. **Premier lancement** : appairer la tablette depuis l'écran d'accueil. Ne jamais copier un `pairing.json` depuis le PC (`refresh_token` Muse à usage unique).

## Déclenchement manuel des tâches utiles

```powershell
# Réinitialiser l'audio Intel SST / WinMM
Start-ScheduledTask -TaskName MuseTabletResetAudio

# Prendre une capture d'écran de la session interactive
Start-ScheduledTask -TaskName MuseTabletScreenshot

# Tester le masquage des mises à jour Intel
Start-ScheduledTask -TaskName HideIntel
```

## Remarques techniques

- **`DoSvc` (Delivery Optimization)** : `Optimize-TabletWindows.ps1` l'arrête, mais Windows peut protéger son `StartType` en `Automatic`.
- **Windows Defender** : reste **actif** ; seules les exclusions `MuseTablet.exe`, `C:\Users\mathi\MuseTablet` et `%LOCALAPPDATA%\MuseTablet` sont ajoutées pour éviter les scans continus sur les WAV, DLL et le cache WebView2.
- **Économies RAM mesurées** (25 déc. 2026) : passage de **`331,4 Mo` libres** à **`435,3 Mo` libres** après nettoyage à chaud (vs `163,4 Mo` libres / 91,5 % utilisés pendant Boukili avant nettoyage).
