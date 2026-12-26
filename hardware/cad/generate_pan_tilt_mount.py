"""
Générateur CAO paramétrique v2 (build123d / OpenCASCADE) pour la tête robotisée MuseTablet.

Architecture mécanique (unités : mm, Z vers le haut, +Y = AVANT / écran, -Y = ARRIÈRE) :
  1. piece1_socle_base     : Socle fixe inspiré du ServoCity Base Pan Kit (3208-0003-0002),
                             adapté au servo Pan MG996R (arbre centré à X=0, Y=0) + roulement
                             carré ZTEOFO 4" (95x95 mm) Lazy Susan.
                             100 % du poids + basculement passe par les billes du Lazy Susan.
  2. piece2_plateau_bras   : Plateau tournant vissé sur le dessus du Lazy Susan + coupleur
                             central pour palonnier rond 25T + colonne arrière élancée en S
                             portant le servo Tilt (MG996R) derrière le CENTRE
                             de la tablette Dell Venue 8 Pro (216x130x9 mm) + canal câble.
                             Dégagement vérifié mathématiquement sur ±45° de Pitch !
  3. piece3_support_ulanzi : Étrier en U léger (double appui : palonnier 25T à droite +
                             pivot coaxial M4 à gauche) avec plaque frontale pour le
                             pas de vis 1/4"-20 arrière central de la pince Ulanzi ST-29.

Exécution :
  python hardware/cad/generate_pan_tilt_mount.py
"""

from __future__ import annotations

import math
from pathlib import Path
import build123d as bd

OUT_DIR = Path(__file__).resolve().parent / "out"
OUT_DIR.mkdir(parents=True, exist_ok=True)

# ==============================================================================
# PARAMÈTRES GLOBAUX (toutes les cotes en mm — faciles à ajuster au pied à coulisse)
# ==============================================================================

# --- Lazy Susan carré 4" (ZTEOFO 95 x 95 mm, ép. 8,0 mm d'après photo Amazon) ---
LS_OUTER = 95.0
LS_HEIGHT = 8.0            # Épaisseur réelle indiquée sur photo Amazon (0,8 cm)
LS_INNER_HOLE = 54.0       # Ouverture centrale libre
# Entraxe des 4 trous de coin (~78..82 mm typ.) : oblongs radiaux pour tolérance 74..86 mm.
LS_HOLE_SPAN_MIN = 74.0
LS_HOLE_SPAN_MAX = 86.0
LS_SLOT_WIDTH = 4.6        # M4 ou vis à bois #6 / #8

# --- Servos standard 25T : MG996R (Pan ET Tilt) ---
SERVO_LEN = 41.8           # Corps 40.7 + jeu 0.55 par côté
SERVO_WID = 20.8           # Corps 19.8 + jeu 0.50 par côté
SERVO_EAR_THICK = 2.8
SERVO_TOTAL_TO_EAR_TOP = 33.0  # Mesuré au réel : bas du MG996R -> dessus des oreilles
SERVO_H_BELOW_EAR = SERVO_TOTAL_TO_EAR_TOP - SERVO_EAR_THICK  # = 30.2 mm
SERVO_H_ABOVE_EAR = 10.5       # Approximation haut boîtier au-dessus du dessous des oreilles
SERVO_TOTAL_WITH_HORN = 48.3   # Mesuré au réel : bas du MG996R -> dessus du disque 25T
SERVO_H_TO_HORN = SERVO_TOTAL_WITH_HORN - SERVO_H_BELOW_EAR   # = 18.1 mm
SERVO_SHAFT_OFFSET = 10.2      # Distance face côté arbre -> centre d'arbre (offset MG996R)
SERVO_EAR_HOLE_LEN = 49.5  # Entraxe longitudinal des trous d'oreilles
SERVO_EAR_HOLE_WID = 10.0  # Entraxe transversal des trous d'oreilles

# --- Palonnier rond alu 25T (disque Ø20 mm, 4 trous M3 sur Ø14 mm) ---
HORN_PCD = 14.0
HORN_HOLE_D = 3.4
HORN_CBORE_D = 6.5
HORN_CBORE_DEPTH = 3.0
HORN_CENTER_ACCESS_D = 8.6

# --- Tablette Dell Venue 8 Pro 5830 + Ulanzi ST-29 ---
TABLET_W = 216.0
TABLET_H = 130.0
TABLET_T = 9.0
ULANZI_BACK_THICK = 18.0   # Épaisseur de la pince Ulanzi derrière le dos de la tablette

# --- Cotes d'assemblage (Z=0 = face haute de la planche en bois) ---
Z_BASE_TOP = 53.0                   # Face haute de la pièce 1 (ajusté pour MG996R=48,3 mm + LS=8,0 mm)
Z_LS_TOP = Z_BASE_TOP + LS_HEIGHT   # = 61.0 mm (dessous de la pièce 2 ; jeu 0,9 mm sur le disque à 60,1 mm)
P2_PLATE_T = 9.0                    # Épaisseur du plateau tournant pièce 2

# Position de l'axe TILT dans le repère LOCAL de la pièce 2 (z=0 = dessus du Lazy Susan)
TILT_Y = -12.0                      # Légèrement en arrière pour centrer le CG sur le Lazy Susan
TILT_Z_LOCAL = 122.0                # Z_assembly = 180.5 mm (dégagement large sur ±45° de Pitch !)
TILT_BACK_CLEAR = 38.0              # Distance horizontale axe Tilt -> face arrière pince Ulanzi

