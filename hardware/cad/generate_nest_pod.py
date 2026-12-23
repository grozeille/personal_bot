"""
Générateur CAO paramétrique — Prototype "Pod Nest Pan/Tilt" (tout-en-un 5 V DC).

Ce script est 100 % indépendant et NE MODIFIE AUCUN fichier de l'Option A.
Il réutilise uniquement en lecture la géométrie validée de :
  - piece2_plateau_bras (generate_pan_tilt_mount.py)
  - piece3_support_ulanzi (generate_pan_tilt_mount.py)
  - gabarit MG996R & Lazy Susan 4" (95 × 95 × 8 mm)

Architecture (unités : mm, Z=0 = dessus de table, +Y = AVANT / écran, -Y = ARRIÈRE) :
  - Alimentation externe existante : BTF-LIGHTING 5 V / 6 A (30 W) -> 1 seul câble fin DC 5.5×2.1 mm à l'arrière.
  - Boîtier tout-en-un : 180 × 162 × 64 mm (surface 292 cm², soit −70 % vs planche Option A 380 × 260 mm).
  - Contenu interne :
      * Raspberry Pi 1 Model B Rev 2 (85 × 56 mm) à gauche, ports Ethernet + 2× USB-A vers l'arrière (-Y)
      * PCA9685 16 canaux (62,5 × 25,4 mm) au centre-droit
      * Mini UPS 5 V / 2 A 1200 mAh (B0HNS3CTXL : 98 × 28 × 28 mm exacts) à droite
      * Mini HP GELRHONR Ø 40 mm (estimé Ø 40 × 22 mm) centré en façade (+Y) avec grille acoustique
      * 2× WAGO 221-415 (30 × 18,6 × 8,3 mm) à l'avant gauche / droite (+5 V et GND)
      * Servo Pan MG996R suspendu au centre du couvercle (arbre à X=0, Y=0)
      * Connecteur DC 5.5×2.1 mm vissé sur la face arrière (-Y)
  - Dessus :
      * Lazy Susan carré 4" (ZTEOFO 95 × 95 × 8 mm) vissé sur pod_nest_couvercle
      * piece2_plateau_bras + MG996R Tilt + piece3_support_ulanzi + Dell Venue 8 Pro (216 × 130 × 9 mm)

Exports (dans hardware/cad/out/, préfixe pod_nest_* uniquement) :
  - pod_nest_base.stl / .step
  - pod_nest_couvercle.stl / .step (exporté retourné à plat Z=0 pour impression sans support)
  - pod_nest_assemblage.step (assemblage complet ouvrable dans FreeCAD)
"""

from __future__ import annotations

import math
import sys
from pathlib import Path

import build123d as bd

CAD_DIR = Path(__file__).resolve().parent
if str(CAD_DIR) not in sys.path:
    sys.path.insert(0, str(CAD_DIR))

import generate_pan_tilt_mount as ptm

OUT_DIR = CAD_DIR / "out"
OUT_DIR.mkdir(parents=True, exist_ok=True)

# ==============================================================================
# PARAMÈTRES DU POD NEST PAN/TILT (mm)
# ==============================================================================
WALL = 3.2
FLOOR = 3.0
INNER_X = 173.6                 # X ∈ [-86.8, +86.8]  -> OUTER_X = 180.0 mm
INNER_Y = 155.6                 # Y ∈ [-77.8, +77.8]  -> OUTER_Y = 162.0 mm
OUTER_X = INNER_X + 2.0 * WALL  # 180.0 mm
OUTER_Y = INNER_Y + 2.0 * WALL  # 162.0 mm
OUTER_R = 18.0                  # Coins arrondis style Google Nest
INNER_R = OUTER_R - WALL

BASE_H = 56.0                   # Hauteur du bac (Z = 0 .. 56.0 mm)
LID_T = 8.0                     # Plaque couvercle épaisse rigide (supporte Lazy Susan + tablette)
LID_LIP_H = 4.0                 # Jupe interne de centrage
LID_LIP_CLEAR = 0.35

Z_POD_TOP = BASE_H + LID_T      # 64.0 mm = dessous du Lazy Susan 4"
Z_LS_TOP = Z_POD_TOP + ptm.LS_HEIGHT  # 72.0 mm = dessous de piece2

# MG996R Pan : orienté 180° (arbre à X=0, Y=0, sortie câble vers -Y)
# Sommet du disque 25T à Z_LS_TOP - 0.9 = 71.1 mm (jeu 0.9 mm sous piece2)
PAN_EAR_TOP_Z = Z_LS_TOP - 0.9 - (ptm.SERVO_TOTAL_WITH_HORN - ptm.SERVO_TOTAL_TO_EAR_TOP)
PAN_EAR_BOTTOM_Z = PAN_EAR_TOP_Z - ptm.SERVO_EAR_THICK   # = 53.0 mm
PAN_SERVO_BOTTOM_Z = PAN_EAR_BOTTOM_Z - ptm.SERVO_H_BELOW_EAR  # = 22.8 mm

