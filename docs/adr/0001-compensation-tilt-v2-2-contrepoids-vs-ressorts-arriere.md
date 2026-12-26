# ADR-0001 — Compensation Tilt v2.2 : pièce générique (contrepoids Onward ou ressorts arrière)

- **Statut** : Accepté
- **Date** : 2026-12-26
- **Périmètre** : `hardware/cad/` (`generate_pan_tilt_mount.py`, `tilt-contrepoids-cassette-onward-v2.2/`, `fablab_ultimaker_s3_v2_2/`)

## Contexte

Sans compensation, le couple statique imposé au servo Tilt **MG996R** par la tablette (`Dell Venue 8 Pro`) + pince (`Ulanzi ST-29`) + support est d'environ **`2,80 kg·cm` à `0°`** (horizon), ce qui limite les gestes rapides et fait forcer le servo en maintien.

Deux contraintes majeures guident le design v2.2 :
1. **Impression 3D au fablab (UltiMaker S3, CPE 2,85 mm, `230 × 190 × 200 mm`)** : pièces robustes, **0 support** partout, minimum de plateaux.
2. **Compromis équilibrage vs inertie** : ajouter un contrepoids réduit le couple statique mais **double l'inertie** (`~22` → `~45 kg·cm²`, `×2,05`) et limite la course haute à `+45°` (contact `+51°`).

Par ailleurs, la v1 réelle a été recalibrée et alignée sur la convention unique **`0°` = horizon, `+90°` = plafond** (`PiServoServer` : `centreUs = 482,0`, `usPerDeg = 11,48`, limites `[24°, 90°]`).

## Options étudiées & rejetées

1. **Cassette contrepoids monobloc intégrée à `piece3`** :
   - *Rejetée* : plus complexe à imprimer sans support, ne permet pas de retirer facilement la cassette pour passer en mode ressorts.
2. **Ressorts de traction par-dessus l'axe Tilt (`piece2` `Y = −47, Z = 135,7` ↔ `piece3` `Y = +27,5, Z = +14`)** :
   - *Rejetée* (voir [ref_ressort_rejete_dessus_axe.png](../../hardware/cad/tilt-contrepoids-cassette-onward-v2.2/ref_ressort_rejete_dessus_axe.png)) : quand la tablette se baisse, le ressort traverse l'axe Tilt et se plie/frotte dessus (`d_axe = 13,9 mm` à `0°`, `5,4 mm` à `−30°`, **`1,0 mm` à `−45°`**).
3. **Deux `piece3` distinctes (`piece3_support_ulanzi` vs `piece3_bras_cassette`)** :
   - *Écartée* : inutile dès lors que les ressorts passent derrière l'axe Tilt et réutilisent les bras arrière déjà nécessaires au contrepoids.
4. **1 seul ressort `B0FKY7Z93B` (`0,6 × 6 × 30 mm`) par côté à l'arrière** :
   - *Rejetée* : limite élastique sûre `62,7 mm` (déformation vers `~71 mm`) alors que la course arrière demande `70 → 99 → 113 mm`.
5. **Ressorts `B0FKY7Z93B` accrochés en bout de bras arrière (`Y = −64,5`)** :
   - *Rejetée* : couple excessif (`15–18 kg·cm`, > 5× le poids de la tablette).

## Décision

Adopter une **paire de pièces imprimées générique (`piece2_plateau_bras` + `piece3_bras_cassette`, 0 support)** compatible **sans réimpression** avec deux modes :

1. **Mode contrepoids amovible (cassette Onward 2 pièces)** :
   - `cassette_corps` (chargement par le haut `+Z`, fond plein `3,2 mm`, 3 positions indexées `88 / 96 / 104 mm`, 3 plaques Onward nominales / max 6 + mousse EVA) + `cassette_couvercle` (2× M4×20 sur écrous prisonniers).
   - Fixée par **4× M4×20** en bout de bras arrière (`Y = −64,5 mm`).
   - Couple résiduel `~0,1 kg·cm` @ `0°` (`96 mm`), inertie **`×2,05`**, course **`−66°..+45°`** (`0,00 mm³` collision, jeu min `+2,88 mm`).
