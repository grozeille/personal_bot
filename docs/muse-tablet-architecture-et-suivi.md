# MuseTablet — Architecture, problèmes résolus et reste à faire

> Document de synthèse et de reprise pour la branche `grozeille/muse-charm` (état au commit `1d12ce6`, 11 décembre 2026).

## 1. Cible et périmètre

- **Appareil** : Dell Venue 8 Pro 5830 (`DESKTOP-T1C6RA8`, IP locale `192.168.0.52`, SSH `mathi@192.168.0.52`, clé `~/.ssh/id_robot_ed25519`), Windows 10 **32 bits (`win-x86`)**, Intel Atom Z3745D (4 cœurs), 2 Go RAM, Edge WebView2 `x86` installé, 7 capteurs WinRT (`HID\SMO91D0`), Bluetooth 4.0/BLE Central uniquement (`IsPeripheralRoleSupported=False`).
- **Exécutable** : `src/MuseTablet/MuseTablet.csproj` compilé en single-file autonome `win-x86` (`publish-musetablet/MuseTablet.exe`), déployé dans `C:\Users\mathi\MuseTablet\MuseTablet.exe`, autostart Windows configuré (`MuseTablet.lnk`) + raccourci Bureau `Patate (MuseTablet).lnk`.
- **Contrainte de repo** : `src/TabletApp/` et `src/LocalVoiceServer/` n'ont jamais été modifiés (réutilisation uniquement par `<Compile Include>` / `<EmbeddedResource>` dans `MuseTablet.csproj`).

---

## 2. Choix d'architecture retenus

### 2.1 Client natif Meta Muse 100 % C# (zéro Python / WSL sur la tablette)
- **Transport chiffré natif** (`src/MuseTablet/Protocol/` : `X25519`, `NoiseXX`, `NoiseProto`, `NoiseTransport`) : réimplémentation pure C# du tunnel `Noise_XX_25519_AESGCM_SHA256` sur WebSocket vers la VM Meta Muse (`wss://hatch.metaaivm.com/v1/noise`).
- **Appairage BLE** : comme la puce Bluetooth de la Dell ne supporte pas le rôle périphérique BLE, l'appairage initial se fait une seule fois depuis le PC via WSL (`Appairer-MuseWsl.ps1`), puis `pairing.json`, `identity.json` et `sdk_token` sont copiés dans `%LOCALAPPDATA%\MuseTablet\`.
- **Token rotatif** : ne jamais lancer `MuseTablet.exe` sur le PC avec une copie du `pairing.json` de la tablette (le `refresh_token` est à usage unique). `MuseApiClient` rafraîchit proactivement le token toutes les 12 h.
- **Session enfant isolée (« Patate »)** : discussion dédiée (`sideChatSessionId` déterministe) + règles strictes dans `MuseCredentialStore.DefaultGuideMarkdown` (≤ 4096 octets UTF-8) interdisant à Muse d'accéder aux emails, Google Calendar/Tasks/Drive et autres conversations, et imposant la personnalité Patate.

### 2.2 Pipeline vocal & wake word « Hey Patate » 100 % local
- **Micro 16 kHz unique et continu** (`MuseWakeWordListener.cs`) : un seul `WaveInEvent` 16 kHz mono ouvert en continu, avec routage purement logiciel (`ModeWakeWord` / `ModeRecording` / `ModeMuted`) pour éviter les erreurs WinMM `AlreadyAllocated` du pilote Intel SST.
- **Détection ONNX native** (`OpenWakeWordEngine.cs`) : pipeline `melspectrogram.onnx` → `embedding_model.onnx` → `hey_patate.onnx` (fenêtre glissante ~1,96 s évaluée toutes les 80 ms) avec gain doux `2.4x`, `threshold = 0.52`, `patience = 2` (2 trames consécutives).
- **Audit des déclenchements** : tampon circulaire RAM de 2,56 s (zéro écriture disque au repos), sauvegardé uniquement au déclenchement dans `%LOCALAPPDATA%\MuseTablet\wake-debug\wake_YYYYMMDD_HHmmss_<score>.wav` (rotation max 10 fichiers).
- **Conversation fluide** : envoi de la note vocale WAV sur `/chat/stream` + flux temps réel `/chat/subscribe` + téléchargement TTS MP3 `/voice/tts-stream` avec pitch shift `1.28x` (`robotMix = 0`). Écoute de suivi automatique après chaque réponse (`12 s` après une question, `7,5 s` sinon), interrompue immédiatement par l'outil `conversation.stop`, un « bye bye » ou le silence.