# Raspberry Pi 1 Model B Rev 2 (85 × 56 mm, tourné -90°)
STANDOFF_H = 6.0
STANDOFF_D = 6.4
PILOT_M25_R = 1.15
PI_X0 = -70.0                   # bord RCA/audio X=-70, bord GPIO X=-14
PI_Y_TOP = 9.5                  # bord micro-USB / carte SD Y=+9.5 (bord arrière USB-A Y=-75.5, à 2,3 mm du mur !)
PI_PCB_L = 85.0
PI_PCB_W = 56.0

# PCA9685 16 canaux (62,5 × 25,4 mm)
PCA_CX = 28.0                   # X ∈ [15.3 .. 40.7]
PCA_CY = -4.0                   # Y ∈ [-35.25 .. +27.25]
PCA_L = 62.5
PCA_W = 25.4
PCA_HOLE_L = 55.88
PCA_HOLE_W = 19.05

# Mini UPS 5 V / 2 A 1200 mAh (B0HNS3CTXL : dimensions exactes page Amazon = 98 × 28 × 28 mm)
UPS_L = 98.0
UPS_W = 28.0
UPS_H = 28.0
UPS_CX = 60.0                   # X ∈ [46.0 .. 74.0]
UPS_CY = -16.0                  # Y ∈ [-65.0 .. +33.0]

# Paire de mini HP GELRHONR Ø 40 mm (lot de 2 stéréo, profondeur estimée 22 mm)
SPK_D = 40.0
SPK_DEPTH = 22.0
SPK_CZ = 29.0                   # Z ∈ [9.0 .. 49.0]
SPK_Y_FRONT = INNER_Y / 2.0 - 0.5   # 77.3 mm (contre la paroi intérieure avant)
SPK_XS = (-25.0, 25.0)          # Stéréo gauche/droite (10 mm entre les deux aimants)

# 2× WAGO 221-415 (30 × 18,6 × 8,3 mm) à l'avant gauche / droite (extérieur aux HP)
WAGO_L = 30.0
WAGO_W = 18.6
WAGO_H = 8.3
WAGO_Y = 44.5
WAGO_LX = -62.0
WAGO_RX = 62.0

# 4 colonnettes M3 aux coins pour fermer le couvercle
BOSS_D = 9.0
BOSS_POS = [
    (-INNER_X / 2.0 + 7.5, -INNER_Y / 2.0 + 7.5),
    (INNER_X / 2.0 - 7.5, -INNER_Y / 2.0 + 7.5),
    (-INNER_X / 2.0 + 7.5, INNER_Y / 2.0 - 7.5),
    (INNER_X / 2.0 - 7.5, INNER_Y / 2.0 - 7.5),
]

# Connecteur DC 5.5×2.1 mm arrière (-Y)
DC_JACK_X = 31.2
DC_JACK_Z = 16.0
DC_JACK_R = 5.6                 # trou Ø 11.2 mm pour embase DC panneau standard


def pi_to_world(x_pi: float, y_pi: float) -> tuple[float, float]:
    return (PI_X0 + y_pi, PI_Y_TOP - x_pi)


