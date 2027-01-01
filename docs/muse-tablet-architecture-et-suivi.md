# MuseTablet — Architecture, décisions d'implantation et suivi

> Document de référence technique et de reprise pour la branche **`main`** (mis à jour le **24 décembre 2026**, basé sur `05e9065` + correctif guide/test du même jour ; suite relancée : **104/104 verts** — voir §6.1/§7).  
> L’ancienne architecture à IA locale (`TabletApp`, `LocalVoiceServer`, `CharmAvatarServer`, `TtsBench`) a été supprimée de `main` et archivée sur **`old_version`** (`02d14e5`). Les docs `docs/tablette.md`, `docs/tablette-ssh.md` et `docs/debug-audio.md` ont été réalignées sur MuseTablet le 24 déc. 2026 (elles décrivaient encore l'ancienne app locale : IP `.34`, `P:\RobotMaj`, `TabletApp.exe`).
> Voir aussi : [Guide d'utilisation des fonctionnalités (voix, tactile, invariants UX)](muse-tablet-guide-utilisation.md) et [README technique `src/MuseTablet`](../src/MuseTablet/README.md).

---

## 1. Cible, périmètre et contraintes

- **Appareil cible** : Dell Venue 8 Pro 5830 (`DESKTOP-T1C6RA8`, IP locale `192.168.0.52`, SSH `mathi@192.168.0.52`, clé `~/.ssh/id_robot_ed25519`), Windows 10 **32 bits (`win-x86`)**, Intel Atom Z3745D (4 cœurs), 2 Go RAM, Edge WebView2 `x86` installé, 7 capteurs WinRT (`HID\SMO91D0`), Bluetooth 4.0/BLE Central uniquement (`IsPeripheralRoleSupported=False`).
- **Exécutable** : `src/MuseTablet/MuseTablet.csproj` compilé en single-file autonome `win-x86` (`publish-musetablet/MuseTablet.exe`), déployé dans `C:\Users\mathi\MuseTablet\MuseTablet.exe`, autostart Windows (`MuseTablet.lnk`) + raccourci Bureau `Patate (MuseTablet).lnk`. Cible Velopack après migration : `%LOCALAPPDATA%\MuseTablet\MuseTablet.exe` via `P:\MuseMaj\Setup.exe`.
- **Service compagnon PC (optionnel)** : `src/MuseSttServer/` — serveur STT local Windows (tray app + WebSocket, Whisper CUDA sur GPU du PC fixe, archive vocale glissante 24 h).
- **NAS** : lecteur `P:` monté sur le PC et la tablette ; flux Velopack `P:\MuseMaj` (MuseTablet) distinct de `P:\RobotMaj` (TabletApp).
- **Architecture autonome Muse-only** : les 15 fichiers `.cs` et 3 assets jadis liés depuis `src/TabletApp/` ont été rapatriés dans `src/MuseTablet/` (`EveFace/`, `Skills/`, `Vision/`, `Uno/`, `Assets/`). `src/MuseTablet/MuseTablet.csproj` n'a plus aucune dépendance externe.
- **Audit matinal automatisé (Orca)** : automation `Audit logs tablette Patate` (`25e01e3e-ff22-4e6e-8f9e-31275e5341d2`) planifiée tous les jours à **07:00** (`America/Toronto`, `antigravity` / `gemini-helium`, effort `xhigh`, session fraîche, lecture seule, precheck SSH sur `192.168.0.52`).
- **Contraintes de sécurité & confidentialité** :
  - `MuseCredentialStore.DefaultGuideMarkdown` doit rester **≤ 4096 octets UTF-8** : c'est la **vraie limite dure Muse/SDK** pour `device.guide` (« at most 4096 bytes… Only the 4096-byte limit is checked », `facebookincubator/muse-gadget-sdk`, `linux/AGENTS.md`), appliquée en local par `MuseCredentialStore.MaxGuideUtf8Bytes` + `TruncateUtf8`. Le seuil **3000 o** qu'imposait un seul test (`ProgressiveDisclosure_...KeepsGuideCompact`) était un **budget interne « compact »** inventé lors du chantier *progressive disclosure* (`271d739`), **pas** une limite Muse — il a été aligné sur `MaxGuideUtf8Bytes` (4096) le 24 déc. 2026. Le guide fait aujourd'hui **3489 o** (marge ~600 o sous le plafond ; au-delà, `TruncateUtf8` couperait silencieusement) et la consigne caméra a retrouvé « ombres nettoyées » (voir §7.3).
  - Ne jamais commiter ni logguer `SPOTIFY_CLIENTID`, `spotify.json`, `pairing.json`, `identity.json`, `sdk_token`, `adbkey`, `audio-prefs.json` ou `publish-musetablet/`.
  - Ne jamais lancer `MuseTablet.exe` sur le PC avec une copie du `pairing.json` de la tablette (le `refresh_token` Meta Muse est à usage unique).

---

## 2. Vue d'ensemble de l'architecture

### 2.1 Découpage des modules (`src/MuseTablet/` et `src/MuseSttServer/`)

| Couche | Fichiers principaux | Rôle |
|---|---|---|
| **Protocole Noise_XX** | `Protocol/X25519.cs`, `NoiseXX.cs`, `NoiseProto.cs`, `NoiseTransport.cs` | Tunnel chiffré pur C# `Noise_XX_25519_AESGCM_SHA256` sur WebSocket vers `wss://hatch.metaaivm.com/v1/noise`, fragmentation/multiplexage des flux Protobuf. |
| **Session & API Muse** | `Muse/MuseCredentials.cs`, `MuseApiClient.cs`, `MuseNoiseSession.cs`, `MuseLiveLink.cs`, `MuseAvatarSync.cs` | Chargement `pairing.json`/`identity.json`/`sdk_token`, auto-réveil VM (`502`/`SUSPENDED`), rotation proactive du token (12 h), `link.register` (43 outils locaux + `guide.md` enfant), gestion side-chat « Patate », suivi séparé `task.status` vs `agent.status`. |
| **Pipeline vocal & STT** | `Muse/MuseWakeWordListener.cs`, `OpenWakeWordEngine.cs`, `MusePcSttClient.cs`, `MuseMetaAsrClient.cs`, `MuseVoiceNoteClient.cs`, `MuseVoiceCall.cs`, `MuseAudioDevices.cs`, `MuseAudioPrefs.cs`, `MuseVoiceHistoryStore.cs` | Micro 16 kHz unique continu, wake word « Hey Patate » ONNX natif + gain adaptatif + vérificateur, chaîne STT hybride à 3 niveaux, synthèse vocale `/voice/tts-stream` avec pitch `1.28x` + fallback `VoiceRepeat` (même voix), sélection speaker A2DP / micro interne, récupération audio 2 niveaux sans `.ps1`. |
| **Outils locaux (43)** | `Muse/MuseDeviceTools.cs` (+ `face.set_expression` dans `MuseLiveLink.cs`) | Exécution des appels `link.invoke` : visage, météo/heure/lieu, sons, caméra, Uno, mini-apps & URL child-safe, médias, impression, Chromecast, Android TV ADB, routines, boîte à messages, Spotify, tête motorisée, paramètres, fin de conversation. |
| **Médias, réseau & domotique** | `Muse/MuseUrlSafetyFilter.cs`, `MuseImagePrinter.cs`, `MuseChromecastClient.cs`, `MuseAndroidTvAdbClient.cs`, `MuseSpotifyClient.cs`, `MuseHeadController.cs`, `MuseDockDetector.cs`, `MuseRoomMapStore.cs` | Filtrage Web enfant + blocage streaming vidéo, impression couleur/coloriage Letter US, Google Cast v2 (mDNS/ARP + Protobuf TLS), client ADB TCP + RSA pur .NET, Spotify lecture seule (PKCE + Web API 2026 `/items` + histoires), tête Raspberry Pi TCP JSONL, détection support (`head.check_dock`, micro-pan ±4° + gyro 60 Hz), cartographie panoramique de pièce (`rooms.json`, bande 5 vignettes 32×24, `room.*`). |
| **Routines & notifications** | `Muse/MuseRoutineStore.cs`, `MuseInboxStore.cs` | Routines planifiées (`schedule`, avec garde noirceur/expiration/présence) et événementielles (`tv_youtube`), file de messages différés (`inbox.json`) avec indicateur visuel orange sur le visage. |
| **Interface & capteurs** | `UI/MuseTabletForm.cs`, `MuseCanvasRenderer.cs`, `MuseSettingsPanel.cs`, `MuseWebAppOverlay.cs`, `MuseTabletSensors.cs`, `MuseWakeCollectorForm.cs` | Visage EVE SkiaSharp (FPS adaptatif), barre haute réduite, panneau Paramètres 4 onglets (`Audio`, `STT`, `Routines`, `Spotify`), overlay `WebView2` (mini-apps, navigateur enfant, lecteur Spotify plein écran avec fondu, OAuth PKCE embarqué), capteurs WinRT (lumière, accéléromètre, orientation), collecteur 5 essais wake word. |
| **Mise à jour OTA** | `Muse/MuseUpdater.cs`, `Program.cs` | Velopack `1.2.161` sur `P:\MuseMaj`, vérification silencieuse toutes les 5 min, bouton MAJ dans Paramètres. |
| **Serveur STT PC** | `src/MuseSttServer/` (`WhisperCudaEngine.cs`, `SttWebSocketHandler.cs`, `VoiceArchive24h.cs`, `SttTrayContext.cs`) | Transcription Whisper CUDA locale pour la tablette via WebSocket LAN, avec archive glissante 24 h. |

### 2.2 Pipeline vocal & conversationnel

```text
[Micro Intel SST 16 kHz continu]
   │
   ├──► OpenWakeWord ONNX (melspectrogram → embedding → hey_patate, gain adaptatif, seuil 0.52, patience 2)
   │        └─► Détection "Hey Patate" (ou tap / bouton Parler)
   │               ├─► Pause auto Spotify si en lecture (ducking conversationnel)
   │               └─► Capture utterance (VAD + garde préfixe wake word)
   │
   ├──► Chaîne STT hybride (priorité configurable dans Paramètres → STT)
   │        1. Serveur PC local Whisper CUDA (MuseSttServer via WebSocket LAN)
   │        2. Meta Voice ASR (suivi conso / plafond budget quotidien)
   │        3. Fallback natif : envoi WAV brut vers Muse (/chat/stream)
   │
   ├──► Tunnel Noise_XX → Muse VM (session side-chat "Patate", guide enfant ≤ 4096 o)
   │        ├─► Appels d'outils locaux (link.invoke, budget 45 s)
   │        ├─► Réponses texte/voix (/chat/subscribe + /voice/tts-stream, pitch 1.28x)
   │        └─► Si réponse sans audio : fallback VoiceRepeat (même voix Muse, texte nettoyé)
   │
   └──► Fin de tour : décision d'écoute de suivi
            ├─► Si tâche async / handoff ("je reviens", task.status actif) → PAS d'écoute, routines différées 75 s
            ├─► Si action terminale (Spotify play/story, WebApp/URL, tour Uno joué, conversation.stop) → PAS d'écoute
            ├─► Sinon → écoute de suivi (12 s après question, 7,5 s après affirmation)
            └─► Au retour Idle → reprise auto Spotify si mis en pause par Patate, ou annonce messages en attente (inbox)
```

### 2.3 Inventaire des 43 outils locaux exposés à Muse (`link.register`)

- **Visage & conversation (2)** : `face.set_expression`, `conversation.stop` (avec drapeau `silent`).
- **Contexte & matériel** : `device.time`, `device.location`, `device.weather`, `sound.play` (dont 5 `prout` embarqués sans répétition immédiate), `camera.capture`, `head.gesture`, `head.move`, `head.check_dock` (micro-pan ±4° + gyroscope), `room.scan`, `room.save_map`, `room.list`, `room.look_at`, `room.recenter`.
- **Interface, Web & médias (10)** : `ui.show_html`, `ui.save_app`, `ui.list_apps`, `ui.open_app`, `ui.open_url`, `ui.get_logs`, `ui.show_image` (avec `keep_open`), `ui.show_video`, `ui.show_settings`, `ui.close`.
- **Jeu de Uno natif (5)** : `uno.new_game`, `uno.set_players`, `uno.play_turn`, `uno.undo_turn`, `uno.end_game`.
- **Impression (1)** : `printer.print_image` (mode couleur ou coloriage N&B, orientation auto).
- **Chromecast & Google TV (5)** : `cast.list_devices`, `cast.show_image`, `cast.stop`, `tv.now_playing`, `tv.launch_show` (Netflix / Crunchyroll via ADB).
- **Routines & boîte à messages (6)** : `routine.list`, `routine.set`, `routine.delete`, `inbox.list`, `inbox.add`, `inbox.consume`.
- **Spotify lecture seule (7)** : `spotify.search`, `spotify.play`, `spotify.play_story`, `spotify.control`, `spotify.list_favorite_playlists`, `spotify.add_favorite_playlist`, `spotify.remove_favorite_playlist`.

---

## 3. Décisions d'architecture et d'implantation (ADR)

| # | Sujet | Décision retenue | Pourquoi / Compromis |
|---|---|---|---|
| **ADR-01** | **Client 100 % C# natif `win-x86`** | Réimplémentation complète `X25519` + `Noise_XX` + Protobuf + `OpenWakeWord` en C# single-file, zéro Python/WSL sur la tablette. | L'Atom Z3745D (2 Go RAM, Windows 10 32 bits) ne supporte pas WSL2 ni les wheels Python x64 ; un seul `.exe` simplifie drastiquement le déploiement SSH et Velopack. |
| **ADR-02** | **Session enfant isolée & migration `guide.md`** | `sideChatSessionId` dédié + `DefaultGuideMarkdown` (≤ 4096 o) interdisant emails/agenda/Drive ; migration auto des guides par défaut antérieurs tout en préservant les guides custom. | Protège les données personnelles du parent sur le compte Muse tout en garantissant que les nouveaux outils (`ui.show_settings`, Spotify, Uno, etc.) sont connus de Muse après mise à jour. |
| **ADR-03** | **Réveil automatique VM (`502` / `SUSPENDED`)** | Détection de la mise en pause VM (`502` / `SUSPENDED`) au boot et sur requêtes, avec réveil automatique sans intervention manuelle dans le navigateur. | Meta Muse met en veille la VM après inactivité prolongée ; la tablette doit récupérer seule au réveil du matin. |
| **ADR-04** | **STT hybride à 3 niveaux + quota Meta ASR** | Ordre configurable dans Paramètres (`PC Whisper CUDA` ↔ `Meta Voice ASR` → fallback `Muse WAV`) avec compteur d'utilisation et plafond journalier Meta ASR. | Réduit la latence sur réseau local (GPU du PC fixe), garde une transcription rapide même PC éteint via Meta Voice ASR tout en maîtrisant son quota, et garantit un fallback sans dépendance externe. |
| **ADR-05** | **Même voix en fallback (`VoiceRepeat`) + nettoyage** | Si Muse répond en texte sans flux audio, génération TTS avec la **même voix Muse** (mécanisme `VoiceRepeat` sur texte assaini : suppression markdown `**`, retours ligne contrôlés, zéro glyph carré). | Évite de casser l'illusion de Patate avec une voix Windows SAPI robotique différente, et empêche l'affichage de carrés sur les caractères de contrôle ou le markdown brut. |
| **ADR-06** | **Protection des tâches async & fin d'écoute contextuelle** | 1) Suivi séparé `task.status` (par `task_id`, purge stale 90 s, états `pending_init`/`scheduled`/`waiting` non-bloquants) vs `agent.status`.<br>2) `LooksLikeWorkingHandoff(reply.Text)` bloque l'écoute de suivi et retarde les routines de 75 s.<br>3) `SuppressFollowUpAfterToolAction` (fenêtre 30 s) coupe l'écoute après lancement Spotify, WebApp/URL ou tour Uno joué (`UnoTurnCompleted`). | Résout les interruptions matinales observées dans les logs (`Interrupted`) où l'écoute de suivi captait le bruit ambiant pendant une tâche en cours ou après un lancement Spotify/Uno. Garde l'écoute active après `uno.new_game` ou si Muse pose explicitement une question. |
| **ADR-07** | **Retour automatique au visage (10 min / 30 min)** | Minuteur d'inactivité universel ramenant au visage EVE : **10 min** (`AppInactivityTimeout`) pour Spotify en pause, WebApps/URL (suivi d'activité JS passif dans `BridgeScript`), Paramètres ; **30 min** (`ExtendedInactivityTimeout`) pour images épinglées (`keep_open=true`) et table Uno. Jamais déclenché pendant une lecture Spotify active. | Évite qu'un écran oublié reste figé toute la journée tout en laissant suffisamment de temps pour dessiner/colorier un modèle ou jouer une partie de Uno. |
| **ADR-08** | **Navigation Web enfant (Option 1) + blocage streaming + diagnostics** | Ouverture d'URLs via `ui.open_url` dans `WebView2` avec filtrage enfant modéré (pas de mode 100 % hors-ligne bloquant les webapps par 403), **blocage volontaire des sites de streaming vidéo** (YouTube, Netflix, etc.), bouton retour navigateur, et outil `ui.get_logs` permettant à Muse d'inspecter les erreurs console JS après lancement d'une mini-app. | Permet à une enfant d'âge scolaire d'ouvrir des mini-jeux Web tout en bloquant le binge-watching vidéo sur la tablette, et donne à Muse une boucle d'auto-correction sur ses mini-apps générées. |
| **ADR-09** | **Impression & mode coloriage** | `MuseImagePrinter` imprime en couleur sur l'imprimante Windows configurée (feuille US Letter), déduit automatiquement portrait/paysage selon le ratio de l'image, et supporte la conversion préalable en dessin de coloriage N&B. Garde anti-base64 dans le prompt/tool pour éviter que Muse ne récite du base64. | Répond à l'usage quotidien de coloriage sans PC ; l'orientation auto évite le rognage. |
| **ADR-10** | **Chromecast v2 & Android TV ADB 100 % pur .NET** | Découverte mDNS/ARP + protocole Cast v2 TLS/Protobuf en C# (en ignorant les groupes Cast / ports dynamiques erronés) et client ADB TCP + authentification RSA (`adbkey`) sans binaire `adb.exe`. Détection YouTube via `dumpsys media_session` et lancement direct Netflix/Crunchyroll par deep-link. | Zéro dépendance externe sur la tablette ; contourne les bugs CEC/barre de son et les groupes Google Home qui cassaient le cast vers « Télé du haut ». |
| **ADR-11** | **Routines génériques & boîte à messages (`inbox`)** | Abandon des routines de séries codées en dur au profit de routines génériques (`schedule` avec fenêtre horaire ex. 7h15–8h00, `tv_youtube` événementielle) et d'un mode de livraison différée (`inbox.json`) matérialisé par une pastille/expression orange clignotante sur EVE + proposition en fin de discussion. | Évite d'inciter à regarder la TV au mauvais moment ; reproduit le confort asynchrone des notifications tout en gardant un déclenchement proactif sur YouTube enfant. |
| **ADR-12** | **Spotify lecture seule, PKCE embarqué & API 2026** | OAuth 2.0 PKCE sans `CLIENT_SECRET` (uniquement `CLIENT_ID`), ouvert dans `WebView2` embarqué (pour ne pas être masqué par le kiosk `TopMost`), scopes strictement **lecture seule** (aucun scope `playlist-modify-*`), favoris stockés localement dans `spotify.json` (max 16), migration vers `/v1/playlists/{id}/items` (`entry.item`), lecteur Web Playback SDK avec onglet `Histoires`, pagination infinie, mode plein écran avec fondu après 30 s, timer histoire 30 min, volume persisté et ducking conversationnel. | Empêche toute modification accidentelle des playlists du compte parent, survit au changement cassant Spotify Web API 2026, et absorbe le démarrage à froid lent de l'Atom (timeout SDK 28 s / `link.invoke` 45 s). |
| **ADR-13** | **UI Paramètres 4 onglets & icônes vectorielles SkiaSharp** | Panneau tactile natif SkiaSharp (`Audio`, `STT`, `Routines`, `Spotify`) avec icônes dessinées en vecteurs SkiaSharp / GDI+ (micro sur le bouton `Parler`, play/note dans Spotify) au lieu de glyphes Unicode (`▶`, `♫`). | Windows 10 Segoe UI ne contient pas certains glyphes (affichés en carrés `□`) ; le rendu vectoriel est net à toute taille et coûte < 1 ms. |
| **ADR-14** | **Récupération audio & CPU Atom** | `WaveInEvent` unique continu + tâche planifiée SYSTEM `--reset-audio` désactivant la veille D3 Intel SST ; désactivation du flou gaussien `enableGlow` et FPS adaptatif (30 / 15 / 5 FPS). | Stabilise le micro Intel SST sur > 24 h sans `.ps1` et ramène le CPU total autour de ~22 % sur l'Atom. |
| **ADR-15** | **Pont vocal générique WebApp ↔ Patate** | `window.patate.registerActions(spec)`, `window.patate.listen(opts?)` et `window.patate.onAction(name, params)` supportant les iframes `srcdoc` et Promises ; outils génériques `webapp.call_action` / `webapp.get_state` + contexte injecté `[WebApp active : …]`. | Zéro code spécifique par jeu dans `MuseTablet` (Uno, bingo, recette…) ; fix thread WebView2 (`BeginInvoke` avant accès `CoreWebView2`) et fix cache HTML `musefs-cache` (`no-store` pour `.html`/`.htm`). |
| **ADR-16** | **Vérification wake-word systématique + garde batterie servos** | `expectPcWakeVerify` toujours actif dès qu’un STT externe (`MetaAsr`) est disponible (suppression de `&& wakeScore < _wakeThreshold`) ; blocage automatique de toutes les commandes servos dans `MuseHeadController` lorsque la tablette est sur batterie (`PowerLineStatus.Offline`). | Élimine les faux positifs TV à score élevé (~0,96–0,99) en filtrant sur le préfixe *« Hey Patate »* en streaming (~700 ms), et évite de piloter les moteurs quand la tablette est déplacée hors socle. |
| **ADR-17** | **Détection support & cartographie pièce 3 niveaux (`rooms.json`)** | Niveau 1 : `MuseDockDetector` (`head.check_dock`, micro-pan ±4° + intégration gyro projetée sur la gravité, retry si base instable). Niveau 2 : filtre local 0 token IA (`32×24` + bande panoramique 5 vignettes avec recherche étendue `±105°`, recouvrement partiel `≥ 55 %`, fenêtre `±50°`, `NCC` + gradient horizontal `gncc`). Niveau 3 : scan serpentine multi-pitch `26°/45°` en mosaïques HD `5×2` envoyées via `/chat/stream` + `room.look_at` (auto-recalage `Δyaw` local + repli photo spill-safe) + CLI `--test-room-look`. | Permet à Patate de reconnaître la pièce, compenser un pivotement du socle sur le bureau sans coût IA, et cibler naturellement un repère en évitant le piège du pitch relatif de `head.move` et le conflit avec `SpeakerLook`. |
| **ADR-18** | **Réflexes de geste natifs, pensée en attente & journal (`docs/spec-reflexes-pensee-en-attente-patate.md`)** | Classifieur local conservateur (`MuseReflexClassifier`, début de réponse seulement, ambigu/double négation/question → aucun geste) + gate à temps injecté (`MuseReflexGate` : 1 geste/réponse, cooldown 20 s même geste, anti-double agent 8 s, `excited_wiggle` 3/jour, `listening` espacé 12 s), joué ~200 ms après le début de la TTS sans la bloquer ; garde webapp/Réglages/balayage/`SpeakerLook` réutilisée ; interrupteur persisté `head.reflexes` (défaut activé). Pensée unique persistée (`MuseThoughtStore`, `thought.set/get/clear`, expiration ~2 h, jamais dite spontanément : tap sur la bulle EveFace → directive agent `thought.get` → dit → `thought.clear(said)`). Journal JSON 30 jours (`MuseInteractionJournal` + `thought.journal`) : cooldowns par type, variété (pas 2 pensées du même type de suite sous 24 h), réflexes en agrégat quotidien. Météo : polling ~30 min (`MuseWeatherWatch`, instantané Open-Meteo structuré), événement seulement sur changement (neige/pluie/éclaircie/coucher de soleil), regard ~5 s vers le repère fenêtre de la pièce si présent + pensée, cooldown d'épisode 6 h. Pitch de repos actif uniformisé à **+45°** dans les textes de garde (guide, erreurs tête bloquée, descriptions). | Les hochements demandés après coup par l'agent arrivent désynchronisés ; seul le natif voit le texte avant la synthèse vocale. Classification conservatrice (mieux vaut rater un hochement que hocher à contresens), aucun LLM dans la boucle temps réel, et « remarquer → regarder → seulement ensuite éventuellement parler si on le demande ». |