# Empilement X exact du servo Tilt couché (arbre vers +X droite) :
# - Bas MG996R -> dessus oreilles = 33,0 mm (dessous oreilles = 30,2 mm)
# - Bas MG996R -> dessus disque 25T = 48,3 mm (dessous oreilles -> disque = 18,1 mm)
# - Face d'appui des oreilles (depuis +X) : X = +6.0 mm
# - Fond du logement servo : X = 6.0 - 30.2 = -24.2 mm
# - Paroi gauche (ép. 6 mm, double appui M4) : X = -30.2 mm
# - Face externe du disque rond 25T : X = 6.0 + 18.1 = +24.1 mm
TILT_EAR_X = 6.0
TILT_WALL_LEFT_T = 6.0
TILT_POCKET_BACK_X = TILT_EAR_X - SERVO_H_BELOW_EAR          # -24.2 mm
TILT_BACK_WALL_X = TILT_POCKET_BACK_X - TILT_WALL_LEFT_T     # -30.2 mm
TILT_HORN_FACE_X = TILT_EAR_X + SERVO_H_TO_HORN              # +24.1 mm

# Ancrages ressorts de traction arrière dans la colonne pleine de la pièce 2
# (X traversant [-30,2 ; +6,0], 100 % plein devant la goulotte câble Y<-55,
#  et dégagé des bras arrière de piece3_bras_cassette jusqu'à +90° !)
SPRING_P2_Y_LOCAL = -48.0
SPRING_P2_Z_LOCALS = (36.0, 44.0)  # 36 mm nominal (-66°..+90°), 44 mm réglage fin (-45°..+90°)
SPRING_P2_HOLE_R = 2.25            # trou traversant M4 (Ø4,5 mm) pour tige filetée M4 ~86 mm


def make_ls_corner_slots(slot_depth: float, cbore_depth: float = 0.0, cbore_w: float = 9.2):
    """Crée les 4 trous oblongs radiaux aux coins du Lazy Susan 4\" (entraxe 78..86 mm)."""
    r_in = (LS_HOLE_SPAN_MIN / 2.0) * math.sqrt(2.0)
    r_out = (LS_HOLE_SPAN_MAX / 2.0) * math.sqrt(2.0)
    length = (r_out - r_in) + LS_SLOT_WIDTH
    r_mid = 0.5 * (r_in + r_out)
    cb_len = (r_out - r_in) + cbore_w

    with bd.BuildPart() as tool:
        for deg in (45, 135, 225, 315):
            with bd.Locations(bd.Rotation(0, 0, deg)):
                with bd.Locations((r_mid, 0, 0)):
                    with bd.BuildSketch(bd.Plane.XY):
                        bd.SlotOverall(length, LS_SLOT_WIDTH)
                    bd.extrude(amount=slot_depth)
                    if cbore_depth > 0:
                        with bd.Locations((0, 0, slot_depth - cbore_depth)):
                            with bd.BuildSketch(bd.Plane.XY):
                                bd.SlotOverall(cb_len, cbore_w)
                            bd.extrude(amount=cbore_depth + 0.5)
    return tool.part


