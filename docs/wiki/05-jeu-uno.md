# 05 — Moteur de jeu Uno Express

> **En 10 secondes** : Patate peut jouer de vraies parties de **Uno Express** avec l'enfant. Toute la logique (paquet de 104 cartes, main secrète du robot, validation des coups, combos, cumuls `+1`/`+2`, affichage du plateau) est **100 % déterministe en C#** côté tablette ([`UnoEngine.cs`](../../src/TabletApp/Uno/UnoEngine.cs)) afin que le LLM n'invente jamais une carte qu'il ne possède pas.

---

## Pourquoi un moteur C# déterministe (et pas le LLM seul) ?

Les LLM (locaux comme cloud) hallucinent facilement les cartes de leur main ou oublient les règles de cumul. L'architecture sépare donc strictement :
- **La mécanique du jeu** → [`UnoEngine.cs`](../../src/TabletApp/Uno/UnoEngine.cs) (état exact, IA tactique de choix de carte, parseur français tolérant).
- **L'affichage tactile** → [`UnoTable.cs`](../../src/TabletApp/UI/UnoTable.cs) + [`UnoAtlas.cs`](../../src/TabletApp/Uno/UnoAtlas.cs) (sprites découpés depuis [`docs/uno-atlas/atlas.png`](../../docs/uno-atlas/atlas.png) + `atlas.json`, généré par [`UnoAtlasBuilder.cs`](../../src/TabletApp/Uno/UnoAtlasBuilder.cs)).
- **La narration vocale** → le LLM + raccourci `DIRECT_SPEAK:` dans [`VoiceSessionHandler.cs`](../../src/LocalVoiceServer/Session/VoiceSessionHandler.cs#L683-L696).

---

## Règles implémentées (`UnoEngine.cs`)

| Règle | Implémentation |
| :--- | :--- |
| **Paquet** | **104 cartes** (Uno Express maison, sans `+4` ni `+2` de couleur) : 4 couleurs × (`1..9`, `+1`, `passe ton tour`, `inverser`) + 4 `joker` + 4 `+2` (joker qui choisit sa couleur) |
| **Donne initiale** | **8 cartes** secrètes pour le robot ; pioche illimitée |
| **Combos multi-cartes** | Autorisés sur les **chiffres uniquement** (`Comboable => IsNumber`), 2+ cartes de même nombre |
| **Cumuls** | `+1` sur `+1` et `+2` sur `+2` (cumul même valeur uniquement) |
| **Parseur vocal tolérant** | `UnoCard.TryParse` gère la casse, les accents et les homophones STT courants (ex. `"vers"` / `"verre"` / `"vair"` → `vert` sans confondre `"inverser"`), et rejette les cartes impossibles (`"+2 rouge"`, `"joker vert"`) |

---

## Déroulé d'un tour Uno

```mermaid
sequenceDiagram
    participant E as Enfant
    participant S as LocalVoiceServer (LLM)
    participant T as TabletApp (UnoEngine + UnoTable)

    E->>S: "On joue au Uno !"
    S->>T: toolCall uno_new_game()
    Note over T: Distribue 8 cartes secrètes, affiche le plateau
    T-->>S: toolResponse ("Partie prête...")

    E->>S: "J'ai posé un 6 bleu, à toi !"
    S->>T: toolCall uno_play_turn(top="6 bleu")
    Note over T: UnoEngine choisit la meilleure carte (ou pioche), met à jour l'écran
    T-->>S: toolResponse ("DIRECT_SPEAK: Je pose mon 6 rouge ! À toi !")
    Note over S: Prononce directement la phrase sans 2e round LLM (0 hallucination)
    Note over T: PauseAfterCurrentTurn() -> micro en pause pendant que l'enfant joue
```

### Fichiers clés
- [`src/TabletApp/Uno/UnoEngine.cs`](../../src/TabletApp/Uno/UnoEngine.cs) : `UnoColor`, `UnoRank`, `UnoCard`, `UnoEngine` (état, règles, stratégie, parseur).
- [`src/TabletApp/UI/UnoTable.cs`](../../src/TabletApp/UI/UnoTable.cs) : rendu du plateau, pile de défausse et dos de cartes du robot.
- [`src/TabletApp/Uno/UnoAtlas.cs`](../../src/TabletApp/Uno/UnoAtlas.cs) & [`UnoAtlasBuilder.cs`](../../src/TabletApp/Uno/UnoAtlasBuilder.cs) : chargement/construction de l'atlas de sprites depuis `docs/uno-source/`.
- [`src/TabletApp/Skills/uno.md`](../../src/TabletApp/Skills/uno.md) : prompt de règles injecté au LLM via `load_skill`.
- [`tests/TabletApp.Tests/UnoSessionTests.cs`](../../tests/TabletApp.Tests/UnoSessionTests.cs) : tests unitaires complets du moteur et de l'orchestration de tour.
