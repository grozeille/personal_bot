# Spec — Uno Express (WebApp)

> **Statut (23 déc. 2026) : implémentée et jouée en vrai sur la tablette**
> (`patate-uno.html`, fichier unique autonome). Cette spec a été mise à jour
> le 23 déc. 2026 pour refléter la WebApp réelle et les décisions prises ce
> jour-là : pilotage vocal via le pont générique
> ([`spec-pont-vocal-webapp.md`](spec-pont-vocal-webapp.md), actions déclarées
> + `webapp.call_action`), cible du +1/+2, décompte d'humains, flux unique
> « Patate a mal compris ». Détail du branchement et conduite vocale :
> [`patate-uno-branchement-musetablet.md`](patate-uno-branchement-musetablet.md).

**Objectif :** ré-implémenter en WebApp le jeu de Uno Express maison que
Patate joue déjà sur la tablette : moteur C# et plateau ci-dessous
(chemins d'origine : `src/TabletApp/Uno/UnoEngine.cs` et
`src/TabletApp/UI/UnoTable.cs` ; depuis la migration Muse-only, le moteur
natif vit dans `src/MuseTablet/Uno/` — `UnoEngine.cs`, `UnoTable.cs`,
`UnoAtlas.cs` — et `docs/wiki/05-jeu-uno.md` n'existe plus dans `main`,
les règles de référence sont celles du §3 de cette spec). Cette spec est le contrat
complet pour l'implémentation : un Muse qui ne connaît pas le projet doit
pouvoir livrer le jeu en la suivant seule, étape par étape (§10).

**Modèle de jeu — rien à inventer :** les **humains jouent avec de vraies
cartes physiques** autour de la tablette ; il y a toujours **exactement
une seule adversaire : Patate**, dont la main secrète est suivie par le
moteur et affichée en dos sur la tablette. La WebApp remplace seulement
le canal vocal actuel (l'humain annonce sa carte au LLM, qui appelle les
outils `uno_*`) par des saisies tactiles équivalentes (§6). Il n'y a ni
bots multiples, ni mains humaines à l'écran, ni adversaires simulés.

**Livrable :** un **seul fichier** `uno-express.html` autonome, atlas
d'images intégré dedans (§7 — le chargeur de jeux de MuseTablet ne lit
qu'un fichier HTML unique), à déposer dans `%LOCALAPPDATA%\MuseTablet\apps\` sur la
tablette (même famille que `patate-runner.html`, cf.
[`spec-poop-run.md`](spec-poop-run.md)). **Aucune ressource externe** (ni
CDN, ni police web, ni appel réseau) : le sandbox WebView2 de MuseTablet
est hors-ligne. Texte en français, public enfant (~7 ans).

**Résolution utile — les 72 px du header à ne jamais compter :**
l'écran physique de la Dell Venue 8 Pro fait **1280×800**, MuseTablet y
tourne en plein écran sans bordure, mais au-dessus de la WebView2,
[`MuseWebAppOverlay`](../../src/MuseTablet/UI/MuseWebAppOverlay.cs) ajoute
sa barre native noire (`_topBar`, **hauteur 72 px** : « ← Retour Patate »,
titre, « Parler »). La zone réellement visible par la WebApp fait donc
**1280 × 728 px** (800 − 72, à échelle Windows 100 %). Conséquences
obligatoires pour l'implémentation :

- concevoir et valider la table pour **1280 × 728**, jamais pour 800 px
  de hauteur : aucun élément (carte, bouton, badge) dans les 72 px du
  haut, aucun scroll — toute la table tient dans les 728 px ;
- ne pas redessiner de faux header ni de bouton « Retour »/« Parler » :
  cette barre appartient à MuseTablet et reste toujours accessible ;
- hauteur en `100dvh`/`100vh` (la WebView donne déjà le viewport sans le
  header) et largeurs fluides : ne pas graver « 728 px » en fixe, pour
  absorber l'échelle DPI Windows et le mode fenêtré de test ;
- hors MuseTablet (navigateur seul), même layout fluide en fenêtre
  complète, minimum utile **800 × 600**.

---

## 0. Faits du jeu existant (à appliquer tels quels, pas des options)

