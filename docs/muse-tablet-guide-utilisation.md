# MuseTablet (« Patate ») — Guide des fonctionnalités et invariants UX

> Guide fonctionnel à double usage : mode d'emploi quotidien pour la famille **et** carte de contexte rapide pour tout LLM ou développeur intervenant sur le projet (déclencheurs voix/tactile, outils Muse associés et **invariants à ne jamais régresser**).  
> Voir aussi : [Architecture et décisions d'implantation](muse-tablet-architecture-et-suivi.md).

---

## 1. Voix, réveil « Hey Patate » et conversations

- **Déclencheurs** :
  - **À la voix** : dire *« Hey Patate »* (détection locale ONNX continue sur le micro interne Intel SST).
  - **Au tactile** : tap court sur le visage EVE, ou clic sur le bouton **Parler** (icône micro en haut à droite des overlays Web/Spotify).
- **Transcription (STT) & voix** :
  - Chaîne automatique configurable dans **Paramètres → STT** : serveur PC local Whisper CUDA (`MuseSttServer`) ↔ Meta Voice ASR (avec compteur & plafond quotidien) → fallback WAV natif Muse.
  - Patate répond toujours avec la **même voix Muse** (pitch `1.28x` par défaut ; tonalités via `voice.set_tone` : `tres_grave`, `patate`, `ecureuil`, **`helium` `2.35x`**, `robot`), y compris en secours via `VoiceRepeat` si Muse répond en texte seul. Le texte affiché est nettoyé (suppression du markdown `**` et des caractères de contrôle).
- **Diagnostics locaux (`device.battery`, `head.get_pose`)** :
  - **`device.battery`** : retourne le pourcentage exact de la tablette, secteur/en charge, état batterie faible et autonomie restante estimée. Alerte visuelle (`Tired`) à `<= 15 %` débranchée, et **alerte vocale proactive envoyée à Muse à `<= 10 %`** (anti-spam réinitialisé au branchement ou à `>= 20 %`).
  - **`head.get_pose`** : lit en lecture seule les angles actuels `yaw` (pan) / `pitch` (tilt) / `roll`, l'offset par rapport au repos actif (`+45°`), les limites et si les moteurs sont coupés (`relaxed`).
- **Gestes & capteurs sur le visage EVE** :
  - **Caresser** l'écran → `Love` + son `wow` ; **chatouiller** → `Laugh` + `giggle`.
  - **Secouer** la tablette → `Dizzy` + `oops`.
  - **Retourner face contre table** → `Sleep` + mode silencieux.
  - **Pièce sombre** (`< 5 lux` pendant 12 s) → `Sleep` doux (réveillable au tap ou au retour de la lumière) ; retour lumière (`≥ 15 lux`) → `Happy`.
  - **Veille batterie (wake word)** : pendant le sommeil (`Sleep`), le wake word *« Hey Patate »* est mis en pause pour économiser la batterie et reprend automatiquement au réveil (tap écran ou retour lumière).
  - **Inactivité prolongée** : tête fatiguée (`Tired`) après **45 min** sans interaction, puis endormissement (`Sleep`) après **1 h**.
  - **Caméra** : bouton photo en barre haute ou demande vocale (`camera.capture`) en **résolution native maximale** (JPEG haute qualité 95 % avec garde anti-troncature > 48 Ko pour que Muse crée toujours un fichier `device.invoke-*.json` neuf) et consigne à Muse d'**améliorer systématiquement chaque photo par IA** (netteté, lumière, fidélité sans inventer ; si c'est un **dessin**, extraire uniquement le dessin recadré sans mains ni personne/décor en fond et nettoyer les ombres/plis) puis de l'afficher (`ui.show_image(keep_open=true)`).
- **Invariants UX à préserver** :
  - Session enfant isolée (`sideChatSessionId` + `guide.md` ≤ 4096 o) : Patate ne doit **jamais** accéder aux emails, agenda ou Drive du parent.
  - Si Muse lance une tâche asynchrone (*« je regarde et je te reviens »*, `task.status` actif), **ne pas ouvrir l'écoute de suivi** et différer les routines (75 s) pour éviter toute interruption (`Interrupted`).
  - L'écoute de suivi est **coupée** après le lancement d'une musique/histoire Spotify, d'une mini-app/URL Web, d'un tour Uno joué, ou d'un `conversation.stop` / *« bye bye »*. Elle reste active après une question de Muse (12 s) ou une réponse conversationnelle simple (7,5 s).

---

## 2. Spotify — Musique & Histoires (mode lecture seule)

