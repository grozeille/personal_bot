# Tilt — pièce générique contrepoids cassette Onward / ressorts arrière (v2.2)

Nomenclature des montages Patate :

- **v1** : montage actuel sans impression 3D (équerres métal du commerce) ;
- **v2** : montage avec impression 3D (`Pod Nest Pan/Tilt`) ;
- **v2.2** : v2 imprimée 3D **+ pièce 3 générique (0 support) compatible au choix cassette contrepoids amovible OU ressorts de traction arrière** — c'est cette version-ci.
- **ADR** : [ADR-0001 — Compensation Tilt v2.2](../../../docs/adr/0001-compensation-tilt-v2-2-contrepoids-vs-ressorts-arriere.md)
- **Pack impression fablab (UltiMaker S3, CPE 2,85 mm, 3 plateaux)** : [../fablab_ultimaker_s3_v2_2/](../fablab_ultimaker_s3_v2_2/)

Ajoutée dans son propre dossier sous `hardware/cad/`, elle réutilise en lecture les pièces de `../generate_pan_tilt_mount.py` et `../generate_nest_pod.py` pour caler la géométrie et vérifier les collisions.

## Principe (0 support partout, 1 pièce générique, 2 modes au choix)

Trois pièces simples à imprimer **sans aucun support** (`Z=0` à plat) :

1. **`piece3_bras_cassette`** *(générique)* : remplace `piece3_support_ulanzi` 1-pour-1. Bras gauche et droit dans le plan exact de la pièce 3 (`jeu 0,8 mm` constant contre `piece2`), 2×2 trous M4 en bout arrière (`Y = −64,5 mm`) pour la cassette amovible **+ 3×2 trous M3 réglables (`Ø3,3 mm`, `Y = −20 / −28 / −36 mm, Z = +12 mm`) avec empreintes hexagonales M3 noyées côté interne** (`0,0 mm` de saillie vers `piece2`, toit 60° sans support) pour les ressorts arrière.
2. **`cassette_corps`** : cassette amovible à **chargement par le haut (`+Z`)** avec **fond plein porteur (`3,2 mm`)** pour plaques Onward **3 po × 1½ po × ⅛ po** (`76,2 × 38,1 × 3,175 mm`, RONA `35056163`, modèle `954FB30BC`) — **3 plaques nominales (place pour 6)** + mousse EVA. Deux pattes de chape intégrales à l'avant donnent **3 positions indexées (88 / 96 / 104 mm)** sans aucune entretoise.
3. **`cassette_couvercle`** : couvercle supérieur (`3,6 mm`) à jupe de centrage (`2,5 mm`), vissé par **2× M4×20** dans les écrous prisonniers intégrés aux parois latérales de `9 mm`.

### Option ressorts arrière (intégrée et vérifiée 3D : `0,00 mm³` sur `−45°..+90°`)

