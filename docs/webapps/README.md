# Specs des WebApps Patate

Regroupées ici le 23 déc. 2026 (avant : `docs/spec-*.md`).

- [`spec-uno.md`](spec-uno.md) — Uno Express (`patate-uno.html`) : humains en
  cartes physiques, Patate seule adversaire, tactile + voix.
- [`spec-poop-run.md`](spec-poop-run.md) — Patate Runner (`patate-runner.html`).
- [`spec-esquive-murs-camera.md`](spec-esquive-murs-camera.md) — détection de la tête par caméra pour « Esquive les murs » (`patate-esquive-webgl.html`) : YuNet local natif, contrat `face_tracking_start/stop` + `window.__patateFace`, calibration et verdict côté webapp.
- [`spec-pont-vocal-webapp.md`](spec-pont-vocal-webapp.md) — pont vocal
  générique WebApp ↔ Patate : actions déclarées par la WebApp, outil unique
  `webapp.call_action`, bouton « Parler ».
- [`patate-uno-branchement-musetablet.md`](patate-uno-branchement-musetablet.md)
  — branchement vocal de patate-uno et conduite vocale de Patate (texte à
  coller dans ses instructions permanentes).

La spec matériel/architecture de la tablette n'est pas une WebApp : elle
vit dans [`docs/muse-tablet-architecture-et-suivi.md`](../muse-tablet-architecture-et-suivi.md)
(ADR + suivi) et [`docs/muse-tablet-guide-utilisation.md`](../muse-tablet-guide-utilisation.md).
(Y figurait autrefois `docs/spec-muse-charm.md`, fichier supprimé.)

Convention de construction des webapps (fichier unique, atlas WebP
base64, viewport, actions vocales, source git) :
[`webapps/README.md`](../../webapps/README.md), section « Convention ».
