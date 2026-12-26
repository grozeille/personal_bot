# Pièces 3D — Tête robotisée MuseTablet (Lazy Susan 4" + Ulanzi ST-29)

Conception paramétrique générée avec **`build123d` (OpenCASCADE)** — inspirée de l'architecture à tambour du *ServoCity Base Pan Kit* (`3208-0003-0002`), mais adaptée à :
- **Lazy Susan carré 4" ZTEOFO** (`95 × 95 mm`, ép. **`8,0 mm`**, ouverture centrale ~54 mm, trous oblongs tolérants **`74..86 mm`**)
- **Servos standard 25T** : **MG996R** pour **Pan ET Tilt** (Pan : arbre centré à `X=0, Y=0` ; Tilt : monté couché derrière le centre de la tablette)
- **Pince arrière Ulanzi ST-29** (pas de vis central `1/4"-20`) + **Dell Venue 8 Pro 5830** (`216 × 130 × 9 mm`)

## Fichiers exportés (`hardware/cad/out/`)

### Bras Pan/Tilt (Lazy Susan 4" + Ulanzi ST-29)

| Fichier | Rôle | Dimensions | Volume (100 % plein) | Supports |
| :--- | :--- | :---: | :---: | :---: |
| `piece1_socle_base.stl` / `.step` | Socle fixe + berceau MG996R Pan + sortie câble arrière | `132 × 132 × 53,0 mm` | `238,9 cm³` | **Aucun** |
| `piece2_plateau_bras.stl` / `.step` | Plateau haut Lazy Susan + coupleur 25T + colonne arrière alignée + cage Tilt + empreinte hex M4 + **2 trous M4 ressorts arrière (`Z = 36 / 44 mm`)** | `98 × 107 × 139,4 mm` | `207,0 cm³` | **Aucun** *(1 solide unique)* |
| `piece3_support_ulanzi.stl` / `.step` | *(v2 sans bras)* Étrier en U double appui (`25T` droite + `M4` gauche) vers le `1/4"-20` de l'Ulanzi ST-29 | `67,1 × 42 × 50,5 mm` | `31,1 cm³` | **Aucun** |
| `assemblage_complet.step` | Assemblage de référence v2 (ouvrable dans FreeCAD / Fusion / OrcaSlicer) | — | — | — |

### Variante v2.2 (recommandée) — Pièce générique contrepoids / ressorts arrière

- **Documentation & fichiers** : [tilt-contrepoids-cassette-onward-v2.2/README.md](tilt-contrepoids-cassette-onward-v2.2/README.md)
- **ADR (choix contrepoids vs ressorts arrière)** : [ADR-0001](../../docs/adr/0001-compensation-tilt-v2-2-contrepoids-vs-ressorts-arriere.md)
- **Dossier clé USB fablab (UltiMaker S3, CPE 2,85 mm, 3 plateaux)** : [fablab_ultimaker_s3_v2_2/](fablab_ultimaker_s3_v2_2/)
- **Remplace `piece3_support_ulanzi`** par `piece3_bras_cassette` (`46,9 cm³`, 0 support) compatible au choix avec la cassette Onward (`cassette_corps` + `cassette_couvercle`) ou **2× `B0FKY7Z93B` en série/côté** à l'arrière.

### Boîtier électronique séparé — Option A (Pi 1 B Rev 2 + PCA9685)

Conçu pour être vissé à plat sur la planche en bois lourde à côté de la Pièce 1 (`generate_electronics_box.py`). Le Raspberry Pi 1 Model B Rev 2 et le PCA9685 sont posés côte à côte avec le header **GPIO 26 broches** directement face au PCA9685. Une fois le boîtier posé à **`-90°`** sur la planche, les ports **Ethernet + 2× USB-A** (dongle/antenne Wi-Fi) sortent côté extérieur gauche (`-X`, hors tablette), tandis que la **micro-USB + carte SD pleine taille** et l'**arche unifiée `32 mm`** (câbles servos + alim `5 V / 4 A`) sortent côté droit (`+X`, vers le robot et la TROND).

