# Spécification Technique : Compagnon IA « Muse Charm » (Tablette Dell Venue 8 Pro + PC Fixe RTX)

> **Statut :** Prêt pour implémentation dans un worktree dédié.  
> **Cible matérielle :** Dell Venue 8 Pro 5830 (`win-x86`, Windows 10 32 bits, Atom Z3745D, 2 Go RAM, tactile `1280×800`, caméras Front/Back, accéléromètre/orientation, `192.168.0.34`) + PC fixe Windows (`RTX 4070 Ti SUPER`, Godot 4.4.1, FFmpeg NVENC, `LocalVoiceServer`, `192.168.0.42`).

---

## 1. Vision & Objectif

Construire un équivalent maison et ouvert du **Meta Muse Charm** pour la maison/le bureau en combinant :
- **La tablette (Corps & Capteurs — Client léger `.NET 8 win-x86`) :** écran tactile dédié à un avatar vivant (zéro grille d'icônes), déclenchement vocal en un tap ou par mot-clé (`Hey Patate`), caméras avant/arrière pour montrer des objets, capteurs physiques (secousse, retournement, branchement chargeur), interactions tactiles (*fidget* : caresser, tapoter), et approbations tactiles `✓ / ✗`.
- **Le PC fixe (Cerveau IA & Moteur 3D — `LocalVoiceServer` + `CharmAvatarServer` Godot 4.4) :** rendu 3D temps réel haute qualité de l'avatar personnalisable (expressions, lip-sync, tenues/accessoires, éclairage dynamique jour/nuit) diffusé en H.264 ultra-basse latence (`D3D11VA`), voix temps réel (local/hybride ou Gemini Live), et **agent proactif en tâche de fond** (rappels, recherches, veilles, notifications qui réveillent l'avatar).

### Principes directeurs
1. **Repli autonome gracieux :** si le PC fixe est éteint ou hors-ligne, la tablette bascule automatiquement en < 3 s sur le visage 2D SkiaSharp existant ([RobotFaceRenderer.cs](../src/TabletApp/UI/RobotFaceRenderer.cs)) + Gemini Live, et revient en 3D dès que le serveur réapparaît.
2. **Zéro régression `personal_bot` :** s'appuie sur les briques déjà éprouvées du dépôt (`TabletApp`, `LocalVoiceServer`, `CameraCapture`, `ConfirmDialog`, `RobotSounds`, `MemoryStore`, `UnoEngine`, pipeline `D3D11VA` 2-device, déploiement Velopack `Publier-Maj.ps1`).
3. **100 % testable en local sur le PC de dev (`127.0.0.1`)** avant déploiement sur la tablette (simulation clavier/souris pour les capteurs accéléromètre/chargeur/orientation + mode fenêtré `--face-size 1280x800`).

---

## 2. Architecture Système & Flux Réseau

```mermaid
flowchart LR
    subgraph Tablet["Dell Venue 8 Pro — TabletApp (.NET 8 win-x86)"]
        MIC["Micro + WakeWord\n(Hey Patate / Tap)"]
        CAM["Caméras Front & Back\n(CameraCapture)"]
        SENS["Capteurs & Tactile\n(Accéléro, Chargeur,\nCaresse / Tap)"]
        D3D["Décodeur D3D11VA\n(2-Device DXGI Shared)\n60 FPS Plein Cadre"]
        UI2D["Repli 2D SkiaSharp\n+ Overlay Alertes\n+ Confirm ✓ / ✗"]
    end

    subgraph PC["PC Fixe — RTX 4070 Ti SUPER (192.168.0.42)"]
        VOICE["LocalVoiceServer (:8765)\nVAD + STT + LLM + TTS\n+ Vision"]
        SCHED["ProactiveTaskRunner\n(Rappels, Veilles,\nRecherches, Approvals)"]
        AVATAR["CharmAvatarServer (Godot 4.4)\nAvatar 3D + Lip-Sync\n+ Tenues + Réactions"]
        NVENC["FFmpeg h264_nvenc\n(p1/ull/zerolatency\n1280x800 ou 960x600)"]
    end

    MIC <-->|"WS :8765 (BidiGenerateContent)"| VOICE
    CAM -->|"Photos JPEG (tool vision)"| VOICE
    SENS -->|"TCP/JSON :9060\n(touch, sensor, emotion, rms)"| AVATAR
    VOICE -->|"Émotions + Lip-Sync RMS"| AVATAR
    SCHED <-->|"WS :8765/charm/events\n(pings proactifs + approvals)"| UI2D
    SCHED -->|"État alerte / humeur"| AVATAR
    AVATAR --> NVENC
    NVENC -->|"MPEG-TS H.264 UDP :9061"| D3D
    D3D --> UI2D
```

