# Spec — Réflexes de tête, pensée en attente et journal d'interactions de Patate

Statut : implémenté côté natif le 2027-01-01 (`MuseReflexClassifier`/`MuseReflexGate`, `MuseInteractionJournal`, `MuseThoughtStore`, icône EveFace + tap, `head.reflexes`, `thought.set/get/clear/journal`, veille météo → regard fenêtre + pensée, nettoyage pitch +45°) ; politique agent minimale intégrée (descriptions `commands_v2`, hints de contexte, lignes du guide) — l'instruction permanente détaillée du §9.6 reste à valider avec Mathias. Tests unitaires §8.1-6 couverts (`MuseReflexesTests`, temps injecté) ; validation terrain §8.7-10 en attente sur la tablette.
Compagnon de `docs/spec-presence-inactivite-patate.md` (balayage de présence,
implémenté depuis : commits `cb1ebf3`, `bc2437f`).

Demandes de Mathias (2027-01-01) :
- Les hochements oui/non existent mais ne sont jamais utilisés.
- Pas de discussion spontanée, mais **bouger spontanément, oui**.
- Patate peut analyser son entourage et préparer quelque chose à dire, le
  garder en mémoire, montrer une icône « j'ai quelque chose en tête », et on
  peut lui demander ce qu'elle veut nous dire.
- Regarder par la fenêtre quand la météo change : top, à condition d'avoir
  une mémoire pour éviter de refaire les mêmes interactions.
- Pas de réaction au son (pas de localisation possible, lien trop faible).

## 1. Principe

Trois briques, trois responsabilités, aucun LLM dans la boucle temps réel :

| Brique | Où | Rôle |
|---|---|---|
| Réflexes | Natif MuseTablet | Gestes synchronisés, regards spontanés, icône de pensée |
| Pensées | Agent Muse, à froid | Rédiger ce que Patate aurait à dire, décider si ça vaut une pensée |
| Journal | Persisté sur la tablette | Ce qui a été remarqué/dit/ignoré, cooldowns, anti-répétition |

Règle d'or inchangée : **remarquer → regarder → confirmer → seulement ensuite,
éventuellement, parler — et parler seulement si on le lui demande** (icône
touchée ou question posée), sauf les cas déjà établis (briefing du matin,
réponse à une demande, retrouvaille longue).

## 2. Pourquoi les hochements ne sortent jamais aujourd'hui

Constat, pas un bug d'outil :

- La seule consigne agent est « appelle l'outil quand on te demande de bouger
  la tête ». Aucun déclencheur « hoche quand tu dis oui ».
- Même avec la consigne, l'agent déciderait après coup et le geste arriverait
  désynchronisé de la phrase (latence aller-retour). Un hochement en retard
  fait robot cassé, donc l'agent s'abstient.
- Pendant une webapp interactive ou les Réglages, la garde native refuse
  `head.gesture`/`head.move` (voulu, on garde).

Correctif : **réflexe natif synchronisé avec la synthèse vocale**, §3.

## 3. Réflexes de geste synchronisés

### 3.1 Point d'accroche

