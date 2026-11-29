# 04 — TabletApp (Visage, Caméra, Wake-word & Mises à jour)

> **En 10 secondes** : [`src/TabletApp/`](../../src/TabletApp/) est une application WinForms .NET 8 auto-contenue **`win-x86`** conçue pour la tablette Dell Venue 8 Pro (Atom). Elle rend un visage expressif façon EVE en SkiaSharp, écoute localement « Hey Patate » via `sherpa-onnx` (~5 Mo), gère la session vocale WebSocket, la caméra (`take_photo`), la mémoire locale, les skills, et les mises à jour automatiques Velopack depuis le NAS (`P:\RobotMaj`).

---

## Cycle de vie et états principaux

```mermaid
stateDiagram-v2
    [*] --> Veille: Démarrage (visage Neutral + regard + clignement)
    Veille --> Fatigue: IdleOptions.TiredAfterMinutes (5 min)
    Fatigue --> Sommeil: IdleOptions.SleepAfterMinutes (10 min)
    Sommeil --> Veille: Tap écran / WakeWord / touche W
    Veille --> SessionLive: Tap visage / "Hey Patate" / touche D
    SessionLive --> EnPause: Tool pause_conversation (contexte conservé)
    EnPause --> SessionLive: Tap visage / "Hey Patate" (reprise)
    SessionLive --> Veille: Tool end_conversation / silence 60 s / touche D
    SessionLive --> Calibration: Tool run_calibration
    Calibration --> Veille: Fin enrôlement wake-word
    Veille --> Confirmation: Tap coin haut-gauche (quitter) ou icône MAJ
    Confirmation --> Veille: Œil gauche (X)
    Confirmation --> [*]: Œil droit (✓) -> quitter ou redémarrer MAJ
```

---

## Sous-systèmes de `TabletApp`

### 1. Visage expressif (`src/TabletApp/UI/`)
- **14 expressions** définies dans [`RobotExpression.cs`](../../src/TabletApp/UI/RobotExpression.cs) : `Neutral`, `Dead`, `Mean`, `Dizzy`, `Happy`, `Laugh`, `Love`, `Wink`, `Sleep`, `Tired`, `Thinking`, `Shocked`, `Confirm`, `Busy` (avec alias tolérants aux variantes LLM : `"angry"` → `Mean`, `"joy"` → `Happy`…).
- **Rendu pur et testable** : [`FacePainter.cs`](../../src/TabletApp/UI/FacePainter.cs) + [`RobotFaceRenderer.cs`](../../src/TabletApp/UI/RobotFaceRenderer.cs) + [`SvgFaceLoader.cs`](../../src/TabletApp/UI/SvgFaceLoader.cs) dessinent des SVG vectoriels (`docs/faces/`) avec transitions *squash-swap-stretch* de 300 ms, bouche synchronisée sur la parole et halo (`VoiceGlow`).
- **Automates découplés (temps injecté)** :
  - [`BlinkController.cs`](../../src/TabletApp/UI/BlinkController.cs) : clignements naturels réguliers.
  - [`GazeController.cs`](../../src/TabletApp/UI/GazeController.cs) : saccades de regard de surveillance.
  - [`IdleController.cs`](../../src/TabletApp/UI/IdleController.cs) + [`SleepController.cs`](../../src/TabletApp/UI/SleepController.cs) : passage progressif Neutre → Fatigué (5 min) → Endormi (10 min).

### 2. Wake-word & Calibration (`src/TabletApp/AI/`)
- [`WakeWordListener.cs`](../../src/TabletApp/AI/WakeWordListener.cs) : détection locale *always-on* **`"Hey Patate"`** via `sherpa-onnx` KWS (`sherpa-onnx-kws-zipformer-zh-en-3M`, ~5 Mo, 0 $). Seuils configurables dans la section `WakeWord` (`Threshold: 0.25`, `Score: 1.0`, `GateRms: 150.0`).
- [`WakeEnrollment.cs`](../../src/TabletApp/AI/WakeEnrollment.cs) : guide vocal de calibration pour adapter le mot-clé à la voix de l'utilisateur. Utilise les 8 WAV embarqués (`src/TabletApp/Models/audio/enroll-*.wav`, générés avec la voix Qwen3 `aiden`) et `POST /api/tts` de `LocalVoiceServer` pour les consignes dynamiques.

### 3. Session vocale, Mémoire & Skills (`src/TabletApp/AI/`, `Skills/`, `Data/`)
- [`LiveSession.cs`](../../src/TabletApp/AI/LiveSession.cs) + [`LiveProtocol.cs`](../../src/TabletApp/AI/LiveProtocol.cs) : client WebSocket `BidiGenerateContent`. Si `Live:Endpoint` est défini (ex. `ws://192.168.0.42:8765`), se connecte à `LocalVoiceServer` sans nécessiter de clé API Gemini ; sinon se connecte à Google Gemini Live (avec repli unaire [`Conversation.cs`](../../src/TabletApp/AI/Conversation.cs) + [`GeminiBrain.cs`](../../src/TabletApp/AI/GeminiBrain.cs)).
- [`PauseTracker.cs`](../../src/TabletApp/PauseTracker.cs) : mémorise l'état de pause (`pause_conversation` ou fin de tour Uno) pour reprendre avec le contexte.
- [`MemoryStore.cs`](../../src/TabletApp/AI/MemoryStore.cs) : persistance locale des souvenirs / préférences de l'enfant.
- [`SkillLibrary.cs`](../../src/TabletApp/Skills/SkillLibrary.cs) : charge dynamiquement les règles Markdown dans `src/TabletApp/Skills/` (`uno.md`, `devinette-animaux.md`, `devinette-pokemon.md`) via le tool `load_skill`.
- [`WikipediaSearch.cs`](../../src/TabletApp/AI/WikipediaSearch.cs) & [`PokedexReader.cs`](../../src/TabletApp/Data/PokedexReader.cs) : outils de connaissance locale/web appelés par le LLM.

### 4. Caméra ponctuelle (`src/TabletApp/Vision/`)
- [`CameraCapture.cs`](../../src/TabletApp/Vision/CameraCapture.cs) : ouvre Windows `MediaCapture` + `MediaFrameReader` **uniquement à la demande** (`take_photo`), en vidéo seule (ne perturbe jamais le micro NAudio), attend la convergence de l'exposition auto (spécialement calibré pour le capteur `MT9M114` de la Dell Venue 8 Pro), applique un boost gamma si la scène est sombre, redimensionne en JPEG via SkiaSharp et libère immédiatement la caméra.

### 5. Mises à jour autonomes (`src/TabletApp/Update/`)
- [`RobotUpdater.cs`](../../src/TabletApp/Update/RobotUpdater.cs) + [`VelopackUpdateSource.cs`](../../src/TabletApp/Update/VelopackUpdateSource.cs) : interroge `P:\RobotMaj` au démarrage puis toutes les `5` minutes (silencieux si hors-ligne). Quand une version supérieure existe, affiche [`UpdateIcon.cs`](../../src/TabletApp/UI/UpdateIcon.cs) ; un tap ouvre l'écran `Confirm` (`✓` télécharge, installe et redémarre).
- Publication depuis le PC de dev : `.\Publier-Maj.ps1 -Version 1.0.28-localvoice.X`.
