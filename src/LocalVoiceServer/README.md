# LocalVoiceServer (.NET 8)

Serveur vocal local compatible avec le protocole WebSocket Gemini Live (`BidiGenerateContent`) utilisé par `TabletApp`.
Il tourne sur le PC de dev (Windows, RTX 4070 Ti SUPER + Ollama) et permet à la tablette Dell Venue 8 Pro de garder exactement la même `LiveSession`, les mêmes tools (`set_emotion`, `play_gesture`, `take_photo`, `uno_*`, `pause_conversation`, etc.) et le même flux audio (16 kHz PCM in / 24 kHz PCM out).

## Lancer le serveur

```powershell
dotnet run --project src/LocalVoiceServer/LocalVoiceServer.csproj
```

Par défaut, le serveur écoute sur `0.0.0.0:8765` :
- WebSocket : `ws://<IP_PC>:8765` (accepte `/`, `/ws`, ou le chemin Google `BidiGenerateContent`)
- État / diagnostic : `http://<IP_PC>:8765/health`

### Pare-feu Windows (pour la tablette sur le réseau local)

```powershell
New-NetFirewallRule -DisplayName "LocalVoiceServer 8765" -Direction Inbound -Protocol TCP -LocalPort 8765 -Action Allow
```

## Pointer `TabletApp` vers le serveur local

Dans `src/TabletApp/appsettings.json` (ou via la variable d'environnement `LIVE_ENDPOINT`) :

```json
"Live": {
  "Endpoint": "ws://<IP_PC>:8765",
  "Voice": "Sadaltager"
}
```

Laisser `"Endpoint": ""` revient à l'endpoint Google Gemini Live par défaut.
Lorsqu'un endpoint local est configuré, `TabletApp` peut démarrer une discussion sans clé API Gemini.

## Pipeline & configuration (`appsettings.json`)

| Brique | Providers supportés | Défaut actuel |
| --- | --- | --- |
| **Isolation voix** | **VoxLock** ONNX int8 (`sherpa-onnx` Target-Speaker Extraction, activé après la 1ʳᵉ phrase, `NumThreads=2`, skip silence pur), `gtcrn`, `dpdfnet`, `off` | `voxlock` |
| **VAD & fin de tour** | `silero` (**Silero VAD** via `sherpa-onnx` + pre-roll exact `350 ms`) + **Pipecat Smart Turn v3.2** ONNX (`400 ms` si fin de phrase, `1800 ms` sur hésitation), `energy` | `silero` + `smart-turn` |
| **Verrou locuteur** | **CAM++** (`3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx`) + proximité relative + reprise par mot-clé `"patate"` | Activé (`thr=0.36`) |
| **STT** | `parakeet` (**Parakeet TDT 0.6B v3 int8** via `sherpa-onnx`, `BlankPenalty=-2`, padding `1,5 s`, normalisation `-3 dBFS`, filtres rires/parasites), `sherpa_whisper` (`whisper-small`), `whisper_http`, `gemini`, `windows` | `parakeet` |
| **LLM** | `meta` (`muse-spark-1.3-contributor` OpenAI-compatible) + vision `ollama` (`gemma4:12b`), `ollama`, `hybrid`, `gemini` | `meta` + `vision:ollama` |
| **TTS** | `qwen_rust` (**Qwen3-TTS Rust CUDA** `/tts-stream` binaire temps réel, 0 Python), `piper` (CLI CPU), `gemini`, `supertonic`, `kokoro`, `sherpa_vits`, `windows` + `FallbackTtsEngine` | `qwen_rust` (`aiden`, `cuda`) → fallback `piper` |

### Enregistrement & rejeu déterministe (`--replay`)
Chaque session enregistre `raw-mic.wav`, les segments (`utt-*.wav`, `rej-*.wav`) et `events.jsonl` dans `%LOCALAPPDATA%\LocalVoiceServer\recordings\` (rétention auto des 20 dernières sessions).
```powershell
dotnet run --project src/LocalVoiceServer/LocalVoiceServer.csproj -- --replay <dossier-ou-wav>
```
Un endpoint HTTP `POST /api/tts` (`{"text":"...","voice":"..."}` → WAV 24 kHz) est également exposé pour la synthèse à la volée (ex. phrases dynamiques de calibration côté tablette).

### Modèles locaux (`%LOCALAPPDATA%\LocalVoiceServer\models\`)
- VAD : `silero_vad.onnx` + `smart-turn-v3.2-cpu.onnx`
- Isolation / Locuteur : `sherpa-onnx-voxlock-int8/` (`enroll.onnx`, `chunk_int8.onnx`) + `3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx`
- STT : `sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8/` (ou `sherpa-onnx-whisper-small/`)
- TTS : `qwen3-tts-candle` (`%LOCALAPPDATA%\LocalVoiceServer\qwen3-tts-rust\tts-server.exe`) + repli `vits-piper-fr_FR-siwis-medium/fr_FR-siwis-medium.onnx`

### Vision (`take_photo`)
Lorsque `TabletApp` renvoie un `toolResponse` avec `parts.inlineData` (JPEG) :
- Si `Llm:VisionModel` diffère de `Llm:Model` (ex. `qwen2.5vl:7b` avec `qwen3-8b-64k:latest`), la requête est routée automatiquement vers `VisionModel` sans déclaration de tools.
- Si `Llm:Model` gère nativement la vision et les tools (ex. `gemma4:12b`), il suffit de mettre `Llm:VisionModel` identique à `Llm:Model` (ou vide).

### Clé Gemini (optionnelle, mode hybride)
`LocalVoiceServer` partage le même `UserSecretsId` que `TabletApp` (`GEMINI_API_KEY` → User Secrets → `appsettings.json`). Sans clé, le serveur fonctionne 100 % en local (Ollama + Windows SAPI `fr-FR`).

## Tests

```powershell
dotnet test tests/LocalVoiceServer.Tests/LocalVoiceServer.Tests.csproj
```
