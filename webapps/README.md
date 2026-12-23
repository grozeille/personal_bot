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
| Recette Magique | `patate-magic-recipe.html` | Merge game. **Assets binaires non commités** (voir ci-dessous) : le HTML seul ne suffit pas à jouer. |
| Oiseaux en colère | `patate-oiseaux-en-colere.html` | Fichier unique autonome. |

## Assets binaires non commités

Le connecteur GitHub utilisé pour ce dépôt ne pousse que de l'UTF-8, pas de
binaire. Manquent donc dans git les 14 sprites PNG `-v3` de Recette Magique,
référencés par le HTML en `sandbox://workspace/your_files/patate-magic-recipe-assets/<nom>-v3.png` :

`aubergine`, `carotte`, `citrouille`, `fraise`, `marmite`, `oignon`,
`orange`, `panier`, `pasteque`, `patate`, `poire`, `poivron`, `pomme`,
`raisin` (tous en `-v3.png`, ~990 Ko au total).

À commiter via un clone git local dans `webapps/patate-magic-recipe-assets/`,
ou à intégrer en base64 dans le HTML pour en faire un fichier unique comme
les autres webapps. En attendant, la copie de référence des sprites reste
dans le workspace Muse (`your_files/patate-magic-recipe-assets/`).
