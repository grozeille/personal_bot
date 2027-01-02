# Projet Robot Patate v2 — Pod Nest Pan/Tilt (tout-en-un 5 V DC)

Guide de reprise du projet **v2 compact** (inspiré du Google Nest Hub, avec Pan/Tilt 2 axes intégré).  
*Note : tous les fichiers de la v1 (« Option A », planche bois `380 × 260 mm`) restent intacts dans `hardware/cad/`.*

---

## 1. Vue d’ensemble & Dimensions

- **Dimensions du Pod :** **`180 × 162 × 64 mm`** (`~7 ⅛ × 6 ⅜ × 2 ½ po`)
- **Gain d’encombrement :** **−70 %** de surface au sol vs Option A (`292 cm²` vs `988 cm²`)
- **Alimentation :** **1 seul câble fin `5 V DC`** qui entre à l’arrière (bloc externe `BTF-LIGHTING 5 V / 6 A` recyclé). **Zéro 120 V AC** dans le boîtier.
- **Audio :** **2× mini HP `Ø 40 mm` stéréo** intégrés en façade derrière une double grille acoustique (glissés par le haut dans des berceaux concaves, **0 vis / 0 colle**).
- **Mobilité sans reboot :** **Mini UPS `5 V / 2 A` (`1200 mAh`)** intégré uniquement sur le Raspberry Pi → permet de débrancher et déplacer le robot sans couper le Pi.
- **Câblage propre en rotation :** le câble du servo Tilt + l’alim micro-USB et l’audio `3,5 mm` de la tablette passent **ensemble par le trou central `Ø 54 mm`** du Lazy Susan (zéro traction en Pan `±90°`).

---

## 2. Architecture électrique & câblage interne

```text
[Prise murale]
      │
[BTF-LIGHTING 5 V / 6 A (30 W) — externe, déjà possédé + embase DC bornier incluse]
      │  (1 seul câble DC 5,5 × 2,1 mm à l'arrière du Pod)
      ▼
[Carte de distribution DAOKAI 2×6 positions (B0H329WWWT) — vissée au fond]
      │
      ├─── Rail +5 V / GND #1 ──► PCA9685 (+ condo 1000 µF) ──► MG996R Pan & Tilt
      ├─── Rail +5 V / GND #2 ──► Fusible 3 A ──► Relais Gebildet 5 V (contact NC, GPIO Pi) ──► Tablette Dell Venue 8 Pro
      │                                              (charge limitée ~65–80 %, cf. docs/spec-charge-tablette-80.md)
      ├─── Rail +5 V / GND #3 ──► Cordon USB-A femelle PATIKIL ──► Paire HP GELRHONR Ø40 mm (alim USB)
      └─── Rail +5 V / GND #4 ──► Cordon USB-A femelle PATIKIL ──► Mini UPS 5V/2A (1200 mAh)
                                                                       │ (sortie USB-C + adaptateur micro-USB)
                                                                       └──► Raspberry Pi 1B Rev 2
```

**Audio & Données :**
- **Dell Venue 8 Pro** → splitter **MillSO TRRS** → **Micro Comica** (entrée micro) + **HP GELRHONR 3,5 mm** (sortie son, passe par le centre `Ø 54 mm`).
- **Raspberry Pi 1B Rev 2** → **PCA9685** en I2C (4 fils Dupont courts : `3.3V`, `GND`, `SDA`, `SCL`) + **Dongle Wi-Fi USB** sortant par la découpe arrière (`−Y`).

*Note puissance :* consommation typique `10–15 W` (`2–3 A`). Les pics ponctuels (démarrage servos + charge tablette) sont lissés par le condensateur `1000 µF`, la batterie interne de la tablette Dell et le mini UPS du Pi.

---

## 3. Liste des pièces (BOM)

### A. Déjà possédées / recyclées
- **Alimentation externe :** BTF-LIGHTING `5 V / 6 A` (`30 W`, fiche DC `5,5 × 2,1 mm`, câble `1,2 m`)
- **Électronique :** Dell Venue 8 Pro (`216 × 130 × 9 mm`), Raspberry Pi 1 Model B Rev 2 (`85 × 56 mm`) + dongle Wi-Fi, PCA9685 + condensateur `1000 µF`
- **Mécanique :** 2× servos `MG996R` (+ 2 palonniers ronds alu `25T`), roulement carré `Lazy Susan 4"` ZTEOFO (`95 × 95 × 8 mm`), pince `Ulanzi ST-29`
- **Audio :** splitter `MillSO` TRRS + micro `Comica`

