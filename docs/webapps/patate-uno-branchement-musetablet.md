# Spec — Branchement vocal de patate-uno côté MuseTablet

**Objectif :** quand la WebApp `patate-uno.html` est à l'écran sur la tablette,
Patate doit pouvoir agir dedans à la voix. L'humain dit « j'ai joué le
9 rouge », la pile se met à jour, Patate joue son tour, sa carte s'affiche,
le compteur de sa main descend, et Patate dit sa phrase à voix haute.

**État des lieux (établi) :**

- La WebApp expose désormais **`window.patateUno`** (API JS, §2 ci-dessous),
  testée hors tablette (44 tests API + 96 moteur + 31 UI, tous verts).
- Le pont existant `window.patate` ne va que dans un sens
  (WebApp → Patate : `send`, `close`). Il ne permet **pas** à Patate
  d'agir dans la WebApp.
- Il faut donc le canal inverse : **MuseTablet injecte un appel JS dans la
  WebView** qui affiche patate-uno et récupère l'objet JSON retourné.
- Le moteur Uno natif de Patate (`uno.new_game` et compagnie) a son propre
  état, **non synchronisé** avec celui de la WebApp. Les deux ne doivent
  jamais être utilisés en même temps pour la même partie (§4).

**Ce qui est à adapter dans ton code** est marqué **[À ADAPTER]** : je ne
connais pas l'intérieur de MuseTablet au-delà de WebView2, du dossier
`%LOCALAPPDATA%\MuseTablet\apps\` et du pont `window.patate` existant.

---

## 1. Principe

```
Mayssam : « J'ai joué le 9 rouge ! »
   │
   ▼
Patate (LLM) appelle l'outil  uno.webapp_play(card="9 rouge")
   │
   ▼
MuseTablet injecte dans la WebView patate-uno :
   JSON.stringify(window.patateUno.humanPlayed("9 rouge"))
   │
   ▼
La WebApp joue le tour (même chemin moteur que le clic palette),
re-rend la table, et retourne un JSON :
   {"ok":true,"spokenLine":"Je pose 6 rouge.","played":["6 rouge"],
    "handCount":6,"top":"6 rouge", ...}
   │
   ▼
