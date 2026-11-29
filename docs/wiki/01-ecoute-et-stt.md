# 01 — Écoute & STT (Pipeline « Ears »)

> **En 10 secondes** : le flux micro 16 kHz reçu en WebSocket traverse un pipeline 100 % CPU local conçu pour un **salon bruyant (TV, autres voix)** : **VoxLock** isole ta voix, **Silero VAD + Pre-roll exact 350 ms + Smart Turn v3.2** découpe tes phrases sans couper l'attaque ni les hésitations, **SpeakerLock CAM++** rejette la TV et les autres locuteurs, et **Parakeet TDT 0.6B v3** transcrit en français en ~160 ms.

---

## Flux complet du signal audio

```mermaid
flowchart TD
    IN["PCM16 16 kHz depuis TabletApp (WebSocket realtimeInput.audio)"]
    REC["SessionRecorder.AppendRawMic -> raw-mic.wav"]
    HD{"AllowBargeIn=false et tour actif ?"}
    DROP["Ignore audio + Reset VAD & Enhancer"]
    VOX["1. SherpaSpeechEnhancer (VoxLock int8, NumThreads=2)"]
    SIL["Court-circuit si peak <= 25 pendant > 5 chunks"]
    VAD["2. SherpaSileroVad (fenêtre 32 ms + ring-buffer Pre-roll 350 ms)"]
    ST["3. SmartTurnVad (Pipecat Smart Turn v3.2 ONNX)"]
    RMS{"utteranceRms >= MinSpeechRms (250) ?"}
    SPK["4. SessionSpeakerGuard (Proximité relative + CAM++ cosinus)"]
    STT["5. SherpaParakeetSttEngine (Parakeet TDT 0.6B v3, BlankPenalty=-2)"]
    LOCK["CommitSpeaker + TryActivateVoxLock sur la 1ère phrase"]
    LLM["Vers VoiceSessionHandler (LLM)"]

    IN --> REC
    IN --> HD
    HD -->|Oui| DROP
    HD -->|Non| VOX
    VOX -.-> SIL
    VOX --> VAD
    VAD --> ST
    ST -->|Phrase terminée| RMS
    RMS -->|Non| DROP
    RMS -->|Oui| SPK
    SPK -->|Accept / CheckHandoff| STT
    SPK -->|Rejet TV / autre voix| DROP
    STT -->|Texte propre| LOCK
    LOCK --> LLM
```

---

## Les 5 briques (chacune résout une cause racine unique)

### 1. Isolation de voix — `SherpaSpeechEnhancer` (VoxLock)
- **Fichier** : [`src/LocalVoiceServer/Audio/SpeechEnhancer.cs`](../../src/LocalVoiceServer/Audio/SpeechEnhancer.cs)
- **Modèle** : `sherpa-onnx-voxlock-int8/` (`enroll.onnx` + `chunk_int8.onnx`), exécuté en streaming CPU (`NumThreads: 2`).
- **Cycle de vie** :
  1. Sur la 1ʳᵉ phrase de la session, VoxLock est en attente (`ActiveMode = "off"`, le débruiteur `GTCRN` a été volontairement désactivé car il déformait le timbre et faisait chuter CAM++).
  2. Dès que la 1ʳᵉ phrase (`>= 0,8 s`) est validée, `TryActivateVoxLock()` normalise l'extrait et le **répète avec 100 ms de silence jusqu'à `>= 3,2 s`** (`NormalizePcmForEnroll`) afin que `PrepareVoxLockVoiceSample` de `sherpa-onnx` accepte même un court « Salut ! ».
  3. À partir de la 2ᵉ phrase, VoxLock extrait uniquement *ta* voix et efface physiquement la TV ou les autres voix simultanées.
- **Optimisation CPU** : `ProcessChunk` court-circuite `_denoiser.Run()` quand `peak <= 25` (silence numérique pur) pendant plus de 5 chunks (~500 ms), sans rappeler `_denoiser.Reset()` à la reprise (un reset dégradait le score CAM++ sur la phrase suivante). Sur un enregistrement réel de `306,8 s`, le coût passe de `0,89x` à **`0,54x` temps réel (-40 % CPU)**.

### 2. Découpage de parole & Pre-roll exact — `SherpaSileroVad`
- **Fichier** : [`src/LocalVoiceServer/Audio/SherpaSileroVad.cs`](../../src/LocalVoiceServer/Audio/SherpaSileroVad.cs)
- **Modèle** : `silero_vad.onnx` (`WindowSize = 512` = 32 ms à 16 kHz, `SileroThreshold = 0.50`, `MinSpeechDurationSec = 0.15`).
- **Pre-roll exact (`PreRollMs = 350`)** :
  - Problème résolu : Silero déclenche légèrement après le début d'une consonne sourde (`"Ca-libration"` devenait `"télébration"` ou `"Comment ça va"` perdait `"Co-"`).
  - Solution : un ring-buffer glissant de 2 s (`_historyRing`) est figé au début de parole (`CapturePreRollHistory`), puis découpé exactement avant `SpeechSegment.Start` (`SlicePreRollBefore`) au moment de `DrainSegments()`.
- **Invariant `sherpa-onnx`** : après tout appel à `_vad.Flush()`, `_vad.Reset()` est **obligatoire** pour éviter une corruption d'indice interne (`circular-buffer.cc: Invalid n < 0`).