def build_pod_base() -> bd.Part:
    """Bac principal imprimable à plat (Z=0) sans support."""
    with bd.BuildPart() as b:
        # 1) Coque extérieure arrondie (style Nest)
        with bd.BuildSketch(bd.Plane.XY):
            bd.RectangleRounded(OUTER_X, OUTER_Y, radius=OUTER_R)
        bd.extrude(amount=BASE_H)

        # Chanfrein doux en bas (aspect posé / flottant Nest)
        try:
            bot_edges = b.edges().filter_by(lambda e: abs(e.center().Z) < 0.05)
            bd.chamfer(bot_edges, length=2.0)
        except Exception:
            pass

        # 2) Cavité interne
        with bd.BuildSketch(bd.Plane.XY.offset(FLOOR)):
            bd.RectangleRounded(INNER_X, INNER_Y, radius=INNER_R)
        bd.extrude(amount=BASE_H + 1.0, mode=bd.Mode.SUBTRACT)

        # 3) 4 poches peu profondes sous la base pour patins silicone Ø16 mm (antidérapant)
        for sx in (-1, 1):
            for sy in (-1, 1):
                with bd.Locations((sx * 64.0, sy * 54.0, -0.1)):
                    bd.Cylinder(
                        radius=8.0,
                        height=1.3,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )

        # 4) 4 colonnettes M3 de fermeture du couvercle (en retrait dans les coins arrondis)
        for bx, by in BOSS_POS:
            with bd.Locations((bx, by, FLOOR)):
                bd.Cylinder(
                    radius=BOSS_D / 2.0,
                    height=BASE_H - FLOOR,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                )
            with bd.Locations((bx, by, BASE_H - 16.0)):
                bd.Cylinder(
                    radius=1.35,
                    height=17.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

        # 5) Colonnettes M2,5 exactes — Raspberry Pi 1 Model B Rev 2
        for xp, yp in [(25.5, 18.0), (80.1, 43.6)]:
            wx, wy = pi_to_world(xp, yp)
            with bd.Locations((wx, wy, FLOOR)):
                bd.Cylinder(
                    radius=STANDOFF_D / 2.0,
                    height=STANDOFF_H,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                )
            with bd.Locations((wx, wy, FLOOR + 0.8)):
                bd.Cylinder(
                    radius=PILOT_M25_R,
                    height=STANDOFF_H + 0.5,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )
        for xp, yp in [(6.0, 46.0), (79.0, 6.0)]:
            wx, wy = pi_to_world(xp, yp)
            with bd.Locations((wx, wy, FLOOR)):
                bd.Cylinder(
                    radius=2.8,
                    height=STANDOFF_H,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                )

        # 6) 4 colonnettes M2,5 exactes — PCA9685 (55,88 × 19,05 mm)
        for sx in (-1, 1):
            for sy in (-1, 1):
                wx = PCA_CX + sx * (PCA_HOLE_W / 2.0)
                wy = PCA_CY + sy * (PCA_HOLE_L / 2.0)
                with bd.Locations((wx, wy, FLOOR)):
                    bd.Cylinder(
                        radius=STANDOFF_D / 2.0 - 0.3,
                        height=STANDOFF_H,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    )
                with bd.Locations((wx, wy, FLOOR + 0.8)):
                    bd.Cylinder(
                        radius=PILOT_M25_R,
                        height=STANDOFF_H + 0.5,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )

        # 7) Guides de maintien latéraux du mini UPS 1200 mAh (2 petites nervures basses)
        for side_x in (UPS_CX - UPS_W / 2.0 - 2.0, UPS_CX + UPS_W / 2.0 + 2.0):
            with bd.BuildSketch(bd.Plane.XY.offset(FLOOR)):
                with bd.Locations((side_x, UPS_CY)):
                    bd.Rectangle(2.4, 52.0)
            bd.extrude(amount=8.0)

        # 8) Glissières en U ("slots") imprimées pour insérer les 2 mini HP Ø 40 mm sans vis ni colle
        #    - Parois latérales verticales fusionnées dans la façade (jeu +0,4 mm -> largeur interne 40,8 mm)
        #    - Butée arrière ouverte au centre (largeur 18 mm) pour laisser sortir le câble et éventer l'arrière
        #    - 2 rails d'appui bas à Z = 9,0 mm pour centrer les HP exactement devant les grilles
        slot_clear = 0.4
        slot_back_y = SPK_Y_FRONT - SPK_DEPTH - slot_clear   # 54.9 mm
        slot_front_y = INNER_Y / 2.0 + 0.2                   # fusionné dans la paroi avant
        slot_len_y = slot_front_y - slot_back_y              # 23.1 mm
        slot_top_z = SPK_CZ + SPK_D / 2.0 - 3.0              # 46.0 mm (ouvert en haut pour glisser le HP)
        rib_t = 3.0
        for spk_x in SPK_XS:
            half_in = SPK_D / 2.0 + slot_clear               # 20.4 mm
            # Parois latérales gauche & droite prolongées jusqu'à l'arrière du rebord -> angle plein monolithique !
            side_y_min = slot_back_y - rib_t                 # 51.9 mm
            side_len_y = slot_front_y - side_y_min           # 26.1 mm
            for sx in (-1, 1):
                rx = spk_x + sx * (half_in + rib_t / 2.0)
                with bd.BuildSketch(bd.Plane.XY.offset(FLOOR)):
                    with bd.Locations((rx, side_y_min + side_len_y / 2.0)):
                        bd.Rectangle(rib_t, side_len_y)
                bd.extrude(amount=slot_top_z - FLOOR)
            # Rebord arrière gauche & droit fusionné sur toute la largeur du rail latéral (ouverture centrale 18 mm)
            flange_w = 11.4
            flange_tot_w = flange_w + rib_t                  # recouvre complètement le coin 3×3 mm
            for sx in (-1, 1):
                fx = spk_x + sx * (half_in + rib_t - flange_tot_w / 2.0)
                with bd.BuildSketch(bd.Plane.XY.offset(FLOOR)):
                    with bd.Locations((fx, slot_back_y - rib_t / 2.0)):
                        bd.Rectangle(flange_tot_w, rib_t)
                bd.extrude(amount=slot_top_z - FLOOR)
            # Berceau bas concave (arc R = 20,4 mm) épousant la courbure du HP Ø 40 mm
            # -> centre exactement le HP à Z = SPK_CZ (29,0 mm) devant sa grille acoustique !
            saddle_h = 15.0  # Z = 3..18 mm avant découpe cylindrique (berceau propre sans porte-à-faux)
            with bd.BuildSketch(bd.Plane.XY.offset(FLOOR)):
                with bd.Locations((spk_x, slot_back_y + slot_len_y / 2.0)):
                    bd.Rectangle(2.0 * half_in + 0.4, SPK_DEPTH - 2.0)
            bd.extrude(amount=saddle_h)
            with bd.Locations((spk_x, slot_back_y - 1.0, SPK_CZ)):
                bd.Cylinder(
                    radius=SPK_D / 2.0 + slot_clear,
                    height=slot_len_y + 2.0,
                    rotation=(-90, 0, 0),
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

        # 9) Double grille acoustique avant (+Y) centrée sur les 2 HP Ø 40 mm
        for spk_x in SPK_XS:
            for i in range(-3, 4):
                sx = spk_x + i * 5.0
                slot_h = 34.0 - abs(i) * 4.2
                with bd.BuildSketch(bd.Plane.XZ.offset(-INNER_Y / 2.0 + 1.0)):
                    with bd.Locations((sx, SPK_CZ)):
                        bd.SlotOverall(slot_h, 2.6, rotation=90)
                bd.extrude(amount=WALL + 4.0, dir=(0, +1, 0), mode=bd.Mode.SUBTRACT)

        # 10) Découpe arrière (-Y) : Ethernet RJ45 (X ∈ [-69..-53]) + 2× USB-A Pi (X ∈ [-45.5..-30.5])
        #     Centrée à X = -48.0, larg. 50 mm (X ∈ [-73..-23]), haut. 23 mm (Z ∈ [8..31]) :
        #     -> +4 mm libre à côté du RJ45 pour le clip du câble réseau, 1,8 mm plein avant la colonnette M3 !
        with bd.BuildSketch(bd.Plane.XZ.offset(INNER_Y / 2.0 - 1.0)):
            with bd.Locations((-48.0, 19.5)):
                bd.RectangleRounded(50.0, 23.0, radius=2.5)
        bd.extrude(amount=WALL + 4.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

        # 11) Trou rond arrière (-Y) pour embase DC 5.5×2.1 mm (1 seul câble d'alim externe !)
        with bd.Locations((DC_JACK_X, -INNER_Y / 2.0 + 1.0, DC_JACK_Z)):
            bd.Cylinder(
                radius=DC_JACK_R,
                height=WALL + 4.0,
                rotation=(90, 0, 0),
                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                mode=bd.Mode.SUBTRACT,
            )

        # 12) Fentes d'aération latérales (-X et +X) pour convection passive
        for side_dir in (-1, +1):
            x_off = side_dir * (INNER_X / 2.0 - 1.0)
            for i in range(6):
                vy = -42.0 + i * 16.0
                with bd.BuildSketch(bd.Plane.YZ.offset(x_off)):
                    with bd.Locations((vy, 28.0)):
                        bd.SlotOverall(24.0, 3.8, rotation=90)
                bd.extrude(amount=WALL + 4.0, dir=(side_dir, 0, 0), mode=bd.Mode.SUBTRACT)

        # 13) Petite fente d'aération arrière haute (évacuation chaleur au-dessus du UPS/PCA)
        for i in range(3):
            sx = 18.0 + i * 14.0
            with bd.BuildSketch(bd.Plane.XZ.offset(INNER_Y / 2.0 - 1.0)):
                with bd.Locations((sx, 40.0)):
                    bd.SlotOverall(16.0, 3.6, rotation=90)
            bd.extrude(amount=WALL + 4.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

    p = b.part
    p.label = "pod_nest_base"
    return p


def build_pod_lid() -> bd.Part:
    """
    Couvercle porteur du Lazy Susan 4" + berceau MG996R Pan intégré.
    En coordonnées assemblage : face supérieure à Z = Z_POD_TOP (64.0 mm),
    dessous de la plaque principale à Z = BASE_H (56.0 mm).
    """
    lip_x = INNER_X - 2.0 * LID_LIP_CLEAR
    lip_y = INNER_Y - 2.0 * LID_LIP_CLEAR
    lip_r = max(4.0, INNER_R - LID_LIP_CLEAR)

    # Berceau MG996R Pan suspendu sous le couvercle (arbre à X=0, Y=0, rot Z=180°)
    # Vérifié OpenCASCADE : MG_Pan rot180 s'étend de Y = -10.2 à Y = +30.5 (oreilles jusqu'à +37.4)
    servo_cy = ptm.SERVO_LEN / 2.0 - ptm.SERVO_SHAFT_OFFSET  # +10.7 mm
    cradle_w = ptm.SERVO_WID + 8.0      # 28.8 mm
    cradle_l = ptm.SERVO_LEN + 20.0     # 61.8 mm (place pour oreilles + passage câble)
    cradle_h = BASE_H - PAN_EAR_BOTTOM_Z + 1.0  # descente jusqu'à Z = 52.0 mm (4 mm sous BASE_H)
    ear_z_bottom = PAN_EAR_BOTTOM_Z     # 53.0 mm

    with bd.BuildPart() as lid:
        # 1) Plaque supérieure
        with bd.BuildSketch(bd.Plane.XY.offset(BASE_H)):
            bd.RectangleRounded(OUTER_X, OUTER_Y, radius=OUTER_R)
        bd.extrude(amount=LID_T)

        try:
            top_edges = lid.edges().filter_by(lambda e: abs(e.center().Z - Z_POD_TOP) < 0.05)
            bd.chamfer(top_edges, length=1.6)
        except Exception:
            pass

        # 2) Jupe interne d'alignement (laisse place libre autour des 4 colonnettes M3)
        with bd.BuildSketch(bd.Plane.XY.offset(BASE_H - LID_LIP_H)):
            bd.RectangleRounded(lip_x, lip_y, radius=lip_r)
            bd.RectangleRounded(lip_x - 4.4, lip_y - 4.4, radius=max(2.0, lip_r - 2.2), mode=bd.Mode.SUBTRACT)
        bd.extrude(amount=LID_LIP_H + 0.1)

        for bx, by in BOSS_POS:
            with bd.Locations((bx, by, BASE_H - LID_LIP_H - 0.5)):
                bd.Cylinder(
                    radius=BOSS_D / 2.0 + 1.5,
                    height=LID_LIP_H + 1.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

        # 3) Renfort épais sous le couvercle pour les oreilles du MG996R Pan (6,5 mm de matière sous les vis M3)
        cradle_bot_z = ear_z_bottom - 6.5   # 46.5 mm (au lieu de 50 mm : filet M3 plein et rigide)
        with bd.BuildSketch(bd.Plane.XY.offset(cradle_bot_z)):
            with bd.Locations((0.0, servo_cy)):
                bd.RectangleRounded(cradle_w, cradle_l, radius=4.0)
        bd.extrude(amount=BASE_H - cradle_bot_z + 0.2)

        # 4) Découpe traversante centrale pour insérer le MG996R Pan par le DESSUS (avant de visser le Lazy Susan !)
        with bd.BuildSketch(bd.Plane.XY.offset(cradle_bot_z - 1.0)):
            with bd.Locations((0.0, servo_cy)):
                bd.Rectangle(ptm.SERVO_WID, ptm.SERVO_LEN)
        bd.extrude(amount=(Z_POD_TOP - cradle_bot_z) + 3.0, mode=bd.Mode.SUBTRACT)

        # Encoche latérale (+X, vers le PCA9685) pour passer la fiche Dupont 3 broches lors de l'insertion
        # -> 100 % hors des 4 vis M3 d'oreilles !
        with bd.BuildSketch(bd.Plane.XY.offset(cradle_bot_z - 1.0)):
            with bd.Locations((ptm.SERVO_WID / 2.0 + 1.8, servo_cy + 8.0)):
                bd.Rectangle(4.5, 10.0)
        bd.extrude(amount=(Z_POD_TOP - cradle_bot_z) + 3.0, mode=bd.Mode.SUBTRACT)

        # Chambrage des oreilles du MG996R Pan (profondeur = jusqu'à ear_z_bottom)
        ear_recess_l = ptm.SERVO_EAR_HOLE_LEN + 8.5
        with bd.BuildSketch(bd.Plane.XY.offset(ear_z_bottom)):
            with bd.Locations((0.0, servo_cy)):
                bd.Rectangle(ptm.SERVO_WID, ear_recess_l)
        bd.extrude(amount=Z_POD_TOP - ear_z_bottom + 2.0, mode=bd.Mode.SUBTRACT)

        # 4 avant-trous M3 (profondeur 6 mm dans le renfort plein de 6,5 mm)
        for sx in (-1, 1):
            for sy in (-1, 1):
                hx = sx * (ptm.SERVO_EAR_HOLE_WID / 2.0)
                hy = servo_cy + sy * (ptm.SERVO_EAR_HOLE_LEN / 2.0)
                with bd.Locations((hx, hy, ear_z_bottom - 6.0)):
                    bd.Cylinder(
                        radius=1.35,
                        height=7.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )

        # 5) 4 trous oblongs radiaux pour fixer le Lazy Susan 4" (95 × 95 mm, entraxe 74..86 mm)
        ls_slots = ptm.make_ls_corner_slots(slot_depth=LID_T + 2.0, cbore_depth=0.0)
        ls_slots = ls_slots.translate((0.0, 0.0, BASE_H - 1.0))
        bd.add(ls_slots, mode=bd.Mode.SUBTRACT)

        # 6) Passage souple câbles tablette (micro-USB + audio 3,5 mm) côté -X du trou Ø54 mm du Lazy Susan
        #    (zone 100 % libre à gauche du berceau MG996R Pan : X ∈ [-23,75 ; -16,25], R_max = 25,2 < 27 mm)
        with bd.BuildSketch(bd.Plane.XY.offset(BASE_H - 1.0)):
            with bd.Locations((-20.0, 0.0)):
                bd.SlotOverall(18.0, 7.5, rotation=90)
        bd.extrude(amount=LID_T + 2.0, mode=bd.Mode.SUBTRACT)

        # 7) 4 trous M3 fraisés pour visser le couvercle sur le bac
        for bx, by in BOSS_POS:
            with bd.Locations((bx, by, BASE_H - 1.0)):
                bd.Cylinder(
                    radius=1.7,
                    height=LID_T + 2.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )
            with bd.Locations((bx, by, Z_POD_TOP - 2.2)):
                bd.Cylinder(
                    radius=3.2,
                    height=2.5,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

        # 8) Petits tampons anti-soulèvement sous le couvercle pour bloquer les 2 HP Ø 40 mm
        #    (jeu 0,4 mm au-dessus du HP -> zéro colle, zéro vibration, impression à plat sans support)
        spk_hold_z = SPK_CZ + SPK_D / 2.0 + 0.4   # 49.4 mm
        for spk_x in SPK_XS:
            with bd.BuildSketch(bd.Plane.XY.offset(spk_hold_z)):
                with bd.Locations((spk_x, SPK_Y_FRONT - SPK_DEPTH / 2.0)):
                    bd.RectangleRounded(12.0, 8.0, radius=2.0)
            bd.extrude(amount=BASE_H - spk_hold_z + 0.2)

    p = lid.part
    p.label = "pod_nest_couvercle"
    return p


def build_dummies() -> list[bd.Part]:
    """Gabarits de référence pour contrôle de collisions et rendu FreeCAD."""
    z0 = FLOOR + STANDOFF_H
    parts: list[bd.Part] = []

    # 1. Raspberry Pi 1 Model B Rev 2
    with bd.BuildPart() as pi:
        with bd.BuildSketch(bd.Plane.XY.offset(z0)):
            with bd.Locations((PI_X0 + PI_PCB_W / 2.0, PI_Y_TOP - PI_PCB_L / 2.0)):
                bd.RectangleRounded(PI_PCB_W, PI_PCB_L, radius=3.0)
        bd.extrude(amount=1.6)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PI_X0 + 9.0, PI_Y_TOP - PI_PCB_L + 10.0)):
                bd.Rectangle(16.0, 21.0)
        bd.extrude(amount=14.0)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PI_X0 + 32.0, PI_Y_TOP - PI_PCB_L + 9.0)):
                bd.Rectangle(15.0, 18.0)
        bd.extrude(amount=16.0)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PI_X0 + PI_PCB_W - 4.0, PI_Y_TOP - 19.0)):
                bd.Rectangle(5.0, 33.0)
        bd.extrude(amount=8.5)
    pi.part.label = "ref_raspberry_pi_1B_rev2"
    parts.append(pi.part)

    # 2. PCA9685 16 canaux
    with bd.BuildPart() as pca:
        with bd.BuildSketch(bd.Plane.XY.offset(z0)):
            with bd.Locations((PCA_CX, PCA_CY)):
                bd.Rectangle(PCA_W, PCA_L)
        bd.extrude(amount=1.6)
        with bd.Locations((PCA_CX - 3.0, PCA_CY - 22.0, z0 + 1.6)):
            bd.Cylinder(radius=5.0, height=16.0, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PCA_CX, PCA_CY + 24.0)):
                bd.Rectangle(14.0, 9.0)
        bd.extrude(amount=10.0)
    pca.part.label = "ref_pca9685_16ch"
    parts.append(pca.part)

    # 3. Mini UPS 5 V / 2 A 1200 mAh (B0HNS3CTXL : 98 × 28 × 28 mm exacts)
    ups = bd.Box(UPS_W, UPS_L, UPS_H).translate((UPS_CX, UPS_CY, FLOOR + UPS_H / 2.0))
    ups.label = "ref_mini_ups_1200mAh_98x28x28"
    parts.append(ups)

    # 4. Paire de mini HP GELRHONR Ø 40 mm (lot de 2 stéréo, profondeur estimée 22 mm)
    for idx, spk_x in enumerate(SPK_XS):
        side = "gauche" if idx == 0 else "droit"
        spk = (
            bd.Cylinder(
                radius=SPK_D / 2.0,
                height=SPK_DEPTH,
                rotation=(90, 0, 0),
                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
            )
            .translate((spk_x, SPK_Y_FRONT, SPK_CZ))
        )
        spk.label = f"ref_gelrhonr_speaker_40mm_{side}"
        parts.append(spk)

    # 5. 2× WAGO 221-415
    wago_l = bd.Box(WAGO_L, WAGO_W, WAGO_H).translate((WAGO_LX, WAGO_Y, FLOOR + WAGO_H / 2.0))
    wago_l.label = "ref_wago_221_415_plus5v"
    wago_r = bd.Box(WAGO_L, WAGO_W, WAGO_H).translate((WAGO_RX, WAGO_Y, FLOOR + WAGO_H / 2.0))
    wago_r.label = "ref_wago_221_415_gnd"
    parts.extend([wago_l, wago_r])

    # 6. Lazy Susan CARRÉ 4" (ZTEOFO 95 × 95 × 8 mm, ouverture centrale Ø 54 mm, 4 trous de coin 80 × 80 mm)
    with bd.BuildPart() as ls_bp:
        with bd.BuildSketch(bd.Plane.XY.offset(Z_POD_TOP)):
            bd.RectangleRounded(ptm.LS_OUTER, ptm.LS_OUTER, radius=3.0)
            bd.Circle(ptm.LS_INNER_HOLE / 2.0, mode=bd.Mode.SUBTRACT)
            for sx in (-1, 1):
                for sy in (-1, 1):
                    with bd.Locations((sx * 40.0, sy * 40.0)):
                        bd.Circle(2.3, mode=bd.Mode.SUBTRACT)
        bd.extrude(amount=ptm.LS_HEIGHT)
    ls = ls_bp.part
    ls.label = "ref_lazy_susan_4po"
    parts.append(ls)

    # 7. MG996R Pan (tourné 180°, suspendu au couvercle)
    mg_pan = ptm.build_mg996r_dummy().rotate(bd.Axis.Z, 180).translate((0, 0, PAN_SERVO_BOTTOM_Z))
    mg_pan.label = "ref_MG996R_pan"
    parts.append(mg_pan)

    # 8. Dongle Wi-Fi USB aligné pile sur le bloc 2× USB-A (X = PI_X0 + 32.0 = -38.0 mm) + antenne verticale
    wifi_x = PI_X0 + 32.0
    dongle = bd.Box(14.0, 40.0, 7.0).translate((wifi_x, -OUTER_Y / 2.0 - 20.0, z0 + 9.0))
    ant = bd.Cylinder(
        radius=5.0,
        height=86.0,
        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
    ).translate((wifi_x, -OUTER_Y / 2.0 - 40.0, z0 + 9.0))
    wifi = dongle + ant
    wifi.label = "ref_wifi_dongle_antenne"
    parts.append(wifi)

    return parts