- **Exemples vocaux** :
  - *« Mets de la musique »* / *« Mets ma playlist KPOP »* → `spotify.play`
  - *« Raconte-moi une histoire »* (choisit au hasard dans *Histoire Enfant*) ou *« Mets une histoire de Passe-Partout »* → `spotify.play_story`
  - *« Pause »*, *« Suivant »*, *« Baisse le volume »* → `spotify.control`
  - *« Ajoute cette playlist aux favoris »* / *« Quelles sont mes playlists ? »* / *« Supprime cette playlist »* → `spotify.add_favorite_playlist`, `spotify.list_favorite_playlists`, `spotify.remove_favorite_playlist`
- **Interface tactile (overlay `WebView2`)** :
  - **Onglets** : **`Récent`** (affiché en premier, historique persistant max 100 entrées paginé par 12 cartes), playlists favorites locales (`KPOP`, `Mayssam`, etc.) + onglet **`Histoires`** (triées par écoute récente en premier + bouton *Histoire au hasard*).
  - **Accès rapide** : bouton icône note de musique (`♫`) à côté des jeux sur l'écran EVE (ouvre le lecteur si connecté, sinon Paramètres → Spotify).
  - **Fluidité** : `position_ms` transmis uniquement pour les histoires/podcasts (les musiques démarrent à `0` pour éviter le gel de buffering DRM après 2 s), et `player.getVolume()` throttlé à 1×/10 s.
  - **Grille visuelle** : grandes vignettes carrées (~150×150 px) avec **pagination infinie au scroll** sur les histoires et sur les playlists.
  - **Mode plein écran automatique** : bascule avec fondu fluide au bout de **30 s** pendant la lecture (ou au clic sur la pochette), affichant la pochette en grand et les contrôles essentiels ; retour par clic sur la pochette ou `← Voir les playlists & histoires`.
  - **Volume** : boutons `🔉` / `%` / `🔊` (pas de 8 %), niveau persisté dans `spotify.json` (synchronisé avec la voix) pour rester équilibré face à la voix de Patate.
- **Invariants UX à préserver** :
  - **Lecture seule stricte** : OAuth PKCE sans `CLIENT_SECRET` et sans aucun scope `playlist-modify-*` ; les playlists du compte Spotify parent ne peuvent jamais être altérées (les favoris sont stockés localement dans `spotify.json`, max 16).
  - **Enchaînement musique vs histoires** : les **playlists musique** (voix ou tactile) activent automatiquement le **mode aléatoire (`shuffle=true`)** ; les **histoires/podcasts** forcent **`shuffle=false`** et construisent la file séquentielle des épisodes/chapitres suivants du même podcast dans l'ordre chronologique (Chapitre 1 → 2 → 3…) jusqu'au minuteur 30 min.
  - **OAuth embarqué** : la connexion Spotify s'ouvre dans `MuseWebAppOverlay` (jamais dans un navigateur externe qui serait caché par le kiosk `TopMost`).
  - **Timer d'histoire 30 min** : toute histoire lancée (voix ou onglet `Histoires`) s'arrête après 30 min et demande *« Veux-tu continuer ? »* ; sans réponse, la lecture reste en pause.
  - **Ducking conversationnel** : dire *« Hey Patate »* ou toucher **Parler** met Spotify en pause automatiquement ; à la fin de l'échange, la lecture reprend automatiquement (sauf si l'utilisateur a demandé `pause`, changé de piste ou atteint le timer 30 min).
  - **Démarrage à froid Atom** : conserver le budget d'attente SDK `28 s` / `link.invoke` `45 s`.
  - **API 2026** : lire les pistes via `/v1/playlists/{id}/items` (`entry.item`, avec repli `entry.track`).

---

## 3. Mini-apps interactives, navigation Web enfant & médias

- **Mini-apps Web (`ui.show_html`, `ui.save_app`, `ui.list_apps`, `ui.open_app`, `ui.reload_app`, `ui.set_app_thumbnail`, `ui.get_logs`, `webapp.call_action`, `webapp.get_state`)** :
  - Patate peut générer, sauvegarder, recharger sans cache HTML (`ui.reload_app`), personnaliser la vignette (`ui.set_app_thumbnail`) et rouvrir des mini-jeux/apps HTML interactives dans `WebView2`, avec résolution transparente des assets `sandbox://` et `/media/raw/` via le proxy `musefs.musetablet.local`.
  - **Pont vocal générique** : n'importe quelle WebApp peut déclarer ses actions (`window.patate.registerActions`) et recevoir des commandes vocales via `webapp.call_action` (spec : [docs/webapps/spec-pont-vocal-webapp.md](webapps/spec-pont-vocal-webapp.md)).
  - **Humeur & sécurité moteurs** : après avoir gagné à `feed_patate` ou `patate_runner`, Patate reste heureux (`Happy`) pendant **10 min**. Quand la tablette est débranchée (`PowerLineStatus.Offline`), les commandes moteurs/servos sont automatiquement bloquées.
  - Après ouverture d'une mini-app, Muse peut appeler `ui.get_logs` pour lire les erreurs console JS et se corriger.
