# 07 — Configuration, Tests & Diagnostics

> **En 10 secondes** : référence complète des réglages [`appsettings.json`](../../src/LocalVoiceServer/appsettings.json), des secrets (jamais dans Git), des commandes de tests (`LocalVoiceServer.Tests` + BDD `TabletApp.Tests`) et des outils de diagnostic (`--replay`, `/health`, logs).

---

## 1. Configuration `LocalVoiceServer` (`src/LocalVoiceServer/appsettings.json`)

Toutes les sections sont mappées dans [`src/LocalVoiceServer/ServerOptions.cs`](../../src/LocalVoiceServer/ServerOptions.cs) :

| Section | Clés principales & valeurs par défaut actives | Effet |
| :--- | :--- | :--- |
| `Server` | `Host: "0.0.0.0"`, `Port: 8765` | Écoute WebSocket + `/health` + `/api/tts` |
| `Vad` | `Provider: "silero"`, `SileroThreshold: 0.50`, `MinSpeechDurationSec: 0.15`, `MinSpeechRms: 250`, `AllowBargeIn: false`, `PreRollMs: 350`, `MaxTurnMs: 15000` | Silero VAD + pre-roll exact + mode half-duplex |
| `Enhancement` | `Denoiser: "off"`, `VoxLockEnabled: true`, `NumThreads: 2`, `VoxLockMinEnrollSeconds: 0.8` | VoxLock CPU int8 après la 1ʳᵉ phrase (GTCRN désactivé) |
| `SmartTurn` | `Enabled: true`, `ShortSilenceMs: 400`, `MaxIncompleteSilenceMs: 1800`, `CompleteThreshold: 0.50` | Détection prosodique/sémantique de fin de tour |
| `SpeakerLock` | `Enabled: true`, `SimilarityThreshold: 0.36`, `ShortUtteranceThreshold: 0.30`, `RelativeProximityRatio: 0.35`, `MaxRelativeProximityFloorRms: 1100`, `HandoffKeyword: "patate"` | Verrou CAM++ + rejet TV par proximité relative + reprise de main |
| `Recording` | `Enabled: true`, `MaxSessionsToKeep: 20` | Sauvegarde `raw-mic.wav`, `utt-*.wav`, `events.jsonl` |
| `Stt` | `Provider: "parakeet"`, `Language: "fr-FR"`, `NumThreads: 4` | Parakeet TDT 0.6B v3 int8 CPU |
| `Llm` | `Provider: "meta"`, `Model: "muse-spark-1.3-contributor"`, `VisionProvider: "ollama"`, `VisionModel: "gemma4:12b"`, `Think: false`, `MaxToolRounds: 6`, `AllowIgnoreResponse: true` | Texte/tools sur Meta, photos en local sur Ollama |
| `Tts` | `Provider: "qwen_rust"` (`aiden`, `cuda`, `:5051`), `FallbackProvider: "piper"` (`fr_FR-siwis-medium.onnx`, `22050 Hz`) | Qwen3-TTS Rust CUDA streaming + repli auto Piper |

### Résolution des secrets (jamais commités)
- **Gemini** (`GeminiApiKeyResolver`) : `GEMINI_API_KEY` → `appsettings.json` → User Secrets partagé (`2845a56a-79cc-4c30-b8b0-654897b03861`).
- **Meta** (`MetaApiKeyResolver`) : `META_API_KEY` → `appsettings.json` → User Secrets partagé (`Meta:ApiKey`).

---

## 2. Configuration `TabletApp` (`src/TabletApp/appsettings.json`)