### Cartographie des ports (sans conflit avec l'existant)

| Port | Protocole | Sens | Rôle | Existant / Nouveau |
| :--- | :--- | :--- | :--- | :--- |
| `8765` | WebSocket (`/`) | Tablette ↔ PC | Voix temps réel (`LocalVoiceServer`) | Existant |
| `8765` | WebSocket (`/charm/events`) + REST (`/charm/*`) | Tablette ↔ PC | Bus proactif, tâches de fond, approbations, profil avatar | **Nouveau** |
| `9080` | TCP JSON (`\n`) | Tablette → Pi / Simu | Servos 3-DOF cou (`Simulator3D` / `PiServoServer`) | Existant |
| `9050` / `9051` | UDP | Tablette ↔ PC | Vitrine holographique Off-Axis (`HologramServer`) | Existant |
| `9060` | TCP JSON (`\n`) | Tablette & `LocalVoiceServer` → `CharmAvatarServer` | Commandes avatar 3D (émotions, lip-sync, tactile, capteurs, tenues, veille) | **Nouveau** |
| `9061` | UDP (MPEG-TS H.264) | `CharmAvatarServer` → Tablette | Flux vidéo 3D plein cadre vers décodeur `D3D11VA` | **Nouveau** |

---

## 3. Spécification des Protocoles

### 3.1 Contrôle Avatar 3D : TCP JSON délimité par `\n` (Port `9060`)

Même convention simple et fiable que `src/Simulator3D/PROTOCOL.md` (multi-clients autorisés : `TabletApp` + `LocalVoiceServer` peuvent se connecter simultanément à `CharmAvatarServer`).

#### Messages entrants vers `CharmAvatarServer`
```json
{"type":"hello","client":"tablet","video_ip":"192.168.0.34","video_port":9061,"width":960,"height":600,"fps":60}
{"type":"emotion","name":"happy","duration_ms":3000}
{"type":"speech","speaking":true,"rms":0.42}
{"type":"listening","active":true}
{"type":"touch","gesture":"pet","x":0.52,"y":0.38}
{"type":"sensor","event":"shake","intensity":1.8}
{"type":"sensor","event":"flip","face_down":true}
{"type":"sensor","event":"orientation","angle":90}
{"type":"sensor","event":"power","plugged":true,"battery_pct":84}
{"type":"customize","avatar":"squirtle","outfit":"cap_red","theme":"auto_time"}
{"type":"alert","active":true,"kind":"reminder","priority":"normal"}
{"type":"sleep_mode","sleeping":true}
```

#### Réponses / Accusés (`CharmAvatarServer` → Client)
```json
{"type":"ack","ok":true,"streaming":true,"fps":60,"avatar":"squirtle","outfit":"cap_red"}
```