---

## 4. Fichiers d'état locaux (`%LOCALAPPDATA%\MuseTablet\`)

| Fichier / Dossier | Rôle | Sensible / Git |
|---|---|---|
| `identity.json`, `pairing.json`, `sdk_token` | Clés Noise_XX, jeton SDK et `refresh_token` rotatif Meta Muse | **Secret** (jamais commiter ni copier sur le PC) |
| `guide.md` | Personnalité Patate et consignes outils (≤ 4096 o, migré auto si géré par l'app) | Local |
| `audio-prefs.json` | Speaker/micro sélectionnés, config STT hybride, compteurs quota Meta ASR | Local |
| `spotify.json` | `client_id`, tokens PKCE, `volume_percent`, playlists favorites locales & noms en cache | **Secret** (tokens OAuth) |
| `routines.json` | Routines `schedule` et `tv_youtube` (horaires, expiration, état) | Local |
| `inbox.json` | Messages différés en attente d'annonce | Local |
| `rooms.json` | Cartographie locale des pièces (résumé, repères `yaw/pitch`, vignettes `32×24` de référence) + diagnostics `last-room-scan-p26/p45.jpg`, `last-look-check.jpg` | Local |
| `url-filter.json` | Surcharges locales éventuelles de la politique de filtrage URL | Local |
| `adbkey`, `adbkey.pub` | Paire RSA d'authentification ADB avec les Google TV | **Secret** |
| `avatar-meta.json`, `musefs-cache/` | Cache avatar Muse et assets `sandbox://` / `/media/raw/` | Cache |
| `wake-debug/wake_*.wav` | Tampon circulaire 2,56 s sauvegardé au déclenchement (max 10 fichiers) | Debug |
| `muse.log` | Journal principal (rotatif, diag micro/STT/tâches/Spotify/TV/MAJ) | Debug |
| `muse-agent-trace.log` | Trace complète des événements `/chat/subscribe` (tâches, `title`, sous-agents, `link.invoke`/`link.result`, base64 masqué, rotation 2 Mo) | Debug |

---

## 5. Problèmes rencontrés et solutions appliquées

| Problème rencontré | Cause racine | Solution implémentée |
|---|---|---|
| **Session Muse expirée (401) après ~24 h** | `POST /device_token/refresh` envoyait `hatch-link:<mac>` au lieu de `node_id` | Envoi de `node_id` + rotation proactive toutes les 12 h (`93bb5db`). |
| **VM Muse en pause (`502` / `SUSPENDED`)** | Mise en veille serveur après inactivité | Détection auto et séquence de réveil VM au lancement et sur erreur `502`. |
| **`AlreadyAllocated` & micro Intel SST muet après ~1 min** | Réouvertures WinMM + veille D3 du pilote Intel SST produisant un bruit 1-bit `±1` (`rms=0,48`) | `WaveInEvent` unique continu + `--reset-audio` désactivant D3 + watchdogs recalibrés (`\|sample\| >= 4`, `peakRms >= 1,5`) (`1d12ce6`, `c02c3c1`). |
| **Charge CPU ~196 % sur l'Atom** | Flou gaussien logiciel 26 px à 60 FPS sur EVE | `enableGlow: false` + FPS adaptatif (`30 / 15 / 5 FPS`) → ~22 % CPU total (`c02c3c1`). |
| **Faux positifs « Hey Patate » / voix faible** | Seuil trop bas (`0.42`, `patience = 1`) ou niveau micro variable | `threshold = 0.52`, `patience = 2`, gain adaptatif, collecteur 5 essais (`--wake-collect`) et audit `wake-debug/`. |
| **Réponses parlées manquantes, doublons ou carrés à l'écran** | Réponse texte sans flux audio, doublons multi-événements, markdown `**` et retours ligne bruts | Fallback `VoiceRepeat` (même voix Muse), déduplication 22 s (`697a2ba`), `SanitizeTextForVoiceRepeat` et nettoyage du wrap des sous-titres. |
| **Tâches Muse `Interrupted` & écoute qui reste ouverte (Spotify, WebApp, Uno)** | `agent.status: idle` écrasait un `task.status` actif ; micro de suivi ouvert pendant un handoff ou après un outil terminal ; routine matinale tirée en pleine tâche | Suivi `task.status` par `task_id` (états `pending_init`/`scheduled`/`waiting` non-bloquants), `LooksLikeWorkingHandoff` (hold routines 75 s), `SuppressFollowUpAfterToolAction` (30 s) sur Spotify/WebApp/Uno (`39526dc`, `c5e9f2f`, `8a271f3`, `438114a`). |
| **Bluetooth (Bose) basculé en HFP basse qualité** | Micro Bluetooth `Hands-Free` choisi par défaut par Windows | Sélection auto micro interne `Intel SST` + sortie Bluetooth Stereo A2DP (`309e23e`). |
| **Cast échoué vers « Télé du haut »** | Confusion avec un groupe Google Cast / port dynamique | Filtrage des groupes Cast et résolution IP/port ciblée dans `MuseChromecastClient`. |
| **Spotify OAuth caché derrière Patate** | Fenêtre kiosk `TopMost = true` masquant Edge | Flux PKCE exécuté dans `MuseWebAppOverlay` embarqué (`406052e`). |
| **Playlists Spotify vides & icône cassée** | Changement API Spotify 2026 (`/tracks` → `/items`, champ `entry.item`) + `<img src="">` + `togglePlay` inactif sans contexte | Migration `/v1/playlists/{id}/items` + fallback legacy, placeholder SVG inline, auto-lancement de la playlist active (`4908062`). |
| **Démarrage à froid Spotify en échec à la voix** | L'Atom met ~12,8 s à initialiser le Web Playback SDK (> timeout initial 10 s) | Timeout `WaitForTabletDeviceReadyAsync` porté à `28 s`, `link.invoke` à `45 s`, retry 900 ms après `ready` (`1f64041`). |
| **Glyphes `▶`/`♫` affichés en carrés `□`** | Glyphes absents de Segoe UI sur Windows 10 | Remplacement par icônes vectorielles SkiaSharp / GDI+ (`c27a5f7`, `904fabe`). |
| **`CloseApp()` ne signalait pas la fermeture Spotify** | `_currentMode = "closed"` exécuté avant le test `wasSpotify` | Ordre corrigé dans `MuseWebAppOverlay.CloseApp()` (`1f293ad`). |

---

## 6. Stratégie de tests et couverture actuelle

### 6.1 Suite active : `tests/MuseTablet.Tests/` (**230 tests, 100 % verts** — 181 existants + 49 `MuseReflexesTests` du 1er janv. 2027 (ADR-18) ; précédemment 104 le 24 déc. 2026) — relancés le 24 déc. 2026 après correctif guide/test)

| Fichier de tests | Nb (`[Fact]`/`[Theory]`) | Domaines couverts |
|---|---:|---|
| `MuseProtocolAndClientTests.cs` | **36** | Cryptographie `X25519` (vecteurs RFC 7748 + rejet point nul), `Noise_XX` AEAD + anti-altération, fragmentation `NoiseTransport`, `CredentialStore`, rafraîchissement 401 `MuseApiClient`, `MuseAvatarSync`, cycle `MuseVoiceCall`/barge-in, `MuseVoiceNoteClient` (WAV/TTS/pitch/robot), `MuseLiveLink` (register, guide ≤ 4096 o, side-chat, dédup, fallback Lettres 404, contexte Uno), `OpenWakeWordEngine`, `LooksLikeQuestion`, `MuseDeviceTools` (heure/lieu/météo/Uno/WebApp/Image/Vidéo/Prout/Caméra/Tête), hystérésis `LightSensor`, normalisation audio / filtre langues non supportées, ring buffer `wake-debug`. |
| `MuseAudioSettingsTests.cs` | **34** | Persistance/repli `audio-prefs.json`, sélection speaker A2DP / micro interne, migration `guide.md`, panneau Paramètres (4 onglets `Audio`/`STT`/`Routines`/`Spotify`, hit-test, scroll, anti-rebond `WM_DEVICECHANGE`, rendu SkiaSharp), STT multi-fournisseurs (priorité, fallback croisé, plafond Meta ASR, archive 24 h), routines (`schedule`, `tv_youtube`, noirceur, expiration, présence, suppression 2-taps), `conversation.stop(silent)`, gain adaptatif wake word & détection 502 VM, wrap sous-titres, filtre URL child-safe & `ui.get_logs`, `MuseImagePrinter`, `MuseChromecastClient`, `MuseAndroidTvAdbClient`, `MuseInboxStore`, `MuseSpotifyClient` (PKCE, scopes lecture seule, recherche histoires, favoris, pagination, fullscreen, volume), `MuseSpotifyConversationDucking`, `LooksLikeWorkingHandoff`, `UnoTurnCompleted`, délais 10 min / 30 min, `ProgressiveDisclosure` (voir échecs ci-dessous), spillover caméra + trace agent. |
| `MuseFaceFramingTests.cs` | **19** | Cadrage visage ONNX YuNet, cadrage caméra, prédiction FOV / attente servo. |
| `MusePetStoreTests.cs` | **6** | Store compagnon (`patate-pet` : étoiles/jauges/accessoires — voir `docs/idees-beep-boop.md`). |
| `MuseUpdateTests.cs` | **9** | Cycle Velopack `CheckAsync` / `DownloadAndApply`, résilience NAS hors-ligne, défaut `P:\MuseMaj` (5 min), layout & hit-test des boutons Reconnecter / MAJ. |

> **Correctif du 24 déc. 2026 (les 2 échecs historiques sont résolus)** : la suite était à 102/104 à cause de désyncs guide/test —
> 1. `ProgressiveDisclosure_...` imposait un budget interne de 3000 o alors que la vraie limite Muse/SDK est **4096 o** (§1) : seuil du test aligné sur `MuseCredentialStore.MaxGuideUtf8Bytes` (toujours un garde-fou, sans couper les règles ajoutées : tête immobile en webapp/réglages, postures de tête, `game.play_roblox`/`game.play_switch`, `tv.switch_input`/`tv.launch_app`).
> 2. `CameraSpilloverJpegPadding_And_AgentTraceLog_WorkCleanly` attendait « ombres nettoyées » (raccourcie par une refonte de la ligne caméra, alors que le marqueur de migration de `EnsureAndLoadGuideMarkdown` l'exige) : mention restaurée dans la consigne caméra (« dessin recadré sans mains ni fond, ombres nettoyées »), guide à **3489 o**.
>
> Rappel : `Deploy-MuseTablet.ps1` et `Publier-MuseMaj.ps1` lancent `dotnet test` et **échouent tant que la suite est rouge** (sauf `-SkipTests`) — la suite repassée au vert le 24 déc. 2026 les débloque.

> **Projets de tests legacy** : `tests/LocalVoiceServer.Tests/` et `tests/TabletApp.Tests/` existent encore sur disque en local mais ne sont **plus versionnés** (`git ls-files` = 0, hors périmètre `MuseTablet`, branche `old_version`).

### 6.2 Limites assumées (vérification terrain sur Dell)

Les tests unitaires ne simulent pas le matériel physique ; les éléments suivants restent validés par déploiement SSH + lecture de `muse.log` sur la Dell :
- Pilote audio WinMM / Intel SST et tâche planifiée `--reset-audio`.
- Rendu réel `WebView2` / DRM Widevine Spotify Web Playback SDK / gestes tactiles multipoints.
- Tunnel réseau live vers la VM Meta Muse, appareils Chromecast/Google TV et imprimante sur le LAN.

---

## 7. Reste à faire & backlog

1. **Déployer le visage *kawaii* (`2628e2c` / `d37f3ce`) sur la Dell** et vérifier le rendu animé (joues fixes au clignement, ω fixe pendant la parole).
2. **Watchdog Wi-Fi tablette** : dès que la Dell (`192.168.0.52`) est rallumée, vérifier s’il existe un script ou une tâche planifiée Wi-Fi et le versionner dans le repo.
3. ✅ **Résolu le 24 déc. 2026 — 2 tests rouges de la suite** (voir §6.1) : (a) limite du guide tranchée — **4096 o est la vraie limite Muse/SDK** (§1), le budget interne de 3000 o du test `ProgressiveDisclosure_...` a été aligné sur `MaxGuideUtf8Bytes` (guide : 3489 o) ; (b) « ombres nettoyées » restaurée dans la ligne caméra du guide (cohérent avec le marqueur de migration). Suite **104/104 verte**, `Deploy-MuseTablet.ps1` / `Publier-MuseMaj.ps1` débloqués sans `-SkipTests`.
4. **Worktree local** `C:/Users/mathias/Work/Projects/personal_bot` : revenu sur `main` (`05e9065`) ; restent non commités les modifs `src/Simulator3D/` et du contenu exploratoire (`docs/transcript_reachy_mini_local_voice_ai.md`, `generated_images/`) à trier quand prêt.
5. **Migration Velopack sur la Dell** : lancer une fois `P:\MuseMaj\Setup.exe` puis repointer `MuseTablet.lnk` vers `%LOCALAPPDATA%\MuseTablet\MuseTablet.exe`.
6. **Mesures finales Pod Nest v2** : confirmer les cotes exactes du Mini UPS (`B0HNS3CTXL`) avant impression (le Lazy Susan réel est déjà validé dans `hardware/cad/POD_NEST_V2_GUIDE.md`).
7. **Évolutions futures suivies en issues GitHub** : notamment `#47` (*Reconnaissance du locuteur par empreinte vocale locale ONNX*), mode danse, histoires interactives, compagnon Minecraft/Hytale.

---

## 8. Commandes de référence

```powershell
# 1. Exécuter les 230 tests MuseTablet (verts au 1er janv. 2027 — §6.1)
dotnet test tests\MuseTablet.Tests\MuseTablet.Tests.csproj -c Release

# 2. Compiler le binaire autonome win-x86
dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o .\publish-musetablet

# 3. Déployer en SSH sur la Dell (192.168.0.52)
.\Deploy-MuseTablet.ps1

# 4. Publier une mise à jour Velopack sur le NAS (P:\MuseMaj)
.\Publier-MuseMaj.ps1 -Version 1.0.1

# 5. Lancer le serveur STT Whisper CUDA sur le PC fixe
.\Lancer-MuseSttServer.ps1
```
