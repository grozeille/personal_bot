# Spec — « Esquive les murs » : détection de la tête par caméra

Date : 2027-01-01
Statut : implémenté le 2027-01-01 (natif MuseTablet via Orca, commit 1166e14 ; mode Caméra « Avec ma tête » dans la webapp WebGL)
Jeu : `webapps/patate-esquive-webgl.html` (webapp HTML autonome, WebGL1, résolution interne 800×500 par défaut ; la spec visait au départ la version Canvas, même contrat)
Mesure de référence sur la Dell Venue 8 Pro (Atom Z3740D, 2 Go) : ~50 FPS, pire image ~33 ms, sans caméra.

## 1. Objectif et principes

Le joueur (Mathias pour les tests, Mayssam ensuite) esquive les murs avec sa vraie tête :
gauche, droite ou baisse-toi. Pas de position centre (décision du 2026-12-31 : risque de
confusion centre/bas en détection).

Principes non négociables :

1. **Détection 100 % locale.** YuNet/ONNX déjà embarqué dans MuseTablet
   (`MuseYuNetFaceDetector`, modèle `face_detection_yunet_2023mar.onnx` ~230 Ko).
   Aucune image ne quitte la tablette, aucune image n'est transmise à la webapp :
   seulement des coordonnées normalisées.
