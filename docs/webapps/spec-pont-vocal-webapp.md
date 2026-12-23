# Spec — Pont vocal générique WebApp ↔ Patate (MuseTablet)

Objectif : permettre à **n'importe quelle webapp** affichée sur la tablette (Uno, bingo, recette, jeux futurs) de dialoguer à la voix avec Patate, **sans outil spécifique par jeu**. Un seul mécanisme générique, réutilisable partout.

## État actuel (constaté le 23 déc. 2026, matin)

> **Mise à jour 23 déc. 2026 (midi)** : le pont est branché côté MuseTablet
> (`webapp.call_action` générique, actions déclarées par la WebApp) et une
> partie de Uno complète a été jouée à la voix sur la tablette. Le texte
> ci-dessous reste la spec du mécanisme ; l'« état actuel » décrit la
> situation d'avant branchement.

- La webapp peut déjà **faire parler** Patate : `window.patate.send(texte)` envoie un message dans la conversation, Patate le dit à voix haute (ex. bingo : « La prochaine carte est … »).
- La webapp peut signaler des événements : `window.patate.action(nom, payload)` (ex. `game_won`).
- **Ce qui manque : le sens retour.** Quand l'utilisateur parle à Patate (bouton « Parler » ou « Hey Patate »), Patate comprend, mais n'a **aucun outil pour transmettre un ordre à la webapp affichée** (ex. appeler `window.patateUno.humanPlayed('6 bleu')`), ni pour lire l'état de la webapp.
- Conséquence : les boutons tactiles fonctionnent, la voix ne peut pas agir dans le jeu.

## Principe

Un **canal générique bidirectionnel** entre Patate (agent) et la webapp active, basé sur des **actions déclarées par la webapp** :

1. La webapp déclare ses actions disponibles (nom, description en français, paramètres).
2. Patate voit cette déclaration dans ses outils (description dynamique ou outil de lecture).
3. Quand l'utilisateur parle, Patate choisit l'action, l'appelle via un **outil générique unique**, la tablette injecte l'appel JS dans la WebView, récupère le retour JSON, et Patate dit la phrase de retour.

Aucun code spécifique à un jeu côté MuseTablet : tout le spécifique reste dans la webapp.

## Côté webapp (contrat JS)

### Déclaration des actions

```js
window.patate.registerActions({
  app: 'patate-uno',
  actions: [
    {
      name: 'human_played',
      description: "Un humain a joué une carte et c'est au tour de Patate. Paramètre card = la carte sur la pile, en français (ex. '6 bleu', 'plus deux rouge', 'joker bleu').",
      params: { card: 'string' }
    },
    {
      name: 'human_won',
      description: "Un humain a gagné la partie (il n'a plus de cartes).",
      params: {}
    },
    {
      name: 'undo',
      description: "Patate a mal compris : annuler son dernier tour et attendre la correction.",
      params: {}
    },
    {
      name: 'state',
      description: "Lire l'état actuel du jeu (carte sur la pile, nombre de cartes de Patate, nombre d'humains).",
      params: {}
    }
  ]
});
```

Règles :
- `registerActions` est appelé au chargement de la webapp (et peut être rappelé si les actions changent).
- Les descriptions sont en français, pensées pour être lues par le modèle : elles disent **quand** utiliser l'action et **comment** remplir les paramètres.
- La webapp ne doit jamais exposer d'information secrète dans `state` (ex. la main de Patate au Uno : seulement le nombre de cartes).

### Implémentation des actions

```js
window.patate.onAction = function (name, params) {
  // Retourner un objet JSON, jamais d'exception.
  // { ok: true, spokenLine: "Je joue un 4 bleu, il m'en reste 5.", ... }
  // { ok: false, spokenLine: "Je n'ai pas compris la carte, tu peux répéter ?" }
  // { ok: false, needsInput: 'color', spokenLine: "Tu demandes quelle couleur ?" }
};
```

Contrat de retour :
- `ok` : booléen, l'action a été appliquée ou non.
- `spokenLine` : **la phrase exacte que Patate dit à voix haute**. C'est la webapp qui la formule (elle connaît l'état du jeu) ; Patate la dit mot pour mot, sans la reformuler.
- `needsInput` (optionnel) : information manquante ; Patate pose la question (`spokenLine`), écoute la réponse, puis rappelle l'action complétée.
- Tout autre champ est libre (état, compteurs…) pour le contexte de Patate.
- **Jamais d'exception** : toute erreur métier devient `ok: false` + `spokenLine` explicative.

### Bouton « Parler » dans la webapp

```js
window.patate.listen(); // déclenche l'écoute vocale (équivalent bouton Parler natif)
```