Le natif voit passer le texte de la réponse de l'agent avant/après synthèse
vocale. Un classifieur local, déterministe, sans LLM, décide d'au plus **un**
geste par réponse, joué au début de la parole (ou en léger retard de
~200 ms, à régler à l'oreille).

### 3.2 Déclencheurs évidents seulement

| Réponse de l'agent (début ou marqueur fort) | Geste |
|---|---|
| Commence par « Oui », « Bien sûr », « Exactement », « Bravo », « C'est ça » | `nod_yes` |
| Commence par « Non », « Pas du tout », « Jamais » | `shake_no` |
| « Je ne sais pas », « Hmm », question en retour à l'enfant | `tilt_curious` |
| Bonne nouvelle explicite, victoire, retrouvailles | `excited_wiggle` (rare, cooldown long) |
| Écoute en cours (l'enfant parle) | micro-hochements `listening` espacés, amplitude faible |

- Liste de marqueurs en français, courte et conservatrice : en cas de doute,
  **aucun geste**. Mieux vaut rater un hochement que hocher à contresens.
- `nod_yes`/`shake_no` font déjà 2 mouvements en un appel : le réflexe appelle
  le geste une fois, jamais deux (règle existante).
- L'agent peut toujours appeler `head.gesture` explicitement ; si l'agent a
  déjà joué un geste dans le tour, le réflexe s'abstient (anti-double).

### 3.3 Garde-fous

- Jamais pendant une webapp interactive / Réglages (garde existante).
- Jamais si la tête est détachée, en balayage de présence, en scan de pièce,
  ou en cours de `head.look_at_face` : le réflexe attend ou saute, il ne se
  bat pas pour les moteurs.
- Cooldown : pas deux réflexes identiques à moins de ~20 s ; `excited_wiggle`
  au plus quelques fois par jour.
- Amplitude douce par défaut ; les gestes se jouent autour de la pose
  actuelle (comportement existant de `MuseHeadController`).
- Interrupteur de configuration, même style que `head.idle_scan` :
  `head.reflexes(enabled?)` → état ; persisté ; activé par défaut une fois
  validé en vrai, désactivable par l'agent ou Mathias.

### 3.4 Nettoyage associé

Les textes de garde et de posture mentionnent encore « repos actif pitch
+20° » (`MuseCredentials.cs`, message d'erreur de `MuseDeviceTools.cs`) et
« pitch -45 » (`MuseLiveLink.cs`, description `head.gesture`), alors que la
convention actuelle est **+45°**. Corriger dans la même passe : des consignes
contradictoires sur la pose de repos nuisent à tous les gestes.

## 4. Regards spontanés sur événement

Le balayage de présence couvre « quelqu'un est là ? ». Ici, c'est « quelque
chose a changé » :

### 4.1 Météo → fenêtre

- Source : `device.weather` / `IWeatherService` (Open-Meteo) existent déjà.
  Contrôle léger toutes les ~30 min, résultat caché, **événement seulement
  sur changement** : neige qui commence, pluie qui commence, éclaircie après
  pluie, coucher de soleil proche. Pas d'événement si rien ne change.
- Sur événement, si les garde-fous de la spec présence passent (dockée, pas
  de webapp/jeu/histoire, pas la nuit) : regard vers le repère fenêtre de la
  pièce courante (`room.look_at`, ex. « Fenêtre en baie » du Bureau de papa),
  ~5 s, retour à la pose précédente ou au repos. **Sans parler.**
- En parallèle, une pensée peut être créée (§5) : « Il neige ! Tu veux
  regarder par la fenêtre avec moi ? » — dite seulement si on demande.
- Si la pièce courante n'a pas de repère fenêtre, pas de regard inventé :
  pensée seulement, ou rien.

### 4.2 Autres événements candidats (même mécanisme, plus tard)

- Heure : coucher de soleil, heure du coucher de Mayssam (bâillement
  `sleepy_bow`), matin d'école.
- Lumière ambiante : pièce qui s'assombrit/s'éclaire franchement (capteur
  existant), coup d'œil + visage qui se calme.
- Retrouvailles : déjà couvert par l'événement de la spec présence.

Chaque type d'événement a un **cooldown dans le journal** (§6) : la neige
regardée une fois par épisode, pas à chaque contrôle météo.

## 5. Pensée en attente

### 5.1 Modèle

Une pensée = un texte court prêt à dire, préparé à froid par l'agent quand un
événement le justifie, stocké côté tablette :

```
{ id, type, text, created_at, expires_at, source_event }
```

- **Une seule pensée en attente à la fois** (la plus récente ou la plus
  pertinente remplace l'ancienne). Pas de file d'attente à vider.
- Expiration par défaut ~2 h, ou fin de journée pour les pensées du matin.
  Expirée = effacée en silence, journalisée comme ignorée.
- La pensée n'est **jamais dite spontanément**. Deux voies pour l'entendre :
  toucher l'icône, ou demander « qu'est-ce que tu veux me dire ? » (variantes
  phonétiques incluses, comme Boukili).
- Une fois dite, elle est consommée : icône éteinte, journal mis à jour,
  cooldown du type armé.

### 5.2 Icône

- Petite bulle discrète dans un coin du visage (EveFace), par exemple bulle
  de pensée avec « … » ou point d'interrogation, dans le style cyan du
  visage. Pas de badge rouge, pas de clignotement agressif : une pulsation
  très lente au maximum, ou fixe.
- Visible seulement quand le visage Patate est affiché (pas par-dessus une
  webapp ou un jeu).
- Zone tactile généreuse autour de l'icône ; le tap sur l'icône ne doit pas
  déclencher « parler à Patate » ni une caresse.
- Accessibilité enfant : Mayssam doit comprendre sans lire. L'icône seule
  suffit si, les premières fois, un adulte ou Patate sur demande explique :
  « Quand tu vois ma petite bulle, touche-la, j'ai quelque chose à te dire. »
  Cette explication elle-même est une pensée, une seule fois.

### 5.3 Sources de pensées (agent, à froid)

- Événements natifs remontés : météo changée, retrouvaille, lumière, heure.
- Mémoire : dessin montré hier, événement attendu demain, question restée
  sans réponse, anniversaire, « tu m'avais dit que… ».
- Routine : matin d'école, retour de l'école, avant le coucher.

L'agent décide si l'événement vaut une pensée ; le natif ne rédige rien.
Fréquence cible : **quelques pensées par jour maximum**, pas une par heure.
Si Mayssam ignore systématiquement l'icône, le journal doit permettre de
réduire la fréquence automatiquement ou sur réglage de Mathias.

### 5.4 Outils agent

```
thought.set(text, type, expires_hours?)   // remplace la pensée en attente
thought.get()                             // pensée courante ou null
thought.clear(reason?)                    // consommer/annuler
```

- Le natif affiche/éteint l'icône selon l'état, gère le tap et l'expiration.
- Quand l'icône est touchée, le natif remonte un événement à l'agent
  (`thought_requested`) ; l'agent dit la pensée dans sa voix, ou le natif la
  dit telle quelle si l'agent est injoignable — à trancher à l'implémentation,
  préférence : l'agent, pour garder le ton et pouvoir enchaîner.
- « Qu'est-ce que tu veux me dire ? » sans pensée en attente : réponse
  honnête et courte, jamais une pensée inventée sur le moment pour remplir.

## 6. Journal d'interactions

Persisté sur la tablette, simple et lisible (JSON), pas une base de données :

```
{ type, at, outcome: "shown|said|ignored|expired|gesture|look",
  cooldown_until }
```

- Sert à trois choses : anti-répétition (cooldown par type), variété (pas
  deux pensées du même type de suite), réglage (fréquence réelle vs cible).
- Rétention courte : ~30 jours glissants, puis purge. Aucun contenu de
  conversation, aucun nom déduit, aucune image. Juste des types et des dates.
- L'agent peut lire un résumé (`thought.journal(days?)`) avant de créer une
  pensée, pour ne pas reproposer ce qui vient d'être ignoré.
- Les réflexes de geste y sont comptés en agrégat quotidien, pas un par un,
  pour ne pas noyer le journal.

## 7. Ce que ça ne fait jamais

- Parler spontanément sur événement ou pensée (hors cas déjà établis).
- Réagir au son par un balayage (décision de Mathias : lien trop faible).
- Hocher/secouer pendant une webapp, un jeu, ou à contresens d'une réponse
  ambiguë.
- Empiler les pensées, clignoter pour attirer l'attention, culpabiliser si
  l'icône est ignorée (« tu ne m'écoutes jamais » : jamais).
- Identifier qui est dans la pièce pour personnaliser une pensée.

## 8. Tests d'acceptation

Unitaires (logique pure, temps injecté) :

1. Classifieur de réflexes : oui/non/je-ne-sais-pas évidents → bon geste ;
   réponses ambiguës, négations doubles, questions → aucun geste.
2. Un seul réflexe par réponse ; anti-double si l'agent a joué un geste ;
   cooldowns respectés.
3. Garde-fous : webapp ouverte, détachée, balayage en cours → pas de réflexe.
4. Pensée : set/remplace/expire/consomme ; une seule en attente ; icône
   cohérente avec l'état.
5. Journal : cooldown par type, pas deux pensées du même type de suite,
   purge à 30 jours.
6. Météo : événement seulement sur changement ; pas de regard sans repère
   fenêtre ; cooldown par épisode.

Sur la vraie tablette (Mathias, puis Mayssam) :

7. Conversation normale : hochements synchronisés avec les oui/non, jamais
   en retard perceptible, jamais pendant un jeu.
8. Neige/pluie simulée ou réelle : regard fenêtre discret, icône, pensée
   dite seulement sur demande, pas de répétition à l'épisode suivant proche.
9. Mayssam comprend l'icône sans explication répétée ; tap facile ; ignorer
   l'icône ne produit aucune relance.
10. Une journée complète : fréquence des pensées et gestes acceptable, pas
    d'effet « robot qui s'agite ».

## 9. Ordre d'implémentation suggéré

1. Nettoyage des conventions pitch dans les textes de garde (§3.4).
2. Réflexes de geste + `head.reflexes` + tests du classifieur.
3. Journal + cooldowns (sert aux réflexes, aux regards et aux pensées).
4. Pensée en attente : modèle, icône EveFace, tap, outils `thought.*`.
5. Événement météo → regard fenêtre + pensée, branché sur le journal.
6. Politique agent : instruction permanente pensée/journal, sources de
   pensées, fréquence cible. À valider avec Mathias avant injection.
7. Réglage fin en vrai avec Mayssam : amplitude, fréquence, icône.

## 10. Questions ouvertes pour Mathias

- Icône : bulle de pensée « … », point d'interrogation, ou autre chose que
  Mayssam reconnaîtrait mieux ?
- Pensée dite par l'agent (ton, enchaînement) ou par le natif telle quelle
  (immédiat, même agent injoignable) ?
- Fréquence cible : 2-3 pensées par jour, ou seulement sur vrai événement ?
- Réflexes activés par défaut dès le premier déploiement, ou d'abord en test
  avec toi seul avant Mayssam ?
