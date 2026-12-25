# Tilt — contrepoids cassette Onward MONOBLOC à chargement par le haut (v2.2)

Nomenclature des montages Patate :

- **v1** : montage actuel sans impression 3D (équerres métal du commerce) ;
- **v2** : montage avec impression 3D (`Pod Nest Pan/Tilt`) ;
- **v2.2** : v2 imprimée 3D **+ contrepoids monobloc ouverture par le haut** — c'est cette version-ci.

Ajoutée dans son propre dossier sous `hardware/cad/`, sans modifier aucun CAD existant en dehors de l'empreinte hexagonale M4 ajoutée sur `piece2` : elle réutilise en lecture les pièces de `../generate_pan_tilt_mount.py` et `../generate_nest_pod.py` pour caler la géométrie et vérifier les collisions.

## Principe (monobloc + ouverture par le haut — 2 pièces, 2 vis M4)

La pièce 3 qui fixe la tablette et le logement de contrepoids ne font qu'**une seule pièce monobloc rigide** (`piece3_contrepoids_monobloc`) + un simple couvercle supérieur (`cassette_couvercle`) :

- **Pièce unique** : plaque frontale Ulanzi ST-29 (`1/4"-20` + 2× M3 anti-rotation) + bras latéraux alignés dans le plan exact de la pièce 3 (`jeu 0,8 mm` constant contre pièce 2) + évasements progressifs latéraux + cassette arrière intégrée (centre à **`94 mm`** derrière l'axe).
- **Ouverture par le haut (`+Z`)** : logement de **`77,6 × 20,4 × 41,8 mm`** avec **fond plein porteur (`3,2 mm`)** pour déposer par le haut les plaques de renforcement Onward **3 po × 1½ po × ⅛ po** (`76,2 × 38,1 × 3,175 mm`, RONA article `35056163`, modèle `954FB30BC`) — **3 plaques nominales (place pour 6)** + mousse EVA derrière la pile. Les plaques ne tombent jamais lorsqu'on ouvre le couvercle.
- **2 vis seulement, 0 insert laiton** : le couvercle supérieur à jupe de centrage (`2,5 mm`) se visse avec **2× M4×20** dans deux logements d'écrous prisonniers M4 intégrés dans les parois latérales de `9 mm`.
- **Montage direct par le haut + axe pivot métal M4** : le cadre monobloc descend librement par-dessus le berceau de la pièce 2 (`poche servo vide`), on insère une **vis M4×16 tête hexagonale** depuis l'empreinte hexagonale noyée au fond de `piece2` (prof. `3,4 mm`, `0,0 mm` qui dépasse vers le servo), on glisse le MG996R par-dessus (qui emprisonne définitivement la tête de vis), on monte le palonnier rond 25T par la fenêtre centrale (`55 × 112 mm`, 4× M3 + vis centrale) et on ferme le pivot gauche par une rondelle + **écrou frein M4** à l'extérieur *(alternativement : écrou M4 standard noyé dans l'empreinte de `piece2` + vis M4×12 par l'extérieur)*.
- **Course complète −66° .. +45°** vérifiée à **`0,00 mm³`** de collision contre pièce 2, MG996R Tilt, Pod Nest et antenne Wi-Fi sur `Yaw ±90°`.

## Équilibrage & calibration

Couple statique avant (horizontal, `pitch = 0°`) :
- Dell Venue 8 Pro (~395 g à +60,5 mm) : `~2,39 kg·cm`
- Pince Ulanzi ST-29 (~75 g à +47 mm) + avant pièce 3 (~25 g) : `~0,41 kg·cm`
- **Total avant ≈ `2,80 kg·cm`** (viser `~2,4–2,6 kg·cm` de contrepoids pour garder un léger résiduel nez vers le bas qui supprime le jeu d'engrenage du servo).

La tare arrière du monobloc + couvercle + 2× M4×20 apporte déjà **`~0,60 kg·cm`**. Avec des plaques Onward estimées à `60–68 g` pièce (à peser avant réglage) au centre fixe de **`94 mm`** :

| Configuration | Masse plaques | Couple total arrière | Usage |
| :--- | :---: | :---: | :--- |
| **3 plaques Onward** | `180–204 g` (~195 g) | **`2,43 kg·cm`** *(2,29–2,52)* | **Nominal** (léger résiduel nez bas ~0,37 kg·cm — ajustable finement avec quelques rondelles acier) |
| **4 plaques Onward** | `240–272 g` (~260 g) | **`3,04 kg·cm`** *(2,86–3,16)* | Si micro Comica / accessoires ajoutés à l'avant |
| **5–6 plaques** | jusqu'à ~400 g | jusqu'à ~4,3 kg·cm | Réserve (logement prévu pour 6 plaques max) |

Mouvements Tilt doux et rampés recommandés (l'inertie autour de l'axe Tilt augmente).

## Contenu

- `generate_cassette_onward_v2_2.py` — générateur `build123d` / OpenCASCADE (audit perçages + paires internes + montage vertical + collisions −66°..+45°, exports STL/STEP posés sur `Z=0`, rendu 4 panneaux Z-buffer 2×, page HTML)
- `generate_assemblage_complet_v2_2.py` — assemblage complet v2.2 (Pod Nest v2 entier + électronique de référence + Lazy Susan + servos Pan/Tilt + pièce 2 + pièce 3 monobloc + couvercle supérieur + plaques + mousse + 2× M4×20 + pince + tablette) + contrôle balayage `Yaw ±90° / Pitch −66°..+45°`
- `cad_tilt_cassette_onward_v2_2.png` — rendu 4 panneaux haute précision (Z-buffer 2×)
- `tilt-cassette-onward-v2_2.html` — fiche récapitulative
- `out/assemblage_complet_v2_2.step` — **assemblage complet à ouvrir dans FreeCAD** (pitch `+15°`)
- `out/assemblage_complet_v2_2.png` — rendu Z-buffer 2× de l'assemblage complet
- `out/piece3_contrepoids_monobloc.stl` / `.step` — pièce monobloc prête à trancher (`Z=0`)
- `out/cassette_couvercle.stl` / `.step` — couvercle supérieur prêt à trancher (`Z=0`)
- `out/assemblage_monobloc_v2_2.step` — sous-assemblage tête seule

## Régénérer

Depuis la racine du dépôt :

```powershell
uv run --python 3.11 --with build123d --with numpy --with matplotlib --with pillow python hardware\cad\tilt-contrepoids-cassette-onward-v2.2\generate_cassette_onward_v2_2.py
uv run --python 3.11 --with build123d --with numpy --with matplotlib --with pillow python hardware\cad\tilt-contrepoids-cassette-onward-v2.2\generate_assemblage_complet_v2_2.py
# variante d'angle : --pitch -66..+45
```

## Impression 3D & quincaillerie

- **Matière** : **PETG conseillé** (tenue au fluage sous charge permanente), buse `0,4 mm`, couches `0,2 mm`, **4 périmètres**, remplissage **30–35 % gyroïde**.
- **Orientation (les 2 `.stl` sont déjà posés sur `Z=0`)** :
  - `piece3_contrepoids_monobloc.stl` (`108,1 cm³`, ~80 g PETG, `95,6 × 145,4 × 59,0 mm`) : droite (`+Z` vers le haut), **ouverture de la cassette vers le haut** → **0 support dans la cavité**, supports « plateau uniquement » sous les bras et le fond plat de la cassette. En bonus, les périmètres FDM filent en continu sur toute la longueur des bras (résistance maximale en flexion).
  - `cassette_couvercle.stl` (`12,8 cm³`, ~9 g PETG, `95,6 × 26,8 × 6,1 mm`) : retourné à plat sur `Z=0`, jupe de centrage vers le haut — **0 support**.
- **Quincaillerie minimale** :
  - **4 plaques Onward** (3 utilisées + 1 de réserve/calibration)
  - **2× vis M4×20 + 2× écrous frein M4** (couvercle supérieur dans les logements prisonniers latéraux)
  - **1× vis M4×16 tête hex + rondelle + écrou frein M4** (pivot gauche noyé dans `piece2`)
  - **Mousse EVA** (~10 mm d'épaisseur pour 3 plaques, découpée à `76 × 38 mm`) derrière la pile

Aucun achat ni impression confirmés au 2026-12-25.