### 2.3 Visage EVE, capteurs, UI et mini-apps Web
- **Visage EVE SkiaSharp** (`MuseCanvasRenderer.cs`) : réutilisation de `FacePainter` / `SvgFaceLoader` + contrôleurs clignement, regard, expressions (`11-thinking` pendant la réflexion), sommeil par inactivité, sommeil automatique dans le noir (`LightSensor` < 5 lux pendant 12 s → `Sleep`, ≥ 15 lux → réveil `Happy`), mode silencieux face contre table, chatouille (`Laugh` + `giggle`), caresse (`Love` + `wow`), secousse (`Dizzy` à `0.95 g` + `oops`), réactions chargeur/batterie faible.
- **Mini-apps Web interactives & médias** (`MuseWebAppOverlay.cs`) : `WebView2` intégré (header noir + boutons arrondis bleu foncé pour parler / revenir au visage), préchauffé de manière asynchrone 15 s après le boot. Proxy `musefs.musetablet.local` + cache disque `%LOCALAPPDATA%\MuseTablet\musefs-cache\` + préchargement en arrière-plan pour résoudre les assets `sandbox://` et `/media/raw/` via le tunnel Noise_XX. Support des overlays image (ajustés en hauteur sur fond noir, fermeture au clic ou minuterie) et lecture vidéo.
- **Outils locaux exposés via `link.register` (`MuseDeviceTools.cs`)** : `face.set_expression`, `device.time`, `device.location`, `device.weather`, `sound.play` (`prout` aléatoire, etc.), `camera.capture` (+ bouton photo tactile), `uno.*` (jeu de Uno natif avec atlas de cartes), `ui.show_html` / `ui.close_html` / `ui.show_image` / `ui.show_video`, `conversation.stop`, et `head.gesture` / `head.move` (tête motorisée Raspberry Pi via `MuseHeadController.cs`).

### 2.4 Récupération audio 100 % pur .NET (zéro `.ps1` sur la tablette)
- **Niveau 1** (< 0,4 s, sans admin) : dé-mute / volume CoreAudio (`MMDeviceEnumerator`) + fermeture/réouverture WinMM.
- **Niveau 2** (~8 s, sans UAC) : tâche planifiée `SYSTEM` `MuseTabletResetAudio` exécutant `MuseTablet.exe --reset-audio`, qui désactive la veille D3 d'Intel SST dans le registre, arrête `Audiosrv`, cycle `Intel SST Audio Device (WDM)` et `Realtek I2S Audio Codec` via `cfgmgr32.dll`, puis redémarre `Audiosrv`.

---

## 3. Problèmes rencontrés et solutions appliquées