2. **Pas de `getUserMedia` dans la webapp** (pas de handler de permission caméra
   WebView2, détection JS/WASM trop lourde sur l'Atom), pas de Muse vision par mur
   (latence, image dans le cloud).
3. **La tête du robot ne bouge pas** pendant le jeu (règle webapp interactive) :
   la caméra est fixe, c'est le joueur qui bouge.
4. **Échec doux** : visage perdu = pause du mur, jamais un BOUM injuste.
5. Le mode tactile actuel (doigt/boutons) et la démo auto restent inchangés.
   Le mode Caméra est un troisième mode, choisi à l'écran d'accueil.

## 2. État du code existant (relu le 2027-01-01, clone VM — peut être en retard sur le source local)

- `src/MuseTablet/Muse/MuseYuNetFaceDetector.cs`
  - `DetectedFace(X, Y, Width, Height, Score, RightEyeX/Y, LeftEyeX/Y, NoseX/Y)`
    en pixels de l'image source ; `TargetX/TargetY` = milieu des yeux si présents.
  - `CreateDefault(inputWidth=320, inputHeight=256, scoreThreshold=0.60, nmsThreshold=0.30)`,
    `IntraOpNumThreads=2`, `InterOpNumThreads=1`.
  - `DetectFromBgra(byte[], w, h)` et `DetectFromJpeg(byte[])`.
- `src/MuseTablet/Muse/MuseFaceFramer.cs`
  - Boucle temps réel existante : `MediaCapture` caméra avant
    (`CameraCapture.ListCamerasAsync` / `ResolvePreferredName(CameraFacing.Front)`),
    format préféré ≤ 640×480 à ≥ 10 fps, `MediaFrameReader` Bgra8
    `AcquisitionMode.Realtime`, garde anti-réentrance `Interlocked processing`,
    warmup (≥ 4 images, ≥ 350 ms, luminance moyenne ≥ 12, ou ≥ 1100 ms),
    `DetectFromBgra` par image traitée, journalisation `infer=…ms`.
  - Verrou caméra global : `MuseDeviceTools.HighResCameraGate` (SemaphoreSlim 1,1),
    `IsCameraFramingActive` quand le verrou est pris.
- `src/MuseTablet/UI/MuseWebAppOverlay.cs`
  - Pont JS injecté à la création du document (`AddScriptToExecuteOnDocumentCreatedAsync`) :
    `window.patate.send(text)`, `close()`, `action(name, data)`,
    `registerActions(spec)`, `listen(opts)` ; `window.__patateDispatchAction(callId, name, params)`
    cherche `window.patate.onAction` puis dans les iframes.
  - Messages webapp → natif (`HandleWebMessage`) : `close`, `activity`, `say`,
    `action` (→ événement `WebActionRequested(name, dataJson)`), `register_actions`,
    `action_result`, `listen`, `log`.
  - Natif → webapp : `CoreWebView2.ExecuteScriptAsync(script)` sur le fil UI
    (voir `CallActionAsync` : `BeginInvoke` si `InvokeRequired`).
  - `CloseApp()` / `DestroyWebView()` : points d'arrêt obligatoires du suivi.
  - Attention iframe : le jeu déployé tourne dans une iframe (chargeur) ; le pont est
    injecté dans le document externe et aussi dans le `<head>` de l'iframe par le
    chargeur. Tout push natif → jeu doit atteindre l'iframe (voir §4.4).
- `src/MuseTablet/UI/MuseTabletForm.cs`
  - `HandleWebOverlayAction(actionName, dataJson)` reçoit les `window.patate.action(...)`
    de la webapp (ex. `open_game`, `spotify_ready`, `game_won`).
- Webapp `patate-esquive-les-murs` : actions déclarées via `registerActions`,
  `onAction` (dont `state` avec télémétrie FPS), notification de victoire par
  `window.patate.action('game_won', …)` + `send(...)` une seule fois.
  Télémétrie : ligne `console.log` `[esquive-fps] {…}` toutes les 5 s en partie/démo,
  résumés `start` / `level_end` / `game_won` / `game_lost`, lisible via `ui.get_logs`.

## 3. Architecture

```
Caméra avant 640×480 (MediaFrameReader Bgra8, Realtime)
  → MuseFaceTracker (nouveau, natif) : throttle 10–15 Hz, YuNet 320×256,
    choix du visage, normalisation, miroir X
  → ExecuteScriptAsync : window.__patateFace({...})   (document + iframe)
  → Webapp : calibration, classification gauche/droite/bas, verdict à l'impact
Webapp → natif : window.patate.action('face_tracking_start' | 'face_tracking_stop', {...})
```

## 4. Côté natif MuseTablet

### 4.1 Nouveau service `MuseFaceTracker`

Fichier suggéré : `src/MuseTablet/Muse/MuseFaceTracker.cs`.
Réutiliser le patron de `MuseFaceFramer.LookAtSpeakerAsync` (sélection caméra,
format, reader, warmup, garde `processing`), sans pilotage de tête ni sweep.

API suggérée :

```csharp
internal sealed record FaceSample(
    bool Found, double Cx, double Cy, double W, double H,
    double Score, int Faces, long Tms, double InferMs);

internal sealed class MuseFaceTracker : IAsyncDisposable
{
    public event Action<FaceSample>? SampleReady;
    public event Action<string>? StatusChanged; // "starting" | "running" | "error:…"
    public Task StartAsync(CancellationToken ct = default);
    public Task StopAsync();
    public bool IsRunning { get; }
}
```

### 4.2 Boucle de détection

- Prendre `MuseDeviceTools.HighResCameraGate` avant d'ouvrir la caméra, le relâcher
  à l'arrêt (même discipline que `MuseFaceFramer`). Si le verrou est déjà pris
  (photo, look_at_face en cours) : ne pas attendre indéfiniment — échouer proprement
  avec un statut `error:camera_busy` poussé à la webapp (voir §4.4), ou attendre
  au maximum ~2 s. Trancher à l'implémentation, mais jamais de blocage silencieux.
- Format : préférer ≤ 640×480 ≥ 10 fps, comme l'existant. Ne pas monter en résolution.
- **Throttle d'inférence : une détection toutes les 66 à 100 ms** (10–15 Hz),
  paramètre `targetHz` borné [5, 20], défaut 12. Les images entre deux inférences
  sont ignorées (garde `processing` existante + horodatage de dernière inférence).
  Justification : le jeu tourne à ~50 FPS sur le même CPU ; 12 Hz suffit pour
  placer une tête, le verdict utilise une médiane sur ~300 ms.
- Warmup identique à l'existant (images sombres de démarrage ignorées) ; pendant le
  warmup, pousser `found:false` avec `status:"starting"` plutôt que rien.
- Détecteur : `MuseYuNetFaceDetector.CreateDefault()` tel quel pour commencer
  (320×256, seuil 0,60). Si le CPU souffre, essayer `IntraOpNumThreads=1`
  (paramètre à exposer) avant de toucher au seuil.
- Mesurer `inferMs` par détection (Stopwatch, comme l'existant) et le joindre
  à l'échantillon : c'est la donnée qui dira si 12 Hz tient sur l'Atom.

### 4.3 Choix et normalisation du visage

- 0 visage → `found:false` (avec `faces:0`), poussé au même rythme.
- ≥ 1 visage : choisir le visage suivi. Règle : le plus proche (distance euclidienne
  des centres normalisés) du dernier centre suivi ; à froid, le plus grand
  (`Area`) au-dessus du seuil. Ne jamais sauter d'une personne à l'autre en cours
  de partie sans passer par `found:false`.
- Centre : `TargetX/TargetY` (milieu des yeux) si les yeux sont présents, sinon
  centre de boîte. Normaliser par la taille d'image : `cx = TargetX / imgW`, etc.
  `w = Width / imgW`, `h = Height / imgH`.
- **Miroir horizontal** : `cx = 1 - cx`. Le joueur qui se penche à sa droite doit
  voir le robot aller à droite de l'écran. (Vérifier en vrai : si la caméra avant
  de la Dell livre déjà une image miroir, retirer l'inversion — test §8.2.)
- Arrondir à 4 décimales dans le JSON poussé. `tms` = millisecondes monotones
  depuis le démarrage du suivi (Stopwatch), pas l'heure murale.

### 4.4 Push vers la webapp

- Format d'échantillon poussé :

```js
window.__patateFace && window.__patateFace({
  found: true, cx: 0.5231, cy: 0.4412, w: 0.2410, h: 0.3180,
  score: 0.91, faces: 1, tms: 123456, inferMs: 38.5
});
```

- Statuts poussés par le même canal, champ `status` :
  `starting`, `running`, `stopped`, `error:camera_busy`, `error:no_camera`,
  `error:<message court>`. Un échantillon `found:false` accompagne les erreurs.
- **Iframe** : le jeu tourne dans une iframe du chargeur. Le push doit appeler
  `__patateFace` dans le document externe ET dans chaque iframe accessible,
  sur le modèle de `__patateDispatchAction` (boucle `querySelectorAll('iframe')`,
  try/catch par frame). Le script poussé doit être autonome et défensif :
  aucune exception si le jeu n'a pas encore défini le handler.
- Sérialiser le JSON avec `JsonSerializer.Serialize` (jamais de concaténation
  de chaînes avec des valeurs non échappées).
- `ExecuteScriptAsync` sur le fil UI uniquement (`BeginInvoke` si requis),
  fire-and-forget, erreurs avalées et journalisées au plus une fois par seconde.
- Ne pas pousser si la webapp est fermée ou si le suivi a été arrêté entre-temps
  (jeton de génération incrémenté à chaque start/stop, vérifié avant chaque push).

### 4.5 Démarrage / arrêt

- Déclencheurs webapp → natif, via le pont existant :
  - `window.patate.action('face_tracking_start', { targetHz: 12 })`
  - `window.patate.action('face_tracking_stop', {})`
  Traités dans `MuseTabletForm.HandleWebOverlayAction` (ou directement dans
  l'overlay si plus propre — mais garder un seul point d'entrée).
- Idempotence : start quand déjà en marche = no-op (renvoyer le statut courant) ;
  stop quand arrêté = no-op.
- **Arrêts automatiques obligatoires** : `CloseApp()`, `DestroyWebView()`,
  navigation/rechargement de la webapp, fermeture de l'application.
  La caméra ne doit jamais rester ouverte après la sortie du jeu.
- Conflits : pendant le suivi, `camera.capture` / `head.look_at_face` qui prennent
  le même verrou doivent échouer proprement ou attendre — comportement actuel du
  verrou à préserver, pas de double ouverture caméra.
- Journalisation : start/stop/erreurs dans le log applicatif, avec format caméra,
  Hz réel moyen et `inferMs` moyen toutes les ~10 s (pas par échantillon).

### 4.6 Ce que le natif ne fait pas

- Pas de calibration, pas de classification gauche/droite/bas, pas de verdict :
  tout ça vit dans la webapp (réglable sans rebuild natif).
- Pas de lissage lourd côté natif : échantillons bruts, la webapp lisse.
  (Un rejet des détections `score < 0,60` est déjà fait par le détecteur.)
- Pas de sauvegarde d'images, pas de miniature, pas de JPEG. Zéro persistance.

## 5. Côté webapp `patate-esquive-les-murs`

### 5.1 Modes

Écran d'accueil : trois entrées — **Commencer** (tactile, actuel),
**Avec ma tête** (caméra, nouveau), **Démo auto** (actuel).
Si `window.patate` est absent (navigateur de bureau) ou si le natif répond
`error:*`, le bouton caméra affiche un message clair et le jeu reste jouable
au tactile. Aucun plantage.

### 5.2 Réception des échantillons

```js
window.__patateFace = function (s) { /* anneau des ~30 derniers échantillons */ };
```

- Anneau borné (30 échantillons), aucun tableau qui grandit sans borne.
- Échantillon périmé : si aucun échantillon depuis > 500 ms, considérer le visage
  perdu (même traitement que `found:false`).
- Lissage d'affichage : moyenne exponentielle légère sur `cx, cy` (α ≈ 0,5)
  pour le robot à l'écran ; le verdict utilise les échantillons bruts (médiane).

### 5.3 Calibration

Écran dédié avant la partie, et bouton « Recalibrer » accessible en pause :

1. Consigne : « Mets ta tête dans l'ovale et ne bouge plus ! »
   Ovale cible au centre, point représentant le centre du visage détecté en direct,
   anneau de progression.
2. Collecte pendant ~1,5 s des échantillons `found:true` (≥ 10 échantillons
   valides requis à 12 Hz). Référence = médianes `cx0, cy0, w0, h0`.
3. Critères d'acceptation, sinon message correctif et on recommence la collecte :
   - taille : `0,15 ≤ w0 ≤ 0,38` (sinon « rapproche-toi » / « recule un peu ») ;
   - centrage : `0,32 ≤ cx0 ≤ 0,68` et `0,25 ≤ cy0 ≤ 0,65`
     (sinon « mets-toi bien en face de Patate ») ;
   - stabilité : écart-type de `cx` et `cy` < 0,02 (sinon « tiens-toi tranquille ») ;
   - score moyen ≥ 0,65.
4. Validation éclair (optionnelle mais recommandée) : « Penche-toi à gauche… »
   puis droite, puis baisse-toi, chacun tenu ~0,6 s. Sert à vérifier le sens
   miroir et l'amplitude réelle du joueur ; si un côté n'atteint pas le seuil
   par défaut, adapter le seuil de ce côté à 70 % de l'amplitude mesurée
   (borné, voir §5.4). Pour Mayssam, garder ça ludique et rapide ; possibilité
   de passer (« Jouer directement ») avec les seuils par défaut.
5. Recalibration automatique proposée (pas imposée) si `w` médian sur 3 s
   s'écarte de `w0` de plus de ±35 % : le joueur a changé de distance.

La calibration n'est pas persistée entre sessions (distance et posture changent) ;
elle peut l'être dans la session (revanche sans recalibrer si le visage est
toujours au même endroit).

### 5.4 Classification

Déplacements en unités de taille de visage (indépendant de la distance) :

```
dx = (cx - cx0) / w0
dy = (cy - cy0) / h0
```

Seuils par défaut, à régler en vrai (Mathias puis Mayssam) :

| Zone | Entrée | Sortie (hystérésis) |
|---|---|---|
| Gauche | `dx < -0,75` | `dx > -0,55` |
| Droite | `dx > +0,75` | `dx < +0,55` |
| Baissé | `dy > +0,65` | `dy < +0,45` |

- Priorité si plusieurs zones : baissé d'abord si `dy` dépasse nettement,
  sinon le côté dominant ; en pratique les murs ne demandent qu'une zone.
- Le robot Patate à l'écran suit `dx, dy` en continu (bornés à ±1,2 / 0…1,1),
  pour que le joueur voie exactement ce que le jeu voit. C'est le retour visuel
  principal ; le garder fluide même à 12 Hz d'échantillons (interpolation).
- Seuils adaptés par la validation éclair bornés : entrée gauche/droite
  dans [0,45 ; 0,95], baissé dans [0,40 ; 0,85].

### 5.5 Verdict au passage du mur

- À l'instant d'impact (même moment que le verdict tactile actuel) :
  prendre les échantillons `found:true` des dernières ~350 ms,
  en garder au plus 3–5, calculer la médiane de `dx` et `dy`, classer.
- Succès si la zone classée = ouverture du mur (après bascule éventuelle :
  c'est l'ouverture finale qui compte, comme au tactile).
- Si moins de 2 échantillons valides dans la fenêtre : pas de BOUM —
  traiter comme visage perdu (§5.6), mur repoussé/pausé.
- « Baisse-toi » exige un vrai `dy` : disparaître du cadre ne valide pas.
  La calibration place le joueur assez loin pour baisser la tête en restant visible.
- Journaliser chaque verdict dans la télémétrie existante, préfixe distinct :
  `[esquive-face] {"event":"verdict","level":…,"wall":…,"need":"gauche",
  "got":"gauche","dx":-0.92,"dy":0.10,"ok":true,"samples":4}`
  et un résumé par niveau : taux de détection, `inferMs` moyen si fourni.
  Jamais via `patate.send` (aucun bruit dans la discussion).

### 5.6 Visage perdu, pause, reprise

- `found:false` ou échantillons périmés pendant > 500 ms en pleine approche :
  geler l'approche du mur (le couloir s'arrête), afficher « Je ne te vois plus ! »
  avec le point de visage dès qu'il réapparaît.
