# 00 — Architecture globale

> **En 10 secondes** : **Patate** est un robot compagnon expressif composé d'une tablette Windows 32 bits (`TabletApp`), d'un serveur vocal/IA sur PC (`LocalVoiceServer`), d'un contrôleur de servos de cou (`PiServoServer`) et d'un jumeau numérique 3D (`Simulator3D`). La tablette reste fine et parle le protocole WebSocket **Gemini Live** (`BidiGenerateContent`) : on peut basculer entre Google Cloud et `LocalVoiceServer` en changeant une seule ligne dans `appsettings.json`.

---

## Vue système

```mermaid
flowchart LR
    subgraph Tablet["Tablette Dell Venue 8 Pro (win-x86)"]
        UI["Visage SkiaSharp & Plateau Uno"]
        MIC["Micro 16 kHz + WakeWord sherpa-onnx"]
        SPK["Haut-parleur 24 kHz + Pitch robot"]
        CAM["Caméra front/back (take_photo)"]
        LS["LiveSession (client BidiGenerateContent)"]
    end

    subgraph PC["PC Serveur — LocalVoiceServer (.NET 8, port 8765)"]
        EARS["Écoute : VoxLock + Silero VAD + Smart Turn + CAM++ + Parakeet"]
        BRAIN["Cerveau : VoiceSessionHandler + Meta / Ollama Vision"]
        MOUTH["Voix : Qwen3-TTS Rust CUDA (5051) -> fallback Piper CPU"]
        REC["SessionRecorder + mode --replay"]
    end

    subgraph Hardware["Mouvement tête 3-DOF (port TCP 9080)"]
        PI["PiServoServer (Go -> Raspberry Pi + PCA9685)"]
        SIM["Simulator3D (Godot 4)"]
    end

    MIC --> LS
    LS <-->|"WebSocket JSON (PCM16 16k in / 24k out + tools)"| BRAIN
    EARS --> BRAIN
    BRAIN --> MOUTH
    EARS -.-> REC
    LS --> UI
    LS --> SPK
    LS --> CAM
    LS -->|"TCP JSON lignes (yaw/pitch/roll & pistes)"| PI
    LS -.->|"Même contrat TCP en dev"| SIM
```

---

## Les 4 sous-projets du dépôt

| Dossier | Stack | Rôle | Documentation dédiée |
| :--- | :--- | :--- | :--- |
| [`src/LocalVoiceServer/`](../../src/LocalVoiceServer/) | C# .NET 8, ASP.NET Core, `sherpa-onnx`, ONNX Runtime | Serveur vocal local/hybride compatible Gemini Live (`ws://0.0.0.0:8765`, `/health`, `POST /api/tts`, `--replay`) | [01 — Écoute & STT](01-ecoute-et-stt.md), [02 — Cerveau & Tools](02-cerveau-llm-et-tools.md), [03 — Voix & TTS](03-voix-et-tts.md) |
| [`src/TabletApp/`](../../src/TabletApp/) | C# .NET 8 (`win-x86`), WinForms, SkiaSharp, NAudio, Velopack | Application embarquée sur la tablette : visage animé, wake-word, caméra, jeu Uno, gestes, mises à jour NAS | [04 — TabletApp](04-tablet-app.md), [05 — Jeu Uno](05-jeu-uno.md) |
| [`src/PiServoServer/`](../../src/PiServoServer/) | Go (ARMv6 Raspberry Pi 1) | Récepteur TCP JSON sur port `9080` pour piloter le cou 3-DOF (Pan / Tilt / Roll) | [06 — Mouvements & Simulateur](06-mouvements-et-simulateur.md) |
| [`src/Simulator3D/`](../../src/Simulator3D/) | Godot 4 (GDScript) | Jumeau numérique 3-DOF parlant exactement le même contrat TCP que `PiServoServer` | [06 — Mouvements & Simulateur](06-mouvements-et-simulateur.md) |

Dossiers annexes :
- [`tests/LocalVoiceServer.Tests/`](../../tests/LocalVoiceServer.Tests/) : 46 tests unitaires et d'intégration WebSocket xUnit.
- [`tests/TabletApp.Tests/`](../../tests/TabletApp.Tests/) : scénarios BDD Reqnroll (`.feature` en français) + captures visuelles offscreen générées dans [`docs/rapport-tests/`](../../docs/rapport-tests/).
- [`tools/TtsBench/`](../../tools/TtsBench/) : banc de comparaison TTS local (Qwen3-TTS, Piper, Supertonic, Kokoro).

---

## Contrats réseau entre composants

| Lien | Protocole | Adresse par défaut | Format |
| :--- | :--- | :--- | :--- |
| `TabletApp` ↔ `LocalVoiceServer` | WebSocket (`BidiGenerateContent`) | `ws://<IP_PC>:8765` (`/`, `/ws`, ou chemin Google) | JSON texte (audio PCM16 encodé Base64 : 16 kHz entrant, 24 kHz sortant) |
| `TabletApp` → `LocalVoiceServer` (calibration) | HTTP `POST /api/tts` | `http://<IP_PC>:8765/api/tts` | `{"text":"...","voice":"..."}` → `audio/wav` 24 kHz |
| `LocalVoiceServer` → `tts-server.exe` | HTTP `POST /tts-stream` | `http://127.0.0.1:5051` | Flux binaire de trames `[idx:u32][marker:u32][sr:u32][len:u32][pcm]` |
| `LocalVoiceServer` → `Ollama` (Vision) | HTTP `POST /api/chat` | `http://127.0.0.1:11434` | JSON Ollama avec `images` Base64 et `think: false` |
| `LocalVoiceServer` → `Meta Model API` | HTTPS `POST /v1/chat/completions` | API OpenAI-compatible | JSON `messages` + `tools` (`muse-spark-1.3-contributor`) |
| `TabletApp` → `PiServoServer` / `Simulator3D` | TCP brut (1 JSON par ligne) | `tcp://127.0.0.1:9080` | `{"yaw":…,"pitch":…,"roll":…}` ou `{"moves":[…]}` |

---

## Pourquoi cette architecture ?

1. **Tablette faible puissance (Atom `win-x86`)** : la tablette ne fait que le strict nécessaire temps réel (affichage 60 FPS SkiaSharp, micro/HP NAudio, petit wake-word `sherpa-onnx` de 5 Mo, caméra). Toute l'IA lourde (VoxLock, Silero, Smart Turn, CAM++, Parakeet, LLM, Qwen3-TTS CUDA) tourne sur le PC fixe.
2. **Protocole compatible Google Gemini Live** : `LocalVoiceServer` implémente le même dialecte WebSocket (`setup`, `realtimeInput`, `clientContent`, `toolCall`, `toolResponse`, `serverContent`) que Google. `TabletApp` n'a aucune logique « locale vs cloud » dupliquée : seul `Live:Endpoint` change.
3. **Architecture « anti-Frankenstein »** : chaque couche du pipeline audio résout **une seule cause racine** distincte (pas de filtre qui masque un défaut d'un autre filtre). Voir [01 — Écoute & STT](01-ecoute-et-stt.md).
4. **Confidentialité visuelle locale** : même quand le texte passe par un LLM cloud (Meta), les photos prises par `take_photo` sont routées exclusivement vers **Ollama local** (`gemma4:12b`) via `VisionRoutingLlmClient` — aucune photo ne quitte le réseau local.
