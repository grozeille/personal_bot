# Patate — CodeWiki Offline (`personal_bot`)

Documentation d'architecture **100 % offline** du projet **Patate** (robot compagnon expressif : tablette Dell Venue 8 Pro + serveur vocal local .NET 8 + cou 3-DOF Raspberry Pi / simulateur Godot).

- **Lecture humaine navigateur (offline)** : ouvre [`viewer.html`](viewer.html) directement en double-cliquant dessus (barre latérale, recherche plein texte instantanée, rendu Mermaid).
- **Lecture directe GitHub / VS Code / Obsidian** : navigue dans les fichiers Markdown ci-dessous.
- **Index pour LLM / agents IA** : pointe n'importe quel assistant vers [`llms.txt`](llms.txt) pour qu'il connaisse instantanément toute la carte du dépôt.

---

## Sommaire

| Page | Sujet | Modules couverts |
| :--- | :--- | :--- |
| [**00 — Architecture globale**](00-architecture-globale.md) | Vue d'ensemble, topologie réseau, choix d'architecture | Tous les sous-projets |
| [**01 — Écoute & STT (« Ears »)**](01-ecoute-et-stt.md) | VoxLock, Silero VAD + Pre-roll 350 ms, Smart Turn v3.2, SpeakerLock CAM++, Parakeet TDT, `--replay` | `LocalVoiceServer/Audio`, `LocalVoiceServer/Stt` |
| [**02 — Cerveau, LLM & Tools**](02-cerveau-llm-et-tools.md) | Protocole Gemini Live WebSocket, Meta + Ollama Vision, boucle RPC des 16 tools, `[IGNORE]` | `LocalVoiceServer/Llm`, `Protocol`, `Session` |
| [**03 — Voix & TTS (« Mouth »)**](03-voix-et-tts.md) | Qwen3-TTS Rust CUDA streaming binaire, `FallbackTtsEngine` → Piper CPU, `/api/tts`, pitch tablette | `LocalVoiceServer/Tts`, `TabletApp/AI/RobotVoice` |
| [**04 — TabletApp**](04-tablet-app.md) | Visage SkiaSharp (14 expressions), wake-word « Hey Patate », caméra, mémoire, skills, Velopack | `TabletApp/UI`, `AI`, `Vision`, `Update`, `Skills` |
| [**05 — Moteur de jeu Uno Express**](05-jeu-uno.md) | Règles 104 cartes, parseur vocal tolérant, plateau `UnoTable`, flux `DIRECT_SPEAK:` | `TabletApp/Uno`, `TabletApp/UI/UnoTable.cs` |
| [**06 — Mouvements & Simulateur**](06-mouvements-et-simulateur.md) | Protocole TCP port `9080`, `HeadTcpClient`, `GestureLibrary`, Godot 4 `Simulator3D`, `PiServoServer` | `TabletApp/Gestures`, `Simulator3D`, `PiServoServer` |
| [**07 — Config, Tests & Diagnostics**](07-config-tests-debug.md) | Référence `appsettings.json`, secrets, tests xUnit & BDD Reqnroll, commandes debug | `ServerOptions.cs`, `tests/*` |

---

## Régénérer la visionneuse offline après une mise à jour de doc

Si tu modifies un fichier `.md` dans `docs/wiki/`, lance simplement :
```powershell
.\docs\wiki\build-viewer-data.ps1
```
Cela met à jour `wiki-data.js` consommé par [`viewer.html`](viewer.html).