- Reprise : visage revu stable ~400 ms → compte à rebours court (ou reprise
  immédiate si le mur était encore loin), puis l'approche repart.
- Perte > 10 s : proposer « Recalibrer » ou « Continuer au doigt ».
- Plusieurs visages (`faces ≥ 2`) : le natif suit le bon ; la webapp n'affiche
  rien de spécial, sauf si le suivi saute (changement brutal de `w`) → pause douce.

### 5.7 Fin de partie et nettoyage

- Victoire/défaite/retour accueil : `face_tracking_stop` envoyé au natif.
- `game_won` inchangé (une seule notification).
- La télémétrie `[esquive-fps]` continue de fonctionner en mode caméra :
  c'est elle qui mesurera le coût réel de YuNet sur les FPS du jeu.

## 6. Contrat d'interface (résumé)

Webapp → natif (`window.patate.action`) :

| Action | Données | Effet |
|---|---|---|
| `face_tracking_start` | `{ targetHz?: 5–20 }` | Démarre caméra + YuNet, push d'échantillons |
| `face_tracking_stop` | `{}` | Arrête tout, relâche le verrou caméra |

Natif → webapp (`window.__patateFace(sample)`, document + iframes) :

```json
{ "found": true,  "cx": 0.5231, "cy": 0.4412, "w": 0.2410, "h": 0.3180,
  "score": 0.91, "faces": 1, "tms": 123456, "inferMs": 38.5 }
{ "found": false, "faces": 0, "tms": 123540, "inferMs": 35.2 }
{ "found": false, "status": "starting", "tms": 0 }
{ "found": false, "status": "error:camera_busy", "tms": 0 }
```