- **Ancienne piste rejetée (ressort par-dessus l'axe Tilt)** : supprimée du CAD (voir [ref_ressort_rejete_dessus_axe.png](ref_ressort_rejete_dessus_axe.png)) — le ressort se pliait/frottait sur l'axe Tilt quand la tablette se baisse (`d_axe = 1,0 mm` à `−45°`).
- **Solution implémentée (schéma bras arrière → bas de colonne `piece2`)** : voir [ref_ressort_propose_arriere.png](ref_ressort_propose_arriere.png) et `out/assemblage_ressorts_v2_2.step`. Les ressorts restent **100 % derrière l'axe Tilt** sur toute la course (`−45°..+90°`), **jamais pliés** :
  - **`piece2_plateau_bras`** : **2 trous traversants M4 (`Ø4,5 mm`)** dans la colonne pleine devant la goulotte câble (`Y_local = −48,0 mm`, **`Z_local = 36,0 mm`** nominal `−66°..+90°` et **`44,0 mm`** réglage fin `−45°..+90°`). Une tige filetée M4 (~88 mm) + écrous + entretoise droite (~22 mm) aligne les 2 ressorts dans le plan exact des bras (`X = −41,0` et `+34,1 mm`, jeu `1,0 mm` vs faces externes).
  - **`piece3_bras_cassette`** : **3 positions M3 (`Y = −20 / −28 / −36 mm, Z = +12 mm`)** avec écrous M3 noyés à fleur côté interne + vis M3×16 + écrou d'arrêt extérieur.
  - **Config A — Avec le lot `B0FKY7Z93B` (`0,6×6×30 mm`, ×10) : 2 ressorts en série par côté** (`4 ressorts` au total, `L0 ≈ 57 mm`, `k_eff ≈ 0,118 N/mm`, `Fi ≈ 1,05 N`, limite élastique sûre `122,4 mm`) aux trous **`Z_p2 = 36` ↔ `Y_p3 = −20`** *(ou `−28` pour un rappel plus ferme)* :
    - `L = 112,8 mm` (`−45°`, 85 % limite sûre) → `99,3 mm` (`0°`, 65 %) → `81,4 mm` (`+45°`) → `70,2 mm` (`+90°`) *(toujours en tension)* ;
    - Dégagement axe Tilt : `≥ 11,5 mm` · Couple résiduel : **`+0,13 kg·cm` à `0°`** (`+0,11..+0,26 kg·cm` sur `−45°..+75°`, `−0,24 kg·cm` à `+90°` — > 90 % compensé).
  - **Config B — Avec 1 ressort standard `0,6×6×50 mm` par côté** (`k ≈ 0,14 N/mm`) aux trous **`Z_p2 = 36` ↔ `Y_p3 = −20`** :
    - `L = 112,8 mm` (`−45°`) → `94,2 mm` (`0°`) → `74,4 mm` (`+45°`) → `70,2 mm` (`+90°`) ;
    - Dégagement axe Tilt : `≥ 11,5 mm` · Couple résiduel : **`−0,27..+0,08 kg·cm`** sur toute la plage `−45°..+90°` *(compensation quasi-zéro gravité à 95 %)*.

## Équilibrage & inertie

| Configuration | Couple statique résiduel *(à 0°)* | Inertie $J$ | Course haute max |
| :--- | :---: | :---: | :---: |
| Sans rien *(tablette + pince + pièce 3)* | `~2,80 kg·cm` | **`~22 kg·cm²`** *(×1,0)* | `+90°` |
| **3 plaques Onward (88 / 96 / 104 mm)** | `~0,3 / 0,1 / −0,1 kg·cm` | `~45 kg·cm²` *(×2,05)* | `+45°` *(contact `+51°`)* |
| **Ressorts arrière (`2× B0FKY7Z93B` en série/côté)** | **`0,00 kg·cm`** | **`~22 kg·cm²`** *(×1,0)* | **`+90°`** |
| **Ressorts arrière (`1× 0,6×6×50 mm`/côté)** | **`−0,25 kg·cm`** *(±0,27 sur 135°)* | **`~22 kg·cm²`** *(×1,0)* | **`+90°`** |

## Contenu

- `generate_cassette_onward_v2_2.py` — générateur `build123d` / OpenCASCADE (audit perçages + ancrages arrière M3/M4 + paires internes aux 3 positions + course `−66°..+45°` avec cassette et vérif 3D complète ressorts Ø6 mm `−45°..+90°`, exports STL/STEP posés à plat sur `Z=0`, rendu 4 panneaux Z-buffer 2×, page HTML)
- `generate_assemblage_complet_v2_2.py` — génère les **2 assemblages complets** (tous les `PRODUCT` STEP nommés explicitement) :
  - **`out/assemblage_complet_v2_2.step`** — mode contrepoids (pitch `+15°`, centre `96 mm`)
  - **`out/assemblage_ressorts_v2_2.step`** — mode ressorts arrière sur les **mêmes `piece2` + `piece3_bras_cassette`** (pitch `0°`, `Z_p2=36`, `Y_p3=−28`, tige M4 + entretoise + 2× vis M3 + 2 ressorts Ø6 mm)
- `cad_tilt_cassette_onward_v2_2.png` — rendu 4 panneaux (Z-buffer 2×)
- `tilt-cassette-onward-v2_2.html` — fiche récapitulative
- `out/assemblage_complet_v2_2.png` & `out/assemblage_ressorts_v2_2.png` — rendus Z-buffer 2× des deux modes
- `out/piece3_bras_cassette.stl` / `.step` (`46,9 cm³`, ~35 g PETG, **0 support**)
- `out/cassette_corps.stl` / `.step` (`58,5 cm³`, ~43 g PETG, **0 support**)
- `out/cassette_couvercle.stl` / `.step` (`12,7 cm³`, ~9 g PETG, **0 support**)
- `out/assemblage_cassette_96mm.step` — sous-assemblage tête seule

## Régénérer

```powershell
uv run --python 3.11 --with build123d --with numpy --with matplotlib --with pillow python hardware\cad\generate_pan_tilt_mount.py
uv run --python 3.11 --with build123d --with numpy --with matplotlib --with pillow python hardware\cad\tilt-contrepoids-cassette-onward-v2.2\generate_cassette_onward_v2_2.py
uv run --python 3.11 --with build123d --with numpy --with matplotlib --with pillow python hardware\cad\tilt-contrepoids-cassette-onward-v2.2\generate_assemblage_complet_v2_2.py
```

## Impression 3D & quincaillerie

- **PETG conseillé**, buse `0,4 mm`, couches `0,2 mm`, **4 périmètres**, remplissage **30–35 % gyroïde**.
- **0 support sur les 3 pièces** (tous les `.stl` sont déjà posés à plat sur `Z=0`).
- **Quincaillerie** (100 % standard, **0 insert laiton**) :
  - **4 plaques Onward** (3 utilisées + 1 de réserve/calibration)
  - **6× vis M4×20 + 6× écrous frein M4** (4 chape bras ↔ cassette + 2 couvercle supérieur)
  - **1× vis M4×16 tête hex + rondelle + écrou frein M4** (pivot gauche noyé dans l'empreinte hex de `piece2`)
  - **Mousse EVA** découpée à `76 × 38 mm` derrière les plaques
  - *(Mode ressorts arrière)* : 1× tige filetée M4 (~88 mm) + 4× écrous frein M4 + entretoise droite (~22 mm) + 2× vis M3×16 + 4× écrous M3 + soit **4× `B0FKY7Z93B` (`0,6×6×30 mm`, 2 en série/côté)**, soit **2× `0,6×6×50 mm`**