def export_part(part: bd.Part, name: str) -> None:
    stl_path = OUT_DIR / f"{name}.stl"
    step_path = OUT_DIR / f"{name}.step"
    bd.export_stl(part, str(stl_path), tolerance=0.05, angular_tolerance=0.1)
    bd.export_step(part, str(step_path))
    bb = part.bounding_box()
    print(
        f"[OK] {name}: vol={part.volume / 1000.0:.1f} cm^3  "
        f"BB=({bb.size.X:.1f} x {bb.size.Y:.1f} x {bb.size.Z:.1f} mm)  "
        f"-> {stl_path.name} ({stl_path.stat().st_size // 1024} Ko)"
    )


def overlap_vol(a: bd.Part, b: bd.Part) -> float:
    inter = a & b
    if not inter:
        return 0.0
    return float(sum(s.volume for s in inter.solids()))


def main() -> None:
    print("Building pod_nest_base...")
    base = build_pod_base()
    export_part(base, "pod_nest_base")

    print("Building pod_nest_couvercle...")
    lid_asm = build_pod_lid()
    # Export impression : retourné à plat (dessus du couvercle sur Z=0, zéro support)
    lid_print = lid_asm.rotate(bd.Axis.X, 180)
    bb_l = lid_print.bounding_box()
    lid_print = lid_print.translate((0, 0, -bb_l.min.Z))
    export_part(lid_print, "pod_nest_couvercle")

    # Réutiliser la tête validée (piece2, MG996R Tilt, piece3, Dell Venue 8 Pro)
    p2 = ptm.build_piece2_plateau_bras().translate((0, 0, Z_LS_TOP))
    p2.label = "piece2_plateau_bras"
    p3 = ptm.build_piece3_support_ulanzi().translate((0, ptm.TILT_Y, Z_LS_TOP + ptm.TILT_Z_LOCAL))
    p3.label = "piece3_support_ulanzi"
    mg_tilt = (
        ptm.build_mg996r_dummy()
        .rotate(bd.Axis.Y, 90)
        .translate((ptm.TILT_POCKET_BACK_X, ptm.TILT_Y, Z_LS_TOP + ptm.TILT_Z_LOCAL))
    )
    mg_tilt.label = "ref_MG996R_tilt"
    tablet = bd.Box(ptm.TABLET_W, ptm.TABLET_T, ptm.TABLET_H).translate(
        (0, ptm.TILT_Y + ptm.TILT_BACK_CLEAR + ptm.ULANZI_BACK_THICK + ptm.TABLET_T / 2.0, Z_LS_TOP + ptm.TILT_Z_LOCAL)
    )
    tablet.label = "ref_dell_venue_8_pro"

    dummies = build_dummies()
    by_label = {d.label: d for d in dummies}

    # Vérifications strictes de collisions OpenCASCADE
    checks = [
        ("Base vs Couvercle", base, lid_asm),
        ("Base vs Pi 1B", base, by_label["ref_raspberry_pi_1B_rev2"]),
        ("Base vs PCA9685", base, by_label["ref_pca9685_16ch"]),
        ("Base vs Mini UPS", base, by_label["ref_mini_ups_1200mAh_98x28x28"]),
        ("Base vs Speaker L", base, by_label["ref_gelrhonr_speaker_40mm_gauche"]),
        ("Base vs Speaker R", base, by_label["ref_gelrhonr_speaker_40mm_droit"]),
        ("Base vs MG_Pan", base, by_label["ref_MG996R_pan"]),
        ("Lid vs MG_Pan", lid_asm, by_label["ref_MG996R_pan"]),
        ("Lid vs Speaker L", lid_asm, by_label["ref_gelrhonr_speaker_40mm_gauche"]),
        ("Lid vs Speaker R", lid_asm, by_label["ref_gelrhonr_speaker_40mm_droit"]),
        ("Pi 1B vs MG_Pan", by_label["ref_raspberry_pi_1B_rev2"], by_label["ref_MG996R_pan"]),
        ("PCA9685 vs MG_Pan", by_label["ref_pca9685_16ch"], by_label["ref_MG996R_pan"]),
        ("PCA9685 vs Mini UPS", by_label["ref_pca9685_16ch"], by_label["ref_mini_ups_1200mAh_98x28x28"]),
        ("Pi 1B vs Speaker L", by_label["ref_raspberry_pi_1B_rev2"], by_label["ref_gelrhonr_speaker_40mm_gauche"]),
        ("MG_Pan vs Speaker L", by_label["ref_MG996R_pan"], by_label["ref_gelrhonr_speaker_40mm_gauche"]),
        ("MG_Pan vs Speaker R", by_label["ref_MG996R_pan"], by_label["ref_gelrhonr_speaker_40mm_droit"]),
        ("WAGO_L vs Speaker L", by_label["ref_wago_221_415_plus5v"], by_label["ref_gelrhonr_speaker_40mm_gauche"]),
        ("WAGO_R vs Speaker R", by_label["ref_wago_221_415_gnd"], by_label["ref_gelrhonr_speaker_40mm_droit"]),
        ("WAGO_L vs Pi 1B", by_label["ref_wago_221_415_plus5v"], by_label["ref_raspberry_pi_1B_rev2"]),
        ("WAGO_R vs UPS", by_label["ref_wago_221_415_gnd"], by_label["ref_mini_ups_1200mAh_98x28x28"]),
        ("WAGO_R vs PCA9685", by_label["ref_wago_221_415_gnd"], by_label["ref_pca9685_16ch"]),
        ("Tablette vs Pod(yaw=0)", tablet, lid_asm),
        ("Piece2 vs Pod(yaw=0)", p2, lid_asm),
    ]
    any_fail = False
    for label, a, b in checks:
        vol = overlap_vol(a, b)
        status = "OK" if vol < 0.05 else "COLLISION"
        if status != "OK":
            any_fail = True
        print(f"OVERLAP {label:24s}: {vol:7.2f} mm^3  [{status}]")

    # Test balayage tablette Yaw ±90° / Pitch -45°..+45°
    min_tab_gap = 999.0
    for yaw in (-90, -45, 0, 45, 90):
        for pitch in (-45, 0, 45):
            # centre tablette autour axe Tilt
            t_local = bd.Box(ptm.TABLET_W, ptm.TABLET_T, ptm.TABLET_H).translate(
                (0, ptm.TILT_BACK_CLEAR + ptm.ULANZI_BACK_THICK + ptm.TABLET_T / 2.0, 0)
            )
            t_rot = t_local.rotate(bd.Axis.X, pitch).translate((0, ptm.TILT_Y, Z_LS_TOP + ptm.TILT_Z_LOCAL)).rotate(bd.Axis.Z, yaw)
            bb = t_rot.bounding_box()
            gap = bb.min.Z - Z_POD_TOP
            if gap < min_tab_gap:
                min_tab_gap = gap
    print(f"[CHECK Yaw +-90 / Pitch +-45] Min tablet Z above pod top ({Z_POD_TOP:.1f} mm): {min_tab_gap:.1f} mm margin")

    # Organisation claire en groupes hiérarchiques pour FreeCAD
    grp_base = bd.Compound(label="1_IMPRESSION_BASE", children=[base, lid_asm])
    grp_tete = bd.Compound(label="2_IMPRESSION_TETE", children=[p2, p3])
    grp_meca = bd.Compound(
        label="3_MECANIQUE",
        children=[by_label["ref_lazy_susan_4po"], by_label["ref_MG996R_pan"], mg_tilt],
    )
    grp_elec = bd.Compound(
        label="4_ELECTRONIQUE_NON_IMPRIMEE",
        children=[
            by_label["ref_raspberry_pi_1B_rev2"],
            by_label["ref_pca9685_16ch"],
            by_label["ref_mini_ups_1200mAh_98x28x28"],
            by_label["ref_gelrhonr_speaker_40mm_gauche"],
            by_label["ref_gelrhonr_speaker_40mm_droit"],
            by_label["ref_wago_221_415_plus5v"],
            by_label["ref_wago_221_415_gnd"],
            by_label["ref_wifi_dongle_antenne"],
            tablet,
        ],
    )
    asm = bd.Compound(label="Pod_Nest_PanTilt_v2", children=[grp_base, grp_tete, grp_meca, grp_elec])
    asm_path = OUT_DIR / "pod_nest_assemblage.step"
    bd.export_step(asm, str(asm_path))
    print(f"[OK] pod_nest_assemblage.step exported ({asm_path.stat().st_size // 1024} Ko)")

    if any_fail:
        sys.exit(2)


if __name__ == "__main__":
    main()