| Sujet | Fait |
|---|---|
| Joueurs | **N humains (≥ 1) + toujours 1 seule Patate.** Le nombre d'humains se précise **au démarrage seulement** (défaut 1, pas de correction en cours de partie — décision du 23 déc. 2026) ; « un humain a gagné » **décrémente** ce décompte, la partie continue tant qu'il reste un humain (§5) ; le moteur compte le **total = humains + Patate**, borné 2..10 |
| Déclenchement | Patate ne joue **que sur clic explicite** des humains sur la tablette (« À Patate », avec la carte qui se trouve sur le tas, §6). Entre deux clics, elle n'écoute rien : la table reste figée sur son dernier tour |
| Sens de jeu | **Aucun, pour Patate.** Elle ne suit ni rotation ni direction : les humains jouent entre eux comme ils veulent et ne la préviennent que lorsque c'est à son tour (§3.5) |
| Paquet | **108 cartes** (§2), référence `FullDeck()` du C# — le `0` existe (test `UnoGame`/`UnoCard_ZeroAndAtlas` à l'appui) ; le « 104 » du wiki est périmé |
| Nombre de cartes | **Paramétrage de départ, défaut 7.** C'est le nombre de cartes initiales de Patate dans la WebApp (le moteur C# actuel donne 8 en dur : la WebApp suit le paramètre, pas la constante) ; les humains se donnent leurs cartes physiques en ce même nombre, hors WebApp : l'app ne connaît ni leurs mains ni leur pioche |
| Pioche de Patate | **Illimitée** : chaque carte piochée est tirée uniformément dans la composition complète de 108 (§3.6). Pas de pile finie, pas de recyclage de défausse |
| Poses humaines | **Jamais validées** par le moteur : la carte annoncée devient simplement le dessus de pile. Seules les poses de Patate sont validées dans sa main |
| Score | **Aucun.** Ni points, ni compteur de victoires, ni persistance : une partie se termine, on en propose une autre |

## 1. Vue d'ensemble

- **Partie** : les humains posent leurs vraies cartes entre eux comme
  ils veulent (ordre, sens : hors WebApp, sans que Patate les suive).
  Le seul moment où ils touchent la tablette, c'est pour prévenir
  Patate que c'est à son tour — un clic, avec la carte qui se trouve
  sur le tas. Patate joue alors son tour et la table se met à jour ;
  ensuite elle attend le prochain clic, sans rien écouter.
