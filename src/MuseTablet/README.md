# MuseTablet — Client Windows natif (`win-x86`) pour Meta Muse (« Patate »)

Client autonome C#/.NET 8 (`win-x86`, single-file, **zéro Python sur la tablette**) implémentant nativement le protocole open-source [`facebookincubator/muse-gadget-sdk`](https://github.com/facebookincubator/muse-gadget-sdk) pour transformer une **Dell Venue 8 Pro** (Windows 10 32 bits, Intel Atom, 2 Go RAM) en compagnon vocal et tactile **Meta Muse** utilisant directement votre compte Muse personnel.

> Projet 100 % autonome (les anciens modules `TabletApp`, `LocalVoiceServer`, `CharmAvatarServer` et `TtsBench` ont été retirés de `main` et archivés sur la branche **`old_version`**).
>
> **Documentation complémentaire** :
> - [Architecture, décisions d'implantation (ADR) et suivi](../../docs/muse-tablet-architecture-et-suivi.md)
> - [Guide d'utilisation des fonctionnalités & invariants UX](../../docs/muse-tablet-guide-utilisation.md)

---

## Architecture synthétique

- **Transport & chiffrement 100 % natifs** (`Protocol/`) :
  - `X25519.cs`, `NoiseXX.cs`, `NoiseProto.cs`, `NoiseTransport.cs` : tunnel `Noise_XX_25519_AESGCM_SHA256` sur WebSocket (`wss://hatch.metaaivm.com/v1/noise`), sans DLL x64.
- **Session Meta Muse & outils locaux** (`Muse/`) :
  - `MuseCredentials.cs`, `MuseApiClient.cs`, `MuseNoiseSession.cs`, `MuseLiveLink.cs` : gestion `pairing.json`/`identity.json`/`sdk_token`, réveil auto VM (`502`/`SUSPENDED`), rotation proactive du token (12 h), session enfant isolée (« Patate ») et `guide.md` (≤ 4096 octets), suivi séparé `task.status` / `agent.status` et exposition de **43 outils locaux** (`MuseDeviceTools.cs`).
- **Voix, wake word & STT hybride** (`Muse/`) :
  - Micro 16 kHz unique continu (`MuseWakeWordListener.cs`), détection locale ONNX *« Hey Patate »* (`OpenWakeWordEngine.cs`) + gain adaptatif + collecteur 5 essais (`MuseWakeCollectorForm.cs`).
  - Chaîne STT 3 niveaux : serveur PC Whisper CUDA (`src/MuseSttServer/`) ↔ Meta Voice ASR (`MuseMetaAsrClient.cs` avec suivi quota) → fallback WAV natif `/chat/stream` + `/chat/subscribe` + `/voice/tts-stream` (`MuseVoiceNoteClient.cs`, pitch `1.28x`, fallback `VoiceRepeat` même voix).
  - Sélection speaker Stereo A2DP / micro interne persistée (`MuseAudioPrefs.cs`) et récupération audio 2 niveaux sans `.ps1` (`--reset-audio`).
- **Fonctionnalités connectées** (`Muse/`) :
  - **Spotify lecture seule** (`MuseSpotifyClient.cs`) : OAuth PKCE embarqué dans WebView2, API 2026 `/items`, onglet *Histoires*, pagination infinie, mode plein écran 30 s avec fondu, timer histoire 30 min, ducking conversationnel auto, volume persisté, playlists favorites locales.
  - **Navigation enfant & mini-apps** (`MuseWebAppOverlay.cs`, `MuseUrlSafetyFilter.cs`) : WebView2 préchauffé, proxy `musefs.musetablet.local`, filtre child-safe + blocage streaming vidéo, diagnostic `ui.get_logs`.
  - **Impression, Cast, Google TV, Routines & Inbox** : `MuseImagePrinter.cs` (couleur & coloriage N&B), `MuseChromecastClient.cs` (Cast v2 natif), `MuseAndroidTvAdbClient.cs` (ADB TCP/RSA pur .NET), `MuseRoutineStore.cs` (`schedule` / `tv_youtube`), `MuseInboxStore.cs`, `MuseHeadController.cs`.
- **Interface, capteurs & OTA** (`UI/`, `EveFace/`, `Skills/`, `Vision/`, `Uno/`, `Assets/`, `Muse/MuseUpdater.cs`) :
  - Visage EVE SkiaSharp à FPS adaptatif (`MuseCanvasRenderer.cs`, expressions dans `EveFace/` dont `Kawaii`, icône `.exe` `Assets/app.ico`), jeu de Uno natif (`Uno/`), bouton Spotify `♫` + onglet `Récent` paginé, pont vocal générique WebApp (`webapp.call_action` / `webapp.get_state`), garde batterie pour les servos (`MuseHeadController.cs`), humeur heureuse 10 min après repas/caca, retour auto au visage (10 min apps/Spotify en pause, 30 min images épinglées/Uno), panneau **Paramètres 4 onglets** (`Audio`, `STT`, `Routines`, `Spotify` — `MuseSettingsPanel.cs`), capteurs WinRT (`MuseTabletSensors.cs`), mises à jour OTA Velopack (`P:\MuseMaj`).

---

## Démarrage rapide (3 étapes)

### 1. Obtenir un jeton SDK Muse

1. Créez un jeton SDK (`mgst_...`) sur [https://gadgets.muse.ai/settings/sdk-tokens](https://gadgets.muse.ai/settings/sdk-tokens).
2. Dans l'app mobile **Meta Muse** : *Settings → Devices → Developer mode → Allow community devices*.

### 2. Appairage BLE unique via WSL2 (PC fixe)

```powershell
# Une seule fois (terminal Admin) :
winget install --exact dorssel.usbipd-win

# Appairage unique (~60 s) :
.\Appairer-MuseWsl.ps1 -SdkToken "mgst_VOTRE_TOKEN"
```

Copiez ensuite `identity.json`, `pairing.json` et `sdk_token` dans `%LOCALAPPDATA%\MuseTablet\` de la tablette. **Ne lancez jamais `MuseTablet.exe` sur le PC avec une copie du `pairing.json` de la tablette** (`refresh_token` à usage unique).

### 3. Tester, compiler et déployer sur la Dell (`win-x86`)

```powershell
# Exécuter les 104 tests unitaires (verts au 24 déc. 2026 — voir docs/muse-tablet-architecture-et-suivi.md §6.1) :
dotnet test tests\MuseTablet.Tests\MuseTablet.Tests.csproj -c Release

# Lancer en fenêtre dev sur PC :
dotnet run --project src\MuseTablet\MuseTablet.csproj -- --size 1280x800

# Build single-file win-x86 :
dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o .\publish-musetablet

# Déployer en SSH sur la Dell (compile, copie, redémarre) :
.\Deploy-MuseTablet.ps1

# Publier une mise à jour Velopack sur le NAS (P:\MuseMaj) :
.\Publier-MuseMaj.ps1 -Version 1.0.1
```

---

## Contrôles & options CLI

| Interaction / Touche | Action |
|---|---|
| *« Hey Patate »* ou **Tap court** / bouton **Parler** | Réveiller Patate, parler ou interrompre (met Spotify en pause auto) |
| **Glisser / tapoter** le visage | Caresser (`Love` + `wow`) / chatouiller (`Laugh` + `giggle`) |
| **Secouer la tablette** ou `F6` | Réaction `Dizzy` + `oops` |
| **Retourner face contre table** ou `F7` | Mode silencieux + `Sleep` |
| **Engrenage** (haut droite) ou voix *« montre les paramètres »* | Ouvrir le panneau Paramètres 4 onglets (`Audio`, `STT`, `Routines`, `Spotify`) |
| **Double-tap `×`** (haut gauche) ou `Échap` | Quitter l'application |
| `F8` (dev) | Simuler obscurité / lumière (`LightSensor`) |
| `F` / `V` (dev) | Plein écran ↔ fenêtré / changer de rendu avatar |

Options CLI principales (`Program.cs`) :
- `--info` : affiche le dossier d'état, le statut d'appairage et le `device_id` puis quitte.
- `--state-dir <chemin>` : surcharge `%LOCALAPPDATA%\MuseTablet`.
- `--vm-id <id>`, `--session-id <id>`, `--main-chat`, `--name <nom>` : cibles de session Muse.
- `--size 1280x800`, `--avatar` : options d'affichage dev.
- `--no-wake-word`, `--wake-threshold <float>`, `--test-wake`, `--wake-collect` : diagnostic et calibration wake word.
- `--stt-url <ws://...>` : URL du serveur `MuseSttServer` local.
- `--pitch <float>`, `--robot` : réglage du timbre vocal.
- `--reset-audio` : réinitialisation matérielle Intel SST / `Audiosrv` (utilisée par la tâche planifiée SYSTEM).
- `--update-source <chemin>` : surcharge le dépôt Velopack (`P:\MuseMaj` par défaut).

---

## Capteurs WinRT vérifiés sur la Dell Venue 8 Pro

Hub `HID\SMO91D0&COL01` (7 capteurs `PRESENT`) :

| Capteur WinRT | Usage actuel dans `MuseTablet` |
|---|---|
| `Accelerometer` | Secousse (`0.95 g` × 3 pics / 450 ms) → `Dizzy` + `oops` |
| `SimpleOrientationSensor` | Face contre table (`Facedown`) → `Sleep` + mode silencieux |
| `LightSensor` | Chambre sombre (`< 5 lux` pendant 12 s) → `Sleep` doux ; lumière (`≥ 15 lux`) → réveil `Happy` |
| `Gyrometer`, `Inclinometer`, `Compass`, `OrientationSensor` | Disponibles pour évolutions futures (tournis, boussole, mini-jeux) |