### B. À commander — Liste Amazon [Robot](https://www.amazon.ca/-/fr/hz/wishlist/ls/3CNJ4XZX43NOZ)

| Pièce | ASIN / Lien | Prix (CAD) | Remarque |
| :--- | :--- | :---: | :--- |
| **Mini HP GELRHONR `Ø 40 mm` (lot de 2)** | [B0GVN7L9WY](https://www.amazon.ca/dp/B0GVN7L9WY) | `17,99 $` | Stéréo USB + jack `3,5 mm` |
| **Mini UPS `5 V / 2 A` `1200 mAh`** | [B0HNS3CTXL](https://www.amazon.ca/dp/B0HNS3CTXL) | `8,19 $` | `98 × 28 × 28 mm` — même prix que le 800 mAh |
| **Carte de distribution DAOKAI 2×6 pos.** | [B0H329WWWT](https://www.amazon.ca/dp/B0H329WWWT) | `11,59 $` | Répartiteur `+5 V / GND` à borniers vissé au fond |
| **PATIKIL 5× câbles USB-A femelle fils nus** | [B0DRFGSMHF](https://www.amazon.ca/dp/B0DRFGSMHF) | `13,99 $` | 3 utilisés (Dell + HP + mini UPS), 22 AWG |
| **Adaptateur USB-C femelle → micro-USB** | [B08888ST95](https://www.amazon.ca/dp/B08888ST95) | `7,59 $` | Sortie USB-C du mini UPS → alim Pi 1B *(optionnel si déjà en stock)* |
| **Ressorts traction inox `0,6×6×30 mm` (lot de 10)** | [B0FKY7Z93B](https://www.amazon.ca/dp/B0FKY7Z93B) | `13,69 $` | Mode ressorts arrière v2.2 : 2 en série/côté (4 utilisés, 6 de rechange) |
| **Module relais Gebildet 5 V 1 canal (lot de 4)** | — | à confirmer | Optocoupleur, déclenchement haut/bas, ~50 × 26 × 18,5 mm ; coupe le +5 V tablette pour limiter la charge à ~80 %, cf. `docs/spec-charge-tablette-80.md` ; décision 2027-01-02, commande à confirmer |
| **Total estimé (hors taxes)** | | **`~73,04 $`** | *(ou **`~59,35 $`** sans les ressorts / **`~65,45 $`** si tu as déjà l’adaptateur USB-C → micro-USB)* |

> **Note sur les câbles micro-USB coupés/dénudés :**
> - OK pour alimenter la **tablette Dell** directement sur la carte `DAOKAI` (à condition d’utiliser un bon câble avec fils d’alim `22–24 AWG`, pas un câble cheap ultra-fin).
> - **Ne branche PAS le Raspberry Pi 1B directement sur la `DAOKAI`** : il doit rester derrière la sortie du **mini UPS `1200 mAh`** pour ne pas couper lors des déplacements !

### C. Quincaillerie & consommables (à vérifier dans ton stock)
- Vis **M2,5** × 6–8 mm (6× : 2 pour le Pi 1B, 4 pour le PCA9685)
- Vis **M3** × 10–14 mm (12× : 4 couvercle, 4 MG996R Pan, 4 MG996R Tilt) + 8× M3 courtes (palonniers 25T)
- Vis **M4** + écrous (8× pour le Lazy Susan `4"` haut/bas + 1× pivot coaxial M4 tête hex sur `piece2`/`piece3`)
- *(v2.2 mode contrepoids)* : 4 plaques Onward (`RONA 35056163`), 6× M4×20 + 6× écrous frein M4, mousse EVA `76 × 38 mm`
- *(v2.2 mode ressorts arrière)* : 1× tige filetée M4 (~88 mm) + 4× écrous frein M4 + entretoise droite (~22 mm) + 2× vis M3×16 + 4× écrous M3 + **4× `B0FKY7Z93B`** (2 en série/côté)
- Vis photo **1/4"-20** courte (pince Ulanzi ST-29 sur `piece3`)
- Fil souple **`18–20 AWG`** (rouge / noir, ~1 m) pour relier DC → WAGO → borniers
- 4 patins silicone adhésifs **`Ø 16 mm`** (logements prévus sous la base) + optionnel : lest acier plat au fond

---

## 4. Fichiers CAO & Impression 3D (v2 / v2.2)

- **Décision d’architecture (ADR)** : [ADR-0001 — Compensation Tilt v2.2](../../docs/adr/0001-compensation-tilt-v2-2-contrepoids-vs-ressorts-arriere.md)
- **Dossier clé USB fablab (UltiMaker S3, CPE 2,85 mm, 3 plateaux)** : [fablab_ultimaker_s3_v2_2/](fablab_ultimaker_s3_v2_2/) *(avec `LISEZMOI.txt`)*
- **Scripts paramétriques** : `hardware/cad/generate_nest_pod.py`, `hardware/cad/generate_pan_tilt_mount.py` et `hardware/cad/tilt-contrepoids-cassette-onward-v2.2/`
- **Assemblages complets FreeCAD (tous `PRODUCT` nommés, `0,00 mm³`)** :
  - `tilt-contrepoids-cassette-onward-v2.2/out/assemblage_complet_v2_2.step` *(mode contrepoids)*
  - `tilt-contrepoids-cassette-onward-v2.2/out/assemblage_ressorts_v2_2.step` *(mode ressorts arrière)*
  - `hardware/cad/out/pod_nest_assemblage.step` *(v2 base sans contrepoids/ressorts)*

Rendus HTML sauvegardés dans le repo (`hardware/cad/renders/` & v2.2) :
- [tilt-cassette-onward-v2_2.html](tilt-contrepoids-cassette-onward-v2.2/tilt-cassette-onward-v2_2.html) — fiche v2.2 générique (contrepoids + ressorts arrière)
- [pod-nest-v2.html](renders/pod-nest-v2.html) — 4 vues complètes du Pod Nest v2 corrigé
- [piece2-renfort.html](renders/piece2-renfort.html) — Zoom colonne alignée + gousset pleine largeur `36,2 mm`
- [pod-nest-slots.html](renders/pod-nest-slots.html) — Zoom glissières en U des 2 HP `Ø 40 mm`
- [pod-nest-stereo-3d.html](renders/pod-nest-stereo-3d.html) — Vue interne stéréo annotée avec légende

![Aperçu 4 vues — Pod Nest Pan/Tilt v2](renders/cad_pod_nest_v2.png)

![Renfort bras Tilt — piece2_plateau_bras](renders/cad_piece2_renfort.png)

| Fichier STL | Volume | Plateau UltiMaker S3 | Orientation & Supports |
| :--- | :---: | :---: | :--- |
| `out/pod_nest_base.stl` | `230,2 cm³` | **1** | À plat (`Z=0`) • **0 support** |
| `out/pod_nest_couvercle.stl` | `230,1 cm³` | **2** | Retourné à plat (`Z=0`) • **0 support** |
| `out/piece2_plateau_bras.stl` | `207,0 cm³` | **3** | À plat (`Z=0`) • **0 support** *(1 solide + 2× M4 ressorts arrière)* |
| `tilt-contrepoids-cassette-onward-v2.2/out/piece3_bras_cassette.stl` | `46,9 cm³` | **3** | À plat (`Z=0`) • **0 support** *(générique : cassette OU 3×2 M3 ressorts)* |
| `tilt-contrepoids-cassette-onward-v2.2/out/cassette_corps.stl` | `58,5 cm³` | **3** | À plat (`Z=0`) • **0 support** *(ouverture haut)* |
| `tilt-contrepoids-cassette-onward-v2.2/out/cassette_couvercle.stl` | `12,7 cm³` | **3** | Retourné à plat (`Z=0`) • **0 support** |

*Réglages Cura conseillés (CPE 2,85 mm, `AA 0.4`) : `0,2 mm`, **4 périmètres**, **30–35 % gyroïde**, **0 support**, brim `5–8 mm` + colle sur verre (`~600–700 g` au total).*

---

## 5. TODO List — Étapes restantes

### Phase 1 — Commande & Réception
- [ ] Faire le tri dans la liste Amazon **Robot** (éviter les doublons WAGO/DAOKAI et USB-A ×2/×4) et passer commande.
- [ ] Vérifier le stock de visserie (`M2,5`, `M3`, `M4`, vis `1/4"-20`, fil `18–20 AWG`, patins silicone `Ø 16 mm`).

### Phase 2 — Mesures au pied à coulisse & Ajustement final CAO *(avant d’imprimer !)*
- [x] Mesurer le **Lazy Susan 4"** reçu : **`94,7 × 94,7 × 8,0 mm`** (vs `95,0 × 95,0 × 8,0 mm` prévus → OK), ouverture centrale **`Ø 54,2 mm`** (vs `Ø 54,0 mm` → OK), trous de coin **`Ø ~3,9 mm`** à **`3,6 mm`** du bord → entraxe **`83,6 mm`** (dans la plage oblongue `74..86 mm` ; vis **M3 + rondelles** directes ou M4 après léger réalésage Ø 4,2 mm).
- [ ] Mesurer les **2 mini HP GELRHONR** : diamètre exact (estimé `40,0 mm`), **épaisseur réelle** (estimée `22,0 mm`), et position de sortie des câbles → ajuster `SPK_D` / `SPK_DEPTH` dans `generate_nest_pod.py`.
- [ ] Mesurer le **mini UPS `B0HNS3CTXL`** : dimensions réelles (`98 × 28 × 28 mm` annoncés) et position des ports entrée/sortie → ajouter **4 butées d’angle en L** au fond + **2 colonnettes de maintien sous le couvercle** (avec `+0,5 à +1 mm` de jeu pour ne pas écraser la batterie).
- [ ] Vérifier le **connecteur DC `B07JMY5XXT`** (trou arrière prévu à `Ø 11,2 mm`, ou passage câble simple si embase bornier non filetée) et confirmer **WAGO vs DAOKAI** (si DAOKAI : mesurer l’entraxe de ses trous de montage).
- [ ] Regénérer les STL finaux (`generate_nest_pod.py`) et vérifier `0,00 mm³` sur toutes les paires.

### Phase 3 — Impression 3D (fablab UltiMaker S3, CPE 2,85 mm)
- [ ] Utiliser le dossier prêt à trancher [fablab_ultimaker_s3_v2_2/](fablab_ultimaker_s3_v2_2/) :
  - [ ] Plateau 1 : `pod_nest_base.stl`
  - [ ] Plateau 2 : `pod_nest_couvercle.stl`
  - [ ] Plateau 3 : `piece2_plateau_bras.stl` + `piece3_bras_cassette.stl` + `cassette_corps.stl` + `cassette_couvercle.stl` *(ou `3a`/`3b` si le brim déborde)*

### Phase 4 — Montage électrique & Tests sur table *(avant de fermer)*
- [ ] Câbler `BTF-LIGHTING 5 V / 6 A` → Embase DC → 2× WAGO `221-415` (`+5 V` / `GND`) → PCA9685 (`+ condo 1000 µF`) + 3× USB-A femelle.
- [ ] **Contrôle au multimètre :** vérifier **`+5,0 V`** et la bonne polarité sur **chaque** sortie USB-A et sur le PCA9685 avant de brancher le Pi ou la tablette.
- [ ] Tester le **mini UPS `1200 mAh`** avec le Raspberry Pi 1B : débrancher le bloc secteur `BTF-LIGHTING` et confirmer que le Pi reste allumé sans reboot pendant le déplacement.
- [ ] Tester le son des **2 mini HP GELRHONR** branchés sur le splitter `MillSO` (avec le micro `Comica` actif en même temps).

### Phase 5 — Assemblage mécanique final
- [ ] Fixer le Raspberry Pi 1B (2 vis M2,5), le PCA9685 (4 vis M2,5), glisser les 2 HP dans leurs berceaux concaves, caler le mini UPS et les 2 WAGO.
- [ ] Installer le **MG996R Pan** par le dessus dans `pod_nest_couvercle` (4 vis M3), visser le **Lazy Susan 4"** par-dessous (4× M4 + écrous), et passer les 3 câbles (Tilt servo + micro-USB tablette + audio `3,5 mm`) par la fente centrale `−X`.
- [ ] Fermer le couvercle (4 vis M3), coller les 4 patins silicone sous la base (et ajouter du lest plat au fond si besoin lors des mouvements rapides).
- [ ] Fixer `piece2_plateau_bras` sur le Lazy Susan + palonnier `25T` du Pan, monter le **MG996R Tilt** + `piece3_support_ulanzi` + pince `Ulanzi ST-29` + Dell Venue 8 Pro.
- [ ] Lancer un test complet `Pan ±90° / Tilt ±45°` pour vérifier que les câbles centraux coulissent librement et que la stabilité est bonne.