2. **Mode ressorts de traction arrière** (voir [ref_ressort_propose_arriere.png](../../hardware/cad/tilt-contrepoids-cassette-onward-v2.2/ref_ressort_propose_arriere.png)) :
   - Retirer la cassette (4 vis M4) sans toucher au palonnier 25T.
   - **`piece2_plateau_bras`** : 2 trous traversants **M4 (`Ø4,5 mm`)** dans la colonne pleine devant la goulotte câble (`Y_local = −48,0 mm`, **`Z_local = 36,0 mm`** nominal `−66°..+90°` et **`44,0 mm`** réglage fin `−45°..+90°`) recevant une tige filetée M4 (~88 mm) + écrous + entretoise droite (~22 mm) pour aligner les 2 ressorts dans le plan des bras (`X = −41,0` et `+34,1 mm`).
   - **`piece3_bras_cassette`** : 3×2 trous **M3 (`Ø3,3 mm`)** sur les bras arrière (`Y = −20 / −28 / −36 mm, Z = +12 mm`) avec empreintes hexagonales M3 noyées côté interne (`5,7 mm` AF, prof. `2,6 mm`, toit `60°` sans support, `0,0 mm` de saillie).
   - **Ressorts retenus** : **2× `B0FKY7Z93B` (`0,6 × 6 × 30 mm`, lot de 10) en série par côté** (`4` ressorts utilisés, `6` de rechange ; `L0 ≈ 57 mm`, `k_eff ≈ 0,118 N/mm`, limite élastique sûre **`122,4 mm`**) aux trous **`Z_p2 = 36` ↔ `Y_p3 = −20`** *(ou `−28` pour rappel plus ferme)* :
     - `L = 70,2 mm` (`+90°`) → `99,3 mm` (`0°`, 65 % limite sûre) → `112,8 mm` (`−45°`, 85 % limite sûre) ;
     - Couple résiduel : **`+0,13 kg·cm` @ `0°`** (`+0,11..+0,26 kg·cm` sur `−45°..+75°`, `−0,24 kg·cm` @ `+90°` — > 90 % compensé) ;
     - Inertie **`×1,0`**, course **`−45°..+90°`**, **0 pliure**, **`0,00 mm³` collision**.
   - *(Alternative 1 seul ressort/côté compatibles sur les mêmes trous : `0,6 × 6 × 50 mm` à `Y = −20`, ou `0,6 × 6 × 60 mm` à `Y = −28`.)*

## Conséquences

- **Corrections incluses** :
  - `piece2_plateau_bras` corrigée en **1 solide unique** (ancien jeu flottant de `0,5 mm` éliminé, protégé par `assert len(solids()) == 1`).
  - Empreinte hexagonale M4 noyée côté poche servo de `piece2` pour le pivot coaxial gauche (`0,00 mm³` vs MG996R).
  - Tous les `PRODUCT` STEP de `assemblage_complet_v2_2.step` et `assemblage_ressorts_v2_2.step` portent des noms explicites (zéro `Open CASCADE STEP translator`).
- **Impression 3D (UltiMaker S3, CPE 2,85 mm)** : **3 plateaux minimum** (`0 support`, ~`600–700 g` au total), prêts à glisser sur clé USB dans [fablab_ultimaker_s3_v2_2/](../../hardware/cad/fablab_ultimaker_s3_v2_2/) :
  1. `plateau_1/` : `pod_nest_base.stl` (`180 × 162 × 56 mm`)
  2. `plateau_2/` : `pod_nest_couvercle.stl` (`180 × 162 × 17,5 mm`)
  3. `plateau_3/` : `piece2_plateau_bras.stl` + `piece3_bras_cassette.stl` + `cassette_corps.stl` + `cassette_couvercle.stl` (`~208 × 169 × 139,4 mm`, ou `3a`/`3b` si le brim CPE l'exige).
- **Quincaillerie supplémentaire mode ressorts** : lot `B0FKY7Z93B` (Amazon.ca), 1× tige filetée M4 (~88 mm) + écrous frein M4 + entretoise droite (~22 mm), 2× vis M3×16 + 4× écrous M3.

## Références

- [hardware/cad/tilt-contrepoids-cassette-onward-v2.2/README.md](../../hardware/cad/tilt-contrepoids-cassette-onward-v2.2/README.md)
- [hardware/cad/POD_NEST_V2_GUIDE.md](../../hardware/cad/POD_NEST_V2_GUIDE.md)
- [hardware/cad/README.md](../../hardware/cad/README.md)