| Problème rencontré | Cause racine | Solution implémentée |
|---|---|---|
| **Session Muse expirée (401) après ~24 h** alors que l'appareil est toujours appairé | `POST /device_token/refresh` envoyait `hatch-link:<mac>` au lieu de `node_id` (`gadget-540d1e`) | Envoi de `node_id` (aligné sur `musegadget/service.py`) + rotation proactive toutes les 12 h (`93bb5db`). |
| **`AlreadyAllocated calling waveInOpen`** | Fermeture/réouverture répétée du micro entre wake word et enregistrement sur Intel SST | Flux `WaveInEvent` unique 16 kHz ouvert en continu avec bascule logicielle (`ModeWakeWord`/`ModeRecording`/`ModeMuted`). |
| **Micro muet après ~1 min ou au démarrage** (`peakRms=0`, aucun `near-miss`, pas de réaction au tap) | 1) Le pilote `Intel SST Audio Device (WDM)` avait `ConservationIdleTime=30`, `PerformanceIdleTime=30`, `IdlePowerState=3` (D3), figeant l'ADC Realtek en **bruit 1-bit `±1` (`rms=0,48`)** qui trompait les watchdogs `!= 0` et `peakRms == 0`.<br>2) Handles CoreAudio/`WaveOut` encore ouverts pendant `--reset-audio` (`CR_REMOVE_VETOED`). | 1) `--reset-audio` passe les 3 clés `PowerSettings` à `0` (D0 permanent), attend l'arrêt d'`Audiosrv` et utilise `CM_DISABLE_HARDWARE` (`1d12ce6`).<br>2) Libération de `_speaker.ReleaseDevice()` + aucun appel `MMDeviceEnumerator` avant le reset.<br>3) Watchdogs recalibrés sur signal analogique réel (`\|sample\| >= 4`, `peakRms >= 1,5`) + watchdog 0-trame + log `WakeWord health (5s)` (`c02c3c1`). |
| **Charge CPU ~196 % sur l'Atom** (UI 128 % + ONNX 68 %) | `FacePainter.DrawFace(..., enableGlow: true)` appliquait un flou gaussien logiciel 26 px à 60 FPS | `enableGlow: false` + framerate adaptatif (`30 FPS` actif, `15 FPS` repos, `5 FPS` veille/app web) → CPU ramené à ~87 % d'un cœur (~22 % total) et inférence ONNX à ~40 ms (`c02c3c1`). |
| **Faux positif « Hey Patate » en discutant à côté** | `threshold = 0.42` + `patience = 1` laissait passer un pic isolé sur 1 fenêtre de 80 ms | Passé à `threshold = 0.52` + `patience = 2` + sauvegarde WAV automatique dans `wake-debug` (`aebeb44`). |
| **Halo bloqué au démarrage ou après « Bye bye »** | `ConnectionChanged` ne remettait `Idle` que depuis `Connecting` ; `_agentBusy` pouvait rester `true` après `conversation.stop`/au revoir | Remise systématique `_agentBusy = false` / `CallState = Idle` sur `link.register ACCEPTED`, au revoir, bruit ignoré, annulation, plus garde-fou 45 s sur `Working` et nettoyage `Connecting` résiduel (`aebeb44`, `654336d`). |
| **Réponses parlées en double** (« Bye bye ! » ×2) | Muse réémettait parfois le même texte sur deux événements / tours outils | Déduplication sur texte normalisé (fenêtre 22 s) dans `MuseLiveLink.cs` (`697a2ba`). |
| **Bruits de fond → réponse anglaise « Icelandic »** | Hallucinations Whisper sur bruit ambiant | Interception `IsUnsupportedLanguageReply` + gestion silencieuse `[SILENCE]` (`7cac56b`). |
| **Images cassées dans les mini-apps Web** (*Bingo Demon Slayer*) | URLs `sandbox://` et `/media/raw/` inaccessibles directement depuis WebView2 | Proxy virtuel `musefs.musetablet.local` over Noise_XX + cache disque + préchargement asynchrone (`35cf47a`, `3bd66c4`). |
| **Muse créait un Espace HTML Uno** au lieu d'utiliser le jeu natif | Absence d'interdiction explicite dans le contexte vocal | Consigne stricte dans `BuildVoiceContextNote()` et `DefaultGuideMarkdown` forçant `uno.new_game` (`052e62e`). |
| **Espaces « Lettres » (ex. *La Semaine DuckDB*) en 404** | Pas de fichier `ts-spaces/<slug>/index.html` sur la VM | Fallback automatique demandant à Muse un rendu HTML autonome via `ui.show_html`. |
| **Haut-parleur Bluetooth (Bose) basculé en mode casque HFP basse qualité** | Windows plaçait le micro Bluetooth `Hands-Free` en `WaveIn [0]`, forçant le profil HFP dès l'ouverture du micro | Sélection automatique du micro interne `Intel SST` (jamais `Hands-Free`/`Headset`) et de la sortie Bluetooth **Stereo A2DP** (`309e23e`). |
| **Blocages SSH `Register-ScheduledTask` / `schtasks /Change`** sur Atom | Appels CIM lents/bloqués + prompt mot de passe | Réutilisation de la tâche existante `MuseTabletLaunchOnce` via `schtasks /Run`, commandes SSH avec `ssh -n` et `powershell -NoProfile -NonInteractive -InputFormat None -EncodedCommand`. |