- Un bouton dans la webapp appelle `window.patate.listen()` : la tablette ouvre l'écoute, transcrit, envoie à Patate comme un message vocal normal, **avec le contexte de la webapp active** (voir ci-dessous).
- Optionnel : `window.patate.listen({ prompt: "Quelle carte as-tu jouée ?" })` — Patate dit d'abord la question, puis écoute.

## Côté MuseTablet (à implémenter)

### 1. Pont JS injecté (extension de l'existant)

Ajouter à l'objet `window.patate` déjà injecté dans la WebView :
- `registerActions(spec)` → stocke la spec de l'app active, la transmet à l'agent (voir §3).
- `listen(opts?)` → déclenche le flux d'écoute existant.
- Réception d'appel : la tablette peut exécuter `window.patate.onAction(name, params)` dans la WebView et récupérer le retour JSON (mécanisme d'évaluation JS du WebView2 : `ExecuteScriptAsync` + sérialisation JSON du retour, ou `postMessage` aller-retour avec id de corrélation).

### 2. Outil générique unique pour Patate

Un seul outil, quel que soit le jeu :

```
webapp.call_action(name: string, params?: object) -> object (retour JSON de la webapp)
webapp.get_state() -> object   // raccourci pour l'action 'state' si déclarée, sinon erreur propre
```

- `call_action` vérifie que `name` fait partie des actions déclarées par l'app active ; sinon erreur explicite listant les actions disponibles.
- Timeout raisonnable (ex. 5 s) ; en cas d'échec, retour `ok: false` avec message, jamais de blocage de la conversation.
- Si aucune webapp n'est affichée : erreur propre « aucune webapp active ».

### 3. Contexte transmis à Patate

Quand une webapp est affichée et a déclaré des actions, le message vocal de l'utilisateur est accompagné d'une note de contexte (comme les notes d'outils actuelles) :

```
[WebApp active : patate-uno. Actions vocales disponibles via webapp.call_action :
- human_played(card) : Un humain a joué une carte…
- human_won() : …
- undo() : …
- state() : …
Après l'appel, dis exactement la spokenLine retournée.]
```

C'est cette note qui rend le système générique : Patate n'a pas besoin d'outils par jeu, elle lit la déclaration de l'app du moment.

### 4. Cycle de vie

- Ouverture d'une webapp → spec vide jusqu'à `registerActions`.
- Fermeture / changement d'app → spec effacée ; `call_action` refuse proprement.
- Rechargement de l'app → nouvelle déclaration remplace l'ancienne.

## Exemple complet (Uno, sans code spécifique côté tablette)

1. Mayssam clique « Parler » dans le jeu (ou dit « Hey Patate ») : « C'est à ton tour, j'ai joué le six bleu. »
2. Patate reçoit le message + la note « WebApp active : patate-uno, actions… ».
3. Patate appelle `webapp.call_action('human_played', { card: '6 bleu' })`.
4. La tablette exécute `window.patate.onAction('human_played', {card:'6 bleu'})` dans la WebView.
5. La webapp met à jour la pile, joue la carte de Patate, met à jour le nombre de cartes, retourne `{ ok:true, spokenLine:"Je joue un 4 bleu, il m'en reste 5. À toi !" }`.
6. Patate dit exactement cette phrase. L'écran est déjà à jour.

Même mécanisme pour le bingo (« tire une carte »), la recette (« j'ai fini la recette »), ou tout jeu futur : **zéro code tablette par jeu, seule la webapp déclare ses actions.**

## Sécurité / garde-fous

- Seules les actions déclarées sont appelables ; pas d'exécution JS arbitraire par l'agent.
- Paramètres validés côté webapp (elle reste maîtresse de ses règles) ; retour toujours JSON.
- La webapp ne peut pas déclencher d'action système via ce canal (le pont existant `send`/`action` reste séparé).
- Journaliser les appels (nom, params, ok) dans les logs de l'app pour débogage (`ui.get_logs`).

## Critères d'acceptation

1. Une webapp de test déclarant une action `dire_bonjour(nom)` : « Hey Patate, dis bonjour à Mayssam » → Patate appelle l'action, la webapp affiche le bonjour et retourne la phrase, Patate la dit.
2. Patate Uno : « j'ai joué le six bleu » → pile mise à jour, carte de Patate jouée et annoncée à la voix, compteur de cartes à jour.
3. Action inconnue ou aucune webapp active → erreur propre, Patate explique sans inventer.
4. `needsInput` : joker sans couleur → Patate demande la couleur, écoute, rappelle l'action complétée.
5. Bouton « Parler » dans la webapp → écoute déclenchée, même flux que « Hey Patate ».
6. Fermeture de la webapp → les actions ne sont plus proposées à Patate.
