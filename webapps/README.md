# Webapps Patate — source

Source des webapps `patate-*` déployées sur la tablette MuseTablet.
**Source de vérité = git** (ce dossier, branche `grozeille/muse-charm`) ;
le déploiement tablette (`%LOCALAPPDATA%\MuseTablet\apps\`) n'est qu'une copie.
Toute correction se fait ici, puis se redéploie sur la tablette — pas l'inverse.
Specs : [`docs/webapps/`](../docs/webapps/).

| Webapp | Fichier canonique | Notes |
| --- | --- | --- |
| Patate Uno | `patate-uno.html` | Fichier unique autonome, atlas de cartes intégré en base64, actions vocales déclarées (`webapp.call_action`). Spec : [`docs/webapps/spec-uno.md`](../docs/webapps/spec-uno.md). |
| Patate Runner | `patate-runner/patate-runner.html` | Jeu complet (audio intégré en base64). `patate-runner/patate-runner-v8.html` est la copie versionnée identique que le chargeur tablette fetch pour contourner le cache sandbox — garder les deux synchronisés tant que ce contournement existe. Spec : [`docs/webapps/spec-poop-run.md`](../docs/webapps/spec-poop-run.md). |
| Recette Magique | `patate-magic-recipe.html` | Merge game. Fichier unique autonome : 14 sprites en atlas WebP unique intégré en base64, décodé une fois au démarrage. |
| Oiseaux en colère | `patate-oiseaux-en-colere.html` | Fichier unique autonome. |
| Esquive les murs (WebGL) | `patate-esquive-webgl.html` | Jeu 3D WebGL1 brut, fichier unique autonome hors-ligne, 5 mondes low-poly, modes tactile / démo / caméra « Avec ma tête » (suivi visage natif YuNet, contrat `face_tracking_start/stop` + `window.__patateFace`). Spec caméra : [`docs/webapps/spec-esquive-murs-camera.md`](../docs/webapps/spec-esquive-murs-camera.md). |

## Convention — construire une webapp Patate (contrat)

À appliquer par Muse (ou tout agent) qui construit ou modifie une webapp
`patate-*`. Mathias peut fournir des PNG (sprites, images) tels quels :
**c'est à Muse de les convertir et de les intégrer.** Jamais de référence
externe ni `sandbox://` dans le livrable.

1. **Fichier HTML unique, autonome, hors-ligne.** Aucun CDN, aucune police
   web, aucun appel réseau, aucun asset à côté du HTML : le chargeur de jeux
   MuseTablet ne lit qu'un fichier.
2. **Images : atlas WebP unique en base64**, décodé une seule fois au
   démarrage, sprites découpées en mémoire (`drawImage`). Transparence
   préservée, marge anti-bleeding entre cases, sprite entière dans sa case
   (jamais recadrée), résolution adaptée à la taille d'affichage réelle
   (vérifier dans le layout avant de choisir), qualité WebP ~82.
3. **Repli propre si le décodage échoue** : emoji ou forme dessinée, jamais
   d'image cassée.
4. **Exceptions à justifier** : image unique plein écran ou photo (WebP
   base64 individuel acceptable), son court (base64). Tout le reste passe
   par l'atlas.
5. **Viewport utile tablette** : 1280×728 (écran 1280×800 moins le header
   natif MuseTablet de 72 px, jamais redessiné), aucun scroll, fluide
   jusqu'à 800×600. Texte en français, public enfant.
6. **Actions vocales déclarées** pour le pont générique
   (`webapp.call_action`, spec : `docs/webapps/spec-pont-vocal-webapp.md`)
   si le jeu s'y prête : boutons tactiles et bouton « Parler » sont deux
   voies équivalentes vers le même état.
7. **Source de vérité = git** (`webapps/` sur `grozeille/muse-charm`) ;
   déploiement tablette = copie du fichier. Toute correction se commite
   ici puis se redéploie — pas l'inverse.
8. **Pas de fichier versionné** (`-v2`, `-v3`…) pour contourner le cache :
   utiliser le tool de refresh d'app. Un seul nom canonique par webapp :
   `patate-<nom>.html`.