> **Économie GPU automatique :** quand `{"type":"sleep_mode","sleeping":true}` est reçu (tablette en sommeil), `CharmAvatarServer` abaisse `Engine.max_fps` à **10 FPS** (et coupe l'encodage ou passe à 5 FPS), puis repasse instantanément à **60 FPS** au réveil (`sleeping: false`).

---

### 3.2 Flux Vidéo Avatar 3D : UDP MPEG-TS H.264 (Port `9061`)

Contrairement à la vitrine holographique (Side-by-Side RGB+Depth), l'avatar Muse Charm n'a pas besoin de Depth Map : **100 % de la bande passante sert à la qualité d'image RGB plein cadre** !

- **Résolution configurable :**
  - `960×600` (ratio 16:10 exact de la Dell Venue 8 Pro, **par défaut sur Wi-Fi 4** : léger pour le Wi-Fi et le QuickSync de l'Atom, très net sur un écran 8 pouces) ;
  - `1280×800` (natif, sur LAN rapide / loopback PC).
- **Pipeline NVENC éprouvé :**
  ```text
  ffmpeg -nostats -loglevel error -fflags +nobuffer -flags +low_delay
         -f rawvideo -pix_fmt rgb24 -s 960x600 -r 60 -i pipe:0
         -vf scale=out_color_matrix=bt709:out_range=tv,format=nv12
         -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv
         -c:v h264_nvenc -preset p1 -tune ull -zerolatency 1 -delay 0
         -rc cbr -b:v 4M -maxrate 4M -bufsize 1M -g 30 -bf 0 -forced-idr 1
         -profile:v main -muxdelay 0 -muxpreload 0 -mpegts_flags +resend_headers -flush_packets 1
         -f mpegts udp://<IP_TABLETTE>:9061?pkt_size=1316
  ```
- **Décodage côté Tablette (`win-x86`) :** réutilisation directe de l'architecture **2-device `ID3D11Device` + `IMFDXGIDeviceManager` + DXGI Shared Resource (`Format.NV12`)** déjà validée à **60+ FPS / 2,3 ms** dans [H264StreamReceiver.cs](../src/TabletApp/Hologram/H264StreamReceiver.cs) (zéro DLL FFmpeg sur la tablette, zéro contention avec `SwapChain.Present(1)`), avec un shader HLSL minimaliste **NV12 → RGB BT.709** (`CharmDisplay.hlsl`).

---

### 3.3 Bus Proactif & Approbations : WebSocket `/charm/events` (Port `8765`)

Hébergé directement dans `LocalVoiceServer` (ASP.NET Core existant).

#### Serveur → Tablette
```json
{
  "type": "proactive_ping",
  "id": "evt_01",
  "kind": "reminder",
  "title": "Goûter dans 5 minutes",
  "spoken_summary": "Coucou ! Il est l'heure du goûter dans cinq minutes.",
  "emotion": "happy",
  "sound": "giggle",
  "auto_speak": false
}
```
```json
{
  "type": "approval_request",
  "id": "apr_42",
  "title": "Envoyer un rappel par email ?",
  "summary": "Je peux t'envoyer la liste de courses par mail. Tu confirmes ?",
  "timeout_sec": 30
}
```
```json
{
  "type": "avatar_state",
  "emotion": "thinking",
  "speaking": false,
  "rms": 0.0
}
```

#### Tablette → Serveur
```json
{"type":"ping_ack","id":"evt_01","action":"opened"}
{"type":"approval_response","id":"apr_42","approved":true}
{"type":"context_update","battery_pct":84,"plugged":true,"ambient_state":"awake"}
```

---

## 4. Spécification Détaillée des Modules

### Module 1 — Capteurs Physiques & Interactions Tactiles (*Fidget*) (`src/TabletApp/Charm/`)

#### 1.1 Capteurs Windows (`DeviceSensors.cs`)
Ciblant `net8.0-windows10.0.19041.0` (`win-x86`), 100 % natif WinRT/.NET (0 dépendance externe) :
- **Chargeur & Batterie :** `Microsoft.Win32.SystemEvents.PowerModeChanged` + `SystemInformation.PowerStatus` :
  - Détecte le passage débranché → branché (`power: plugged=true`) → son joyeux + animation « recharge / énergie » sur l'avatar.
  - Détecte batterie faible (`< 15 %` et non branché) → émotion `tired` + remarque bienveillante.
- **Orientation & Retournement :** `Windows.Devices.Sensors.SimpleOrientationSensor.GetDefault()` :
  - `FaceDown` (tablette posée face contre table) → `flip: face_down=true` → passe en mode silencieux / `sleep_mode` (comme poser son téléphone pour couper la sonnerie).
  - Rotation `90° / 180° / 270°` → l'avatar s'adapte ou réagit avec humour (« Hé, j'ai la tête en bas ! »).
- **Secousse (*Shake*) :** `Windows.Devices.Sensors.Accelerometer.GetDefault()` (intervalle `50 ms`, filtrage passe-haut sur `|a - g| > 1.35 G` sur 3 échantillons en < 400 ms, cooldown 2 s) :
  - Déclenche `sensor: shake` → émotion `dizzy` + son `oops` / `giggle` + animation tournis sur l'avatar 3D.
- **Mode simulation PC de dev (sans accéléromètre) :**
  - Si `GetDefault()` renvoie `null` (PC fixe), aucun crash : raccourcis clavier dev dédiés (`F6` simule secousse, `F7` simule retournement, `F8` simule branchement chargeur, `F9` simule un ping proactif).

#### 1.2 Classificateur Tactile *Fidget* (`TouchGestureClassifier.cs`)
Sur l'écran tactile de la tablette (en distinguant proprement les zones existantes : coin haut-gauche = quitter, coin haut-droit = icône maj/notification) :
- **Tap court sur l'avatar** (< 250 ms, déplacement < 25 px) :
  - Si un **ping proactif** est en attente → lit vocalement `spoken_summary` et acquitte l'alerte.
  - Si une **approbation** est active → œil gauche `✗` = refuser, œil droit `✓` = approuver (réutilise [ConfirmDialog.cs](../src/TabletApp/UI/ConfirmDialog.cs)).
  - Sinon → démarre/stoppe la **conversation vocale** (comportement existant, « One-Tap Voice »).
- **Caresse (*Pet*)** (glissement doux > 80 px, vitesse modérée, sur la zone tête/corps) :
  - Envoie `touch: pet (x, y)` → émotion `love` (cœurs / ronronnement / `giggle`) sans lancer de session vocale !
- **Tapotage rapide (*Tickle*)** (3 taps en < 900 ms) :
  - Envoie `touch: tickle` → émotion `laugh` + rire + petit saut sur l'avatar 3D.
- **Swipe depuis le bord droit** : ouvre le panneau tactile minimaliste de **personnalisation** (changer d'avatar / tenue / thème) ou la **liste des tâches actives** (max 5 cartes lisibles au doigt).
- **Appui bouton photo rapide (icône discrète caméra en bas à droite pendant une discussion ou swipe bas)** : capture caméra **Back** (par défaut pour montrer un objet/dessin) ou **Front** via [CameraCapture.cs](../src/TabletApp/Vision/CameraCapture.cs) et l'injecte directement dans la conversation IA.

---

### Module 2 — Serveur Avatar 3D Personnalisable (`src/CharmAvatarServer/`, Godot 4.4)

Projet Godot 4.4 dédié (séparé de `Simulator3D` et `HologramServer`, mais réutilisant `NvencStreamer.gd` en plein cadre `960×600` / `1280×800`).

#### 2.1 Scène & Ambiance Dynamique
- **Décor studio épuré et chaleureux** (fond dégradé doux + socle + particules ambiantes légères) qui s'adapte à l'heure de la journée (`matin`, `journée`, `soir`, `nuit`) ou à la météo locale (`theme: "auto_time"`).
- **Éclairage 3 points** + ombres douces + léger bloom (`WorldEnvironment`), `Engine.max_fps = 60`, `VSYNC_DISABLED` (pour ne jamais être bridé quand la fenêtre est en arrière-plan sur le PC).

#### 2.2 Système d'Avatar & Personnalisation (`AvatarRig.gd`)
- **Catalogue extensible dans `assets/avatars/` :**
  - Avatar par défaut inclus : **Carapuce** (`squirtle.glb`, déjà présent) + un **avatar robot compagnon 3D** minimaliste (procédural ou `.glb` style EVE/Stack-Chan avec écran facial expressif) pour pouvoir tester le changement d'avatar dès le jour 1.
- **Accessoires / Tenues modulaires (`accessories`) :** nœuds attachables sur un point d'ancrage `HeadAnchor` / `BodyAnchor` (ex. `none`, `cap_red`, `glasses`, `crown`, `headphones` — primitives propres ou petits `.glb` légers), sélectionnables par la voix (« mets ta casquette ! ») ou l'UI tactile.
- **Machine à états expressive (14 états)** :
  - `neutral` (respiration douce, clignement, micro-regards vivants), `listening` (se penche légèrement en avant, halo cyan doux autour du socle), `thinking` (regard vers le haut, bulles/orbes qui tournent), `speaking` (**lip-sync temps réel** : ouverture bouche / squash-stretch rythmique piloté par `rms ∈ [0..1]`), `happy`, `laugh`, `love` (particules cœurs), `shocked`, `tired` (bâillement), `sleep` (yeux fermés, bulles `Zzz`, FPS réduit à 10), `dizzy` (étoiles qui tournent après `shake`), `charging` (halo vert/électrique joyeux), `alert` (petit rebond + badge cloche lumineux pour ping proactif), `confirm` (pose attentive).
- **Regard interactif :** quand un événement `touch` arrive en `(x, y)` normalisé, l'avatar tourne doucement la tête/le corps vers le point touché.

---

### Module 3 — Vue Hybride 3D/2D & Repli Automatique (`src/TabletApp/Charm/`)

- **`CharmAvatarView.cs` :**
  - Héberge un contrôle D3D11 plein écran (`CharmD3DControl.cs`) avec décodeur **2-device `D3D11VA` + DXGI Shared NV12** (réutilise la mécanique validée de [H264StreamReceiver.cs](../src/TabletApp/Hologram/H264StreamReceiver.cs) sans lecture de tuiles Depth).
  - **Shader `CharmDisplay.hlsl`** : conversion pure **NV12 → RGB BT.709** à 60 FPS (< 0,1 ms).
  - **Watchdog connexion (3 secondes) :**
    - Si `CharmAvatarServer` répond sur `:9060` et envoie des frames sur `:9061` → affiche l'avatar 3D plein écran.
    - Si le flux s'interrompt > 3 s (PC éteint ou Wi-Fi coupé) → bascule automatiquement et silencieusement sur [RobotFaceRenderer.cs](../src/TabletApp/UI/RobotFaceRenderer.cs) (visage 2D SkiaSharp) avec un tout petit indicateur discret, puis rebascule en 3D dès que le serveur revient.
  - **Overlay natif minimaliste** par-dessus le flux vidéo :
    - Badge cloche animé (haut-droite, à côté de l'icône MAJ) lorsqu'un `proactive_ping` attend d'être lu.
    - Bandeau/dialogue de confirmation tactile `✗ / ✓` lorsqu'une `approval_request` arrive.
    - HUD debug optionnel (`F3`) : FPS écran, FPS vidéo, latence décode ms, état capteurs, connexion WS/TCP.

---

### Module 4 — Cerveau Proactif, Tâches de Fond & Garde-fous (`src/LocalVoiceServer/Charm/`)

Extension propre de `src/LocalVoiceServer/` (sans casser l'endpoint existant `ws://...:8765/`).

#### 4.1 Stockage & Planificateur (`CharmTaskStore.cs`, `ProactiveTaskRunner.cs`)
- **Persistance locale** : fichier JSON atomique (`%LOCALAPPDATA%\LocalVoiceServer\charm-tasks.json` + `charm-profile.json` pour le nom, l'avatar, la tenue et la voix choisis).
- **Types de tâches supportées en V1 :**
  1. **`reminder`** : rappel horodaté ou minuteur (« rappelle-moi dans 15 minutes de sortir le gâteau », « demain à 8h »).
  2. **`weather_watch`** : vérification météo planifiée (ex. chaque matin ou avant une sortie) via Open-Meteo (déjà utilisé dans `WeatherService`).
  3. **`web_research`** : recherche asynchrone en arrière-plan (Wikipedia / recherche web + synthèse courte par le LLM local/hybride) qui notifie l'utilisateur dès que la réponse est prête (« cherche-moi des infos sur les volcans et dis-moi quand c'est prêt »).
- **BackgroundService ASP.NET Core** : vérifie toutes les 10 s les tâches échues, exécute les workers asynchrones, pousse un `proactive_ping` sur `/charm/events` (et envoie `{"type":"alert","active":true}` à `CharmAvatarServer` sur `:9060`).
- **Heures calmes (*Quiet Hours*) :** configurable (ex. `21h00 – 07h30`) — aucun son ni `auto_speak` pendant la nuit, seul le badge discret s'affiche au réveil.

#### 4.2 Nouveaux Tools LLM (Function Calling)
Ajoutés au contrat d'outils existant (`LiveProtocol` / `VoiceSessionHandler`) :
- `schedule_reminder(title, delay_minutes | at_iso, spoken_message)`
- `create_research_task(query, title)`
- `list_tasks()` / `cancel_task(id_or_title)`
- `customize_avatar(avatar?, outfit?, theme?)`
- `capture_camera(facing: "front" | "back", question)` *(déclenche [CameraCapture.cs](../src/TabletApp/Vision/CameraCapture.cs) sur la tablette et renvoie l'image au modèle vision)*
- `request_user_approval(title, summary, action_payload)`

#### 4.3 Garde-fous & Approbations (`ApprovalManager.cs`)
- Toute action déclarée sensible dans `appsettings.json` (`RequireApprovalFor`: ex. actions externes, webhooks, suppression de mémoire/tâches en masse) est mise en attente dans `ApprovalManager`.
- Envoie `approval_request` sur `/charm/events` → la tablette affiche le visage/overlay `✗ / ✓` et lit le résumé.
- **Fail-safe :** sans réponse explicite `approved: true` sous 30 s, l'action est **automatiquement annulée** (jamais exécutée par défaut).

---

## 5. Configuration (`appsettings.json`)

### Côté Tablette (`src/TabletApp/appsettings.json`)
```json
"Charm": {
  "Enabled": true,
  "ServerHost": "192.168.0.42",
  "AvatarControlPort": 9060,
  "AvatarVideoPort": 9061,
  "EventsUrl": "ws://192.168.0.42:8765/charm/events",
  "StreamWidth": 960,
  "StreamHeight": 600,
  "StreamFps": 60,
  "FallbackTimeoutSeconds": 3,
  "SensorsEnabled": true,
  "ShakeThresholdG": 1.35,
  "DebugHud": false
}
```

### Côté PC (`src/LocalVoiceServer/appsettings.json`)
```json
"Charm": {
  "AvatarControlHost": "127.0.0.1",
  "AvatarControlPort": 9060,
  "QuietHoursStart": "21:00",
  "QuietHoursEnd": "07:30",
  "ApprovalTimeoutSeconds": 30,
  "MaxActiveTasks": 20
}
```

---

## 6. Contraintes Matérielles & Budget Performance

| Ressource | Cible Dell Venue 8 Pro (`win-x86`, 2 Go RAM) | Cible PC Fixe (RTX 4070 Ti SUPER) |
| :--- | :--- | :--- |
| **RAM** | `< 220 Mo` total (mode 3D actif), zéro fuite sur bascule 3D ↔ 2D | `< 600 Mo` Godot + `LocalVoiceServer` |
| **CPU** | `< 35 %` (décodage matériel Intel QuickSync D3D11VA + Wake Word) | `< 10 %` (encodage NVENC dédié) |
| **Décodage vidéo** | `< 5 ms` (2-device `D3D11VA` + DXGI Shared, 0 DLL FFmpeg) | Encodage NVENC `< 2 ms`, rendu Godot `< 4 ms` |
| **Bande passante LAN** | `4 Mbps` CBR (`960×600 @ 60 FPS`) — passe aisément en Wi-Fi 4 | Idem |
| **Packaging** | `dotnet publish -c Release -r win-x86 --self-contained` + `Publier-Maj.ps1` (Velopack) | Scripts de lancement PowerShell (`Lancer-CharmLocal.ps1`) |

---

## 7. Feuille de Route d'Implémentation (5 Jalons)

Chaque jalon est livrable, testable en local (`127.0.0.1`) et couvert par des tests unitaires avant de passer au suivant.

### Jalon 1 — Serveur Avatar 3D Godot 4.4 (`src/CharmAvatarServer/`) + Contrôle TCP `:9060`
- Créer le projet Godot 4.4 (`Engine.max_fps = 60`, `VSYNC_DISABLED`), scène studio jour/nuit, `squirtle.glb` + un avatar robot 3D minimaliste + accessoires modulaires (`cap_red`, `glasses`, `crown`).
- Implémenter le serveur TCP JSON `:9060` (`AvatarControlServer.gd`) : émotions, lip-sync RMS, réactions tactiles/capteurs, personnalisation, mode veille 10 FPS.
- Brancher `NvencStreamer.gd` plein cadre (`960×600` / `1280×800` → UDP `:9061`).
- **Validation :** script de test TCP envoyant émotions/RMS/secousse + aperçu flux décodé.

### Jalon 2 — Client Vidéo 3D Plein Cadre & Repli 2D Automatique (`src/TabletApp/Charm/`)
- Extraire/réutiliser le décodeur 2-device `D3D11VA` (`CharmVideoReceiver.cs` + `CharmDisplay.hlsl` NV12→RGB plein écran, sans logique Depth).
- Créer `CharmAvatarClient.cs` (TCP `:9060` avec reconnexion auto + heartbeat) et `CharmAvatarView.cs` (bascule transparente 3D ↔ 2D SkiaSharp en 3 s).
- Câbler les émotions existantes (`set_emotion`) et le volume vocal (`Speaking` / RMS audio) de `MainForm` / `LiveSession` vers l'avatar 3D.
- **Validation :** couper/relancer Godot en direct → bascule fluide 3D → 2D → 3D sans fuite mémoire.

### Jalon 3 — Capteurs Physiques & Interactions Tactiles *Fidget*
- Implémenter `DeviceSensors.cs` (accéléromètre `shake`, `SimpleOrientationSensor` `flip`, `PowerModeChanged` chargeur/batterie) + simulateur clavier dev (`F6`–`F8`).
- Implémenter `TouchGestureClassifier.cs` (`tap` voix/alerte, `pet` caresse, `tickle` tapotage rapide, swipe panneau personnalisation/tâches).
- Ajouter un geste rapide « Montrer à l'avatar » reliant `CameraCapture` (Front/Back) à la session vocale active.
- **Validation :** tests unitaires sur les seuils `shake` / `pet` / `tickle` + test live sur PC (`F6`–`F8` + souris) et sur tablette.

### Jalon 4 — Cerveau Proactif, Tâches de Fond & Approbations (`src/LocalVoiceServer/Charm/`)
- Ajouter `CharmTaskStore`, `ProactiveTaskRunner` (`reminder`, `weather_watch`, `web_research`), `ApprovalManager` et les endpoints WebSocket `/charm/events` + REST `/charm/tasks` dans `LocalVoiceServer`.
- Exposer les tools LLM (`schedule_reminder`, `create_research_task`, `list_tasks`, `cancel_task`, `customize_avatar`, `request_user_approval`).
- Connecter `CharmEventsClient.cs` dans `TabletApp` : badge cloche animé, tap pour écouter le résumé, confirmation tactile `✗ / ✓` pour les `approval_request` (timeout fail-safe 30 s).
- **Validation :** tests unitaires/intégration ASP.NET Core (`WebApplicationFactory` / xUnit) sur les tâches, les heures calmes et le timeout d'approbation.

### Jalon 5 — Polish, Calibration Tablette & Déploiement Velopack
- Créer `Lancer-CharmLocal.ps1` (lance `LocalVoiceServer` + `CharmAvatarServer` + `TabletApp --charm 127.0.0.1 --face-size 1280x800` en 1 commande).
- Profilage réel sur la **Dell Venue 8 Pro** (`192.168.0.34`) : RAM < 220 Mo, CPU < 35 %, 60 FPS VSync, réactions accéléromètre/chargeur réelles.
- Mise à jour de `README.md` et publication via `.\Publier-Maj.ps1`.

---

## 8. Critères d'Acceptation Globaux

- [ ] `dotnet test` passe à 100 % (tests existants Reqnroll/xUnit + nouveaux tests unitaires `CharmTests` : protocole TCP `:9060`, classificateur `pet/tickle/shake`, scheduler proactif, timeout d'approbation, bascule 3D ↔ 2D).
- [ ] En mode local (`Lancer-CharmLocal.ps1`), l'avatar 3D tourne à **60 FPS** avec décodage matériel **D3D11VA < 5 ms**, réagit au lip-sync, aux émotions, aux caresses et aux touches capteurs `F6`–`F9`.
- [ ] Si `CharmAvatarServer` est fermé, `TabletApp` bascule proprement sur le visage 2D SkiaSharp en ≤ 3 s et reprend en 3D dès la relance du serveur.
- [ ] Un rappel vocal (« préviens-moi dans 1 minute ») crée la tâche côté PC, réveille l'avatar avec le badge cloche à l'échéance, et lit le message au tap.
- [ ] Une demande d'approbation affiche `✗ / ✓`, s'exécute uniquement sur `✓`, et expire proprement sur refus ou après 30 s.
- [ ] `dotnet publish src/TabletApp/TabletApp.csproj -c Release -r win-x86 --self-contained` réussit sans erreur et reste déployable via `Publier-Maj.ps1`.