---

## 4. Ce qui reste à faire pour remplacer définitivement `TabletApp`

Côté usage quotidien sur la tablette, **toutes les fonctionnalités utiles sont déjà migrées** (et la Dell démarre déjà sur `MuseTablet`). Il reste uniquement :

1. **Validation terrain (24–48 h)** :
   - Confirmer la stabilité du micro après > 1 h d'inactivité et sortie de veille (grâce à la désactivation D3),
   - Vérifier le taux de déclenchement / absence de faux positifs « Hey Patate » (auditer `%LOCALAPPDATA%\MuseTablet\wake-debug\` si besoin),
   - Vérifier la rotation du token Muse sur > 24 h et tester la tête motorisée une fois le Raspberry Pi connecté.
2. **Écran tactile « Paramètres de son » (nouvelle feature demandée)** :
   - Panneau **SkiaSharp natif** (ouverture < 10 ms, scroll tactile au doigt, bouton `×` en haut à gauche) avec **2 colonnes** : liste des **Speakers** à gauche, liste des **Micros** à droite (bouton actif mis en évidence, non sélectionnés grisés, bascule à chaud sans redémarrer).
   - Boutons bonus dans le panneau : **Tester le son** (bip) et **Reset audio** (`--reset-audio`), + persistance du choix dans `%LOCALAPPDATA%\MuseTablet\audio-prefs.json` avec repli auto si le Bluetooth est débranché.
   - Exposer un tool local **`ui.show_audio_settings`** dans `MuseDeviceTools` + 1 ligne dans `DefaultGuideMarkdown` (≤ 4096 octets UTF-8) pour l'ouvrir à la voix (*« montre-moi les paramètres de son »*).
   - Ajouter une **icône son (`🔊`)** dans la barre en haut à droite comme filet de sécurité tactile si Patate n'écoute plus.
3. **Découpler `MuseTablet.csproj` de `src/TabletApp/`** *(indispensable avant toute suppression de `TabletApp`)* :
   - Déplacer les ~15 fichiers actuellement liés par `<Compile Include="..\TabletApp\...">` (`FacePainter`, `SvgFaceLoader`, `Blink/Gaze/Expression/Sleep/IdleController`, `UnoEngine`/`UnoTable`/`UnoAtlas`, `RobotSounds`, `CameraCapture`, `LocalContextTools`, `HeadTcpClient`/`GestureLibrary` + ressources SVG/atlas/sons) dans `src/MuseTablet/` ou une bibliothèque partagée.
4. **Finaliser Git et le nettoyage** :
   - Mettre à jour le `README.md` racine (remplacer les instructions `TabletApp`/`LocalVoiceServer` par `MuseTablet`),
   - Merger `grozeille/muse-charm` dans `master`,
   - Supprimer l'ancien dossier `TabletApp` sur la Dell une fois la stabilité confirmée.
5. **Optionnel — Mise à jour OTA (Velopack)** :
   - Porter `RobotUpdater` / `VelopackUpdateSource` / `Publier-Maj.ps1` uniquement si besoin de mettre à jour la tablette hors du Wi-Fi local (sinon `Deploy-MuseTablet.ps1` via SSH suffit).

---

## 5. Commandes de référence

- **Tests + build `win-x86`** :
  ```powershell
  dotnet test tests\MuseTablet.Tests\MuseTablet.Tests.csproj -c Release
  dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o .\publish-musetablet
  ```
- **Déploiement sur la tablette** : `.\Deploy-MuseTablet.ps1` (ou `scp` + `schtasks /Run /TN "MuseTabletLaunchOnce"`).
- **Logs & debug sur la Dell** :
  - `C:\Users\mathi\AppData\Local\MuseTablet\muse.log`
  - `C:\Users\mathi\AppData\Local\MuseTablet\wake-debug\wake_*.wav`