- **Réglages de départ** (écran d'accueil, §6) :
  1. le **nombre de joueurs humains** (1 par défaut, 1..9), jamais le
     nombre d'adversaires — Patate est toujours seule. Ce nombre n'a
     qu'un effet de règle : à 1 humain (total 2), quand Patate pose
     passe/inverser elle rejoue dans le même tour ; à 2 humains et +
     (total 3 et +), son tour s'arrête là (§3.5). Il peut être corrigé
     à tout moment (§6) ;
  2. le **nombre de cartes de départ** (**7 par défaut**, 1..20) :
     cartes initiales de Patate (§2) et nombre que les humains se
     donnent physiquement. Fixé au démarrage d'une partie, il ne se
     change qu'à la partie suivante (revanche = même réglages, §5).
- **Démarrage** : une partie démarre pile inconnue (dos affiché). Soit
  les humains préviennent Patate que c'est à son tour en lui disant la
  carte qui se trouve sur la pile — au tactile (« À Patate » + palette)
  ou à la voix (bouton « Parler », §6). Il n'y a **pas** de bouton
  « Patate commence » (retiré le 23 déc. 2026) : le premier tour passe
  comme les autres, avec annonce de la carte du tas.
- **Fin** : main de Patate vide (victoire de Patate), victoire d'un
  humain **annoncée** par les joueurs, ou partie arrêtée à la demande
  (« ranger les cartes », §5). Aucun timer, aucun score.

## 2. Le paquet (108 cartes, référence = `FullDeck()` du C#)

4 couleurs : **rouge, jaune, vert, bleu**. Par couleur (25 cartes) :

| Cartes par couleur | Quantité |
|---|---|
| `0` | 1 |
| `1` à `9` | 2 chacune (18) |
| `+1` (pioche 1) | 2 |
| `passe ton tour` | 2 |
| `inverser` | 2 |

Plus les jokers sans couleur propre : **4 × `joker`** et
**4 × `+2`** (joker pioche 2, §3.4). Total : 4 × 25 + 8 = **108**.

Écarts assumés avec le Uno classique : **pas de `+4`, pas de `+2` de
couleur** (le `+2` est un joker qui choisit sa couleur). Noms français
canoniques des cartes (`ToFrench()`, à réutiliser partout où un nom est
affiché) : `6 bleu`, `+1 rouge`, `passe ton tour vert`,
`inverser jaune`, `joker`, `+2`.

**Donne de Patate :** paquet complet mélangé (Fisher-Yates), les
**N premières cartes = main secrète de Patate**, N = nombre de cartes
de départ paramétré à l'accueil (**7 par défaut**, 1..20, §1). Aucune
carte de défausse n'est tirée par l'app en début de partie (§1).

---

## 3. Règles (celles de `UnoGame`/`UnoEngine` C#, appliquées à Patate)

### 3.1 Pose normale

Une carte de Patate est jouable sur le dessus de la pile si : **même
couleur**, **même symbole** (même chiffre, ou même spéciale : `+1` sur
`+1`, passe sur passe…), ou **joker** (toujours jouable). Si le dessus
est un joker, la **couleur choisie** fait loi : seule cette couleur (ou
un joker) est jouable, et tant qu'aucune couleur n'a été annoncée,
Patate ne peut pas jouer — l'app demande d'abord la couleur (§3.4).
Premier coup de la partie (aucun dessus) : toute carte est jouable.
Toute pose refusée produit un refus explicite listant les cartes
réellement jouables (comportement `Fail` du C#, utile pour les tests).

### 3.2 Combo (tour de Patate uniquement)

Patate peut poser en un seul tour **2 cartes ou plus de même chiffre**,
toutes couleurs confondues (ex. `6 rouge` + `6 bleu`) : la première doit
être jouable sur le dessus, la **dernière posée devient le nouveau
dessus**. Les spéciales (`+1`, passe, inverser, jokers) se jouent une
par une : un combo les contenant est refusé. Pour les humains, rien à
valider ni à composer dans l'app : leur combo physique est annoncé
comme un dessus ordinaire (la dernière carte posée, §6).

### 3.3 Cumuls de pioche

- `+1` sur `+1` (n'importe quelle couleur) : total +1. `+2` sur `+2` :
  total +2. **Cumul même valeur uniquement** : un `+1` ne répond jamais
  à un `+2`, ni l'inverse.
- Face à un total en attente, Patate **cumule** si elle a la même carte,
  sinon elle **pioche le total** et son tour s'arrête. Le total en cours
  est un état suivi par l'app (§8) et affiché près de la pile.
- **Cible de la pioche (décision du 23 déc. 2026)** : un +1/+2 sur la pile
  ne vise pas forcément Patate — à plusieurs humains, il a pu s'appliquer
  à un humain qui a déjà pioché. À **1 humain**, la pioche est forcément
  pour Patate, aucune question. À **2 humains et +**, l'app demande
  « La pioche, c'est pour Patate ? » (tactile Oui/Non après la couleur ;
  vocal : `needsInput`/`drawTarget`, Patate pose la question) avant de
  jouer le tour. Si non : total consommé, Patate joue normalement sur la
  pile (sur +2 rouge, elle pose du rouge) sans piocher. Si oui : total
  en attente, cumul ou pioche. Même logique en cumul : non consomme le
  total en attente, oui l'augmente.

### 3.4 Joker et `+2`

- `joker` : toujours jouable ; Patate choisit la couleur active —
  **la plus présente dans sa main restante** après la pose.
- `+2` : même pose et même choix de couleur, puis le total de pioche
  démarre à 2 (cumulable sur `+2`, §3.3).
- Symétriquement, si le **dessus annoncé par un humain est un joker ou
  un `+2`**, sa couleur doit être précisée (annonce « joker bleu »,
  « +2 rouge ») : sans couleur, le tour de Patate rend « besoin d'une
  entrée » (`NeedsInput`) et l'app demande la couleur avant de rejouer.

### 3.5 Passe ton tour / Inverser — aucun sens suivi pour Patate

Pour Patate, ces cartes n'ont **aucun effet de sens ni d'ordre** : elle
ne suit aucune rotation entre humains. Une carte passe/inverser
annoncée comme dessus par un humain est une carte ordinaire (même
couleur ou même symbole pour jouer par-dessus, §3.1) — Patate ne
« change pas de sens » et ne fait sauter personne. Quand Patate pose
elle-même passe/inverser, le dessus devient sa carte et :

- **1 humain (total 2)** : elle **rejoue aussitôt** dans le même tour
  automatique (§4), au plus 4 chaînages — si elle ne peut rien poser
  ensuite, elle pioche 1 carte ;
- **2 humains et + (total 3 et +)** : son tour **s'arrête là**. Les
  humains continuent entre eux comme ils veulent — l'app ne suit pas
  ce qui se passe ensuite et attend le prochain clic « À Patate » (§6).

Les anciennes mentions de phrase vocale (« le joueur suivant passe »,
« on change de sens ») ne sont pas reprises à l'écran (§4).

### 3.6 Pioche illimitée de Patate

Chaque carte piochée est tirée **uniformément et indépendamment** dans
la composition complète des 108 cartes (§2) — doublons avec la main
existante possibles et normaux, exactement comme `Draw()` du C#. Il n'y
a ni pile commune ni défausse recyclable. Cas de pioche, et eux seuls :

1. Patate n'a aucune carte jouable → pioche **1** carte, fin de tour.
2. Un total est en attente et Patate ne peut pas cumuler → pioche **le total**.
3. Après un chaînage passe/inverser (§3.5), rien à poser → pioche **1**.

Patate ne pioche jamais volontairement.

### 3.7 UNO et victoire

- Main de Patate à **1 carte** après son tour : « UNO » dans sa phrase
  et compteur « 1 carte — UNO ! » (§6). Aucune pénalité d'annonce n'existe.
- Main de Patate à **0 carte** : Patate a gagné, la partie s'arrête (§5).
- Victoire d'un humain : elle est **annoncée** par les joueurs (§6) —
  l'app ne suit pas les mains humaines, elle ne peut pas la détecter.

### 3.8 Corriger un malentendu — rollback du dernier tour de Patate

Cas visé : Patate a **mal compris la carte posée sur le tas** (mauvaise
carte ou mauvaise couleur annoncée, éventuellement accompagnée d'un
nombre d'humains à corriger). Les deux voies font la même opération
moteur (`uno_undo_turn`) :

- **WebApp (v1, chemin requis)** : bouton **« Patate a mal compris »**
  (§6) — rollback puis redemande de la carte du tas, étape par étape
  ci-dessous ;
- **App tablette native actuelle** : clic + voix (« tu t'es trompé… »)
  → `uno_undo_turn(..., retry)`. Équivalence informative seulement :
  aucune entrée vocale n'est à implémenter dans la WebApp.

Protocole du bouton, pas à pas :

1. Avant chaque tour (§4), l'app sauvegarde un **instantané complet**
   du tour à venir : main de Patate, paramètres d'entrée (dessus
   annoncé, couleur, total) et affichage de la table d'avant le tour
   (miroir de `UnoTurnSnapshot` + `UnoSessionTracker`). Un seul niveau :
   chaque nouveau tour remplace l'instantané.
2. Clic sur **« Patate a mal compris »** (actif uniquement tant qu'un
   instantané existe : après un tour de Patate, avant le suivant) →
   **rollback** : sa main est restaurée à l'identique, sa pose ou sa
   pioche du dernier tour disparaît de la table, dessus effectif,
   total et phrase reviennent à l'état d'avant ce tour.
3. L'app **redemande la carte sur le tas** : palette du §6 titrée
   « Quelle carte sur le tas ? » (+ choix de la couleur si joker/`+2`,
   avant tout rejeu, §3.4 ; correction du nombre d'humains possible
   dans la même séquence si besoin).
4. Valider la palette = Patate **rejoue aussitôt** son tour sur la
   carte corrigée (`retry=true`), avec un nouvel instantané pris depuis
   sa main restaurée. L'ancienne interprétation ne laisse aucune trace :
   ni carte jouée, ni pioche, ni total résiduel.

**Flux unique (décision du 23 déc. 2026)** : il n'y a pas de bouton
« Annuler le dernier coup » séparé — annuler et mal compris, c'est la
même chose : on annule, puis on écoute ce qui a été mal compris. Fermer
la palette sans valider laisse l'état rollbacké en attente de correction
(`awaitingCorrection`) ; le prochain « À Patate » normal repart de là.
Côté vocal : `undo` sans carte = rollback + question « Pardon ! C'est
quoi la carte sur le tas ? », rappel avec la carte corrigée = rejeu
**sans second rollback** (idempotence par `awaitingCorrection`).
Rien d'autre n'est annulable : les poses humaines physiques sont hors
app, et le rollback ne remonte qu'un seul tour de Patate.

## 4. Tour de Patate (automatique, priorités de `PlayAutoTurn`)

À chaque clic des humains (§6), Patate joue **un tour complet
d'elle-même** — jamais spontanément, jamais entre deux clics :

1. **Cumul d'abord** : si un total est en attente, elle cumule avec la
   même carte si elle l'a (§3.3), sinon elle pioche le total.
2. Sinon, parmi ses cartes jouables, dans cet ordre :
   **combo** de chiffres (le plus gros groupe de même chiffre, ordre :
   carte jouable d'abord, fin sur la couleur la plus présente en main) ;
   **passe / inverser** ; **`+1`** ; **chiffre** (couleur la plus
   présente en main, puis plus gros chiffre) ; **`+2`** ; **joker**.
3. **Chaînage à 1 humain** : après un passe/inverser, elle rejoue dans
   le même tour (§3.5), jusqu'à 4 segments, puis pioche si bloquée.
4. **Rien de jouable** → pioche (§3.6).

Choix déterministes (mains forcées = tests reproductibles) ; seul le
mélange initial et le tirage de pioche utilisent le hasard. Le tour
produit une **phrase** construite par le moteur (pose simple, « Double
coup ! » pour un combo, cumul, pioche, UNO, victoire) : la WebApp
l'affiche telle quelle (§6), elle ne la réécrit pas — sauf les mentions
de sens/joueur suivant d'un passe/inverser à 2 humains et +, supprimées
conformément au §3.5.

## 5. Fin de partie

- **Patate gagne** (sa main atteint 0) : table figée avec compteur
  « GAGNÉ ! » et sa phrase de victoire ; boutons **« Revanche »** (nouvelle
  partie, même nombre d'humains) et **« Terminer »**.
- **Un humain a gagné** (annoncé à l'app, §6) : **décrémente le décompte
  d'humains** choisi au début de partie (décision du 23 déc. 2026).
  S'il reste ≥ 1 humain, la partie continue (« Bravo ! Il reste N
  humain(s). À vous ! », badge « N humain(s) + Patate » sur la table) et
  la règle passe/inverser bascule automatiquement à 1 humain restant.
  Au dernier humain (1 → 0) : fin de partie, victoire des humains.
  La revanche repart du décompte initial, pas du décrémenté.
- **Arrêter** (« ranger les cartes ») : la table disparaît, retour à
  l'écran d'accueil. Revanche = nouvelle donne (même nombre de cartes
  paramétré, §1) pour Patate.
- Aucun score, aucun classement, rien n'est conservé entre parties.

## 6. Écrans : la table existante + les saisies tactiles

Viewport utile **1280 × 728** (cf. intro). La table reprend telle quelle
la mise en page de `UnoTablePainter` (vue logique 800 × 550 mise à
l'échelle, fond noir) :

- **Pile annoncée** (centre-gauche) : la face du dessus humain en grand
  (150 × 218), ou son dos si la pile est encore inconnue ; étiquette
  « pile ». Bordure = couleur choisie si le dessus est un joker/`+2`
  (8 px), blanche sinon (5 px).
- **Cartes posées par Patate** (centre-droite) : éventail de leurs faces
  (110 × 160, 4 max) ; si elle a pioché, un dos à la place ; étiquette
  « moi », « pioche » si pioche sans pose, ou « moi — rouge » (couleur
  qu'elle a choisie sur un joker).
- **Main de Patate** (bas) : éventail de **dos uniquement** (96 × 140,
  quantité affichée bornée à 24), **jamais les faces** — c'est une main
  secrète, le compteur seul est exact.
- **Compteur** (très bas) : « N cartes », « 1 carte — UNO ! » ou
  « GAGNÉ ! ».
- **Phrase de Patate** : la phrase du dernier tour (§4), affichée telle
  quelle sous la table — c'est l'équivalent à l'écran de sa voix.
- **Total de cumul** éventuel près de la pile (« +N à piocher ») quand
  un `+1`/`+2` vient d'être posé — simple affichage de l'état du moteur.

Saisies (équivalents tactiles des outils `uno_*` actuels), gros boutons.
**Protocole : Patate ne joue jamais spontanément.** Entre deux clics,
la table reste figée sur son dernier résultat et aucune saisie de jeu
n'est attendue (hors boutons de correction §3.8 ou de fin de partie). Le seul
déclencheur d'un tour est un clic humain explicite :

- **Accueil** : deux sélecteurs — **« Nombre de joueurs humains »**
  (1 par défaut ; afficher « + Patate » à côté pour le total) et
  **« Nombre de cartes »** (**7 par défaut**, 1..20) — puis bouton
  **« Nouvelle partie »** → donne de Patate au nombre choisi (§2),
  table vierge.
- **« À Patate »** (bouton principal pendant la partie) : le clic qui
  prévient Patate que c'est à son tour. Il ouvre la palette des 54 faces
  triées par couleur puis symbole, nommées en français (`ToFrench()`,
  §2) ; **valider la face du tas** = signal + annonce du dessus → le
  tour de Patate se joue aussitôt. Pour `joker`/`+2`, la palette demande
  ensuite la couleur annoncée (4 boutons) **avant** de jouer le tour —
  une carte « +2 rouge » n'existe pas comme carte, mais l'annonce
  « +2, couleur rouge choisie » existe (§3.4). Un combo humain physique
  s'annonce par sa **dernière** carte (§3.2).
- **Pas de « Ils ont pioché / passé » ni de « Patate commence »**
  (retirés le 23 déc. 2026) : on ne dit pas à Patate ce que font les
  humains, on lui dit juste que c'est à son tour et ce qu'il y a sur la
  pile. Pas non plus de correction du nombre d'humains en cours de
  partie (§0, §5).

- **Voix (bouton « Parler »)** : équivalente au tactile, même état.
  La WebApp déclare ses actions au pont vocal générique
  ([`spec-pont-vocal-webapp.md`](spec-pont-vocal-webapp.md)) via
  `window.patate.registerActions` ; Patate les appelle par
  `webapp.call_action(name, params)`, la tablette injecte
  `window.patate.onAction(name, params)`. Actions déclarées :
  `human_played(card, color?, forPatate?)`, `human_won`, `undo(card?,
  color?, forPatate?)`, `new_game(humans?, cards?)`, `end_game`,
  `state`. Retour JSON, jamais d'exception, `spokenLine` dite mot pour
  mot, `needsInput` (couleur, cible du +1/+2, carte du tas) = Patate
  pose la question, écoute, rappelle avec l'info. Après avoir annoncé
  sa carte, Patate **arrête d'écouter** (`conversation.stop(silent=true)`,
  règle portée par la description de l'action `human_played`) : les
  humains discutent entre eux entre les tours. **Cliquer la zone des
  cartes** (pile, cartes jouées, main de Patate) **réveille l'écoute**
  (`window.patate.listen()`), plus facile que « Hey Patate ».
  L'API JS `window.patateUno` (humanPlayed, newGame, undo, humanWon,
  endGame, state) reste le chemin moteur unique, partagé tactile/vocal.
- **« Patate a mal compris »** (bouton de correction, §3.8) : actif
  uniquement juste après un tour de Patate. Un clic rollback son
  dernier tour (main et table restaurées) puis ouvre la palette titrée
  **« Quelle carte sur le tas ? »** (+ couleur si joker) ; valider =
  Patate rejoue aussitôt sur la carte corrigée.
- **« Un humain a gagné »** et **« Terminer »** : les fins de §5.

Hors tablette (navigateur seul) : même table et mêmes saisies en fenêtre
complète, minimum utile **800 × 600**, aucun scroll, et rien dans la
bande haute réservée au header natif dans MuseTablet.

## 7. Cartes et assets

Réutiliser les images existantes, sans aucun téléchargement ni CDN,
mais **dans un seul fichier HTML** :

- **Contrainte vérifiée dans le code :** le chargeur de jeux de
  MuseTablet (`TryLoadGameApp`) ne lit qu'un seul fichier `.html`, et
  `ShowHtmlAsync` l'écrit seul dans le dossier servi sous
  `media.musetablet.local`. Un dossier `assets/uno/` à côté du HTML
  dans `apps\` ne serait donc **jamais servi** (404) : les images
  doivent être intégrées au HTML.
- **Source : l'atlas déjà construit** —
  [`docs/uno-atlas/atlas.png`](../uno-atlas/atlas.png) (2048 × 2800,
  55 cases de 256 × 400) + [`atlas.json`](../uno-atlas/atlas.json)
  (nom → `[x, y, l, h]` : `n0_red`…, `plus1_…`, `skip_…`,
  `reverse_…`, `wild`, `wildplus2`, `back`), lui-même généré depuis les
  55 PNG unitaires de [`docs/uno-source/cards/`](../uno-source/cards/).
  Même principe que l'app native : **une seule image chargée en
  mémoire, toutes les faces découpées dedans**.
- **Intégration fluide :** générer une version web allégée de l'atlas
  (WebP ; l'original fait ~6,6 Mo, les PNG unitaires ~11 Mo au total —
  ne pas les embarquer tels quels), l'intégrer en base64 dans le HTML,
  puis au démarrage la charger et la **décoder une seule fois**
  (état « chargement… » jusqu'à `decode()` terminé) en gardant un
  unique objet image. Toutes les faces affichées (pile, posées, dos,
  palette) sont des découpes de cette même image en cache mémoire —
  zéro requête image pendant la partie, aucun re-décodage par tour,
  exactement comme le `Blit` de régions d'atlas côté natif.
- **Le cache MuseFs ne s'applique pas ici :** MuseWebAppOverlay sait
  préfetcher et mettre en cache disque (`musefs-cache`, dédup en vol,
  `Cache-Control: max-age=86400`, 8 Mo max/fichier) les images
  `musefs.musetablet.local` des mini-apps générées via le lien VM —
  inutile et hors-ligne pour des PNG déjà sur la tablette : ne pas y
  router les cartes Uno.
- Tailles d'affichage de la table existante : pile 150 × 218, posées
  110 × 160, dos de main 96 × 140, coins arrondis.
- ⚠️ Licence : faces @Mattel, **usage personnel/familial uniquement**
  (même régime que [`docs/uno-atlas/README.md`](../uno-atlas/README.md)) —
  ne pas redistribuer. Si une redistribution devenait nécessaire, repli
  prévu : dessiner les cartes en CSS/couleurs + symboles, sans images.

## 8. État suivi par l'app (miroir de `UnoSessionTracker`)

Un seul objet d'état sérialisable, source unique du rendu (§9) :

- `hand` : main secrète de Patate (cartes, jamais affichées en face) ;
- `played` + `drew` : cartes posées par Patate au dernier tour, ou
  pioche sans pose (pour l'éventail de droite, §6) ;
- `top` + `topColor` : dessus effectif (annoncé par les humains ou
  dernière pose de Patate) et couleur choisie s'il est joker/`+2` ;
- `stack` : total de pioche en attente (0 = aucun). Mis à jour par les
  poses de Patate (§3.3) ; une annonce humaine `+1`/`+2` de même rang
  que le dessus courant l'augmente, sinon il démarre à sa valeur ;
- `humans` (1..9) et `playerCount = humans + 1` borné 2..10 ;
- `cardsDealt` : nombre de cartes de départ paramétré (**7 par
  défaut**, 1..20, §1), fixé pour la partie en cours ;
- `snapshot` : instantané complet avant le dernier tour de Patate —
  main, dessus/couleur/total d'entrée, affichage de table (§3.8) ; un
  seul niveau, remplacé à chaque nouveau tour ;
- `started` / `gameOver` : partie en cours ou terminée.
- Aucun état de rotation, de sens ni de joueur humain courant : entre
  deux clics, l'app est simplement en attente du prochain signal (§6).

Les noms français affichés (§2, §6) viennent de la même fonction
`toFrench(card)` que les phrases du moteur : jamais de « skip » à
l'écran.

## 9. Structure du code (un HTML, JS en sections commentées)

Moteur **pur et testable sans DOM**, même découpe que le C#
(`UnoGame` ≠ affichage) :

```
buildDeck()           -> les 108 cartes du §2 (objets neufs, sans référence partagée)
shuffle(deck, rng)    -> Fisher-Yates, rng injectable pour les tests
newGame(humans, cardsDealt=7, rng)
                      -> main de Patate = cardsDealt cartes du paquet mélangé ; total = humans+1 borné 2..10
drawCards(n, rng)     -> n tirages uniformes indépendants dans les 108 (§3.6), n borné 1..20
playableCards(top, color, stack) -> cartes de la main jouables (§3.1/§3.3)
playCards(cards, ctx) -> validation pose/combo/cumul (§3.1-§3.4) ou refus listant les jouables
patateTurn({top?, color?, stack?}, rng)
                      -> tour complet §4 ; rend {needsInput, drew, won, uno,
                         played, handCount, top, topColor, stack, spokenLine}
toFrench(card)        -> nom canonique (§2) pour palette et phrases
undoTurn({retry, top?, color?, stack?, humans?})
                      -> rollback §3.8 depuis le snapshot ; retry=true rejoue sur les paramètres corrigés
```

Le DOM se re-render depuis l'état (§8) à chaque transition ; aucun état
caché dans le HTML. Le pont `window.patate` de MuseTablet est utilisé
défensivement (`try/catch`) : le jeu est complet dans un navigateur seul.
Côté vocal, la WebApp déclare ses actions (`registerActions`) et répond
dans `window.patate.onAction` (§6) ; l'annonce vocale passe par
`window.patate.send(spokenLine)` avec `announced=true` dans le retour,
pour que l'agent ne répète pas la phrase.
Aucune récompense n'est définie pour le Uno côté MuseTablet aujourd'hui
(les branches `game_won` existantes ne couvrent que `feed_patate` et
`patate_runner`) : la v1 n'émet rien et n'invente pas de table de prix.

## 10. Étapes d'implémentation pour Muse (dans l'ordre)

Chaque étape se termine par son critère **avant** de passer à la suivante :

1. **Squelette** — `uno-express.html` seul, atlas web allégé généré
   depuis [`docs/uno-atlas/`](../uno-atlas/) et intégré en base64 (§7),
   accueil (sélecteurs d'humains et de nombre de cartes) + table
   statique (§6) sur découpes d'atlas décodé une fois,
   responsive du viewport utile 1280×728 → 800×600. ✔ S'ouvre seul
   (file://, onglet ou MuseTablet), zéro erreur console, aucun 404
   image, zéro requête réseau.
2. **Moteur** — §9 au complet : paquet 108, donne de Patate au nombre
   paramétré (7 par défaut), poses
   validées, combo, cumuls, pioche illimitée, tour de Patate §4,
   snapshot/undo. Tester à mains forcées (§11). ✔ Les cas §11 passent
   en tests JS reproductibles (page de test ou console, au choix).
3. **Déclenchement et saisies** — bouton « À Patate » + palette des
   faces du tas (+ couleur des jokers, + cible du +1/+2 à 2+ humains),
   actions vocales déclarées au pont générique (§6).
   ✔ Chaque clic de signal déclenche le tour de Patate avec les bons
   paramètres (dessus/couleur/total) ; sans clic, aucun tour ne part.
4. **Table vivante** — rendu depuis l'état (§8) : pile annoncée, posées
   de Patate, dos de sa main, compteur, phrase exacte du moteur,
   total de cumul affiché. ✔ Après chaque tour, l'écran correspond au
   `(top, topColor, played, drew, handCount)` rendu par le moteur.
5. **Corrections et fins** — bouton « Patate a mal compris » (rollback
   + palette « Quelle carte sur le tas ? » + rejeu) et annulation
   simple (§3.8), demande de couleur si joker humain annoncé sans
   couleur (§3.4), victoires et arrêt (§5). ✔ Après correction, main
   et table revenues à avant le tour, puis Patate rejoue sur la seule
   carte corrigée ; aucune partie bloquée.
6. **Validation finale** — repasser §11 en parties réelles à 1, 2 et 3
   humains ; vérifier le viewport utile 1280×728 (1280×800 moins les
   72 px du header) et la fenêtre réduite 800×600 ; déposer le livrable
   dans `%LOCALAPPDATA%\MuseTablet\apps\` et tester dans MuseTablet.
   ✔ Critères §11 tous verts, notés dans le compte rendu de livraison.

## 11. Critères d'acceptation (à vérifier avant livraison)

1. Paquet : 108 cartes, composition §2 (un `0` par couleur) ; donne
   **de Patate seule** = nombre paramétré à l'accueil (**7 par défaut**,
   autre valeur vérifiée : ex. 5 → 5 cartes) ; pile inconnue au démarrage.
2. Joueurs et déclenchement : réglages = nombre d'**humains** (défaut
   1, au début seulement ; « un humain a gagné » décrémente) et nombre de cartes (défaut 7) ; il n'existe
   **aucun autre adversaire que Patate** — aucun bot, aucune main
   humaine à l'écran. Patate ne joue **que sur clic explicite** (« À
   Patate » + carte du tas, ou clic sans dessus) : entre deux clics,
   aucun tour ne se joue et l'app ne suit ni l'ordre ni le sens du jeu
   entre humains.
3. Pose de Patate : même couleur ✓, même symbole ✓, joker toujours ✓,
   refus sinon **avec la liste des cartes jouables**. Sur dessus joker :
   seule la couleur choisie (ou un joker) passe ; sans couleur annoncée,
   `needsInput` et demande de couleur, pas de tour joué.
4. Combo de Patate : 2+ chiffres identiques ✓, dernière carte = nouveau
   dessus ; combo de spéciales refusé ; première carte non jouable
   refusée.
5. Cumuls : `+1` sur `+1` autre couleur ✓, `+2` sur `+2` ✓, croisés
   refusés ; à défaut de la même carte Patate pioche **le total exact**.
6. Passe/inverser : **aucun sens suivi**. À **1 humain**, Patate
   enchaîne dans son tour (max 4 segments, puis pioche) ; à **2 humains
   et +**, son tour s'arrête sur sa pose et rien d'autre ne se passe
   côté app jusqu'au prochain clic ; un passe/inverser annoncé comme
   dessus humain se joue comme une carte ordinaire.
7. Pioche : uniquement les trois cas §3.6, tirages uniformes
   indépendants dans les 108 (doublons possibles) ; jamais de pile
   finie ni de recyclage.
8. UNO/victoire : à 1 carte, phrase + compteur « UNO » ; à 0, « GAGNÉ ! »
   et fin de partie ; victoire humaine uniquement sur annonce (§6).
9. Correction d'un malentendu : le bouton « Patate a mal compris »
   rollback **exactement** main, table, dessus et total d'avant le
   dernier tour de Patate, puis redemande la carte du tas (palette,
   couleur si joker) ; valider rejoue Patate sur la carte corrigée —
   l'ancienne pose/pioche/total a disparu. Annulation simple = même
   rollback sans rejeu, en attente du prochain clic. Bouton inactif
   sans instantané (avant le premier tour ou après le suivant).
10. Table : faces de Patate **jamais affichées** (dos seul), pile =
    dessus annoncé ou dos si inconnu, compteur exact ; phrase affichée
    = phrase du moteur, mot pour mot.
11. Rendu : table complète sans scroll dans le viewport utile
    **1280×728** (1280×800 moins les 72 px du header natif
    « Retour Patate / Parler », aucun élément du jeu dans cette bande,
    aucun faux header redessiné) et fenêtre réduite 800×600 ; fichier
    unique, atlas intégré décodé une fois au démarrage (§7) : aucune
    requête image pendant la partie, aucun 404, aucune erreur console ;
    complet sans `window.patate`.

## 12. Hors périmètre v1

Tout adversaire autre que Patate (bots, IA multiples) ; mains ou pioche
des humains dans l'app (leurs cartes restent physiques) ; pile finie et
recyclage ; `+4` et `+2` de couleur ; scores et classement ; multijoueur
réseau ; photo. La voix, elle, est **dans** le périmètre depuis le
23 déc. 2026 : pont générique `webapp.call_action` + actions déclarées
(§6), boutons tactiles et bouton « Parler » équivalents.