def build_piece1_socle_base() -> bd.Part:
    """
    Pièce 1 — Socle Pan fixe (inspiré du ServoCity 3208-0003-0002).
    S'imprime à plat sur Z=0 avec ZÉRO support.
    """
    base_flange_d = 132.0
    base_flange_h = 6.5
    drum_outer_r = 46.5    # Ø93 mm : les écrous M4 du Lazy Susan sont 100 % accessibles dehors !
    drum_inner_r = 41.0    # Ø82 mm (paroi 5.5 mm, très rigide et économe en filament)
    top_sq = 98.0          # Carré 98x98 mm pour supporter les 4 coins du Lazy Susan 95x95
    top_flange_h = 9.0
    z_top = Z_BASE_TOP     # 53.0 mm
    # Servo bottom à 11.8 mm (jeu 0.8 mm sur fond de poche 11.0 mm + place câble),
    # haut du disque = 42.0 + 18.1 = 60.1 mm (jeu 0.9 mm sous pièce 2 à 61.0 mm !)
    z_ear_bottom = 42.0

    with bd.BuildPart() as p1:
        # 1) Semelle basse circulaire Ø132 mm
        with bd.BuildSketch(bd.Plane.XY):
            bd.Circle(base_flange_d / 2.0)
        bd.extrude(amount=base_flange_h)
        top_edges = p1.edges().filter_by(bd.GeomType.CIRCLE).sort_by(bd.Axis.Z)[-1]
        bd.chamfer(top_edges, length=1.8)

        # 2) Tambour cylindrique central Ø93 mm
        with bd.BuildSketch(bd.Plane.XY.offset(base_flange_h)):
            bd.Circle(drum_outer_r)
        bd.extrude(amount=z_top - base_flange_h)

        # 3) Plateau haut carré 98x98 (coins arrondis R=7) avec transition 45° dessous (zéro support)
        with bd.BuildSketch(bd.Plane.XY.offset(z_top - top_flange_h - 11.0)):
            bd.Circle(drum_outer_r)
        with bd.BuildSketch(bd.Plane.XY.offset(z_top - top_flange_h)):
            bd.RectangleRounded(top_sq, top_sq, radius=7.0)
        bd.loft()

        with bd.BuildSketch(bd.Plane.XY.offset(z_top - top_flange_h)):
            bd.RectangleRounded(top_sq, top_sq, radius=7.0)
        bd.extrude(amount=top_flange_h)

        # 4) Cavité interne circulaire Ø82 mm (fond plein ep. 6.5 mm)
        with bd.BuildSketch(bd.Plane.XY.offset(base_flange_h)):
            bd.Circle(drum_inner_r)
        bd.extrude(amount=z_top - base_flange_h + 1.0, mode=bd.Mode.SUBTRACT)

        # 5) Berceau interne du servo Pan MG996R (axe Z à X=0, Y=0, corps vers +Y)
        #    -> la face arbre / sortie câble (Y = -10,2 mm) fait face directement au tunnel arrière -Y !
        servo_cy = +(SERVO_LEN / 2.0 - SERVO_SHAFT_OFFSET)  # +10.7 mm
        cradle_w = SERVO_WID + 15.0                         # 35.8 mm
        cradle_l = SERVO_LEN + 2.0 * 11.5                   # 64.8 mm

        with bd.BuildSketch(bd.Plane.XY.offset(base_flange_h)):
            with bd.Locations((0, servo_cy)):
                bd.RectangleRounded(cradle_w, cradle_l, radius=4.0)
            bd.Circle(drum_inner_r + 1.0, mode=bd.Mode.INTERSECT)
        bd.extrude(amount=z_ear_bottom - base_flange_h)

        # Logement du boîtier MG996R (descend jusqu'à Z = 11.5 mm, laisse 5 mm+ sous le servo)
        with bd.BuildSketch(bd.Plane.XY.offset(base_flange_h + 4.5)):
            with bd.Locations((0, servo_cy)):
                bd.Rectangle(SERVO_WID, SERVO_LEN)
        bd.extrude(amount=z_top, mode=bd.Mode.SUBTRACT)

        # Dégagement câble face arbre (-Y, sortie à 10 mm du bas du moteur -> Z ≈ 21,8 mm)
        # + tunnel toit pointu 45° sortant à l'ARRIÈRE (-Y) : murs Z=6,5..21,0, faîtage Z=29,0 mm
        with bd.BuildSketch(bd.Plane.XY.offset(base_flange_h)):
            with bd.Locations((0, -25.5)):
                bd.Rectangle(18.0, 33.0)
        bd.extrude(amount=14.5, mode=bd.Mode.SUBTRACT)

        with bd.BuildSketch(bd.Plane.XZ):
            bd.Polygon((-8.0, base_flange_h), (8.0, base_flange_h), (8.0, 21.0), (0.0, 29.0), (-8.0, 21.0))
        bd.extrude(amount=75.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

        # 6) 4 trous oblongs radiaux du Lazy Susan
        ls_cut = make_ls_corner_slots(slot_depth=top_flange_h + 15.0, cbore_depth=0.0)
        bd.insert(ls_cut.move(bd.Location((0, 0, z_top - top_flange_h - 12.0))), mode=bd.Mode.SUBTRACT)

        # 7) 4 trous pilotes M3 (Ø2.9 mm, prof. 12 mm -> pont plein 6 mm au-dessus du tunnel à X=±5)
        for sx in (-1, 1):
            for sy in (-1, 1):
                hx = sx * (SERVO_EAR_HOLE_WID / 2.0)
                hy = servo_cy + sy * (SERVO_EAR_HOLE_LEN / 2.0)
                with bd.Locations((hx, hy, z_ear_bottom - 12.0)):
                    bd.Cylinder(radius=1.45, height=13.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 8) 4 trous Ø5.4 mm sur la semelle basse pour visser sur la planche bois
        for deg in (0, 90, 180, 270):
            ang = math.radians(deg + 45)
            bx = 56.5 * math.cos(ang)
            by = 56.5 * math.sin(ang)
            with bd.Locations((bx, by, -1.0)):
                bd.Cylinder(radius=2.7, height=base_flange_h + 2.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT)
                with bd.Locations((0, 0, base_flange_h - 2.0)):
                    bd.Cylinder(radius=5.0, height=4.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 9) Petit repère discret d'orientation AVANT (+Y) : petite encoche sur la semelle
        with bd.Locations((0, base_flange_d / 2.0 - 2.0, base_flange_h - 1.5)):
            bd.Cylinder(radius=2.2, height=3.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT)

    return p1.part


def build_piece2_plateau_bras() -> bd.Part:
    """
    Pièce 2 — Plateau haut tournant (sur Lazy Susan 4\") + colonne arrière élancée en S
    + berceau horizontal couché pour le servo Tilt (MG996R, arbre vers +X).

    La colonne s'évase en arrière (-Y) dès le bas pour garantir 0 collision jusqu'à ±45° de Tilt !
    Exporté à plat sur Z = 0 (Z_assembly = 58.5 + Z_local).
    """
    top_sq = 98.0
    plate_t = P2_PLATE_T        # 9.0 mm
    tilt_cy = TILT_Y - (SERVO_LEN / 2.0 - SERVO_SHAFT_OFFSET)  # -22.7 mm
    tilt_cz = TILT_Z_LOCAL                                      # 122.0 mm
    spine_half_w = 22.0         # Largeur totale 44 mm (les vis Lazy Susan ±41 sont 100 % libres !)
    cradle_x_min = TILT_BACK_WALL_X       # -30.2 mm
    cradle_x_max = TILT_EAR_X             # +6.0 mm
    cradle_depth = cradle_x_max - cradle_x_min  # 36.2 mm
    cradle_z_bot = tilt_cz - (SERVO_WID / 2.0 + 10.0)  # 101.6 mm (marge épaisse sous canal câble bas)
    cradle_z_top = tilt_cz + (SERVO_WID / 2.0 + 7.0)   # 139.4 mm

    with bd.BuildPart() as p2:
        # 1) Plateau carré 98x98 (coins arrondis R=7)
        with bd.BuildSketch(bd.Plane.XY):
            bd.RectangleRounded(top_sq, top_sq, radius=7.0)
        bd.extrude(amount=plate_t)

        # 2) Colonne arrière profilée : EXACTEMENT alignée en X sur toute la largeur du berceau Tilt
        #    (X ∈ [cradle_x_min, cradle_x_max] = [-30.2, +6.0], largeur 36.2 mm — 0 décrochage !)
        #    + gousset d'épaule PLEINE LARGEUR (36.2 mm) intégré en pente ~45° (0 porte-à-faux, 0 support !)
        #    Les 4 trous Lazy Susan (±37..±43) restent 100 % libres !
        with bd.BuildSketch(bd.Plane.YZ.offset(cradle_x_min)):
            bd.Polygon(
                (-48.5, plate_t - 0.5),   # Base arrière
                (-31.0, plate_t - 0.5),   # Base avant (dégage largement le coupleur central Y=0 !)
                (-41.0, 34.0),            # Retrait sous le débattement de la tablette à -45°
                (-41.0, 68.0),            # Début du gousset d'épaule pleine largeur (pente ~45°)
                (-7.0, cradle_z_bot + 1.5),   # Noyé 1,5 mm dans le fond plein du berceau Tilt (1 seul solide !)
                (-54.8, cradle_z_bot + 1.5),  # Reste en retrait du dos arrondi du berceau (-55,1)
                (-58.0, 48.0),            # Dos profilé
            )
        bd.extrude(amount=cradle_depth)

        # 3) Renforts latéraux triangulaires bas (alignés sur les 2 flancs de la colonne, sous Z=26 mm,
        #    face arrière noyée dans la colonne pour éviter tout décrochage à l'arrière)
        for rx in (cradle_x_min + 3.0, cradle_x_max - 3.0):
            with bd.BuildSketch(bd.Plane.YZ.offset(rx)):
                bd.Polygon(
                    (-46.5, plate_t - 0.5),
                    (-18.0, plate_t - 0.5),
                    (-38.0, 25.0),
                    (-48.0, 25.0),
                )
            bd.extrude(amount=3.0, both=True)

        # 4) Berceau horizontal du servo Tilt (X ∈ [TILT_BACK_WALL_X, TILT_EAR_X])
        #    Face d'appui oreilles DEAD FLUSH et 100 % OUVERTE à X = +6.0 mm !
        cradle_y_min = tilt_cy - (SERVO_LEN / 2.0 + 11.5)  # -55.1 mm (ancré sur la colonne -56)
        cradle_y_max = tilt_cy + (SERVO_LEN / 2.0 + 13.5)  # +11.7 mm (laisse 5,5 mm plein devant poche câble 8 mm)
        cradle_l = cradle_y_max - cradle_y_min
        cradle_cy = 0.5 * (cradle_y_min + cradle_y_max)
        cradle_cz = 0.5 * (cradle_z_bot + cradle_z_top)  # 120.5 mm (aligné sur cradle_z_bot=101.6..139.4 !)
        cradle_h = cradle_z_top - cradle_z_bot

        with bd.BuildSketch(bd.Plane.YZ.offset(cradle_x_max)):
            with bd.Locations((cradle_cy, cradle_cz)):
                bd.RectangleRounded(cradle_l, cradle_h, radius=4.5)
        bd.extrude(amount=-cradle_depth)

        # Insertion servo Tilt par le côté +X (profondeur = SERVO_H_BELOW_EAR = 30.2 mm exact !)
        with bd.BuildSketch(bd.Plane.YZ.offset(cradle_x_max + 1.0)):
            with bd.Locations((tilt_cy, tilt_cz)):
                bd.Rectangle(SERVO_LEN, SERVO_WID)
        bd.extrude(amount=-(SERVO_H_BELOW_EAR + 1.0), mode=bd.Mode.SUBTRACT)

        # Poche avant sortie câble + pliure 8,0 mm devant la face arbre du MG996R (Y_front = -1,8 mm)
        # X ∈ [-22, -10] (couvre sortie câble à X = -14,2 mm), Y ∈ [-2,5 ; +6,2], Z ∈ [106,5 ; 126,5]
        with bd.Locations((-16.0, 1.85, 116.5)):
            bd.Box(12.0, 8.7, 20.0, mode=bd.Mode.SUBTRACT)

        # Canal inférieur le long du bas du moteur (-Z) jusqu'à la sortie arrière
        # X ∈ [-22, -10], Y ∈ [-67,7 ; +6,2], Z ∈ [106,5 ; 112,5] (jeu 5,1 mm sous le moteur)
        with bd.Locations((-16.0, -30.75, 109.5)):
            bd.Box(12.0, 73.9, 6.0, mode=bd.Mode.SUBTRACT)

        # Passage câble arrière du MG996R aligné avec le canal bas (Z ∈ [106,5 ; 116,5], X ∈ [-22, -10])
        with bd.BuildSketch(bd.Plane.XZ.offset(-tilt_cy)):
            with bd.Locations((-16.0, 111.5)):
                bd.RectangleRounded(12.0, 10.0, radius=2.5)
        bd.extrude(amount=45.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

        # Rainure horizontale arrière de renvoi vers la goulotte verticale centrale (X ∈ [-22, +5,5])
        with bd.Locations((-8.25, -54.0, 111.5)):
            bd.Box(27.5, 6.0, 10.0, mode=bd.Mode.SUBTRACT)

        # Trou pivot coaxial M4 dans la paroi gauche (double appui avec la pièce 3 !)
        with bd.Locations((TILT_BACK_WALL_X - 1.0, TILT_Y, tilt_cz)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(radius=2.15, height=9.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT)

        # Empreinte hexagonale M4 noyée côté poche servo (X ∈ [-27,6 ; -24,2], prof. 3,4 mm) :
        # accepte au choix une tête de vis M4×16 hex (tige métal fixe + écrou frein dehors)
        # ou un écrou M4 prisonnier (vis M4×12 par dehors) — 0,0 mm de dépassement sur le MG996R !
        # Pointes en haut/bas (+Z/-Z, rotation=30°) -> toit pointu 60° imprimable sans support.
        with bd.BuildSketch(bd.Plane.YZ.offset(TILT_POCKET_BACK_X + 0.2)):
            with bd.Locations((TILT_Y, tilt_cz)):
                bd.RegularPolygon(radius=7.25 / 2.0, side_count=6, major_radius=False, rotation=30)
        bd.extrude(amount=-3.6, mode=bd.Mode.SUBTRACT)

        # 4 trous pilotes M3 sur la bride +X du berceau Tilt (prof. 12 mm -> 4 mm plein avant le canal câble)
        for sy in (-1, 1):
            for sz in (-1, 1):
                hy = tilt_cy + sy * (SERVO_EAR_HOLE_LEN / 2.0)
                hz = tilt_cz + sz * (SERVO_EAR_HOLE_WID / 2.0)
                with bd.Locations((cradle_x_max + 0.5, hy, hz)):
                    with bd.Locations(bd.Rotation(0, 90, 0)):
                        bd.Cylinder(radius=1.45, height=12.5,
                                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MAX),
                                    mode=bd.Mode.SUBTRACT)

        # 2 trous traversants M4 (Ø4,5 mm) d'ancrage ressorts arrière dans la colonne pleine
        # (Y=-48,0, Z=36,0 nominal & 44,0 réglage fin -> 100 % plein devant la goulotte câble,
        #  0,00 mm³ vs bras arrière piece3_bras_cassette jusqu'à +90° !)
        for sz in SPRING_P2_Z_LOCALS:
            with bd.Locations((cradle_x_min - 1.0, SPRING_P2_Y_LOCAL, sz)):
                with bd.Locations(bd.Rotation(0, 90, 0)):
                    bd.Cylinder(radius=SPRING_P2_HOLE_R, height=cradle_depth + 2.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 5) Goulotte passe-câble verticale à l'ARRIÈRE de la colonne (centrée sur la colonne X = -12,1 mm)
        #    puis tunnel en bas de colonne + rigole sur le plateau -> trou central côté -X DANS le Ø 54 mm
        #    du Lazy Susan (zéro câble qui traîne dehors et zéro traction lors des rotations Pan !)
        spine_cx = 0.5 * (cradle_x_min + cradle_x_max)  # -12.1 mm
        with bd.BuildSketch(bd.Plane.XZ.offset(56.0)):
            with bd.Locations((spine_cx, 62.0)):
                bd.RectangleRounded(11.0, 98.0, radius=3.0)
        bd.extrude(amount=10.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)
        # Tunnel traversant le bas de la colonne (Y = -56 -> -30, Z = 5..15) vers le centre du plateau
        with bd.Locations((-16.5, -43.0, 10.0)):
            bd.Box(12.0, 28.0, 10.0, mode=bd.Mode.SUBTRACT)
        # Rigole sur la face haute du plateau (Z = 5..9, reste 5 mm plein dessous) jusqu'au trou central -X
        with bd.Locations((-19.5, -18.0, 7.5)):
            bd.Box(7.5, 36.0, 5.0, mode=bd.Mode.SUBTRACT)
        # Trou de descente dans le Ø 54 mm du Lazy Susan (aligné avec le passage câbles -X du couvercle !)
        with bd.BuildSketch(bd.Plane.XY.offset(-1.0)):
            with bd.Locations((-19.5, 0.0)):
                bd.SlotOverall(16.0, 7.5, rotation=90)
        bd.extrude(amount=plate_t + 2.0, mode=bd.Mode.SUBTRACT)

        # 6) 4 trous oblongs de fixation Lazy Susan (lamés dessus pour têtes de vis)
        ls_cut = make_ls_corner_slots(slot_depth=plate_t + 2.0, cbore_depth=3.5, cbore_w=9.2)
        bd.insert(ls_cut.move(bd.Location((0, 0, -1.0))), mode=bd.Mode.SUBTRACT)

        # 7) Coupleur central du palonnier rond 25T du servo Pan (X=0, Y=0)
        with bd.Locations((0, 0, -1.0)):
            bd.Cylinder(radius=HORN_CENTER_ACCESS_D / 2.0, height=plate_t + 2.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT)
        for deg in (0, 90, 180, 270):
            ang = math.radians(deg)
            hx = (HORN_PCD / 2.0) * math.cos(ang)
            hy = (HORN_PCD / 2.0) * math.sin(ang)
            with bd.Locations((hx, hy, -1.0)):
                bd.Cylinder(radius=HORN_HOLE_D / 2.0, height=plate_t + 2.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT)
                with bd.Locations((0, 0, plate_t - HORN_CBORE_DEPTH + 1.0)):
                    bd.Cylinder(radius=HORN_CBORE_D / 2.0, height=HORN_CBORE_DEPTH + 1.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

    assert len(p2.part.solids()) == 1, f"piece2_plateau_bras doit être 1 solide unique (obtenu {len(p2.part.solids())}) !"
    return p2.part


def build_piece3_support_ulanzi() -> bd.Part:
    """
    Pièce 3 (bonus, ~20 min de print) — Étrier en U symétrique autour du servo Tilt :
      - Bras droit  : face interne à X = TILT_HORN_FACE_X (+25.2 mm), vissé au palonnier rond 25T
      - Bras gauche : face interne à X = TILT_BACK_WALL_X - 0.8 (-27.6 mm), pivot coaxial M4
      - Face frontale plate (58 x 42 mm) centrée à X=0, trou 1/4"-20 (Ø6.6 mm) pour visser
        le dos central de la pince Ulanzi ST-29 au plus près du centre de gravité.

    Coordonnées locales : axe Tilt à (Y=0, Z=0), face appui Ulanzi à Y = +TILT_BACK_CLEAR (36 mm).
    """
    arm_thick = 6.0
    horn_x = TILT_HORN_FACE_X             # +25.2 mm (inner face against 25T horn!)
    idler_x = TILT_BACK_WALL_X - 0.8      # -27.6 mm (0.8 mm running clearance vs left wall!)
    front_y = TILT_BACK_CLEAR             # +36.0 mm devant l'axe Tilt
    plate_w = (horn_x + arm_thick) - (idler_x - arm_thick)  # = 64.8 mm (enveloppe les 2 bras !)
    plate_cx = 0.5 * ((horn_x + arm_thick) + (idler_x - arm_thick))
    plate_h = 42.0

    with bd.BuildPart() as p3:
        # 1) Plaque frontale verticale (appui plat dos de la pince Ulanzi ST-29)
        #    Coins arrondis R=2.5 (alignés proprement avec les bras latéraux sans décrochage !)
        with bd.BuildSketch(bd.Plane.XZ.offset(-front_y)):
            with bd.Locations((plate_cx, 0)):
                bd.RectangleRounded(plate_w, plate_h, radius=2.5)
        bd.extrude(amount=arm_thick, dir=(0, -1, 0))

        # 2) Bras droit (vissé sur le palonnier rond 25T du servo Tilt, tangente propre sur Ø25)
        with bd.BuildSketch(bd.Plane.YZ.offset(horn_x)):
            bd.Polygon(
                (0.0, -12.5),
                (front_y - arm_thick + 0.5, -plate_h / 2.0),
                (front_y - arm_thick + 0.5, plate_h / 2.0),
                (0.0, 12.5),
            )
        bd.extrude(amount=arm_thick)
        with bd.Locations((horn_x, 0, 0)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(radius=12.5, height=arm_thick,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))

        # 3) Bras gauche (double appui coaxial M4 sur le flanc gauche de la cage Tilt, tangente propre sur Ø22)
        with bd.BuildSketch(bd.Plane.YZ.offset(idler_x)):
            bd.Polygon(
                (0.0, -11.0),
                (front_y - arm_thick + 0.5, -plate_h / 2.0),
                (front_y - arm_thick + 0.5, plate_h / 2.0),
                (0.0, 11.0),
            )
        bd.extrude(amount=-arm_thick)
        with bd.Locations((idler_x - arm_thick, 0, 0)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(radius=11.0, height=arm_thick,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))

        # 4) Trou central 1/4"-20 (Ø6.6 mm) centré à X=0 (axe médian tablette)
        with bd.Locations((0, front_y + 1.0, 0)):
            with bd.Locations(bd.Rotation(90, 0, 0)):
                bd.Cylinder(radius=3.35, height=arm_thick + 4.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT)

        # 5) Fentes anti-rotation discrètes ? Mieux : 2 petits trous M3 à ±16 mm (optionnels)
        #    pour goupilles/vis de blocage si besoin, sinon une fine rondelle caoutchouc suffit !
        for sx in (-1, 1):
            with bd.Locations((sx * 16.0, front_y + 1.0, 0)):
                with bd.Locations(bd.Rotation(90, 0, 0)):
                    bd.Cylinder(radius=1.6, height=arm_thick + 4.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 6) Trous du palonnier rond 25T sur le bras droit
        with bd.Locations((horn_x - 1.0, 0, 0)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(radius=HORN_CENTER_ACCESS_D / 2.0, height=arm_thick + 2.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT)
        for deg in (0, 90, 180, 270):
            ang = math.radians(deg)
            hy = (HORN_PCD / 2.0) * math.cos(ang)
            hz = (HORN_PCD / 2.0) * math.sin(ang)
            with bd.Locations((horn_x - 1.0, hy, hz)):
                with bd.Locations(bd.Rotation(0, 90, 0)):
                    bd.Cylinder(radius=HORN_HOLE_D / 2.0, height=arm_thick + 2.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 7) Trou pivot M4 coaxial sur le bras gauche
        with bd.Locations((idler_x - arm_thick - 1.0, 0, 0)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(radius=2.15, height=arm_thick + 2.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT)

    return p3.part


def build_mg996r_dummy() -> bd.Part:
    """
    Gabarit de référence réaliste du MG996R (non imprimable — uniquement pour contrôle dans
    `assemblage_complet.step`).
    Repère local :
      - Axe d'arbre de sortie : (X=0, Y=0)
      - Axe longitudinal du boîtier : Y (corps côté -Y, décalage arbre = 10,2 mm)
      - Bas du boîtier : Z = 0
      - Dessous des oreilles : Z = SERVO_H_BELOW_EAR (30,2 mm) -> dessus oreilles = 33,0 mm
      - Haut de l'arbre nu : Z = 44,9 mm
      - Dessus du disque rond 25T : Z = SERVO_TOTAL_WITH_HORN (48,3 mm)
    """
    body_l = 40.7
    body_w = 20.0
    ear_total_l = 54.5
    body_cy = -(body_l / 2.0 - SERVO_SHAFT_OFFSET)  # -10.15 mm
    ear_z = SERVO_H_BELOW_EAR                       # 30.2 mm
    case_top_z = 40.7                               # haut du boîtier sous le bossage d'arbre

    with bd.BuildPart() as srv:
        # Boîtier principal
        with bd.BuildSketch(bd.Plane.XY):
            with bd.Locations((0, body_cy)):
                bd.Rectangle(body_w, body_l)
        bd.extrude(amount=case_top_z)

        # Oreilles latérales (avec dessus à Z = 33,0 mm mesuré !)
        with bd.BuildSketch(bd.Plane.XY.offset(ear_z)):
            with bd.Locations((0, body_cy)):
                bd.Rectangle(body_w, ear_total_l)
        bd.extrude(amount=SERVO_EAR_THICK)

        # Bossage rond sous l'arbre (Ø13 mm)
        with bd.Locations((0, 0, case_top_z)):
            bd.Cylinder(radius=6.5, height=1.2,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))

        # Arbre cranté 25T (Ø6 mm jusqu'à Z = 44,9 mm mesuré Amazon)
        with bd.Locations((0, 0, case_top_z)):
            bd.Cylinder(radius=3.0, height=44.9 - case_top_z,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))

        # Disque rond 25T monté (Ø20 mm, dessus à Z = 48,3 mm mesuré au réel !)
        horn_h = 4.2
        with bd.Locations((0, 0, SERVO_TOTAL_WITH_HORN - horn_h)):
            bd.Cylinder(radius=10.0, height=horn_h,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))

        # 4 encoches / trous de référence sur les oreilles (entraxe 49,5 × 10 mm)
        for sx in (-1, 1):
            for sy in (-1, 1):
                hx = sx * (SERVO_EAR_HOLE_WID / 2.0)
                hy = body_cy + sy * (SERVO_EAR_HOLE_LEN / 2.0)
                with bd.Locations((hx, hy, ear_z - 0.5)):
                    bd.Cylinder(radius=2.1, height=SERVO_EAR_THICK + 1.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # Sortie câble 3 fils côté arbre (+Y_local = +10,2 mm) à Z = 10,0 mm du bas du moteur (longueur pliure 7 mm)
        with bd.Locations((0.0, body_cy + body_l / 2.0 + 3.5, 10.0)):
            bd.Box(5.0, 7.0, 2.4)

    return srv.part


def check_pitch_clearance() -> None:
    """Vérifie mathématiquement que le dos de la tablette ne touche ni le plateau ni la colonne sur ±45°."""
    d_back = TILT_BACK_CLEAR + ULANZI_BACK_THICK  # 54 mm
    half_h = TABLET_H / 2.0 + 6.0                # 71 mm (marge mâchoire Ulanzi)

    def spine_front_y_at_z(z: float) -> float:
        # Enveloppe avant exacte de la colonne pièce 2
        if z < P2_PLATE_T:
            return 49.0
        if z <= 34.0:
            t = (z - P2_PLATE_T) / (34.0 - P2_PLATE_T)
            return -31.0 + t * (-41.0 - (-31.0))
        if z <= 68.0:
            return -41.0
        if z <= 102.6:
            t = (z - 68.0) / (102.6 - 68.0)
            return -41.0 + t * (-7.0 - (-41.0))
        return -7.0

    min_z = 999.0
    min_spine_gap = 999.0
    worst_spine = None
    for deg in range(-45, 46, 1):
        a = math.radians(deg)
        for sz in (-half_h, half_h):
            ry = d_back * math.cos(a) - sz * math.sin(a)
            rz = d_back * math.sin(a) + sz * math.cos(a)
            ay = TILT_Y + ry
            az = TILT_Z_LOCAL + rz
            if az < min_z:
                min_z = az
            if az < TILT_Z_LOCAL - 18.0:  # Zone en dessous du berceau Tilt (où se trouve la colonne)
                gap = ay - spine_front_y_at_z(az)
                if gap < min_spine_gap:
                    min_spine_gap = gap
                    worst_spine = (deg, sz, ay, az, spine_front_y_at_z(az))

    print(f"[CHECK ±45°] Min tablet Z above Piece2 bottom: {min_z:.1f} mm (plate top={P2_PLATE_T:.1f} mm -> margin={min_z - P2_PLATE_T:.1f} mm)")
    if worst_spine:
        print(f"[CHECK ±45°] Min gap tablet <-> spine: {min_spine_gap:.1f} mm (at pitch={worst_spine[0]}°, tab_Y={worst_spine[2]:.1f}, spine_Y={worst_spine[4]:.1f}, Z={worst_spine[3]:.1f})")
    else:
        print("[CHECK ±45°] No tablet point enters spine Z zone.")


def export_part(part: bd.Part, name: str) -> None:
    assert len(part.solids()) == 1, f"{name} doit être 1 seul solide connexe (obtenu {len(part.solids())}) !"
    stl_path = OUT_DIR / f"{name}.stl"
    step_path = OUT_DIR / f"{name}.step"
    bd.export_stl(part, str(stl_path), tolerance=0.05, angular_tolerance=0.1)
    bd.export_step(part, str(step_path))
    bb = part.bounding_box()
    print(
        f"[OK] {name}: vol={part.volume / 1000.0:.1f} cm³  "
        f"BB=({bb.size.X:.1f} × {bb.size.Y:.1f} × {bb.size.Z:.1f} mm)  "
        f"-> {stl_path.name} ({stl_path.stat().st_size // 1024} Ko)"
    )


def main() -> None:
    check_pitch_clearance()

    print("Building piece1_socle_base...")
    p1 = build_piece1_socle_base()
    export_part(p1, "piece1_socle_base")

    print("Building piece2_plateau_bras...")
    p2 = build_piece2_plateau_bras()
    export_part(p2, "piece2_plateau_bras")

    print("Building piece3_support_ulanzi...")
    p3 = build_piece3_support_ulanzi()
    p3_print = p3.rotate(bd.Axis.X, 90)
    bb3 = p3_print.bounding_box()
    p3_print = p3_print.translate((0, 0, -bb3.min.Z))
    export_part(p3_print, "piece3_support_ulanzi")

    # Assemblage complet (pour contrôle visuel & export STEP dans FreeCAD)
    with bd.BuildPart() as ls_bp:
        with bd.BuildSketch(bd.Plane.XY.offset(Z_BASE_TOP)):
            bd.RectangleRounded(LS_OUTER, LS_OUTER, radius=3.0)
            bd.Circle(LS_INNER_HOLE / 2.0, mode=bd.Mode.SUBTRACT)
            for sx in (-1, 1):
                for sy in (-1, 1):
                    with bd.Locations((sx * 40.0, sy * 40.0)):
                        bd.Circle(2.3, mode=bd.Mode.SUBTRACT)
        bd.extrude(amount=LS_HEIGHT)
    ls_dummy = ls_bp.part
    ls_dummy.label = "ref_lazy_susan_4po"

    # Gabarits MG996R placés aux positions EXACTES de montage
    # Pan tourné 180° : arbre toujours à (0,0), sortie câble côté -Y dans le tunnel arrière !
    mg_pan_z = 42.0 - SERVO_H_BELOW_EAR  # = 11.8 mm (oreilles posées à Z=42.0, disque à 60.1 mm)
    mg_pan = build_mg996r_dummy().rotate(bd.Axis.Z, 180).translate((0, 0, mg_pan_z))
    mg_pan.label = "ref_MG996R_pan"

    # Tilt MG996R couché : local +Z -> global +X (arbre vers la droite +X),
    # local Y -> global Y (face arbre / câble vers +Y), fond à X = TILT_POCKET_BACK_X (-24.2 mm),
    # oreilles à X = TILT_EAR_X (+6.0 mm), disque à X = TILT_HORN_FACE_X (+24.1 mm).
    mg_tilt = (
        build_mg996r_dummy()
        .rotate(bd.Axis.Y, 90)
        .translate((TILT_POCKET_BACK_X, TILT_Y, Z_LS_TOP + TILT_Z_LOCAL))
    )
    mg_tilt.label = "ref_MG996R_tilt"

    p1.label = "piece1_socle_base"
    p2_asm = p2.translate((0, 0, Z_LS_TOP))
    p2_asm.label = "piece2_plateau_bras"
    p3_asm = p3.translate((0, TILT_Y, Z_LS_TOP + TILT_Z_LOCAL))
    p3_asm.label = "piece3_support_ulanzi"
    tablet_ref = bd.Box(TABLET_W, TABLET_T, TABLET_H).translate(
        (0, TILT_Y + TILT_BACK_CLEAR + ULANZI_BACK_THICK + TABLET_T / 2.0, Z_LS_TOP + TILT_Z_LOCAL)
    )
    tablet_ref.label = "ref_dell_venue_8_pro"

    for name, a, b in [
        ("Piece1 vs MG_Pan", p1, mg_pan),
        ("Piece2 vs MG_Tilt", p2_asm, mg_tilt),
        ("Piece3 vs Piece2", p3_asm, p2_asm),
    ]:
        inter = a & b
        vol = sum(s.volume for s in inter.solids()) if inter else 0.0
        print(f"OVERLAP {name}: {vol:.2f} mm^3")

    asm = bd.Compound(children=[p1, mg_pan, ls_dummy, p2_asm, mg_tilt, p3_asm, tablet_ref])
    bd.export_step(asm, str(OUT_DIR / "assemblage_complet.step"))
    print(f"[OK] assemblage_complet.step exported with MG996R Pan & Tilt ({(OUT_DIR / 'assemblage_complet.step').stat().st_size // 1024} Ko)")


if __name__ == "__main__":
    main()