- **Navigation Web sécurisée (`ui.open_url`)** :
  - Permet d'ouvrir un site Web adapté (ex. mini-jeu en ligne) avec bouton **Retour** dans la barre supérieure.
  - **Filtrage enfant (Option 1)** : bloque les contenus adultes/inappropriés et **bloque volontairement tout streaming vidéo** (YouTube, Netflix, Twitch, etc.) sans imposer de blocage 403 hors-ligne qui casserait les webapps.
- **Images & vidéos (`ui.show_image`, `ui.show_video`, `ui.close`)** :
  - Affichage plein cadre sur fond noir. Option `keep_open=true` pour garder une image affichée (modèle de dessin/coloriage) sans minuterie courte ; un clic sur l'image (temporaire ou épinglée) la referme immédiatement pour revenir au visage EVE.
- **Invariants UX à préserver** :
  - **Retour automatique au visage EVE** en cas d'inactivité : **10 min** pour Spotify en pause, WebApps, URLs Web et Paramètres ; **30 min** pour les images épinglées (`keep_open=true`) et le jeu de Uno ; **jamais** pendant une lecture Spotify en cours.
  - Ne jamais laisser l'écoute de suivi ouverte juste après le lancement d'une WebApp ou d'une URL.

---

## 4. Jeu de Uno natif