## 7. Performance — budget et mesures

- Référence sans caméra : ~50 FPS, pire image ~33 ms (Mathias, 2027-01-01).
- Objectif avec caméra : jeu ≥ 40 FPS moyen, pire image ≤ 50 ms hors transitions.
- Leviers si ça ne tient pas, dans l'ordre : `targetHz` 12 → 8 ;
  `IntraOpNumThreads` 2 → 1 ; entrée YuNet 320×256 → 256×192 (vérifier la
  détection de petit visage) ; jamais en dessous de 6 Hz (verdict trop pauvre).
- Mesure : partie complète en mode caméra, lire `[esquive-fps]` et
  `[esquive-face]` via `ui.get_logs`, comparer aux chiffres sans caméra.

## 8. Tests d'acceptation

### 8.1 Natif seul
1. Start depuis une webapp de test : échantillons à ~12 Hz, `found` cohérent,
   `inferMs` journalisé.
2. Stop, fermeture webapp, retour accueil : caméra éteinte (voyant/plus d'échantillons),
   verrou relâché (`camera.capture` refonctionne juste après).
3. Start pendant une capture photo : erreur propre `error:camera_busy`, pas de crash,
   pas de double ouverture.
4. Double start / double stop : no-op.

### 8.2 Sens et géométrie (en vrai, Mathias)
1. Se pencher à sa droite → `cx` augmente, robot à droite. Sinon inverser le miroir.
2. Calibration acceptée en < 5 s à distance normale ; messages correctifs justes
   quand on est trop près/loin/de travers.
3. Gauche/droite/baissé reconnus sans forcer, retour au centre sans oscillation.

### 8.3 Jeu complet
1. Partie caméra complète jusqu'à la victoire, verdicts journalisés cohérents
   avec ce que le joueur a fait.
2. Sortir du cadre en pleine approche : pause, pas de BOUM, reprise propre.
3. Deuxième personne dans le champ : le suivi reste sur le joueur calibré.
4. FPS avec caméra dans le budget §7, sinon appliquer les leviers et remesurer.
5. Modes tactile et démo inchangés ; victoire notifiée une seule fois.

## 9. Hors périmètre v1

- Reconnaissance d'identité (qui joue), suivi des mains/corps, pose 3D.
- Snapshot d'impact pour debug parent (envisagé, seulement local, rien conservé
  par défaut — à décider séparément).
- Persistance de la calibration entre sessions.
- Autres jeux consommateurs du suivi (le contrat §6 est générique exprès).

## 10. Ordre d'implémentation suggéré

1. Natif : `MuseFaceTracker` + actions start/stop + push iframe, testé avec une
   mini webapp de diagnostic (point + chiffres) — valider sens miroir et `inferMs`.
2. Webapp : réception, calibration, classification, robot qui suit la tête,
   sans verdict (mode entraînement libre).
3. Webapp : verdict, pause visage perdu, télémétrie `[esquive-face]`.
4. Réglage des seuils sur Mathias, puis sur Mayssam ; mesure FPS finale.
