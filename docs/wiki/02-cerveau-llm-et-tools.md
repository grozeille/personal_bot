# 02 — Cerveau, LLM & Cycle des Tools

> **En 10 secondes** : [`VoiceSessionHandler.cs`](../../src/LocalVoiceServer/Session/VoiceSessionHandler.cs) orchestre chaque session WebSocket : il gère l'historique, route les tours texte vers **Meta (`muse-spark-1.3-contributor`)** et les tours avec photo vers **Ollama local (`gemma3:4b`)**, fait tourner la boucle de **function calling** jusqu'à `MaxToolRounds = 6` avec la tablette (avec accusé vocal instantané en cache pour les outils lents via [`ToolForegroundPolicy.cs`](../../src/LocalVoiceServer/Session/ToolForegroundPolicy.cs)), et filtre les phrases hors-sujet via `[IGNORE]`.

---

## Architecture du routage LLM

```mermaid
flowchart LR
    VSH["VoiceSessionHandler"] --> VR["VisionRoutingLlmClient"]
    VR -->|"Tour sans image (images historiques retirées)"| TEXT["OpenAiCompatibleLlmClient (Meta: muse-spark-1.3-contributor)"]
    VR -->|"Tour courant avec JPEG (take_photo ou vidéo)"| VIS["OllamaLlmClient (Ollama local: gemma3:4b, think=false)"]
    TEXT -.->|"Optionnel: HybridLlmClient"| FB["Fallback Gemini / Ollama"]
```

### Fichiers clés (`src/LocalVoiceServer/Llm/`)

