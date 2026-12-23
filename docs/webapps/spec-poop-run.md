# Spec — Patate Runner (mini-jeu « Poop Run »)

**Objectif :** quand Patate a envie d'aller aux toilettes (besoin Bathroom de l'Idée 2, `docs/idees-beep-boop.md`), l'enfant lance ce mini-jeu. Patate-robot court toute seule vers des toilettes ; l'enfant la fait sauter par-dessus les cacas. Arrivée aux toilettes = victoire détectée → récompense côté MuseTablet.

**Livrable :** un seul fichier HTML autonome `patate-runner.html`, à déposer dans `%LOCALAPPDATA%\MuseTablet\apps\` sur la tablette (même famille que `magic-recipe.html`). Aucune ressource externe (ni CDN, ni image, ni police web) : le sandbox WebView2 de MuseTablet est hors-ligne. Emojis système et canvas 2D uniquement.

---

## 1. Écran et structure

- Plein écran 1280×800 (Dell Venue 8 Pro), mise à l'échelle propre sur plus petit.
- Un `<canvas>` plein écran pour le jeu + un HUD en DOM par-dessus :
  - **Haut gauche** : 3 cœurs ❤️ (max 3).
  - **Haut centre** : barre de progression du parcours, avec 🚽 à l'extrémité droite et un marqueur qui avance.
  - **Haut droite** : compteur 🧻 (rouleaux ramassés).
- Deux écrans superposés (DOM) :
  - **Écran de départ** : titre « 🏃 Patate Runner », consigne en gros : *« Tape pour sauter par-dessus les cacas 💩 ! »*, bouton **« C'est parti ! »**. Patate immobile au sol, petite animation de rebond.
  - **Écran de fin** (victoire ou défaite) : message + gros bouton **« Encore jouer »** (recommence) ; la barre système « Retour Patate » de MuseTablet reste disponible.

## 2. Personnage (dessiné en canvas)

Un petit robot **avec la tête EVE de Patate**, dessiné en formes simples (coins arrondis, aucun blur coûteux — l'Atom est limité) :

- **Tête** : rectangle arrondi sombre (type `#16233c`), plus large que le corps, avec **deux yeux cyan lumineux** (rectangles arrondis) et une petite bouche.
  - Course : yeux fixes vers l'avant, bouche en petit « o » concentré.
  - Heurté un caca : yeux en X, bouche tordue (grimace).
  - Victoire : yeux joyeux (arcs), bouche sourire.
- **Corps** : petit rectangle arrondi gris-bleu sous la tête, avec un voyant lumineux.
- **Jambes** : deux traits qui s'agitent en alternance pendant la course (phase = fonction de la distance parcourue) ; jambes repliées en saut.
- **Bras** : deux petits traits qui balancent en opposition aux jambes.
- Taille cible : ~65 px de large × ~90 px de haut à 1280×800. Position horizontale fixe à **22 % de la largeur** ; le monde défile.

## 3. Décor

- Ciel : dégradé clair (bleu doux). Nuages (ellipses blanches) en parallaxe lente (×0,3).
- Arrière-plan : maisons/arbres simples en silhouettes, parallaxe ×0,6.
- Sol : bande terreuse en bas (~18 % de la hauteur), chemin avec petits cailloux/tirets qui défilent pour donner la vitesse.
- **Arrivée** : grandes toilettes 🚽 (~120 px) avec étincelles, sur un petit tronçon « propre » sans obstacle, et un panneau « TOILETTES ».

## 4. Constantes de gameplay (à appliquer telles quelles)

| Paramètre | Valeur |
|---|---|
| Longueur du parcours (`FINISH_X`) | 10 500 px (monde) |
| Vitesse de départ | 300 px/s |
| Accélération | +8 px/s par seconde écoulée, plafond 520 px/s |
| Gravité | 2 800 px/s² |
| Vitesse de saut initiale | −1 150 px/s (hauteur ~236 px, temps de vol ~0,8 s) |
| Saut variable | si le doigt est maintenu pendant les 0,18 premières secondes du saut, gravité × 0,55 (saut plus haut) |
| Sol (`groundY`) | 82 % de la hauteur du canvas |

Le parcours dure donc ~30 s. Premier caca pas avant 1 500 px (~4 s) pour laisser le temps d'apprendre.

## 5. Obstacles et bonus