Patate dit spokenLine mot pour mot : « Je pose 6 rouge. »
```

Règles d'or :

1. **La phrase dite = `spokenLine`, mot pour mot.** Patate ne reformule pas,
   n'ajoute rien (même discipline que l'annonce du bingo). L'écran affiche
   déjà la même phrase.
2. **Patate ne devine jamais une carte.** Si l'annonce est ambiguë ou si
   l'API retourne `needsInput`, elle redemande (§6).
3. **Un seul état fait foi** : celui de la WebApp quand elle est à l'écran.

## 2. API JS exposée par la WebApp (déjà livrée, rien à coder côté WebApp)

Toutes les fonctions sont défensives (jamais d'exception), retournent un
objet JSON sérialisable, et réutilisent exactement le même chemin moteur
que les clics tactiles équivalents. La main de Patate n'est jamais exposée
(`handCount` seulement).

| Fonction | Équivalent tactile | Paramètres |
| --- | --- | --- |
| `humanPlayed(cardName, color?, forPatate?)` | « À Patate » + palette | carte annoncée en français, couleur choisie si joker/+2, cible de la pioche si +1/+2 (voir ci-dessous) |
| `newGame(humans?, cards?)` | accueil + « Nouvelle partie » | défauts 1 humain, 7 cartes ; bornes 1..9 / 1..20 |
| `undo(retryCardName?, color?, forPatate?)` | « Patate a mal compris » (bouton unique) | sans carte = rollback exact + `needsInput`/`needs:"topCard"` (on écoute la correction) ; avec carte = rollback + rejeu, ou rejeu seul si le rollback a déjà eu lieu via l'appel sans carte (cible à préciser si la carte corrigée est un +1/+2) |
| `humanWon()` | « Un humain a gagné » (décrément, voir ci-dessous) | — |
| `endGame()` | « Terminer » (ranger les cartes) | — |
| `state()` | — (lecture seule) | — |

**Noms de cartes acceptés** par `humanPlayed` / `undo` : les noms français
canoniques de la spec Uno (« 9 rouge », « +1 rouge », « passe ton tour
vert », « inverser jaune », « joker », « +2 ») plus les variantes vocales
raisonnables : casse et accents ignorés, chiffres en lettres (« neuf
rouge »), « plus un », « pioche un/deux », « passe », « saute ton tour »,
« change de sens », « inverse », et la couleur incluse dans l'annonce
(« joker bleu », « +2 rouge »). Le LLM peut donc passer l'annonce telle
qu'il l'a comprise, sans la normaliser lui-même.

**Format de retour** (toutes les fonctions d'action) :

```json
{
  "ok": true,
  "spokenLine": "Je pose 6 rouge.",
  "played": ["6 rouge"],
  "drew": false, "drewCount": 0,
  "handCount": 6,
  "top": "6 rouge", "topColor": null, "stack": 0,
  "uno": false, "won": false,
  "needsInput": false,
  "started": true, "gameOver": false, "onTable": true,
  "humans": 1, "cardsDealt": 7, "phrase": "Je pose 6 rouge.",
  "humanWon": false, "canUndo": true, "awaitingCorrection": false
}
```

En cas d'erreur : `ok:false`, `error` (texte technique court),
`spokenLine` (phrase à dire, ex. « Je n'ai pas compris quelle carte. Tu
peux répéter ? »), et si une information manque, `needsInput:true` +
`needs:"color"`, `needs:"card"`, `needs:"drawTarget"` (cible de la
pioche, ci-dessous) ou `needs:"topCard"` (carte corrigée après un
« Patate a mal compris », ci-dessous). Pour `color`/`card`/`drawTarget`,
**aucun tour n'est joué** et l'état est inchangé — on rappelle avec
l'info manquante. Exception `topCard` : le rollback a **déjà** eu lieu
(c'est le but de l'appel), seul le rejeu attend la carte corrigée.

Comportements à connaître :

- `humanPlayed` **depuis l'écran d'accueil** démarre une partie avec les
  réglages affichés à l'accueil (défaut 1 humain, 7 cartes) puis joue le
  tour. Pratique : « on joue au Uno, j'ai joué le 9 rouge » marche d'un coup.
- `humanPlayed` sur un joker/+2 **sans couleur** ne joue rien et retourne
  `needsInput`/`needs:"color"` (§6).
- **Cible de la pioche (+1/+2)** : à **1 humain**, un +1/+2 annoncé vise
  forcément Patate — aucune question, elle cumule avec la même carte si
  elle l'a, sinon elle pioche le total et passe son tour. À **2 humains
  et +**, le +1/+2 sur la pile peut viser un humain qui a déjà pioché :
  `forPatate` doit alors être un booléen explicite. Non précisé →
  `needsInput`/`needs:"drawTarget"`, `spokenLine` = « Le +2, c'est pour
  moi ? » (ou « Le +1… »), aucun tour joué, état inchangé ; rappeler avec
  `forPatate:true` (pioche pour Patate : cumul ou pioche du total) ou
  `forPatate:false` (un humain a déjà pioché : total consommé, Patate
  joue normalement sur la pile — sur un +2 rouge, elle pose du rouge et
  ne pioche pas). Pour un +2, la couleur est demandée **avant** la cible.
  Même règle au tactile : écran « La pioche, c'est pour Patate ? »
  Oui/Non après la sélection de la carte (et de la couleur si +2).
  Cumul : si un total est déjà en attente et qu'on annonce à nouveau la
  même carte, `forPatate:false` consomme le total (l'humain a pioché),
  `forPatate:true` l'augmente ; sans cible à 2 humains et +, question.
- **Pas de « Ils ont pioché / passé »** (retiré le 23 déc. 2026, retour de
  Mathias) : on ne dit pas à Patate ce que font les humains entre eux, on
  lui dit juste que c'est à son tour et ce qu'il y a sur la pile. Ni
  bouton, ni `humansDrewOrPassed()`, ni outil miroir.
- **« Patate a mal compris » : un seul flux** (bouton unique, fusion du
  23 déc. 2026 — il n'y a plus de bouton « Annuler le dernier coup »).
  On annule, puis on écoute ce qui a été mal compris. Tactile : clic →
  rollback exact (main, pile, total, décompte d'humains, phrase) →
  palette « Quelle carte sur le tas ? » (+ couleur si joker/+2, + cible
  si +1/+2 à 2 humains et +) ; valider = rejeu aussitôt. Fermer la
  palette sans valider laisse l'état rollbacké en attente de correction
  (`awaitingCorrection:true`) : le prochain « À Patate » normal repart
  de là — c'est l'ancien « annuler sans rejeu », sans bouton de plus.
  Vocal/API : `undo()` sans carte = même rollback, retour
  `needsInput`/`needs:"topCard"`, `spokenLine` = « Pardon ! C'est quoi
  la carte sur le tas ? » ; Patate dit la question, écoute, puis rappelle
  `undo(carteCorrigée)` qui rejoue **sans second rollback**
  (`awaitingCorrection` marque l'attente, le snapshot est déjà consommé).
  Répéter `undo()` en attente ne re-rollback pas. `undo(carte)` direct
  (correction connue d'emblée) = rollback + rejeu en un appel.
- `undo('joker')` sans couleur retourne aussi `needsInput` **sans rien
  annuler ni consommer l'attente de correction** : rappeler
  `undo('joker', 'bleu')` fait le rollback (s'il n'a pas déjà eu lieu) +
  rejeu. Idem pour un rejeu sur +1/+2 à 2 humains et + sans `forPatate` :
  `needs:"drawTarget"`, rien annulé, rappeler avec la cible.
- Après la fin de partie, `humanPlayed` retourne une erreur claire
  (« La partie est terminée… ») au lieu de jouer.
- **Pas de « Patate commence »** (retiré le 23 déc. 2026, retour de
  Mathias) : le premier tour passe comme les autres, par l'annonce de la
  carte sur la pile (`humanPlayed`). « À toi, Patate » sans carte annoncée
  au premier coup = Patate demande ce qu'il y a sur le tas.
- **Nombre d'humains fixé au début de partie** (accueil ou `newGame`) :
  aucun sélecteur en cours de partie, pas de `setHumans`. Le badge
  « N humains + Patate » affiche le décompte restant.
- **`humanWon()` décrémente le décompte** : l'humain qui a fini sort.
  S'il reste au moins 1 humain, la partie continue (`gameOver:false`,
  `spokenLine` = « Bravo ! Il reste N humain(s). À vous ! ») — à 1 humain
  restant, passe/inverser fait de nouveau rejouer Patate dans son tour.
  Si c'était le dernier humain, `gameOver:true`, victoire des humains.
  Le retour contient `humans` (restants) et `initialHumans` (décompte de
  départ, pour la revanche). Le rollback (`undo`) restaure le décompte
  d'avant le tour annulé, comme le reste de l'état.
- Pendant le chargement initial (décodage de l'atlas, très bref), les
  appels retournent `ok:false` « Le jeu charge encore… » : réessayer.

## 3. Outils Patate à créer côté MuseTablet

### 3.1 Outil principal : `uno.webapp_play`

- **Paramètres** : `card` (string, requis — la carte annoncée par l'humain,
  en français, telle quelle : « 9 rouge », « joker bleu »…) ;
  `color` (string, optionnel — couleur choisie si joker/+2 et qu'elle n'est
  pas déjà dans `card`) ;
  `forPatate` (booléen, optionnel — cible de la pioche si `card` est un
  +1/+2 : `true` = la pioche est pour Patate, `false` = un humain a déjà
  pioché. À 2 humains et +, si la cible n'a pas été dite, Patate pose la
  question avant d'appeler, ou appelle sans `forPatate` et relaie la
  question `needs:"drawTarget"` retournée ; à 1 humain, ne jamais poser
  la question, omettre le paramètre).
- **Action [À ADAPTER]** : injecter dans la WebView qui affiche patate-uno,
  via `CoreWebView2.ExecuteScriptAsync` (ou ton équivalent) :

  ```js
  JSON.stringify(window.patateUno.humanPlayed(<card en JSON>, <color en JSON ou null>, <forPatate true/false/null>))
  ```

  Sérialiser les paramètres en JSON pour l'injection (jamais de
  concaténation de chaîne brute : apostrophes et accents de la voix).
  `ExecuteScriptAsync` retourne le résultat JS encodé en JSON : le résultat
  est donc une chaîne JSON contenant notre JSON — désérialiser deux fois
  **[À ADAPTER selon ton code d'injection existant, s'il y en a un]**.
- **Retour à Patate** : l'objet JSON de la WebApp, tel quel. Patate dit
  `spokenLine` mot pour mot, puis s'arrête d'écouter comme d'habitude
  entre deux tours (aucun tour spontané).

### 3.2 Outils miroirs (même mécanique d'injection)

| Outil proposé | Injection | Quand Patate l'appelle |
| --- | --- | --- |
| `uno.webapp_new_game(humans?, cards?)` | `window.patateUno.newGame(humans, cards)` | « on fait une partie de Uno », « revanche », « on recommence à 3 » |
| `uno.webapp_undo(card?, color?, forPatate?)` | `window.patateUno.undo(card, color, forPatate)` | **outil unique de correction** : « tu t'es trompé » sans carte précisée → appeler **sans** carte, dire la question `topCard`, écouter, rappeler **avec** la carte corrigée ; « tu t'es trompé, c'était un 9 rouge » → appeler directement avec la carte (rollback + rejeu en un appel) |
| `uno.webapp_human_won()` | `window.patateUno.humanWon()` | « j'ai gagné ! », « Mayssam a gagné » — décrémente le décompte d'humains ; la partie ne se termine qu'au dernier humain, Patate dit la `spokenLine` (« Bravo ! Il reste N humain(s). À vous ! » ou la victoire) |
| `uno.webapp_end()` | `window.patateUno.endGame()` | « on range les cartes », « on arrête le Uno » |
| `uno.webapp_state()` | `window.patateUno.state()` | « il te reste combien de cartes ? », « c'est quoi la carte sur le tas ? » — lecture seule, Patate répond depuis `handCount`/`top` |

Chaque outil retourne le JSON de la WebApp à Patate ; pour les actions,
Patate dit `spokenLine` mot pour mot. Pour `uno.webapp_state`, pas de
`spokenLine` imposée : Patate répond à la question posée avec les champs
`handCount`, `top`, `topColor`, `stack`.

### 3.3 Savoir si patate-uno est à l'écran **[À ADAPTER]**

Les outils ci-dessus n'ont de sens que si la WebView patate-uno est
l'application au premier plan. MuseTablet sait quelle app il affiche :
exposer cette information à Patate (dans le contexte système de la
discussion tablette, ou comme champ retourné par un outil d'état) pour
qu'elle applique la règle d'aiguillage du §4. Si un outil `uno.webapp_*`
est appelé alors que patate-uno n'est pas ouverte, MuseTablet doit
retourner une erreur claire à Patate (« patate-uno n'est pas à l'écran »)
plutôt qu'injecter dans le vide — et Patate propose alors d'ouvrir le jeu
ou bascule sur le moteur natif selon le contexte (§4).

## 4. Règle d'aiguillage dans les instructions de Patate

À ajouter aux instructions de la discussion tablette (formulation proposée,
à adapter à ton prompt actuel) :

> **Uno — deux moteurs, un seul à la fois.** Si le jeu **patate-uno** est
> affiché à l'écran, joue uniquement avec les outils `uno.webapp_*` :
> les boutons tactiles et la voix (bouton « Parler » du header) sont
> deux voies équivalentes vers le même état. Quand un humain t'explique
> la situation à voix haute (« j'ai joué le 9 rouge », « j'ai joué un
> +2 rouge, c'est pas pour toi », « tu t'es trompé, c'était un 9 rouge »),
> interprète l'explication libre — carte du tas, couleur, cible du
> +1/+2, correction, humain qui a gagné — appelle l'outil
> `uno.webapp_*` correspondant et dis la `spokenLine` retournée mot
> pour mot, sans rien ajouter. N'utilise **jamais** le
> moteur Uno natif (`uno.new_game` et compagnie) pendant que patate-uno
> est à l'écran : les deux parties ne se synchronisent pas, l'écran
> montrerait une autre partie que celle que tu racontes.
> Si patate-uno n'est **pas** à l'écran, comportement inchangé : moteur
> natif, ou propose d'ouvrir le jeu patate-uno si on veut jouer à l'écran.
> Ne devine jamais une carte mal entendue : redemande.

Points de vigilance pour le prompt :

- « À toi », « à Patate » sans carte annoncée — y compris au tout premier
  coup, il n'y a pas de « Patate commence » et pas de « ils ont pioché /
  passé » — Patate demande quelle carte est sur le tas avant d'appeler
  quoi que ce soit. On ne lui raconte pas ce que les humains ont fait
  entre eux : juste la carte sur la pile, et la cible si c'est un +1/+2.
- Un combo humain physique s'annonce par sa **dernière** carte posée
  (spec Uno §3.2) : c'est elle qu'on passe à `uno.webapp_play`.
- Après son tour, Patate s'arrête : aucun tour spontané, elle attend la
  prochaine annonce (même protocole que le tactile).

## 5. Conduite vocale de Patate — où vivent ces règles, et le texte à coller

**Réponse à la question de Mathias (« ces règles sont inscrites où pour
que Patate puisse comprendre à l'oral et ne pas les oublier ? ») :**
elles ne vivent **pas** dans la WebApp. La WebApp sait appliquer les
règles (elle refuse de jouer sans couleur ou sans cible et retourne la
question à poser), mais elle ne peut pas décider à la place de Patate
quoi écouter, quoi demander ni quel outil appeler. Ces règles de
conduite doivent vivre **dans les instructions permanentes de Patate
côté MuseTablet** : le `device.guide` / prompt système de la discussion
tablette, là où sont déjà ses règles durables (parler toujours français,
ne pas imprimer sans demande claire, etc.). C'est le seul endroit relu à
chaque session : **sans ce texte collé là par Mathias / Muse Code,
Patate oubliera la règle entre les sessions** et retombera sur son
moteur natif ou devinera la cible d'un +2. La WebApp reste le filet de
sécurité (`needsInput`), pas la mémoire.

**Texte exact à insérer dans les instructions de Patate** (court,
impératif, à coller tel quel) :

> **Uno à l'écran (patate-uno).** Quand le jeu patate-uno est affiché,
> joue uniquement avec les outils `uno.webapp_*`, jamais avec le moteur
> Uno natif. Les boutons tactiles sont pratiques, mais on peut aussi te
> parler avec le bouton « Parler » : les deux voies mènent au même état,
> en alternance libre dans la même partie. Quand on t'explique la
> situation à voix haute, interprète l'explication libre et appelle
> l'outil correspondant, puis dis la `spokenLine` retournée mot pour
> mot, sans rien ajouter, et attends la prochaine annonce :
> - carte jouée / c'est ton tour (« j'ai joué le 9 rouge », « à toi,
>   c'est un passe vert sur le tas ») → `uno.webapp_play` avec la carte
>   du tas. Si on ne te dit pas la carte, demande « Quelle carte est sur
>   le tas ? » et n'appelle rien avant la réponse ;
> - +1/+2 avec cible dite (« j'ai joué un +2 rouge, c'est pas pour toi »
>   → `forPatate:false` ; « le +2, c'est pour toi » → `forPatate:true`).
>   S'il y a plusieurs humains et que la cible n'est pas dite, demande
>   « Le +2, c'est pour moi ? » (ou « Le +1… ») avant d'appeler. S'il n'y
>   a qu'un humain, ne pose jamais cette question : la pioche est pour
>   toi. Joker/+2 sans couleur dite → demande la couleur ;
> - correction (« tu t'es trompé, c'était un 9 rouge ») →
>   `uno.webapp_undo` avec la vraie carte. « Tu t'es trompé » sans carte
>   précisée → `uno.webapp_undo` **sans** carte : dis la question
>   retournée (« Pardon ! C'est quoi la carte sur le tas ? »), écoute la
>   réponse, puis rappelle `uno.webapp_undo` avec la carte corrigée —
>   un seul rollback, ne ré-annule pas ;
> - « j'ai gagné » / « Mayssam a gagné » → `uno.webapp_human_won` ;
>   « nouvelle partie / revanche » → `uno.webapp_new_game` ;
>   « on range les cartes » → `uno.webapp_end` ; question sur ton nombre
>   de cartes ou la carte du tas → `uno.webapp_state`.
> Si tu n'as pas compris la carte ou l'explication, redemande — ne
> devine jamais.

## 6. Cas d'erreur et reprises

| Cas | Signal | Conduite de Patate |
| --- | --- | --- |
| +1/+2 annoncé sans cible (2 humains et +) | `ok:false, needsInput:true, needs:"drawTarget"`, `spokenLine` = « Le +2, c'est pour moi ? » | Dire la question, écouter oui/non, rappeler `uno.webapp_play(card, color, forPatate)` avec la cible. À 1 humain ce cas n'arrive jamais. |
| Joker/+2 annoncé sans couleur | `ok:false, needsInput:true, needs:"color"`, `spokenLine` = « Quelle couleur a été choisie ? » | Dire la phrase, écouter la réponse, rappeler `uno.webapp_play(card, color)` avec la couleur (puis la cible si +2 à plusieurs humains). Aucun tour n'a été joué entre-temps. |
| Carte non reconnue / mal entendue | `ok:false, needsInput:true, needs:"card"` | Dire `spokenLine` (« Je n'ai pas compris quelle carte. Tu peux répéter ? »), ne **pas** deviner, rappeler avec la carte répétée. |
| patate-uno pas ouverte | erreur MuseTablet (§3.3) | Proposer d'ouvrir patate-uno, ou jouer avec le moteur natif hors écran — jamais mélanger les deux. |
| Partie terminée | `ok:false`, « La partie est terminée… » | Dire la phrase ; si on veut rejouer, `uno.webapp_new_game` (revanche = mêmes réglages : passer `humans`/`cards` de `state()`). |
| Correction sans carte précisée | `ok:false, needsInput:true, needs:"topCard"`, `spokenLine` = « Pardon ! C'est quoi la carte sur le tas ? », `awaitingCorrection:true` | Le rollback a **déjà** eu lieu : dire la question, écouter la carte corrigée, rappeler `uno.webapp_undo(card, color, forPatate)` — rejeu sans second rollback. Ne pas rappeler `undo` sans carte en boucle. |
| Rien à annuler | `ok:false`, « Rien à annuler. » | Le dire simplement, ne rien inventer. |
| Jeu en chargement | `ok:false`, « Le jeu charge encore… » | Réessayer l'appel une fois, sans le dire à voix haute si ça passe. |
| Injection impossible (WebView fermée entre-temps) **[À ADAPTER]** | exception/timeout côté MuseTablet | Patate dit qu'elle ne voit plus le jeu à l'écran et propose de le rouvrir ; aucun état n'est perdu côté WebApp tant qu'elle reste ouverte. |

## 7. Exemple complet de dialogue

Contexte : patate-uno à l'écran, partie en cours (1 humain, 7 cartes),
pile inconnue. Mayssam joue avec de vraies cartes.

> **Mayssam :** « J'ai joué le 9 rouge ! »
>
> **Patate** appelle `uno.webapp_play(card="9 rouge")`
> → MuseTablet injecte `window.patateUno.humanPlayed("9 rouge")`
> → retour (exemple) :
> ```json
> {"ok":true,"spokenLine":"Je pose 6 rouge.","played":["6 rouge"],
>  "drew":false,"drewCount":0,"handCount":6,"top":"6 rouge",
>  "topColor":null,"stack":0,"uno":false,"won":false,"needsInput":false,
>  "canUndo":true, "...": "..."}
> ```
> À l'écran, en même temps : la pile affiche le 9 rouge annoncé puis le
> dessus devient le 6 rouge de Patate (éventail « moi »), sa main passe de
> 7 à 6 dos, compteur « 6 cartes », phrase « Je pose 6 rouge. » affichée.
>
> **Patate dit :** « Je pose 6 rouge. » — puis elle attend.
>
> **Mayssam :** « Je mets un joker ! »
>
> **Patate** appelle `uno.webapp_play(card="joker")`
> → retour : `{"ok":false,"needsInput":true,"needs":"color",
> "spokenLine":"Quelle couleur a été choisie ?", ...}` — rien n'a bougé
> à l'écran.
>
> **Patate dit :** « Quelle couleur a été choisie ? »
>
> **Mayssam :** « Bleu ! »
>
> **Patate** rappelle `uno.webapp_play(card="joker", color="bleu")`
> → retour (exemple) : `{"ok":true,"spokenLine":"Je pose 4 bleu.",
> "played":["4 bleu"],"handCount":5,"top":"4 bleu", ...}`
>
> **Patate dit :** « Je pose 4 bleu. »
>
> **Mayssam :** « Non, tu t'es trompée, c'était pas un joker, c'était le
> 2 bleu ! »
>
> **Patate** appelle `uno.webapp_undo(card="2 bleu")`
> → rollback exact du dernier tour (main restaurée à 6, pile revenue au
> 6 rouge) puis rejeu sur le 2 bleu, retour avec la nouvelle `spokenLine`.
>
> **Patate dit** la nouvelle phrase, mot pour mot.
>
> Variante sans carte précisée (même flux, en deux temps) :
>
> **Mayssam :** « Non, tu t'es trompée ! »
>
> **Patate** appelle `uno.webapp_undo()` sans carte → rollback exact
> immédiat à l'écran, retour `needsInput`/`needs:"topCard"`.
>
> **Patate dit :** « Pardon ! C'est quoi la carte sur le tas ? »
>
> **Mayssam :** « C'était le 9 rouge. »
>
> **Patate** rappelle `uno.webapp_undo(card="9 rouge")` → rejeu sur le
> 9 rouge, **sans second rollback**, nouvelle `spokenLine` dite mot
> pour mot.
>
> Et via le bouton « Parler », explication libre complète, par exemple
> à 2 humains : « J'ai joué un +2 rouge, c'est pas pour toi, à toi ! »
> → `uno.webapp_play(card="+2 rouge", forPatate=false)` : Patate pose
> du rouge sans piocher, `spokenLine` dite mot pour mot.

## 8. Validation côté tablette (à faire après branchement)

1. Ouvrir patate-uno, dire « j'ai joué le 9 rouge » : pile, carte posée
   par Patate, compteur et phrase vocale concordent.
2. Joker sans couleur → question couleur → réponse → tour joué une seule
   fois.
3. « Tu t'es trompée, c'était le 3 bleu » → rollback + rejeu, main exacte.
4. Carte volontairement incompréhensible → Patate redemande, ne devine pas,
   aucun tour joué.
5. Fermer patate-uno, annoncer une carte → pas d'injection dans le vide,
   proposition d'ouvrir le jeu ou moteur natif.
6. Tactile toujours fonctionnel en alternance avec la voix dans la même
   partie (même état, les deux canaux se relaient).
7. Partie à 2 humains, annoncer « +2 rouge » sans cible : Patate demande
   « Le +2, c'est pour moi ? » ; répondre non → elle pose du rouge sans
   piocher ; recommencer en répondant oui → elle cumule ou pioche 2.
   Même annonce à 1 humain : aucune question, elle pioche/cumule.
8. Tactile à 2 humains et + : sélectionner un +1/+2 dans la palette →
   écran « La pioche, c'est pour Patate ? » Oui/Non avant son tour.
9. Bouton « Parler », explication libre : « tu t'es trompé, c'était un
   9 rouge » → rollback + rejeu en un appel ; « tu t'es trompé » seul →
   question « Pardon ! C'est quoi la carte sur le tas ? », réponse,
   rejeu sans double rollback (main exacte) ; à 2 humains, « j'ai joué
   un +2 rouge, c'est pas pour toi » → Patate pose du rouge sans
   piocher, sans poser la question de cible.
10. Tactile « Patate a mal compris » (bouton unique, aucun « Annuler le
    dernier coup ») : rollback + palette « Quelle carte sur le tas ? » ;
    fermer la palette sans valider laisse l'état rollbacké, puis
    « À Patate » normal repart de là.
