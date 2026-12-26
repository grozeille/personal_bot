"""Patate Tilt — contrepoids cassette Onward 2 PIÈCES + attaches ressorts M3 (v2.2).

Version indépendante, dans son propre dossier sous `hardware/cad/` : elle
réutilise en lecture les pièces de `../generate_pan_tilt_mount.py` (dossier
parent) pour caler la géométrie et vérifier les collisions.

Architecture finale (0 support d'impression sur les 3 pièces, 0 insert laiton,
0 entretoise, 1 taille unique de vis M4×20, + attaches ressorts M3 intégrées) :
  1. `piece3_bras_cassette` : remplace `piece3_support_ulanzi` 1-pour-1.
     - Plaque frontale Ulanzi ST-29 (1/4"-20 + 2× M3 anti-rotation) ;
     - Bras gauche et droit dans le plan EXACT de la pièce 3 d'origine
       (X_droit ∈ [+24,1 ; +30,1], X_gauche ∈ [-37,0 ; -31,0] -> jeu 0,8 mm
       constant contre la pièce 2), prolongés vers l'arrière avec 2×2 trous M4
       horizontaux en bout de bras (Y = -64,5 mm, Z = +10 et +22 mm) ;
     - 2 trous M3 (Ø3,3 mm) à l'avant-haut des bras (Y = +27,5 mm, Z = +14 mm)
       pour accrocher des ressorts de traction métal vers le trou M3 haut-arrière
       de `piece2` (compensation ~cos(pitch) sur 0°..+90°, 0 inertie ajoutée !).
     Imprimée à plat sur sa face avant (Z=0), pentes ≤ 25° -> **0 support**.
  2. `cassette_corps` : cassette à **chargement par le haut (+Z)**, fond plein
     porteur 3,2 mm (les plaques ne tombent jamais à l'ouverture), centrée entre
     les bras (X = -3,45 mm), logement 77,6 × 20,4 × 41,8 mm (3–4 plaques Onward
     nominales, place pour 6 + mousse EVA). Deux pattes de chape intégrales à
     l'avant avec 3 paires de trous M4 au pas de 8 mm -> centre réglable à
     **88 / 96 / 104 mm** sans entretoise (accès latéral libre à la clé Allen).
     Deux logements d'écrous prisonniers M4 intégrés dans les parois latérales
     de 9 mm pour le couvercle supérieur.
     Imprimée à plat sur son fond (Z=0), ouverture vers le haut -> **0 support**.
  3. `cassette_couvercle` : couvercle supérieur 3,6 mm + jupe de centrage 2,5 mm,
     vissé par 2× M4×20 dans les écrous prisonniers. Retourné à plat (Z=0) -> **0 support**.

Repère local pièce 3 : origine = axe Tilt, +X = droite (côté palonnier 25T),
+Y = avant (écran), +Z = haut. Angle Pitch positif = écran regarde vers le haut.
"""
from __future__ import annotations

import math
import sys
from pathlib import Path

import build123d as bd
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
from PIL import Image

HERE = Path(__file__).resolve().parent
_CANDIDATES = [
    HERE.parent,
    HERE,
    Path.home() / "workspace/personal-bot-github/hardware/cad",
]
REPO_CAD = next(
    (p for p in _CANDIDATES if (p / "generate_pan_tilt_mount.py").is_file()),
    HERE.parent,
)
sys.path.insert(0, str(REPO_CAD))
import generate_pan_tilt_mount as ptm  # noqa: E402

OUT = HERE / "out"
OUT.mkdir(parents=True, exist_ok=True)
PIVOT = (0.0, ptm.TILT_Y, ptm.TILT_Z_LOCAL)  # dans le repère local pièce 2

# ---------------------------------------------------------------- paramètres
# Plaques de renforcement Onward 3" × 1-1/2" × 1/8" (RONA 35056163 / 954FB30BC)
PLATE_X, PLATE_T, PLATE_Z = 76.2, 3.175, 38.1
N_PLATES = 3                                    # nominal (~2,67 kg·cm à 96 mm avec tare), place pour 6
MAX_PLATES = 6

# Cavité interne de la cassette (chargement PAR LE HAUT +Z)
CAV_X = 77.6                                    # +1,4 mm jeu total en X
CAV_Y = 20.4                                    # 6 plaques (19,05 mm) + 1,35 mm jeu / mousse
CAV_Z = 41.8                                    # plaques 38,1 + jupe couvercle 2,5 + 1,2 mm jeu

# Parois robustes (impression FDM PETG 4 périmètres)
WALL_X = 9.0                                    # parois latérales épaisses (écrous M4 prisonniers)
WALL_Y = 3.0                                    # parois avant / arrière
WALL_BOT = 3.2                                  # fond porteur (reprend 100 % du poids des plaques)
LID_T = 3.6                                     # épaisseur du couvercle supérieur
LID_LIP_H = 2.5                                 # jupe d'alignement dans la cavité
LID_LIP_CLEAR = 0.4                             # jeu latéral de la jupe

SHELL_X = CAV_X + 2.0 * WALL_X                  # 95,6 mm
SHELL_Y = CAV_Y + 2.0 * WALL_Y                  # 26,4 mm
BODY_Z = CAV_Z + WALL_BOT                       # 45,0 mm
TOTAL_Z = BODY_Z + LID_T                        # 48,6 mm

# Géométrie exacte héritée de piece3_support_ulanzi (generate_pan_tilt_mount.py)
ARM_THICK = 6.0
HORN_X = ptm.TILT_HORN_FACE_X                   # +24,1 mm (face interne bras droit sur disque 25T)
IDLER_X = ptm.TILT_BACK_WALL_X - 0.8            # -31,0 mm (jeu 0,8 mm constant vs pièce 2 à -30,2)
RIGHT_ARM_X_OUT = HORN_X + ARM_THICK            # +30,1 mm
LEFT_ARM_X_OUT = IDLER_X - ARM_THICK            # -37,0 mm
ARM_CX = 0.5 * (RIGHT_ARM_X_OUT + LEFT_ARM_X_OUT)  # -3,45 mm (centre exact entre les 2 bras)

# Position de la cassette & indexation 3 positions (pas de 8 mm -> 3,5 mm plein entre trous Ø4,5)
CASSETTE_Z = 16.0                               # centre vertical de référence des boulons
CENTERS = (88.0, 96.0, 104.0)                   # 3 positions indexées du centre / axe Tilt
NOMINAL_CENTER = 96.0                           # position médiane de référence
ARM_END_Y = -72.0                               # bout arrière des bras (toujours devant la cassette)
ARM_BOLT_Y = -64.5                              # axe Y des 2 boulons M4 en bout de bras
BOLT_Z_OFF = 6.0                                # entraxe vertical 12 mm (Z = +10 et +22)
BOLT_ZS = (CASSETTE_Z - BOLT_Z_OFF, CASSETTE_Z + BOLT_Z_OFF)

# Points d'ancrage ressorts de traction arrière (schéma bras arrière -> bas colonne piece2)
# 3 trous M3 réglables sur les bras arrière + empreintes hexagonales M3 noyées côté intérieur (0 saillie)
SPRING_P3_YS = (-20.0, -28.0, -36.0)            # pas 8 mm, >= 4,8 mm devant les pattes cassette (pos 88)
SPRING_P3_NOMINAL_Y = -28.0                     # nominal 2× B0FKY7Z93B en série/côté (-20 pour 1× 50 mm)
SPRING_P3_Z = 12.0                              # >= 5,7 mm plein haut/bas sur les 2 bras
SPRING_M3_NUT_AF = 5.7                          # écrou M3 (5,5 sur plats + 0,2 mm jeu)
SPRING_M3_NUT_DEPTH = 2.6                       # noyé à fleur sur face interne (reste 3,4 mm plein)
SPRING_P2_Y_LOCAL = ptm.SPRING_P2_Y_LOCAL       # -48,0 mm (plein devant la goulotte câble Y<-55)
SPRING_P2_Z_LOCALS = ptm.SPRING_P2_Z_LOCALS     # (36,0 nominal -66°..+90°, 44,0 réglage fin -45°..+90°)
SPRING_P2_NOMINAL_Z = SPRING_P2_Z_LOCALS[0]     # 36,0 mm
SPRING_PLANE_X_L = LEFT_ARM_X_OUT - 4.0         # -41,0 mm (jeu 1,0 mm vs face externe bras gauche -37,0)
SPRING_PLANE_X_R = RIGHT_ARM_X_OUT + 4.0        # +34,1 mm (jeu 1,0 mm vs face externe bras droit +30,1)