- **Cacas 💩** (emoji ~48 px, dessin proche d'un tourbillon brun accepté) : espacés au hasard entre **780 et 1 200 px**, jamais à moins de 700 px l'un de l'autre. **Hitbox généreuse** : 65 % de la taille du sprite, centrée — le joueur ne doit jamais mourir « injustement ».
- **Rouleaux de PQ 🧻** (~40 px) : ~10 au total. Placés soit au sol sur le trajet (ramassés en courant), soit en arc à la hauteur du sommet de saut juste avant certains cacas. Ramassage par chevauchement de boîtes (hitbox du robot réduite de 20 % pour être indulgent).
- Aucun autre obstacle, aucun piège caché.

## 6. Règles de partie

**États :** `ready` → `run` → `win` | `lose`.

- **Saut** : `pointerdown` n'importe où sur le jeu = saut (en `run`). `pointerup` = fin du saut maintenu. Un seul contrôle, aucune autre touche requise.
- **Cœur perdu** : toucher un caca non encore touché → −1 cœur, secousse d'écran brève, son « splat » descendant, Patate clignote invulnérable 1,2 s (alpha alterné), et ce caca devient « écrasé » (aplati, ne compte plus) pour ne pas punir deux fois.
- **Victoire** : `worldX >= FINISH_X` → Patate ralentit et s'arrête devant les toilettes, expression joyeuse, écran de victoire. **Une seule fois** (garde-fou pour ne pas émettre l'action en double).
- **Défaite** : cœurs à 0 → Patate s'assied (yeux X), écran « Aïe aïe aïe… Patate a marché dans les cacas ! » + bouton recommencer. Pas d'autre pénalité.
- **Recommencer** : réinitialise vitesse, distance, cœurs, PQ, obstacles (nouvelle répartition aléatoire respectant les espacements ci-dessus).
- **Pause automatique** : si l'onglet passe en arrière-plan (`visibilitychange`), la simulation se met en pause proprement (pas de rattrapage de dt au retour ; dt borné à 33 ms en permanence).

## 7. Sons (WebAudio, même pattern que magic-recipe.html)

Créer le `AudioContext` à la première interaction tactile. Petites fonctions `tone(freq, delay, dur, type, vol)` :

- **Saut** : ton montant bref (300 → 600 Hz).
- **PQ ramassé** : pop court aigu (880 Hz).
- **Caca touché** : glissando descendant grave (300 → 80 Hz, type sawtooth doux).
- **Victoire** : arpège montant joyeux (type 'recipe'/'win' de magic-recipe).
- **Défaite** : deux tons descendants lents.

## 8. Contrat avec MuseTablet (pont `window.patate`)

Le pont est injecté par MuseTablet (`window.patate.send/action/close`) ; le jeu l'utilise défensivement (`try/catch`, comme magic-recipe).

- **Victoire (une seule fois)** :
  ```js
  window.patate.action('game_won', { game: 'patate_runner', won: true, pq: <nb PQ>, hearts: <0..3> });
  window.patate.send("Merci ! J'ai pu aller aux toilettes !");
  ```
- **Défaite (une seule fois)** :
  ```js
  window.patate.action('game_lost', { game: 'patate_runner', won: false, pq: <nb PQ> });
  ```
- Le jeu **ne calcule jamais sa propre récompense en étoiles** : il rapporte juste le résultat. La table de récompense côté tablette (à câbler plus tard dans `MuseTabletForm.HandleWebOverlayAction`, branche `game_won`) est prévue ainsi : victoire = besoin Bathroom satisfait + 3★, +1★ par PQ jusqu'à +3★ bonus, défaite = 1★ de consolation. Hors ligne / lien Muse absent : le jeu doit fonctionner pareil, les appels `patate.*` sont sans effet.

## 9. Accessibilité et douceur (exigences, pas options)

- Cibles tactiles géantes : tout l'écran sert au saut.
- Aucun timer qui fait perdre ; la vitesse plafonne à 520 px/s.
- Les cacas sont visuellement évidents (emoji 💩 ou tourbillon brun), jamais confondables avec les PQ.
- Texte en français, gros (≥ 20 px), requis pour la consigne de départ.

## 10. Critères d'acceptation (à vérifier avant livraison)

1. Le fichier est autonome : ouvert directement (ou via MuseTablet), aucun appel réseau, aucune erreur console.
2. Tap = saut ; appui maintenu au départ du saut = saut plus haut ; relâcher = gravité normale.
3. Toucher un caca : −1 cœur, invulnérabilité temporaire visible, ce caca ne blesse plus ; 3 contacts = défaite + bouton recommencer fonctionnel.
4. Les PQ se ramassent en courant comme en sautant ; le compteur HUD suit.
5. La ligne d'arrivée est atteinte en ~30 s de course propre ; `game_won` est émis **exactement une fois**, avec le bon payload.
6. « Encore jouer » relance une partie complète et équitable (nouvelle répartition, espacements respectés).
7. Rendu correct à 1280×800 et sur fenêtre réduite (responsive, sol à 82 % de la hauteur).
8. Aucun blocage si `window.patate` est absent (test hors MuseTablet).