- **Outils Muse** : `uno.new_game`, `uno.set_players`, `uno.play_turn`, `uno.undo_turn`, `uno.end_game`.
- **Usage** : partie jouée sur la table native SkiaSharp avec atlas de cartes réel ; bouton `Ranger Uno` en barre haute.
- **Invariants UX à préserver** :
  - Muse doit **toujours** utiliser les outils natifs `uno.*` et jamais générer un Espace HTML Uno.
  - Quand Patate vient de jouer son tour (`UnoTurnCompleted`), **ne pas laisser le micro en écoute de suivi** (c'est au joueur humain de jouer puis de rappeler Patate). En revanche, l'écoute de suivi reste active juste après `uno.new_game` (pour annoncer le jeu / les joueurs).
  - La table Uno bénéficie du délai d'inactivité étendu à **30 min** avant retour au visage.

---

## 5. Impression & mode coloriage

- **Outil Muse** : `printer.print_image` (format US Letter couleur sur l'imprimante Windows de la tablette).
- **Usage** :
  - *« Imprime cette image »* : imprime en couleur avec détection automatique **portrait / paysage** selon le ratio de l'image.
  - *« Imprime la version coloriage »* : convertit d'abord l'image en dessin au trait noir et blanc adapté au coloriage avant d'imprimer.
- **Invariant UX à préserver** :
  - Ne jamais réciter ni afficher du base64 à l'oral ou à l'écran lors de la préparation/impression d'une image.

---

## 6. TV Samsung Frame & Google TV (« Télé du haut » / « Télé du bas »)

- **Registre local (`tv-devices.json`) & détection automatique** (voir [docs/samsung-frame.md](samsung-frame.md)) :
  - Géré depuis **Paramètres → TV** (zéro IP/MAC codée en dur) : bouton **Détecter les TV** (Samsung `:8001/api/v2/` + Google TV `:8008` + récupération **MAC** via ARP / `wifiMac`), **+ Ajouter / Associer** (token dédié `samsung-<id>-token.txt` par TV Samsung, test ADB `5555` pour Google TV), **Renommer** et **Suppr.** (2 taps). Migration transparente depuis `samsung-frame.json`.
- **Outils TV génériques (`tv.list_devices`, `tv.switch_input`, `tv.launch_app`, `tv.now_playing`, `tv.launch_show`)** :
  - **`tv.list_devices`** : liste les TV enregistrées (nom, type, IP, présence MAC WoL, état d'association).
  - **`tv.switch_input(input, device?, power_on=true)`** : vérifie `PowerState` sur la Samsung ciblée ; si déjà `on` (ou `Unknown`), bascule directement sans paquet d'allumage. Sinon, tente **Wake-on-LAN** (MAC enregistrée), puis `KEY_POWER` uniquement en `standby` confirmé avec token existant (jamais de popup de pairing ni d'extinction accidentelle). Canaux après réveil : `com.samsung.tv.mobilebff` puis repli télécommande `KEY_HDMIn`.
  - **`tv.launch_app(device, app)`** : lance une app (`moonlight`, `steamlink`, `youtube`, `netflix`, `crunchyroll` → `com.crunchyroll.crunchyroid`) via ADB sur une Google TV enregistrée.
  - **`tv.now_playing` / `tv.launch_show`** : détection lecture (notamment YouTube enfant) et deep-link Netflix/Crunchyroll.
  - Les raccourcis `game.play_roblox` (PC/HDMI2) et `game.play_switch` (Moonlight + HDMI1) réutilisent le même helper `PowerOnAndSwitchSamsungAsync` (timeout `60 s`).
- **Caster une image (`cast.list_devices`, `cast.show_image`, `cast.stop`)** :
  - Permet d'afficher une image de Patate directement sur *Télé du haut* ou *Télé du bas* en Google Cast v2 natif (en filtrant les groupes Cast parasites).
- **Invariant UX à préserver** :
  - Sur Netflix, privilégier le **profil enfant** (et non le profil adulte).

---

## 7. Routines, outils à la demande & boîte à messages différés (`inbox`)

- **Routines & Outils (`routine.list`, `routine.set`, `routine.delete`)** :
  - **Planifiées (`trigger="schedule"`)** : ex. *Briefing du matin* à `07:15`, expirant à `08:00` (heure d'école), avec garde chambre sombre et détection de présence.
  - **Événementielles (`trigger="tv_youtube"`)** : déclenchées automatiquement lorsqu'une vidéo YouTube enfant est détectée sur la TV pour proposer une alternative plus intéressante.
  - **Outils / commandes à la demande (`trigger="command"` + `triggers`)** : ex. *Jouer à Roblox*, *Lancer Crunchyroll*, *Lancer Netflix* — jamais déclenchés par horaire, index compact injecté uniquement si au moins un outil existe, exécutables manuellement via **`Lancer`** (sans notion d'heure, jour ou lumière).
  - Chaque routine planifiée/événementielle peut soit **parler immédiatement**, soit **mettre son message en file d'attente** (`inbox`).
- **Boîte à messages (`inbox.list`, `inbox.add`, `inbox.consume`)** :
  - Lorsqu'un ou plusieurs messages attendent, EVE affiche un **indicateur visuel orange clignotant** qui invite à cliquer.
  - Si personne ne clique mais qu'une discussion a lieu, Patate propose à la fin : *« J'ai des messages pour toi, veux-tu les écouter ? »*.
- **Invariant UX à préserver** :
  - Ne jamais réintroduire de routine hardcodée qui incite proactivement à allumer la TV hors demande ou hors événement `tv_youtube`.

---

## 8. Paramètres tactiles & maintenance

- **Accès** : icône **engrenage** en haut à droite du visage EVE, ou à la voix (*« montre-moi les paramètres »* → `ui.show_settings`).
- **6 onglets natifs SkiaSharp** :
  1. **Tête** : adresse IP du Robot Controller et tests rapides moteurs (`Repos`, `Dormir`, `Couper PWM`).
  2. **Audio** : choix Speaker (A2DP) / Micro (Intel SST) à chaud avec refresh auto `WM_DEVICECHANGE`, boutons *Tester le son*, *Reset audio* (`--reset-audio` sans UAC), *Reconnecter* et *MAJ Velopack* (`P:\MuseMaj`).
  3. **STT** : ordre des fournisseurs (PC Whisper CUDA ↔ Meta Voice ASR), affichage de la conso / quota Meta ASR, test wake word.
  4. **TV** : détection LAN des TV Samsung et Google TV, association token Samsung / test ADB Google TV, renommage et suppression sécurisée en **2 taps**.
  5. **Routines** : filtres **`Toutes` / `Routines` / `Outils`**, cartes visuellement distinctes (heure/événement vs badge orange `Outil` + bouton **`Lancer`**), bannière des messages en attente, suppression en **2 taps**.
  6. **Spotify** : connexion OAuth PKCE embarquée (avec bouton *Coller* pour le `Client ID`), liste scrollable des playlists favorites avec boutons **Lire** et **Suppr** (2 taps) et noms mis en cache.
- **Sortie de l'application** : bouton `×` en haut à gauche en **double-tap** (évite les fermetures accidentelles par un enfant).