| Fichier | Rôle | Dimensions | Volume (100 % plein) | Supports |
| :--- | :--- | :---: | :---: | :---: |
| `boite_elec_base.stl` / `.step` | Cuve ventilée + 4 pattes vis bois + plots M2,5 exacts (Pi & PCA9685) + 4 colonnettes M3 | `168 × 106 × 39,0 mm` | `100,8 cm³` | **Aucun** |
| `boite_elec_couvercle.stl` / `.step` | Couvercle ventilé à jupe d'alignement (exporté retourné à plat sur `Z=0`) | `138 × 106 × 7,0 mm` | `42,0 cm³` | **Aucun** |
| `boite_elec_assemblage.step` | Assemblage avec gabarits `ref_raspberry_pi_1B_rev2` et `ref_pca9685_16ch` (0 collision) | — | — | — |
| `planche_complete_assemblage.step` | Simulation complète sur planche bois **`380 × 260 × 18 mm`** (`15,0 × 10,2 po`, Option A : écran à `87 mm`, axe Pan à `140 mm`, 0 collision y compris `Yaw ±45°`) | `380 × 260 × 18 mm` | — | *(Référence FreeCAD)* |

## Dégagements vérifiés
- **Course Pitch ±45°** : marge minimale **+17,7 mm** entre le dos de la tablette et la colonne, **+22,6 mm** au-dessus du plateau tournant.
- **Masse & effort** : **100 % du poids et du basculement** est repris par le roulement à billes **Lazy Susan** ; le Tilt est ramené juste derrière le centre de la tablette (levier divisé par ~4).
- **Couple MG996R (Tilt, ~10 kg·cm @ 5 V)** : grâce au pivot ramené derrière le centre de la tablette, le couple requis en pire cas (±45°) descend à **~2,3 kg·cm** (et ~1,1 kg·cm au repos +20°) — marge confortable de **×4**.
- **Double appui sur les 2 axes** : Pan = Lazy Susan 4" ; Tilt = palonnier rond 25T à droite + vis pivot coaxiale M4 à gauche.

## Réglages d'impression recommandés (FabLab — PLA ou PETG)
- **Buse** : `0,4 mm` · **Couches** : `0,2 mm`
- **Parois (périmètres)** : **4 minimum** (essentiel pour la rigidité du bras)
- **Remplissage** : **25–30 % Gyroid** (35 % conseillé pour la pièce 3)
- **Orientation** : les fichiers `.stl` sont déjà posés à plat prêts à trancher dans **OrcaSlicer / PrusaSlicer / Bambu Studio**.

## Visserie nécessaire
- **Socle sur planche bois** : 4 × vis à bois Ø4,5–5 mm (ou M5)
- **Lazy Susan (haut et bas)** : 8 × vis **M4** (12–16 mm) + écrous frein + rondelles
- **Servos Pan & Tilt** : 8 × vis **M3** auto-taraudeuses / machine (dans les trous pilotes Ø2,9 mm)
- **Palonniers ronds alu 25T** : 8 × vis **M3** (12 mm) + rondelles éventuelles (pour ne jamais soulever le Lazy Susan)
- **Double appui gauche du Tilt** : 1 × vis **M4×16 tête hexagonale** (noyée dans l'empreinte hex `3,4 mm` côté poche servo de `piece2` → zéro interférence MG996R) + rondelle + écrou frein M4 à l'extérieur *(ou écrou M4 prisonnier noyé + vis M4×12 par l'extérieur)*
- **Ulanzi ST-29 sur pièce 3** : 1 × vis photo standard **`1/4"-20`** (~12–15 mm) + fine rondelle caoutchouc anti-rotation
- **Boîtier électronique (base & couvercle)** : 2 × vis **M2,5** (Pi 1 B Rev 2) + 4 × vis **M2,5** (PCA9685) + 4 × vis **M3** (8–12 mm, fermeture du couvercle) + 4 × vis à bois Ø4–4,5 mm (pattes externes)

## Ajuster une cote (au pied à coulisse après réception)
Toutes les cotes sont regroupées en haut de [generate_pan_tilt_mount.py](generate_pan_tilt_mount.py). Les deux mesures réelles du MG996R sont déjà intégrées :
- `SERVO_TOTAL_TO_EAR_TOP = 33.0` mm (bas du MG996R → dessus des oreilles ; dessous = `30,2 mm` avec `SERVO_EAR_THICK = 2.8 mm`)
- `SERVO_TOTAL_WITH_HORN = 48.3` mm (bas du MG996R → dessus du disque 25T ; oreilles → disque = `18,1 mm`)

Modifie par exemple `LS_HEIGHT` ou `LS_HOLE_SPAN_MIN/MAX`, puis relance le script avec `build123d` pour régénérer tous les `.stl` et `.step` en quelques secondes.