| Section | Clés principales | Effet |
| :--- | :--- | :--- |
| `Live` | `Endpoint: "ws://192.168.0.42:8765"`, `Voice: "Sadaltager"` | Vide = Google Gemini Live ; sinon `LocalVoiceServer` |
| `Voice` | `RobotFilter: true`, `PitchSemitones: 1` | Filtre voix robot léger (+1 demi-ton) |
| `WakeWord` | `Keyword: "Hey Patate"`, `Threshold: 0.25`, `Score: 1.0`, `GateRms: 150.0` | Détection locale `sherpa-onnx` |
| `Motion` | `TargetHost: "127.0.0.1"`, `Port: 9080` | Simulateur Godot ou Raspberry Pi |
| `Update` | `Source: "P:\\RobotMaj"`, `CheckIntervalMinutes: 5` | Vérification auto Velopack sur le NAS |
| `Idle` | `TiredAfterMinutes: 5`, `SleepAfterMinutes: 10` | Cycle veille → fatigue → sommeil |

---

## 3. Suites de tests

### Tests `LocalVoiceServer` (46 tests xUnit)
```powershell
dotnet test tests/LocalVoiceServer.Tests/LocalVoiceServer.Tests.csproj -v minimal
```
- [`VadAndAudioTests.cs`](../../tests/LocalVoiceServer.Tests/VadAndAudioTests.cs) : pré-roll, VAD, Smart Turn Mel, normalisation audio, filtres Parakeet.
- [`SpeakerAndRecordingTests.cs`](../../tests/LocalVoiceServer.Tests/SpeakerAndRecordingTests.cs) : `SessionSpeakerGuard`, proximité relative, reprise `"patate"`, `SessionRecorder`.
- [`ProtocolAndLlmTests.cs`](../../tests/LocalVoiceServer.Tests/ProtocolAndLlmTests.cs) : `LiveProtocolCodec`, sanitisation OpenAI/Meta, routage Vision, `[IGNORE]`.
- [`TtsEngineTests.cs`](../../tests/LocalVoiceServer.Tests/TtsEngineTests.cs) : décodeur binaire streaming QwenRust, `FallbackTtsEngine`, `TtsFactory`.
- [`WebSocketIntegrationTests.cs`](../../tests/LocalVoiceServer.Tests/WebSocketIntegrationTests.cs) : boucle WebSocket bout-en-bout avec mocks STT/LLM/TTS et tools.

### Tests `TabletApp` (BDD Reqnroll + xUnit)
```powershell
dotnet test tests/TabletApp.Tests/TabletApp.Tests.csproj
```
- Scénarios Gherkin FR dans [`tests/TabletApp.Tests/Features/`](../../tests/TabletApp.Tests/Features/) (`Clignement`, `Surveillance`, `Sommeil`, `Expressions`, `Voice`, `Live`, `Pause`, `Memoire`, `Enrolement`, `Maj`, `Quitter`, `DebugAudio`).
- Génère automatiquement [`docs/rapport-tests/rapport.md`](../../docs/rapport-tests/rapport.md) + captures PNG offscreen.
- Tests unitaires additionnels : [`UnoSessionTests.cs`](../../tests/TabletApp.Tests/UnoSessionTests.cs), [`LiveAudioTests.cs`](../../tests/TabletApp.Tests/LiveAudioTests.cs).

---

## 4. Diagnostics & commandes utiles

| Besoin | Commande / URL |
| :--- | :--- |
| Lancer `LocalVoiceServer` | `dotnet run --project src/LocalVoiceServer/LocalVoiceServer.csproj` |
| Vérifier l'état complet du serveur | `http://127.0.0.1:8765/health` |
| Vérifier Qwen3-TTS CUDA | `http://127.0.0.1:5051/health` |
| Tester la synthèse HTTP | `curl -X POST http://127.0.0.1:8765/api/tts -H "Content-Type: application/json" -d "{\"text\":\"Salut\"}" -o test.wav` |
| Rejouer une session enregistrée | `dotnet run --project src/LocalVoiceServer/LocalVoiceServer.csproj -- --replay "%LOCALAPPDATA%\LocalVoiceServer\recordings\session-..."` |
| Publier une mise à jour tablette | `.\Publier-Maj.ps1 -Version 1.0.28-localvoice.XX` |
| Logs Qwen3-TTS Rust | `%TEMP%\localvoiceserver-qwen-rust-logs\` |
| Logs voix côté tablette | `%TEMP%\tabletapp-voice.log` |