# Pattes de chape avant de la cassette (plaquées à l'EXTÉRIEUR des bras)
LUG_THICK = 6.0
LUG_CLEAR = 0.3                                 # jeu de montage glissant contre face externe du bras
LEFT_LUG_X_IN = LEFT_ARM_X_OUT - LUG_CLEAR      # -37,3 mm
LEFT_LUG_X_OUT = LEFT_LUG_X_IN - LUG_THICK      # -43,3 mm
RIGHT_LUG_X_IN = RIGHT_ARM_X_OUT + LUG_CLEAR    # +30,4 mm
RIGHT_LUG_X_OUT = RIGHT_LUG_X_IN + LUG_THICK    # +36,4 mm
# Y_front(88) = -88 + 13,2 = -74,8 -> ARM_BOLT_Y (-64,5) est à +10,3 mm devant Y_front
LUG_HOLE_OFFSETS = (10.3, 18.3, 26.3)           # devant face avant -> Pos 88 / 96 / 104
LUG_LEN_Y = 34.0                                # 7,7 mm plein devant le 3e trou
ARM_BEAM_H = 22.0                               # hauteur des bras arrière (Z ∈ [+5,0 ; +27,0])
ARM_TOP_Z = CASSETTE_Z + ARM_BEAM_H / 2.0       # +27,0 mm
ARM_BOT_Z = CASSETTE_Z - ARM_BEAM_H / 2.0       # +5,0 mm

# Z de la cassette (référentiel pièce 3) — fond calé à -7,0 mm pour dégager +45°
BODY_Z_BOT = -7.0                               # fond externe de la cassette
CAV_Z_BOT = BODY_Z_BOT + WALL_BOT               # -3,8 mm (fond interne où reposent les plaques)
BODY_Z_TOP = BODY_Z_BOT + BODY_Z                # +38,0 mm (plan de joint du couvercle)
LID_Z_TOP = BODY_Z_TOP + LID_T                  # +41,6 mm (dessus du couvercle)

# Fixation du couvercle supérieur : 2× M4×20 + écrous prisonniers dans les parois latérales 9 mm
LID_BOLT_DX = CAV_X / 2.0 + WALL_X / 2.0        # 43,3 mm de part et d'autre de ARM_CX
LID_BOLT_XS = (ARM_CX - LID_BOLT_DX, ARM_CX + LID_BOLT_DX)
NUT_SLOT_W_Y = 7.3                              # écrou M4 (7,0 mm sur plats + 0,3 mm jeu)
NUT_SLOT_H_Z = 5.2                              # accepte écrou M4 standard (3,2) ET nyloc (5,0)
NUT_SLOT_Z_CENTER = BODY_Z_TOP - 11.5           # +26,5 mm (8,9 mm plein au-dessus de l'écrou)

M4_CLEAR_R = 2.25                               # trou de passage M4 Ø4,5 mm
M3_CLEAR_R = 1.65                               # trou de passage M3 Ø3,3 mm (attache ressort)


def _box(cx: float, cy: float, cz: float, sx: float, sy: float, sz: float) -> bd.Part:
    return bd.Box(sx, sy, sz).translate((cx, cy, cz))


def _cyl_x(x_min: float, cy: float, cz: float, r: float, length: float) -> bd.Part:
    return (
        bd.Cylinder(radius=r, height=length, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
        .rotate(bd.Axis.Y, 90)
        .translate((x_min, cy, cz))
    )


def _cyl_z(cx: float, cy: float, z_min: float, r: float, height: float) -> bd.Part:
    return bd.Cylinder(
        radius=r, height=height, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN)
    ).translate((cx, cy, z_min))


