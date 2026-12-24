# 03 — Voix & TTS (Pipeline « Mouth »)

> **En 10 secondes** : la synthèse vocale vise une voix française naturelle en **< 1 s de premier son (TTFA)** grâce au binaire natif Rust CUDA **Qwen3-TTS** (`tts-server.exe`, streaming binaire sur `:5051`), avec repli automatique transparent vers **Piper CPU** (`fr_FR-siwis-medium.onnx`) via `FallbackTtsEngine`. Les chunks PCM 24 kHz sont streamés à la tablette, qui applique un léger filtre pitch robot (+1 demi-ton).

---

## Chaîne de synthèse et lecture

```mermaid
flowchart LR
    TXT["Réponse texte LLM"] --> CLEAN["VoiceSessionHandler.CleanForTts (retire émojis/symboles)"]
    CLEAN --> FB["FallbackTtsEngine (cooldown 120 s)"]
    FB -->|Prioritaire| QWEN["QwenRustTtsEngine -> tts-server.exe :5051 (/tts-stream CUDA)"]
    FB -->|Si indispo / OOM| PIPER["PiperTtsEngine -> piper.exe CPU (22050 -> 24000 Hz)"]
    QWEN -->|"Trames binaires temps réel"| WS["WebSocket serverContent (PCM16 24 kHz Base64)"]
    PIPER -->|"PCM16 24 kHz découpé en chunks"| WS
    WS --> PLAY["TabletApp: LiveSession -> WaveOutEvent + RobotVoiceFilter (+1 demi-ton)"]
```

---

## Moteurs TTS (`src/LocalVoiceServer/Tts/`)

| Classe | Fichier | Mode | Usage & particularités |
| :--- | :--- | :--- | :--- |
| `QwenRustTtsEngine` | [`QwenRustTtsEngine.cs`](../../src/LocalVoiceServer/Tts/QwenRustTtsEngine.cs) | Streaming binaire (`IStreamingTtsEngine`) + warmup (`IWarmupTtsEngine`) | Pilote `tts-server.exe` (`qwen3-tts-candle`, Rust CUDA, 0 Python). Voix `dylan`, langue `french`. Démarre automatiquement le binaire au lancement du serveur et préchauffe les noyaux CUDA avec `"ok"`. |
| `PiperTtsEngine` | [`PiperTtsEngine.cs`](../../src/LocalVoiceServer/Tts/PiperTtsEngine.cs) | Batch CPU (`ITtsEngine`) | Lance `piper.exe --model fr_FR-siwis-medium.onnx --output-raw`, lit `stdout` et `stderr` en parallèle (`Task.WhenAll`, 0 deadlock) et rééchantillonne `22050 → 24000 Hz`. ~1,2 s par phrase. |
| `FallbackTtsEngine` | [`TtsFactory.cs`](../../src/LocalVoiceServer/Tts/TtsFactory.cs) | Décorateur streaming + batch | Si le moteur principal échoue avant le 1ᵉʳ octet audio, bascule sur le fallback pendant **120 s** de cooldown. |
| `GeminiTtsEngine` | [`GeminiTtsEngine.cs`](../../src/LocalVoiceServer/Tts/GeminiTtsEngine.cs) | Cloud REST | Option cloud (`gemini-3.8-flash-lite-tts`, voix `Puck`). |
| `SherpaTtsEngine` | [`SherpaTtsEngine.cs`](../../src/LocalVoiceServer/Tts/SherpaTtsEngine.cs) | Local ONNX CPU | Supporte `supertonic`, `kokoro`, `sherpa_vits`. |
| `WindowsTtsEngine` | [`WindowsTtsEngine.cs`](../../src/LocalVoiceServer/Tts/WindowsTtsEngine.cs) | SAPI Windows | Filet ultime sans modèle externe (`Microsoft Hortense Desktop`). |

---

## Détails techniques clés

### 1. Protocole binaire streaming de `QwenRustTtsEngine`
Sur `POST http://127.0.0.1:5051/tts-stream`, `tts-server.exe` renvoie un flux continu de trames :
```text
[chunkIndex: u32 BE][marker: u32 BE][sampleRate: u32 BE][dataLen: u32 BE][payload PCM16]
```
- `0xFFFFFFFE` (`FrameMarkerAudio`) : chunk audio immédiatement envoyé sur le WebSocket (après rééchantillonnage si `sampleRate != 24000`).
- `0xFFFFFFFD` (`FrameMarkerEnd`) : fin de synthèse.
- `0xFFFFFFFF` (`FrameMarkerError`) : message d'erreur UTF-8 déclenchant l'exception (et donc le repli Piper si aucun octet n'a encore été émis).

> **Attention mémoire (Windows Commit Charge)** : `tts-server.exe` v0.1.0 charge à la fois `--model-path` et `--custom-voice-model` (~3,6 Go VRAM chacun, ~7 Go total + commit Windows). Si le PC a trop d'applications ouvertes (commit Windows > 85 %), `tts-server.exe` renvoie `CUDA_ERROR_OUT_OF_MEMORY` et `FallbackTtsEngine` bascule automatiquement sur **Piper CPU** pendant 120 s avant de réessayer.

### 2. Endpoint HTTP `POST /api/tts`
Exposé dans [`Program.cs`](../../src/LocalVoiceServer/Program.cs#L335-L348) :
- Prend `{"text": "...", "voice": "..."}` → passe par `CleanForTts` + le même `ITtsEngine` (Qwen3-TTS → fallback Piper) → renvoie un fichier `audio/wav` 24 kHz.
- Utilisé par `TabletApp` ([`MainForm.cs`](../../src/TabletApp/MainForm.cs)) pour synthétiser les phrases dynamiques de calibration avec la même voix `aiden` que les 8 WAV embarqués (`src/TabletApp/Models/audio/enroll-*.wav`).

### 3. Nettoyage texte et filtre voix tablette
- **Serveur** : `VoiceSessionHandler.CleanForTts()` retire les émojis et symboles décoratifs (`🃏`, `😮`, `🎶`) avant synthèse, tout en gardant le texte complet pour la transcription.
- **Tablette** : [`RobotVoice.cs`](../../src/TabletApp/AI/RobotVoice.cs) et [`NAudioVoice.cs`](../../src/TabletApp/AI/NAudioVoice.cs) appliquent le filtre voix robot (`Voice:RobotFilter = true`, `Voice:PitchSemitones = 1` dans [`src/TabletApp/appsettings.json`](../../src/TabletApp/appsettings.json)).
- **Half-duplex (`Vad:AllowBargeIn = false`)** : pendant qu'un tour est actif côté serveur, les chunks micro entrants sont ignorés et `_vad.Reset()` / `_enhancer.Reset()` sont appelés pour éviter que Patate n'entende sa propre voix.
- **Cache audio des fillers outils lents (`ToolAckAudioCache`)** : au démarrage (après préchauffage de `QwenRustTtsEngine`), les très courtes phrases d'attente (`take_photo`, `search_wikipedia`, `get_weather`, `get_location`) sont pré-synthétisées en PCM 24 kHz en mémoire afin d'être envoyées instantanément (&lt; 5 ms) sans contention GPU pendant les outils lents.