| Fichier | Classe(s) | Rôle |
| :--- | :--- | :--- |
| [`ILlmClient.cs`](../../src/LocalVoiceServer/Llm/ILlmClient.cs) | `ILlmClient`, `LlmRequest`, `LlmResponse`, `LlmMessage`, `LlmToolCall`, `ToolDeclaration` | Contrat unique indépendant du provider |
| [`OpenAiCompatibleLlmClient.cs`](../../src/LocalVoiceServer/Llm/OpenAiCompatibleLlmClient.cs) | `OpenAiCompatibleLlmClient` | Client Meta Model API / OpenAI-compatible (`/v1/chat/completions`), **`SanitizeMessagesForOpenAi`** (garantit l'invariant strict `assistant(tool_calls)` ↔ `role:"tool"`) |
| [`OllamaLlmClient.cs`](../../src/LocalVoiceServer/Llm/OllamaLlmClient.cs) | `OllamaLlmClient` | Client Ollama (`/api/chat`), `think: false`, conversion JSON Schema, détection d'images en cours (`HasPendingImages`) |
| [`GeminiLlmClient.cs`](../../src/LocalVoiceServer/Llm/GeminiLlmClient.cs) | `GeminiLlmClient` | Client REST Google Gemini (`generateContent`) |
| [`HybridLlmClient.cs`](../../src/LocalVoiceServer/Llm/HybridLlmClient.cs) | `HybridLlmClient`, `VisionRoutingLlmClient`, `LlmFactory` | Repli avec cooldown (`30 s`) + séparation texte/vision + fabrique de clients |

---

## Fonctionnement interne des Tools (RPC WebSocket)

Un LLM n'exécute jamais de code lui-même : tout passe par un échange JSON Schema ↔ `tool_calls` ↔ `toolResponse` entre `LocalVoiceServer` et `TabletApp`.

```mermaid
sequenceDiagram
    participant T as TabletApp (LiveSession)
    participant S as LocalVoiceServer (VoiceSessionHandler)
    participant L as LLM (Meta / Ollama)

    T->>S: setup (systemPrompt + 16 functionDeclarations)
    Note over S: Stocke _systemPrompt et _tools

    T->>S: Audio -> STT ("Montre-moi ce que tu vois")
    S->>L: POST (systemPrompt + _history + tools)
    L-->>S: tool_calls: [{ id: "c1", name: "take_photo", args: { camera: "front" } }]

    S->>T: WebSocket toolCall (id="c1", name="take_photo", args)
    Note over S: Attend TaskCompletionSource (timeout 25 s)
    Note over T: CameraCapture prend la photo JPEG
    T-->>S: WebSocket toolResponse (id="c1", texte + inlineData JPEG)

    Note over S: Empile assistant(tool_calls) + role:"tool" (images=[jpeg])
    S->>L: Round 2 -> VisionRoutingLlmClient route vers Ollama gemma4:12b
    L-->>S: Texte final ("Je vois une figurine rouge !")
    S->>T: Audio TTS 24 kHz + outputTranscription + turnComplete
```

### Règles importantes de la boucle (`RunLlmAndSpeakLockedAsync`)
- **Insertion atomique dans `_history`** : la paire `assistant(tool_calls)` + `role:"tool"` n'est ajoutée à `_history` **qu'une fois les réponses reçues**, afin qu'un barge-in ou timeout ne laisse jamais un `tool_call` orphelin (erreur HTTP 400 sur l'API Meta/OpenAI).
- **Double sécurité sur l'historique** : `TrimHistory()` et `OpenAiCompatibleLlmClient.SanitizeMessagesForOpenAi()` suppriment tout message `role:"tool"` sans `assistant(tool_calls)` correspondant.
- **Brouillons spéculatifs ignorés** : si un LLM émet du texte *en même temps* qu'un outil bloquant (ex. `take_photo` ou `uno_play_turn`), ce texte n'est pas conservé dans l'historique pour éviter qu'il ne répète une hallucination si l'outil renvoie autre chose.
- **Court-circuit `DIRECT_SPEAK:`** : certains outils déterministes (ex. `uno_play_turn`) peuvent renvoyer un résultat préfixé `DIRECT_SPEAK:` ; `VoiceSessionHandler` prononce directement cette phrase sans faire un 2ᵉ appel LLM (gain de latence et 0 hallucination de carte).
- **Outils terminaux (`end_conversation`, `pause_conversation`)** : si le LLM dit « Au revoir ! » + appelle `end_conversation`, le serveur joue l'audio **avant** d'envoyer le `toolCall`, sinon la tablette coupe la session avant de recevoir la voix.
- **Garde-fous déterministes (`run_calibration`, `uno_end_game`)** : `ShouldForceCalibrationToolCall()` et `ShouldForceEndUnoToolCall()` déclenchent automatiquement l'outil manquant si le LLM acquiesce en texte seul sans émettre le `tool_call` (ex. « On va arrêter de jouer » pendant une partie Uno en cours → appelle `uno_end_game` pour ranger les cartes et réafficher le visage tout en prononçant la réponse du LLM).
- **Silence intelligent (`[IGNORE]`)** : si `Llm:AllowIgnoreResponse = true`, le prompt autorise le LLM à répondre exactement `[IGNORE]` quand une phrase audio ne s'adresse manifestement pas au robot ; le tour est alors retiré de `_history` et le robot reste silencieux.
- **Pattern Foreground / Background léger (accusé vocal outils lents)** : [`ToolForegroundPolicy.cs`](../../src/LocalVoiceServer/Session/ToolForegroundPolicy.cs) classe les outils (`ForegroundImmediate`, `ForegroundWithAck`, et `BackgroundAsync` réservé pour de futures tâches de fond). Pour les outils lents (`take_photo` → *« Attends, je regarde ! »*, `search_wikipedia` → *« Je regarde ça ! »*, `get_weather` → *« Je regarde la météo ! »*, `get_location` → *« Je regarde où on est ! »*), `ToolAckAudioCache` pré-synthétise et met en cache le PCM 24 kHz en mémoire :
  - **Cache chaud** : pousse les chunks PCM (~2 ms) juste avant `toolCall` pour que la tablette joue l'accusé via NAudio pendant que l'outil s'exécute.
  - **Cache froid** : envoie `toolCall` sans attendre et synthétise/stream l'accusé en parallèle, puis attend la fin de l'envoi avant de prononcer la réponse finale.
  - Le filler n'est **jamais** ajouté à `_history`, n'émet ni `outputTranscription` ni `turnComplete`, et respecte le mode half-duplex (`AllowBargeIn = false`) ainsi que l'annulation (`CancellationToken`).