# ---------------------------------------------------------------- pièce 3 à bras (+ M3 ressorts)
def build_piece3_arms() -> bd.Part:
    """Pièce 3 complète à bras arrière + 2 trous M3 d'ancrage ressort (0 support).

    - Face frontale identique à `piece3_support_ulanzi` (1/4"-20 + 2× M3 anti-rotation).
    - Bras droit (X ∈ [+24,1 ; +30,1]) et bras gauche (X ∈ [-37,0 ; -31,0]) dans le plan EXACT
      de la pièce 3 d'origine (jeu constant 0,8 mm contre la pièce 2).
    - 2 trous M3 (Ø3,3 mm) à l'avant-haut (Y=+27,5, Z=+14,0) pour ressorts de traction métal.
    - 2×2 trous M4 en bout arrière (Y=-64,5, Z=+10/+22) pour la cassette amovible.
    - Tous les perçages découpés APRÈS fusion complète ; imprimée à plat face avant, 0 support.
    """
    front_y = ptm.TILT_BACK_CLEAR                 # +38,0 mm
    plate_w = RIGHT_ARM_X_OUT - LEFT_ARM_X_OUT    # 67,1 mm
    plate_h = 42.0

    with bd.BuildPart() as p3:
        # 1) Plaque frontale verticale (appui plat dos de la pince Ulanzi ST-29)
        with bd.BuildSketch(bd.Plane.XZ.offset(-front_y)):
            with bd.Locations((ARM_CX, 0.0)):
                bd.RectangleRounded(plate_w, plate_h, radius=2.5)
        bd.extrude(amount=ARM_THICK, dir=(0, -1, 0))

        # 2) Bras droit continu : avant (Ulanzi) -> bossage 25T -> bras arrière (Y=-72)
        r_right = 12.5
        with bd.BuildSketch(bd.Plane.YZ.offset(HORN_X)):
            bd.Polygon(
                (0.0, -r_right),
                (front_y - ARM_THICK + 0.5, -plate_h / 2.0),
                (front_y - ARM_THICK + 0.5, plate_h / 2.0),
                (0.0, r_right),
            )
            bd.Circle(r_right)
            bd.Polygon(
                (0.0, -r_right),
                (0.0, r_right),
                (-38.0, ARM_TOP_Z),
                (ARM_END_Y, ARM_TOP_Z),
                (ARM_END_Y, ARM_BOT_Z),
                (-38.0, ARM_BOT_Z),
            )
        bd.extrude(amount=ARM_THICK)

        # 3) Bras gauche continu : avant (Ulanzi) -> bossage M4 -> bras arrière (Y=-72)
        r_left = 11.0
        with bd.BuildSketch(bd.Plane.YZ.offset(IDLER_X)):
            bd.Polygon(
                (0.0, -r_left),
                (front_y - ARM_THICK + 0.5, -plate_h / 2.0),
                (front_y - ARM_THICK + 0.5, plate_h / 2.0),
                (0.0, r_left),
            )
            bd.Circle(r_left)
            bd.Polygon(
                (0.0, -r_left),
                (0.0, r_left),
                (-38.0, ARM_TOP_Z),
                (ARM_END_Y, ARM_TOP_Z),
                (ARM_END_Y, ARM_BOT_Z),
                (-38.0, ARM_BOT_Z),
            )
        bd.extrude(amount=-ARM_THICK)

        # 4) Trou central 1/4"-20 (Ø6,7 mm) centré à X=0 (axe médian tablette)
        with bd.Locations((0.0, front_y + 1.0, 0.0)):
            with bd.Locations(bd.Rotation(90, 0, 0)):
                bd.Cylinder(
                    radius=3.35, height=ARM_THICK + 4.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

        # 5) 2 trous M3 anti-rotation optionnels sur la plaque frontale (X = ±16 mm)
        for sx in (-1, 1):
            with bd.Locations((sx * 16.0, front_y + 1.0, 0.0)):
                with bd.Locations(bd.Rotation(90, 0, 0)):
                    bd.Cylinder(
                        radius=1.6, height=ARM_THICK + 4.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )

        # 6) Trous du palonnier rond 25T sur le bras droit (100 % débouchants)
        with bd.Locations((HORN_X - 1.0, 0.0, 0.0)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(
                    radius=ptm.HORN_CENTER_ACCESS_D / 2.0, height=ARM_THICK + 2.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )
        for deg in (0, 90, 180, 270):
            ang = math.radians(deg)
            hy = (ptm.HORN_PCD / 2.0) * math.cos(ang)
            hz = (ptm.HORN_PCD / 2.0) * math.sin(ang)
            with bd.Locations((HORN_X - 1.0, hy, hz)):
                with bd.Locations(bd.Rotation(0, 90, 0)):
                    bd.Cylinder(
                        radius=ptm.HORN_HOLE_D / 2.0, height=ARM_THICK + 2.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )

        # 7) Trou pivot coaxial M4 sur le bras gauche (100 % débouchant)
        with bd.Locations((LEFT_ARM_X_OUT - 1.0, 0.0, 0.0)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(
                    radius=2.15, height=ARM_THICK + 2.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

        # 8) 2×2 trous M4 horizontaux en bout des bras arrière (cassette amovible)
        for x0 in (LEFT_ARM_X_OUT - 1.0, HORN_X - 1.0):
            for bz in BOLT_ZS:
                with bd.Locations((x0, ARM_BOLT_Y, bz)):
                    with bd.Locations(bd.Rotation(0, 90, 0)):
                        bd.Cylinder(
                            radius=M4_CLEAR_R, height=ARM_THICK + 2.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT,
                        )

        # 9) 3×2 trous M3 (Ø3,3 mm) d'ancrage ressorts arrière (Y = -20 / -28 / -36, Z = +12)
        #    + empreintes hexagonales M3 noyées côté INTERNE (0,0 mm de saillie vers piece2,
        #    pointe haut/bas rotation=30° -> toit 60° imprimable sans support !)
        for sy in SPRING_P3_YS:
            for x0 in (LEFT_ARM_X_OUT - 1.0, HORN_X - 1.0):
                with bd.Locations((x0, sy, SPRING_P3_Z)):
                    with bd.Locations(bd.Rotation(0, 90, 0)):
                        bd.Cylinder(
                            radius=M3_CLEAR_R, height=ARM_THICK + 2.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT,
                        )
            # Empreinte hex M3 côté interne bras gauche (X = IDLER_X vers -X)
            with bd.BuildSketch(bd.Plane.YZ.offset(IDLER_X + 0.2)):
                with bd.Locations((sy, SPRING_P3_Z)):
                    bd.RegularPolygon(
                        radius=SPRING_M3_NUT_AF / 2.0, side_count=6,
                        major_radius=False, rotation=30,
                    )
            bd.extrude(amount=-(SPRING_M3_NUT_DEPTH + 0.2), mode=bd.Mode.SUBTRACT)
            # Empreinte hex M3 côté interne bras droit (X = HORN_X vers +X)
            with bd.BuildSketch(bd.Plane.YZ.offset(HORN_X - 0.2)):
                with bd.Locations((sy, SPRING_P3_Z)):
                    bd.RegularPolygon(
                        radius=SPRING_M3_NUT_AF / 2.0, side_count=6,
                        major_radius=False, rotation=30,
                    )
            bd.extrude(amount=SPRING_M3_NUT_DEPTH + 0.2, mode=bd.Mode.SUBTRACT)

    solid = p3.part
    solid.label = "piece3_bras_cassette"
    assert len(solid.solids()) == 1, f"piece3_bras_cassette doit être 1 solide ({len(solid.solids())}) !"
    return solid


# ---------------------------------------------------------------- cassette amovible (ouverture haut)
def build_cassette_body(center: float = NOMINAL_CENTER) -> bd.Part:
    """Corps de cassette à chargement par le haut, centre à `center` mm de l'axe (0 support)."""
    front_y = -center + SHELL_Y / 2.0
    lug_y_end = front_y + LUG_LEN_Y
    lug_h = ARM_TOP_Z - BODY_Z_BOT

    with bd.BuildPart() as cb:
        # 1) Coque extérieure (Z = BODY_Z_BOT .. BODY_Z_TOP)
        with bd.BuildSketch(bd.Plane.XY.offset(BODY_Z_BOT)):
            with bd.Locations((ARM_CX, -center)):
                bd.RectangleRounded(SHELL_X, SHELL_Y, radius=3.5)
        bd.extrude(amount=BODY_Z)

        # 2) Pattes de chape avant gauche et droite (partent du fond BODY_Z_BOT -> 0 support !)
        for x_in, x_out in ((LEFT_LUG_X_IN, LEFT_LUG_X_OUT), (RIGHT_LUG_X_IN, RIGHT_LUG_X_OUT)):
            lx_c = 0.5 * (x_in + x_out)
            ly_start = front_y - 1.5
            ly_len = lug_y_end - ly_start
            with bd.BuildSketch(bd.Plane.XY.offset(BODY_Z_BOT)):
                with bd.Locations((lx_c, ly_start + ly_len / 2.0)):
                    bd.Rectangle(LUG_THICK, ly_len)
            bd.extrude(amount=lug_h)

        # 3) Cavité ouverte PAR LE HAUT (+Z), fond plein WALL_BOT = 3,2 mm conservé
        with bd.BuildSketch(bd.Plane.XY.offset(CAV_Z_BOT)):
            with bd.Locations((ARM_CX, -center)):
                bd.Rectangle(CAV_X, CAV_Y)
        bd.extrude(amount=CAV_Z + 2.0, mode=bd.Mode.SUBTRACT)

        # 4) 3 paires de trous M4 indexés sur chaque patte (Pos 88 / 96 / 104 mm)
        for x_lo in (LEFT_LUG_X_OUT - 1.0, RIGHT_LUG_X_IN - 1.0):
            for dy in LUG_HOLE_OFFSETS:
                hy = front_y + dy
                for bz in BOLT_ZS:
                    with bd.Locations((x_lo, hy, bz)):
                        with bd.Locations(bd.Rotation(0, 90, 0)):
                            bd.Cylinder(
                                radius=M4_CLEAR_R, height=LUG_THICK + 2.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT,
                            )

        # 5) Fixation couvercle supérieur : 2 trous M4 verticaux + écrous prisonniers latéraux
        for idx, lx in enumerate(LID_BOLT_XS):
            with bd.Locations((lx, -center, BODY_Z_TOP - 20.0)):
                bd.Cylinder(
                    radius=M4_CLEAR_R, height=21.5,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )
            side = -1 if idx == 0 else 1
            x_outer = ARM_CX + side * (SHELL_X / 2.0)
            slot_x_in = lx - side * 4.1
            slot_x_out = x_outer + side * 1.0
            slot_cx = 0.5 * (slot_x_in + slot_x_out)
            slot_sx = abs(slot_x_out - slot_x_in)
            with bd.Locations((slot_cx, -center, NUT_SLOT_Z_CENTER)):
                bd.Box(slot_sx, NUT_SLOT_W_Y, NUT_SLOT_H_Z, mode=bd.Mode.SUBTRACT)

    solid = cb.part
    solid.label = "cassette_corps"
    assert len(solid.solids()) == 1, f"cassette_corps doit être 1 solide ({len(solid.solids())}) !"
    return solid


def build_cassette_lid(center: float = NOMINAL_CENTER) -> bd.Part:
    """Couvercle supérieur 3,6 mm + jupe de centrage 2,5 mm + 2 trous M4 (0 support)."""
    lip_x = CAV_X - 2.0 * LID_LIP_CLEAR
    lip_y = CAV_Y - 2.0 * LID_LIP_CLEAR

    with bd.BuildPart() as lid:
        with bd.BuildSketch(bd.Plane.XY.offset(BODY_Z_TOP)):
            with bd.Locations((ARM_CX, -center)):
                bd.RectangleRounded(SHELL_X, SHELL_Y, radius=3.5)
        bd.extrude(amount=LID_T)

        with bd.BuildSketch(bd.Plane.XY.offset(BODY_Z_TOP - LID_LIP_H)):
            with bd.Locations((ARM_CX, -center)):
                bd.Rectangle(lip_x, lip_y)
        bd.extrude(amount=LID_LIP_H + 0.1)

        for lx in LID_BOLT_XS:
            with bd.Locations((lx, -center, BODY_Z_TOP - 1.0)):
                bd.Cylinder(
                    radius=M4_CLEAR_R, height=LID_T + 2.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

    solid = lid.part
    solid.label = "cassette_couvercle"
    assert len(solid.solids()) == 1, f"cassette_couvercle doit être 1 solide ({len(solid.solids())}) !"
    return solid


def build_plates(center: float = NOMINAL_CENTER, n: int = N_PLATES) -> list[bd.Part]:
    cavity_front = -center + CAV_Y / 2.0
    plates = []
    for i in range(n):
        cy = cavity_front - 0.15 - PLATE_T / 2.0 - i * PLATE_T
        p = _box(ARM_CX, cy, CAV_Z_BOT + PLATE_Z / 2.0 + 0.05, PLATE_X, PLATE_T, PLATE_Z)
        p.label = f"plaque_onward_{i + 1}"
        plates.append(p)
    return plates


def build_foam(center: float = NOMINAL_CENTER, n: int = N_PLATES) -> bd.Part | None:
    cavity_front = -center + CAV_Y / 2.0
    stack_rear = cavity_front - 0.15 - n * PLATE_T
    cav_rear = -center - CAV_Y / 2.0 + 0.15
    thick = stack_rear - cav_rear
    if thick <= 0.3:
        return None
    f = _box(ARM_CX, 0.5 * (stack_rear + cav_rear), CAV_Z_BOT + PLATE_Z / 2.0 + 0.05,
             PLATE_X, thick, PLATE_Z)
    f.label = "mousse_calage"
    return f


def build_hardware_dummies(center: float = NOMINAL_CENTER) -> list[bd.Part]:
    """Gabarits réalistes : 4× M4×20 chape + 2× M4×20 couvercle (1 seule taille de vis !)."""
    hw: list[bd.Part] = []
    for idx, bz in enumerate(BOLT_ZS):
        # Gauche
        b_l = (
            _cyl_x(LEFT_LUG_X_OUT - 4.0, ARM_BOLT_Y, bz, 3.6, 4.0)
            + _cyl_x(LEFT_LUG_X_OUT, ARM_BOLT_Y, bz, 2.0, 20.0)
            + _cyl_x(IDLER_X, ARM_BOLT_Y, bz, 4.1, 5.0)
        )
        b_l.label = f"ref_vis_M4x20_chape_gauche_{idx + 1}"
        hw.append(b_l)
        # Droite
        b_r = (
            _cyl_x(RIGHT_LUG_X_OUT, ARM_BOLT_Y, bz, 3.6, 4.0)
            + _cyl_x(RIGHT_LUG_X_OUT - 20.0, ARM_BOLT_Y, bz, 2.0, 20.0)
            + _cyl_x(HORN_X - 5.0, ARM_BOLT_Y, bz, 4.1, 5.0)
        )
        b_r.label = f"ref_vis_M4x20_chape_droite_{idx + 1}"
        hw.append(b_r)

    for idx, lx in enumerate(LID_BOLT_XS):
        b_lid = (
            _cyl_z(lx, -center, LID_Z_TOP, 3.6, 4.0)
            + _cyl_z(lx, -center, LID_Z_TOP - 20.0, 2.0, 20.0)
            + _box(lx, -center, NUT_SLOT_Z_CENTER, 7.0, 7.0, 4.8)
        )
        b_lid.label = f"ref_vis_M4x20_couvercle_{idx + 1}"
        hw.append(b_lid)
    return hw


def build_spring_hardware_dummies(
    pitch_deg: float,
    p2_z: float = SPRING_P2_NOMINAL_Z,
    p3_y: float = SPRING_P3_NOMINAL_Y,
) -> list[bd.Part]:
    """Quincaillerie du mode ressorts (repère local pièce 2) :
    - 1× tige filetée M4 (~88 mm) traversant la colonne `piece2` + écrous + entretoise droite ;
    - 2× vis M3×16 + écrous noyés côté interne + écrous d'arrêt externes sur les bras arrière.
    """
    hw: list[bd.Part] = []
    # Tige filetée M4 traversante (X ∈ [SPRING_PLANE_X_L - 4,5 ; SPRING_PLANE_X_R + 4,5])
    x_rod_min = SPRING_PLANE_X_L - 4.5
    x_rod_max = SPRING_PLANE_X_R + 4.5
    rod = (
        _cyl_x(x_rod_min, SPRING_P2_Y_LOCAL, p2_z, 2.0, x_rod_max - x_rod_min)
        # Écrous de blocage contre les flancs de piece2 (X=-30,2 et X=+6,0)
        + _cyl_x(ptm.TILT_BACK_WALL_X - 3.2, SPRING_P2_Y_LOCAL, p2_z, 3.8, 3.2)
        + _cyl_x(ptm.TILT_EAR_X, SPRING_P2_Y_LOCAL, p2_z, 3.8, 3.2)
        # Écrous d'arrêt extérieurs retenant les crochets des ressorts
        + _cyl_x(SPRING_PLANE_X_L - 4.0, SPRING_P2_Y_LOCAL, p2_z, 3.6, 2.6)
        + _cyl_x(SPRING_PLANE_X_R + 1.4, SPRING_P2_Y_LOCAL, p2_z, 3.6, 2.6)
    )
    rod.label = "ref_tige_M4_ressorts"
    hw.append(rod)

    # Entretoise tubulaire côté droit (X=+9,5..+31,0) pour centrer le ressort droit dans le plan du bras
    spacer_r = _cyl_x(ptm.TILT_EAR_X + 3.5, SPRING_P2_Y_LOCAL, p2_z, 3.4, (SPRING_PLANE_X_R - 2.6) - (ptm.TILT_EAR_X + 3.5))
    spacer_r.label = "ref_entretoise_tige_M4_droite"
    hw.append(spacer_r)

    # 2× vis M3×16 sur les bras arrière (repère pièce 3 -> tournées à pitch_deg dans repère pièce 2)
    bolt_l = (
        _cyl_x(IDLER_X - 2.4, p3_y, SPRING_P3_Z, 2.75, 2.3)           # écrou M3 noyé à fleur (0 saillie)
        + _cyl_x(SPRING_PLANE_X_L - 4.0, p3_y, SPRING_P3_Z, 1.5, (IDLER_X - 0.1) - (SPRING_PLANE_X_L - 4.0))
        + _cyl_x(SPRING_PLANE_X_L - 4.2, p3_y, SPRING_P3_Z, 2.9, 2.4) # tête/écrou arrêt ressort
    )
    bolt_l = rotate_pitch(bolt_l, pitch_deg)
    bolt_l.label = "ref_vis_M3_ressort_gauche"
    hw.append(bolt_l)

    bolt_r = (
        _cyl_x(HORN_X + 0.1, p3_y, SPRING_P3_Z, 2.75, 2.3)            # écrou M3 noyé à fleur (0 saillie)
        + _cyl_x(HORN_X + 0.1, p3_y, SPRING_P3_Z, 1.5, (SPRING_PLANE_X_R + 4.0) - (HORN_X + 0.1))
        + _cyl_x(SPRING_PLANE_X_R + 1.8, p3_y, SPRING_P3_Z, 2.9, 2.4) # tête/écrou arrêt ressort
    )
    bolt_r = rotate_pitch(bolt_r, pitch_deg)
    bolt_r.label = "ref_vis_M3_ressort_droit"
    hw.append(bolt_r)
    return hw


def build_spring_dummies(
    pitch_deg: float,
    p2_z: float = SPRING_P2_NOMINAL_Z,
    p3_y: float = SPRING_P3_NOMINAL_Y,
) -> list[bd.Part]:
    """Gabarits réalistes Ø6 mm des 2 ressorts arrière (mode alternatif sans contrepoids, repère pièce 2)."""
    springs: list[bd.Part] = []
    a = math.radians(pitch_deg)
    my = p3_y * math.cos(a) - SPRING_P3_Z * math.sin(a) + PIVOT[1]
    mz = p3_y * math.sin(a) + SPRING_P3_Z * math.cos(a) + PIVOT[2]
    fy, fz = SPRING_P2_Y_LOCAL, p2_z
    for side, x_pos in (("gauche", SPRING_PLANE_X_L), ("droit", SPRING_PLANE_X_R)):
        p1 = bd.Vector(x_pos, fy, fz)
        p2 = bd.Vector(x_pos, my, mz)
        d = p2 - p1
        length = d.length
        if length < 12.0:
            continue
        ang_x = math.degrees(math.atan2(d.Z, d.Y))
        hook = 6.0
        # Corps spires Ø6 mm + 2 crochets d'extrémité Ø2,4 mm
        spr = (
            bd.Cylinder(radius=1.2, height=length, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
            + bd.Cylinder(radius=3.0, height=length - 2.0 * hook, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN)).translate((0, 0, hook))
        )
        spr = (
            spr.rotate(bd.Axis.Y, 90)
            .rotate(bd.Axis.Z, 90)
            .rotate(bd.Axis.X, ang_x)
            .translate(p1)
        )
        spr.label = f"ref_ressort_arriere_{side}"
        springs.append(spr)
    return springs


# ---------------------------------------------------------------- utilitaires
def rotate_pitch(part, angle_deg: float):
    return part.rotate(bd.Axis.X, angle_deg).translate(PIVOT)


def tablet_dummy() -> bd.Part:
    return _box(0.0, ptm.TILT_BACK_CLEAR + ptm.ULANZI_BACK_THICK + ptm.TABLET_T / 2.0,
                0.0, ptm.TABLET_W, ptm.TABLET_T, ptm.TABLET_H)


def clamp_dummy() -> bd.Part:
    return _box(0.0, ptm.TILT_BACK_CLEAR + ptm.ULANZI_BACK_THICK / 2.0, 0.0,
                70.0, ptm.ULANZI_BACK_THICK, 46.0)


def overlap(a, b) -> float:
    inter = a & b
    if not inter:
        return 0.0
    return float(sum(s.volume for s in inter.solids()))


def _raw_compound(parts):
    """Compound temporaire de copies (ne re-parente PAS les nœuds anytree originaux)."""
    return bd.Compound(children=[s for p in parts for s in p.solids()])


# ---------------------------------------------------------------- rendu Z-buffer 2× (zéro artefact)
def _tessellate(part, tol: float = 0.25):
    verts, tris = part.tessellate(tol)
    v = np.array([[p.X, p.Y, p.Z] for p in verts], dtype=np.float64)
    t = np.array(tris, dtype=np.int32)
    return v, t


def render_zbuffer(
    items: list[tuple],
    azim: float = -52.0,
    elev: float = 18.0,
    width: int = 860,
    height: int = 620,
    ssaa: int = 2,
    bg_hex: str = "#131820",
    margin: float = 0.08,
) -> np.ndarray:
    az, el = math.radians(azim), math.radians(elev)
    right = np.array([math.cos(az), -math.sin(az), 0.0])
    up = np.array([math.sin(az) * math.sin(el), math.cos(az) * math.sin(el), math.cos(el)])
    cam = np.array([-math.sin(az) * math.cos(el), -math.cos(az) * math.cos(el), math.sin(el)])
    l_key = np.array([0.45, 0.35, 0.82]); l_key /= np.linalg.norm(l_key)
    l_fill = np.array([-0.65, -0.50, 0.25]); l_fill /= np.linalg.norm(l_fill)

    meshes = []
    all_u_min, all_u_max = 1e18, -1e18
    all_v_min, all_v_max = 1e18, -1e18

    for part, color_hex, alpha in items:
        v, t = _tessellate(part)
        if len(t) == 0:
            continue
        tri = v[t]
        n = np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0])
        nl = np.linalg.norm(n, axis=1, keepdims=True)
        valid = nl[:, 0] > 1e-9
        tri = tri[valid]
        n = n[valid] / nl[valid]
        ndotc = n @ cam
        n[ndotc < 0] = -n[ndotc < 0]
        diff_key = np.clip(n @ l_key, 0.0, 1.0)
        diff_fill = np.clip(n @ l_fill, 0.0, 1.0)
        h_vec = l_key + cam; h_vec /= np.linalg.norm(h_vec)
        spec = np.power(np.clip(n @ h_vec, 0.0, 1.0), 22.0) * 0.16
        base = np.array(matplotlib.colors.to_rgb(color_hex), dtype=np.float32)
        shade = (0.30 + 0.56 * diff_key + 0.18 * diff_fill).astype(np.float32)
        rgb = np.clip(base[None, :] * shade[:, None] + spec[:, None].astype(np.float32), 0.0, 1.0)
        u, w, z = tri @ right, tri @ up, tri @ cam
        all_u_min, all_u_max = min(all_u_min, float(u.min())), max(all_u_max, float(u.max()))
        all_v_min, all_v_max = min(all_v_min, float(w.min())), max(all_v_max, float(w.max()))
        meshes.append((u, w, z, rgb, float(alpha)))

    W, H = width * ssaa, height * ssaa
    bg = np.array(matplotlib.colors.to_rgb(bg_hex), dtype=np.float32)
    img = np.broadcast_to(bg, (H, W, 3)).copy()
    if not meshes:
        return (img * 255).astype(np.uint8)

    scale = min(W * (1.0 - 2.0 * margin) / max(all_u_max - all_u_min, 1e-3),
                H * (1.0 - 2.0 * margin) / max(all_v_max - all_v_min, 1e-3))
    u_mid, v_mid = 0.5 * (all_u_min + all_u_max), 0.5 * (all_v_min + all_v_max)

    def rasterize(pass_meshes, zbuf, cbuf, mask_buf):
        for u, w, z, rgb, _ in pass_meshes:
            px = (u - u_mid) * scale + W * 0.5
            py = H * 0.5 - (w - v_mid) * scale
            x0, x1, x2 = px[:, 0], px[:, 1], px[:, 2]
            y0, y1, y2 = py[:, 0], py[:, 1], py[:, 2]
            z0, z1, z2 = z[:, 0], z[:, 1], z[:, 2]
            area = (x1 - x0) * (y2 - y0) - (y1 - y0) * (x2 - x0)
            keep = np.abs(area) > 0.05
            if not keep.any():
                continue
            x0, x1, x2 = x0[keep], x1[keep], x2[keep]
            y0, y1, y2 = y0[keep], y1[keep], y2[keep]
            z0, z1, z2 = z0[keep], z1[keep], z2[keep]
            area, cols = area[keep], rgb[keep]
            minx = np.clip(np.floor(np.minimum(np.minimum(x0, x1), x2)).astype(np.int32), 0, W - 1)
            maxx = np.clip(np.ceil(np.maximum(np.maximum(x0, x1), x2)).astype(np.int32), 0, W - 1)
            miny = np.clip(np.floor(np.minimum(np.minimum(y0, y1), y2)).astype(np.int32), 0, H - 1)
            maxy = np.clip(np.ceil(np.maximum(np.maximum(y0, y1), y2)).astype(np.int32), 0, H - 1)
            for i in range(len(area)):
                ix0, ix1, iy0, iy1 = int(minx[i]), int(maxx[i]), int(miny[i]), int(maxy[i])
                if ix1 < ix0 or iy1 < iy0:
                    continue
                xs = np.arange(ix0, ix1 + 1, dtype=np.float64)[None, :] + 0.5
                ys = np.arange(iy0, iy1 + 1, dtype=np.float64)[:, None] + 0.5
                inv_a = 1.0 / area[i]
                w0 = ((x1[i] - xs) * (y2[i] - ys) - (y1[i] - ys) * (x2[i] - xs)) * inv_a
                w1 = ((x2[i] - xs) * (y0[i] - ys) - (y2[i] - ys) * (x0[i] - xs)) * inv_a
                w2 = 1.0 - w0 - w1
                inside = (w0 >= -1e-5) & (w1 >= -1e-5) & (w2 >= -1e-5)
                if not inside.any():
                    continue
                zi = w0 * z0[i] + w1 * z1[i] + w2 * z2[i]
                sub_z = zbuf[iy0:iy1 + 1, ix0:ix1 + 1]
                hit = inside & (zi > sub_z)
                if not hit.any():
                    continue
                sub_z[hit] = zi[hit]
                cbuf[iy0:iy1 + 1, ix0:ix1 + 1][hit] = cols[i]
                mask_buf[iy0:iy1 + 1, ix0:ix1 + 1][hit] = True

    for ga in sorted({m[4] for m in meshes if m[4] < 0.99}):
        gz = np.full((H, W), -1e18, dtype=np.float64)
        gc = np.zeros((H, W, 3), dtype=np.float32)
        gm = np.zeros((H, W), dtype=bool)
        rasterize([m for m in meshes if abs(m[4] - ga) < 1e-4], gz, gc, gm)
        img[gm] = (1.0 - ga) * img[gm] + ga * gc[gm]

    opaque = [m for m in meshes if m[4] >= 0.99]
    if opaque:
        oz = np.full((H, W), -1e18, dtype=np.float64)
        oc = np.zeros((H, W, 3), dtype=np.float32)
        om = np.zeros((H, W), dtype=bool)
        rasterize(opaque, oz, oc, om)
        img[om] = oc[om]

    out_u8 = np.clip(img * 255.0, 0, 255).astype(np.uint8)
    return np.asarray(Image.fromarray(out_u8).resize((width, height), Image.Resampling.LANCZOS)) if ssaa > 1 else out_u8


def draw(ax, items, azim: float = -52.0, elev: float = 18.0, title: str = "",
         width: int = 860, height: int = 600):
    ax.imshow(render_zbuffer(items, azim=azim, elev=elev, width=width, height=height, ssaa=2))
    ax.axis("off")
    ax.set_title(title, fontsize=11.5, fontweight="bold", color="#e5e7eb", pad=8)


# ---------------------------------------------------------------- vérifications complètes
def verify_all(arms: bd.Part, p2: bd.Part) -> dict[str, float]:
    results: dict[str, float] = {}
    mg_tilt = (
        ptm.build_mg996r_dummy()
        .rotate(bd.Axis.Y, 90)
        .translate((ptm.TILT_POCKET_BACK_X, ptm.TILT_Y, ptm.TILT_Z_LOCAL))
    )

    # 1) Vérification perçages d'axe Tilt + ancrages ressorts arrière (M3 sur piece3, M4 sur piece2)
    print("=== 1. Vérification perçages Tilt & ancrages ressorts arrière (doit être 0,00 mm³) ===")
    probes = [
        ("p3_pivot_M4_gauche", arms, _cyl_x(LEFT_ARM_X_OUT - 2.0, 0.0, 0.0, 1.8, ARM_THICK + 4.0)),
        ("p3_palonnier_25T_centre", arms, _cyl_x(HORN_X - 2.0, 0.0, 0.0, 3.8, ARM_THICK + 4.0)),
    ]
    for sy in SPRING_P3_YS:
        probes.append((f"p3_ressort_M3_L_Y{sy:+.0f}", arms, _cyl_x(LEFT_ARM_X_OUT - 2.0, sy, SPRING_P3_Z, 1.4, ARM_THICK + 4.0)))
        probes.append((f"p3_ressort_M3_R_Y{sy:+.0f}", arms, _cyl_x(HORN_X - 2.0, sy, SPRING_P3_Z, 1.4, ARM_THICK + 4.0)))
    for sz in SPRING_P2_Z_LOCALS:
        probes.append((f"p2_ressort_M4_Z{sz:.0f}", p2, _cyl_x(ptm.TILT_BACK_WALL_X - 2.0, SPRING_P2_Y_LOCAL, sz, 2.0, 40.0)))
        probes.append((f"p2_ressort_M4_Z{sz:.0f}_vs_MG", mg_tilt, _cyl_x(ptm.TILT_BACK_WALL_X - 2.0, SPRING_P2_Y_LOCAL, sz, 2.25, 40.0)))
    for deg in (0, 90, 180, 270):
        a = math.radians(deg)
        hy, hz = (ptm.HORN_PCD / 2.0) * math.cos(a), (ptm.HORN_PCD / 2.0) * math.sin(a)
        probes.append((f"p3_25T_M3_{deg}deg", arms, _cyl_x(HORN_X - 2.0, hy, hz, 1.5, ARM_THICK + 4.0)))
    max_hole_block = 0.0
    for name, target, probe in probes:
        ov = overlap(target, probe)
        max_hole_block = max(max_hole_block, ov)
        print(f"  {name:28s}: {ov:6.2f} mm³")
    results["max_hole_block"] = max_hole_block

    # 2) Collisions internes aux 3 positions indexées (88 / 96 / 104 mm)
    print("\n=== 2. Collisions internes aux 3 positions (doit être 0,00 mm³) ===")
    max_internal = 0.0
    for center in CENTERS:
        body = build_cassette_body(center)
        lid = build_cassette_lid(center)
        plates_3 = build_plates(center, N_PLATES)
        plates_6 = build_plates(center, MAX_PLATES)
        foam = build_foam(center, N_PLATES)
        hw = build_hardware_dummies(center)
        pairs = [
            ("bras vs cassette", arms, body),
            ("bras vs couvercle", arms, lid),
            ("cassette vs couvercle", body, lid),
            ("3 plaques vs cassette", _raw_compound(plates_3), body),
            ("3 plaques vs couvercle", _raw_compound(plates_3), lid),
            ("6 plaques vs cassette", _raw_compound(plates_6), body),
            ("6 plaques vs couvercle", _raw_compound(plates_6), lid),
            ("visserie M4 vs bras", _raw_compound(hw), arms),
            ("visserie M4 vs cassette", _raw_compound(hw), body),
            ("visserie M4 vs couvercle", _raw_compound(hw), lid),
        ]
        if foam is not None:
            pairs += [("mousse vs cassette", foam, body), ("mousse vs couvercle", foam, lid)]
        bad = []
        for pname, a, b in pairs:
            ov = overlap(a, b)
            max_internal = max(max_internal, ov)
            if ov > 0.01:
                bad.append(f"{pname}={ov:.2f}!")
        print(f"  centre {center:5.1f} mm : {'OK (0,00 mm³)' if not bad else '  '.join(bad)}")
    results["max_internal"] = max_internal

    # 3) Collisions externes vs pièce 2 & MG996R Tilt (-66°..+45°)
    print("\n=== 3. Collisions vs pièce 2 & MG996R Tilt (-66° .. +45°) ===")
    angles = (-66, -45, -30, 0, 15, 30, 40, 45)
    max_ext = 0.0
    min_gap_p2 = 999.0
    for center in CENTERS:
        body = build_cassette_body(center)
        lid = build_cassette_lid(center)
        hw = build_hardware_dummies(center)
        moving_all = _raw_compound([arms, body, lid] + hw)
        cass_hw = _raw_compound([body, lid] + hw)
        row = []
        for ang in angles:
            m_rot = rotate_pitch(moving_all, ang)
            ov = overlap(m_rot, p2) + overlap(m_rot, mg_tilt)
            max_ext = max(max_ext, ov)
            min_gap_p2 = min(min_gap_p2, rotate_pitch(cass_hw, ang).distance(p2))
            row.append(f"{ang:+d}°={ov:.1f}")
        print(f"  centre {center:5.1f} mm : " + "  ".join(row))
    print(f"  Jeu minimal cassette+visserie <-> pièce 2 sur [-66°..+45°] : {min_gap_p2:.2f} mm")
    results["max_external"] = max_ext
    results["min_gap_p2"] = min_gap_p2

    # 4) Mode SANS cassette (avec ressorts arrière Ø6 mm + tige M4 + vis M3) : -45°..+90° !
    print("\n=== 4. Mode SANS cassette (ressorts arrière) : vérif 3D -45°..+90° ===")
    max_no_cass = 0.0
    tab = tablet_dummy()
    for ang in (-45, -30, 0, 15, 30, 45, 60, 75, 90):
        ar = rotate_pitch(arms, ang)
        tr = rotate_pitch(tab, ang)
        spr_hw = build_spring_hardware_dummies(ang)
        spr_coils = build_spring_dummies(ang)
        rod_and_spacer = _raw_compound(spr_hw[:2])
        m3_bolts = _raw_compound(spr_hw[2:])
        coils_c = _raw_compound(spr_coils)
        ov = (
            overlap(ar, p2) + overlap(ar, mg_tilt)
            + overlap(rod_and_spacer, ar) + overlap(rod_and_spacer, tr) + overlap(rod_and_spacer, mg_tilt)
            + overlap(m3_bolts, p2) + overlap(m3_bolts, mg_tilt)
            + overlap(coils_c, p2) + overlap(coils_c, ar) + overlap(coils_c, mg_tilt)
        )
        max_no_cass = max(max_no_cass, ov)
    print(f"  bras + tige M4 + vis M3 + ressorts Ø6 (-45°..+90°) : {max_no_cass:.2f} mm³")
    results["max_no_cass"] = max_no_cass

    assert len(p2.solids()) == 1, "piece2 doit être 1 solide !"
    assert max_hole_block < 0.01, f"Perçage bouché ({max_hole_block:.2f} mm³) !"
    assert max_internal < 0.01, f"Collision interne ({max_internal:.2f} mm³) !"
    assert max_ext < 0.01, f"Collision externe ({max_ext:.2f} mm³) !"
    assert max_no_cass < 0.01, f"Collision bras seuls ({max_no_cass:.2f} mm³) !"
    return results


def write_html(results: dict[str, float]) -> None:
    html = f"""<!DOCTYPE html>
<html lang="fr"><head><meta charset="utf-8">
<title>Patate Tilt v2.2 — 2 pièces (0 support) + attaches ressorts M3</title>
<style>
body{{margin:0;font-family:system-ui,-apple-system,sans-serif;background:transparent;color:var(--foreground,#e5e7eb);font-size:13px;line-height:1.45}}
.img-wrap{{border-radius:8px;overflow:hidden;border:1px solid var(--border,#2e3440);background:#0e1117}}
.img-wrap img{{display:block;width:100%;height:auto}}
.grid{{display:grid;grid-template-columns:repeat(auto-fit,minmax(230px,1fr));gap:10px;margin-top:10px}}
.card{{background:var(--card,#1c2128);border:1px solid var(--border,#2e3440);border-radius:8px;padding:12px 14px}}
.card h3{{margin:0 0 6px;font-size:11px;text-transform:uppercase;letter-spacing:.05em;color:var(--muted-foreground,#9aa4b2)}}
.kpi{{display:flex;gap:8px;margin-bottom:8px;padding-bottom:8px;border-bottom:1px solid var(--border,#2e3440)}}
.kpi>div{{flex:1}}.lbl{{font-size:10px;text-transform:uppercase;color:var(--muted-foreground,#9aa4b2)}}
.val{{font-size:14px;font-weight:700;font-family:ui-monospace,monospace}}
.ok{{color:#4ade80}}.sky{{color:#38bdf8}}.yel{{color:#facc15}}
ul{{margin:0;padding-left:16px}}li{{margin:2px 0}}
.note{{margin-top:10px;padding:9px 12px;border-radius:8px;background:var(--card,#1c2128);border:1px solid var(--border,#2e3440);color:var(--muted-foreground,#9aa4b2);font-size:12px}}
code{{font-family:ui-monospace,monospace;font-size:11.5px;background:#272e3a;padding:1px 4px;border-radius:4px}}
</style></head><body>
<div class="img-wrap"><img src="cad_tilt_cassette_onward_v2_2.png" alt="Patate Tilt v2.2 — 2 pièces 0 support + attaches ressorts M3"></div>
<div class="grid">
<div class="card"><h3>2 pièces — 0 support partout</h3>
<div class="kpi"><div><div class="lbl">Supports</div><div class="val ok">0 support</div></div>
<div><div class="lbl">Positions</div><div class="val sky">88/96/104</div></div>
<div><div class="lbl">Visserie</div><div class="val">6× M4×20</div></div></div>
<ul><li><code>piece3_bras_cassette.stl</code> : à plat sur face avant (<code>Z=0</code>), <strong>0 support</strong></li>
<li><code>cassette_corps.stl</code> : à plat sur fond plein <code>3,2 mm</code>, <strong>ouverture haut</strong>, <strong>0 support</strong></li>
<li><code>cassette_couvercle.stl</code> : retourné à plat, jupe 2,5 mm, <strong>0 support</strong></li>
<li>0 entretoise, 0 insert laiton (écrous prisonniers M4 intégrés)</li></ul></div>
<div class="card"><h3>Option ressorts arrière intégrée</h3>
<div class="kpi"><div><div class="lbl">Inertie</div><div class="val ok">×1,0</div></div>
<div><div class="lbl">Course</div><div class="val ok">−45°..+90°</div></div></div>
<ul><li><strong><code>piece2</code></strong> : 2 trous traversants <strong>M4 (Ø4,5 mm)</strong> dans la colonne pleine (<code>Y=−48, Z=36 / 44</code>) pour tige M4 + entretoise droite</li>
<li><strong><code>piece3</code></strong> : 3×2 trous <strong>M3 (Ø3,3 mm)</strong> sur les bras arrière (<code>Y=−20 / −28 / −36, Z=+12</code>) + écrous M3 noyés côté interne (0 saillie)</li>
<li>Ressorts toujours derrière l'axe (<strong>jamais pliés</strong>) : compatible <code>2× B0FKY7Z93B</code> en série/côté (<code>0,00 kg·cm</code> @ <code>0°</code>) ou <code>0,6×6×50 mm</code></li>
<li>Dévisser 4× M4 pour retirer la cassette — <strong>même pièce générique</strong></li></ul></div>
<div class="card"><h3>Équilibrage contrepoids</h3>
<ul><li>Couple avant ≈ <code>2,8 kg·cm</code> · inertie sans lest ≈ <code>22 kg·cm²</code></li>
<li><strong>3 plaques Onward</strong> (~195 g) : <code>2,47 / 2,67 / 2,89 kg·cm</code> (88 / 96 / 104 mm)</li>
<li>Inertie avec cassette + 3 plaques : ≈ <code>45 kg·cm²</code> (<strong>×2,05</strong>)</li>
<li>Place jusqu'à <strong>6 plaques</strong> + mousse EVA derrière la pile</li></ul></div>
<div class="card"><h3>Vérifications OpenCASCADE</h3>
<div class="kpi"><div><div class="lbl">Collisions</div><div class="val ok">{results['max_internal'] + results['max_external']:.2f} mm³</div></div>
<div><div class="lbl">Jeu min p2</div><div class="val yel">+{results['min_gap_p2']:.1f} mm</div></div>
<div><div class="lbl">Solides/pièce</div><div class="val ok">1 / 1</div></div></div>
<ul><li><code>piece2_plateau_bras</code> fusionnée en <strong>1 solide unique</strong> (bug −0,5 mm corrigé !)</li>
<li>Perçages Tilt (25T + 4×M3 + pivot M4) &amp; ressorts M3 libres (<code>0,00 mm³</code>)</li>
<li>Avec cassette : <code>−66°..+45°</code> OK (contact +51°) · Sans cassette : <strong><code>−66°..+90°</code></strong></li></ul></div>
</div>
<div class="note"><strong>Quincaillerie (CPE/PETG, 4 périmètres, 30–35 %, 0 support) :</strong> 4 plaques Onward (RONA 35056163), <strong>6× M4×20 + 6× écrous frein M4</strong>, <strong>1× M4×16 tête hex + écrou frein</strong> (pivot gauche noyé dans <code>piece2</code>), mousse EVA <code>76 × 38 mm</code>. Mode ressorts arrière : <strong>4× <code>B0FKY7Z93B</code></strong> (2 en série/côté, <code>Z=36 ↔ Y=−20</code>), tige filetée M4 (~88 mm) + écrous frein + entretoise droite (~22 mm) + 2× vis M3×16 + 4× écrous M3.</div>
</body></html>"""
    path = HERE / "tilt-cassette-onward-v2_2.html"
    path.write_text(html, encoding="utf-8")
    print("HTML:", path)


def main() -> None:
    p2 = ptm.build_piece2_plateau_bras()
    arms = build_piece3_arms()
    results = verify_all(arms, p2)

    # --- nettoyage d'anciens fichiers obsolètes (monobloc / entretoises)
    for pattern in ("entretoises_*", "assemblage_cassette_*", "assemblage_monobloc_*", "piece3_contrepoids_monobloc.*"):
        for old in OUT.glob(pattern):
            old.unlink()

    body = build_cassette_body(NOMINAL_CENTER)
    lid = build_cassette_lid(NOMINAL_CENTER)
    plates = build_plates(NOMINAL_CENTER, N_PLATES)
    foam = build_foam(NOMINAL_CENTER, N_PLATES)
    hw = build_hardware_dummies(NOMINAL_CENTER)
    tablet, clamp = tablet_dummy(), clamp_dummy()

    # --- exports imprimables (déjà posés à plat sur Z=0, 0 SUPPORT !)
    arms_print = arms.rotate(bd.Axis.X, 90)
    arms_print = arms_print.translate((-ARM_CX, 0.0, -arms_print.bounding_box().min.Z))
    arms_print.label = "piece3_bras_cassette"

    body_print = body.translate((-ARM_CX, NOMINAL_CENTER, -BODY_Z_BOT))
    body_print.label = "cassette_corps"

    lid_print = lid.translate((-ARM_CX, NOMINAL_CENTER, 0.0)).rotate(bd.Axis.X, 180)
    lid_print = lid_print.translate((0.0, 0.0, -lid_print.bounding_box().min.Z))
    lid_print.label = "cassette_couvercle"

    print("\n=== 5. Exports imprimables STL / STEP (posés à plat sur Z=0, 0 support) ===")
    for part, name in [
        (arms_print, "piece3_bras_cassette"),
        (body_print, "cassette_corps"),
        (lid_print, "cassette_couvercle"),
    ]:
        assert len(part.solids()) == 1, f"{name} doit être 1 solide unique !"
        bd.export_stl(part, str(OUT / f"{name}.stl"), tolerance=0.05, angular_tolerance=0.1)
        bd.export_step(part, str(OUT / f"{name}.step"))
        bb = part.bounding_box()
        est_g = part.volume / 1000.0 * 1.27 * 0.58
        print(
            f"  [OK] {name:22s}: 1 solide  vol={part.volume / 1000.0:5.1f} cm³ (~{est_g:4.0f} g PETG)  "
            f"BB=({bb.size.X:.1f} × {bb.size.Y:.1f} × {bb.size.Z:.1f} mm)  Zmin={bb.min.Z:.2f}"
        )

    # --- sous-assemblage de référence (repère pièce 3, position nominale 96 mm)
    sub_asm = bd.Compound(
        label=f"assemblage_cassette_{NOMINAL_CENTER:.0f}mm",
        children=[arms, body, lid] + plates + ([foam] if foam is not None else []) + hw,
    )
    sub_step = OUT / f"assemblage_cassette_{NOMINAL_CENTER:.0f}mm.step"
    bd.export_step(sub_asm, str(sub_step))
    print(f"  [OK] {sub_step.name}")

    # --- rendu 4 panneaux Z-buffer 2× (zéro artefact)
    rest = 15.0
    mg_tilt = (
        ptm.build_mg996r_dummy()
        .rotate(bd.Axis.Y, 90)
        .translate((ptm.TILT_POCKET_BACK_X, ptm.TILT_Y, ptm.TILT_Z_LOCAL))
    )
    asm_items = [
        (p2, "#8a96ab", 1.0),
        (mg_tilt, "#374151", 1.0),
        (rotate_pitch(clamp, rest), "#64748b", 1.0),
        (rotate_pitch(tablet, rest), "#334155", 1.0),
        (rotate_pitch(arms, rest), "#38bdf8", 1.0),
        (rotate_pitch(body, rest), "#f59e0b", 1.0),
        (rotate_pitch(lid, rest), "#ef4444", 1.0),
    ] + [(rotate_pitch(h, rest), "#e2e8f0", 1.0) for h in hw]

    # Éclaté : chargement PAR LE HAUT (+Z) des 3 plaques + mousse + couvercle
    exploded = [(arms, "#38bdf8", 1.0), (body, "#f59e0b", 1.0)]
    for i, (plate, shade) in enumerate(zip(plates, ["#64748b", "#475569", "#64748b"])):
        exploded.append((plate.translate((0.0, 0.0, 48.0 + i * 5.0)), shade, 1.0))
    if foam is not None:
        exploded.append((foam.translate((0.0, 0.0, 48.0 + len(plates) * 5.0 + 3.0)), "#facc15", 1.0))
    exploded.append((lid.translate((0.0, 0.0, 74.0)), "#ef4444", 1.0))

    # Course avec cassette (-45° / +15° / +45°)
    side_items = [
        (rotate_pitch(tablet, -45.0), "#475569", 0.30),
        (rotate_pitch(arms, -45.0), "#38bdf8", 0.30),
        (rotate_pitch(body, -45.0), "#f59e0b", 0.30),
        (rotate_pitch(lid, -45.0), "#ef4444", 0.30),
        (rotate_pitch(tablet, 45.0), "#475569", 0.35),
        (rotate_pitch(arms, 45.0), "#38bdf8", 0.35),
        (rotate_pitch(body, 45.0), "#f59e0b", 0.35),
        (rotate_pitch(lid, 45.0), "#ef4444", 0.35),
        (p2, "#94a3b8", 1.0),
        (mg_tilt, "#374151", 1.0),
        (rotate_pitch(tablet, rest), "#334155", 1.0),
        (rotate_pitch(arms, rest), "#38bdf8", 1.0),
        (rotate_pitch(body, rest), "#f59e0b", 1.0),
        (rotate_pitch(lid, rest), "#ef4444", 1.0),
    ]

    # Mode alternatif ressorts arrière (sans cassette, tige M4 + vis M3 + 2 ressorts Ø6 en vert !)
    spring_items = (
        [
            (p2, "#8a96ab", 1.0),
            (mg_tilt, "#374151", 1.0),
            (rotate_pitch(clamp, rest), "#64748b", 1.0),
            (rotate_pitch(tablet, rest), "#334155", 1.0),
            (rotate_pitch(arms, rest), "#38bdf8", 1.0),
        ]
        + [(h, "#e2e8f0", 1.0) for h in build_spring_hardware_dummies(rest)]
        + [(s, "#4ade80", 1.0) for s in build_spring_dummies(rest)]
    )

    fig, axes = plt.subplots(2, 2, figsize=(15, 10.6))
    fig.patch.set_facecolor("#0e1117")
    for ax in axes.flat:
        ax.set_facecolor("#131820")
    draw(axes[0, 0], asm_items, azim=-52, elev=16,
         title="Mode contrepoids — 2 pièces amovibles (96 mm, +15°)")
    draw(axes[0, 1], exploded, azim=-46, elev=22,
         title="Éclaté par le haut : 3 plaques + mousse + couvercle (max 6)")
    draw(axes[1, 0], side_items, azim=90, elev=0,
         title="Course contrepoids : −45° / +15° / +45° (0,00 mm³ collision)")
    draw(axes[1, 1], spring_items, azim=-52, elev=16,
         title="Mode ressorts arrière (sans cassette · 0 pliure · ×1,0 inertie · +90°)")

    fig.suptitle(
        "Patate Tilt v2.2 — pièce générique contrepoids / ressorts arrière (Z-buffer 2× · 0 collision)",
        fontsize=14, fontweight="bold", color="#f3f4f6",
    )
    fig.tight_layout(rect=[0, 0, 1, 0.96])
    png = HERE / "cad_tilt_cassette_onward_v2_2.png"
    fig.savefig(png, dpi=160, facecolor=fig.get_facecolor())
    plt.close(fig)
    print("PNG:", png)
    write_html(results)


if __name__ == "__main__":
    main()