### 3. Fin de phrase sémantique/prosodique — `SmartTurnOnnxDetector` + `SmartTurnVad`
- **Fichier** : [`src/LocalVoiceServer/Audio/SmartTurnDetector.cs`](../../src/LocalVoiceServer/Audio/SmartTurnDetector.cs)
- **Modèle** : `smart-turn-v3.2-cpu.onnx` (Pipecat Smart Turn v3.2, int8, ~8 Mo, multilingue FR).
- **Fonctionnement** :
  - `VadFactory` réduit le silence Silero à **`ShortSilenceMs = 400 ms`** (au lieu de 1100 ms).
  - Dès 400 ms de silence, `SmartTurnOnnxDetector` calcule en C# pur un spectrogramme Whisper **log-Mel 80×800** sur les 8 dernières secondes (`ExtractWhisperLogMelFeatures`, FFT Cooley-Tukey 20×20 + banc Slaney) et prédit la probabilité de fin de tour `p ∈ [0, 1]` (~20–35 ms CPU).
  - Si `p >= 0.50` : la phrase est envoyée immédiatement (gain de ~700 ms de latence !).
  - Si `p < 0.50` (hésitation : *« Euh… tu peux… »*) : `SmartTurnVad` accumule la suite jusqu'à **`MaxIncompleteSilenceMs = 1800 ms`** max.

### 4. Verrouillage locuteur & Proximité relative — `SessionSpeakerGuard`
- **Fichier** : [`src/LocalVoiceServer/Audio/SpeakerLock.cs`](../../src/LocalVoiceServer/Audio/SpeakerLock.cs)
- **Modèle** : `3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx` (CAM++, 28 Mo, ~20 ms CPU, empreinte normalisée L2).
- **Double garde-fou** :
  1. **Proximité relative** : la 1ʳᵉ phrase valide fixe une référence `ReferenceRms`. Tout énoncé ultérieur sous `min(ReferenceRms * 0.35, 1100)` est immédiatement rejeté (`RejectedTooFar`, 0 ms de STT) — c'est ce qui élimine la TV en fond sans aucun réglage manuel du micro.
  2. **Identité vocale (CAM++)** : similarité cosinus comparée à `SimilarityThreshold = 0.36` (assoupli à `ShortUtteranceThreshold = 0.30` sous `0,7 s` pour « oui » / « non »).
  3. **Reprise de main (`AllowWakeWordHandoff`)** : si une autre personne proche (`RMS >= 1000`) parle, `CheckHandoffOnly` laisse passer le STT et vérifie la présence du mot-clé **`"patate"`** — si présent, le verrou bascule proprement sur cette nouvelle voix.

### 5. Transcription locale — `SherpaParakeetSttEngine`
- **Fichier** : [`src/LocalVoiceServer/Stt/SherpaParakeetSttEngine.cs`](../../src/LocalVoiceServer/Stt/SherpaParakeetSttEngine.cs)
- **Modèle** : `sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8` (25 langues européennes dont le français, CPU int8 = 0 VRAM, ~160 ms par phrase).
- **Réglages clés** (inspirés et validés contre `EliteIntel`) :
  - `BlankPenalty = -2.0f` : réduit les hallucinations sur silence/bruits courts.
  - `PcmAudio.NormalizeSpeech(..., targetPeak: 0.71f, maxGain: 6.0f, minRms: 0.005f)` : normalisation bornée à `-3 dBFS` sans amplifier le bruit de fond.
  - `PadTrailingSilence(..., 1500 ms)` : évite que Parakeet ne rate les mots courts isolés (« Oui », « Calibration »).
  - `CleanTranscript()` : rejette les rires générés sur bruits secs (`ha ha ha`) et les fillers parasites (`mm-hmm`, `uh`, `hmm`).
- **Moteurs alternatifs supportés** via [`SttFactory.cs`](../../src/LocalVoiceServer/Stt/SttFactory.cs) : `sherpa_whisper` ([`SherpaWhisperSttEngine.cs`](../../src/LocalVoiceServer/Stt/SherpaWhisperSttEngine.cs)), `whisper_http`, `gemini`, `windows`.

---

## Rejeu déterministe (`--replay`) et enregistrement de session

- [`SessionRecorder.cs`](../../src/LocalVoiceServer/Audio/SessionRecorder.cs) sauvegarde chaque session dans `%LOCALAPPDATA%\LocalVoiceServer\recordings\session-YYYYMMDD-HHMMSS-xxxx\` :
  - `raw-mic.wav` (flux brut complet, lisible même si non finalisé grâce à `PcmAudio.ExtractPcmFromWav`),
  - `utt-*.wav` (énoncés acceptés), `rej-far-*.wav` (rejetés proximité), `rej-spk-*.wav` (rejetés autre voix),
  - `events.jsonl` (timeline horodatée STT, scores CAM++, `[IGNORE]`, VoxLock).
  - Purge automatique au-delà de `MaxSessionsToKeep = 20`.
- **Rejouer un enregistrement** après modification de seuils ou de code :
  ```powershell
  dotnet run --project src/LocalVoiceServer/LocalVoiceServer.csproj -- --replay "%LOCALAPPDATA%\LocalVoiceServer\recordings\session-..."
  ```
  Défini dans [`Program.cs` (`RunReplayAsync`)](../../src/LocalVoiceServer/Program.cs#L77-L224).