- **Purge d'images sur erreur vision** : si `OllamaLlmClient` échoue sur un tour vision, `ClearPendingImagesFromHistory()` retire les images en attente et rebascule immédiatement sur le LLM texte pour éviter toute boucle d'erreur sur les tours suivants.

---

## Catalogue des 16 tools déclarés par `TabletApp`

Déclarés dans [`src/TabletApp/AI/LiveProtocol.cs`](../../src/TabletApp/AI/LiveProtocol.cs#L128-L323) et exécutés dans [`src/TabletApp/AI/LiveSession.cs`](../../src/TabletApp/AI/LiveSession.cs#L470-L611) :

| Catégorie | Tool | Bloquant ? | Effet côté tablette |
| :--- | :--- | :---: | :--- |
| **Expression** | `set_emotion(emotion)` | Non | Change l'expression faciale SkiaSharp |
| **Expression** | `play_gesture(gesture)` | Non | Envoie une piste keyframes au cou TCP + expression/son |
| **Expression** | `play_sound(sound)` | Non | Joue un effet sonore robot (`RobotSounds`) |
| **Expression** | `play_fart()` | Non | Joue un son prout sans réponse vocale |
| **Mouvement** | `move_head(yaw, pitch, roll)` | Oui | Oriente la tête via `HeadTcpClient` (pose tenue) |
| **Vision** | `take_photo(camera)` | Oui | Capture `front` ou `back` via `CameraCapture` et renvoie un JPEG |
| **Session** | `end_conversation()` | Oui | Termine la discussion et retourne en veille |
| **Session** | `pause_conversation()` | Oui | Met en pause en conservant le contexte |
| **Session** | `run_calibration()` | Oui | Relance la calibration du wake-word |
| **Savoir / Jeux** | `search_wikipedia(query)` | Oui | Recherche un résumé Wikipédia FR (`WikipediaSearch`) |
| **Savoir / Jeux** | `load_skill(query)` | Oui | Charge les règles d'une skill Markdown (`Skills/*.md`) |
| **Savoir / Jeux** | `search_pokemon(query)` | Oui | Recherche tolérante dans `Data/pokedex.json` |
| **Savoir / Jeux** | `draw_pokemon()` | Oui | Tire un Pokémon mystère pour les devinettes |
| **Uno** | `uno_new_game()` | Oui | Distribue 8 cartes secrètes au robot et affiche `UnoTable` |
| **Uno** | `uno_play_turn(top, color, stack)` | Oui | Joue automatiquement le tour du robot via `UnoEngine` |
| **Uno** | `uno_end_game()` | Non | Range le plateau Uno et réaffiche le visage |

---

## Codec WebSocket (`LiveProtocolCodec`)

[`src/LocalVoiceServer/Protocol/LiveProtocolCodec.cs`](../../src/LocalVoiceServer/Protocol/LiveProtocolCodec.cs) traduit les messages JSON bidirectionnels :
- **Entrants (client → serveur)** : `setup`, `realtimeInput` (`audio` / `video` / `mediaChunks`), `clientContent` (`turns`, `turnComplete`), `toolResponse` (`functionResponses` + `parts.inlineData` JPEG).
- **Sortants (serveur → client)** : `setupComplete`, `serverContent` (`modelTurn.parts[].inlineData` PCM 24 kHz, `inputTranscription`, `outputTranscription`, `turnComplete`, `interrupted`), `toolCall`.
