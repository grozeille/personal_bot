"""Patate Tilt — contrepoids cassette Onward MONOBLOC (v2.2).

Version indépendante, dans son propre dossier sous `hardware/cad/` : elle
ne modifie aucun CAD existant. Elle réutilise seulement, en lecture, la
géométrie de `generate_pan_tilt_mount.py` (dossier parent) pour caler
l'interface pièce 3 et vérifier les collisions.

Architecture MONOBLOC (2 pièces imprimées au total, 2 vis M4 seulement) :
  1. `piece3_contrepoids_monobloc` : remplace `piece3_support_ulanzi` 1-pour-1.
     Fusionne en une seule pièce rigide :
       - la plaque frontale Ulanzi ST-29 (1/4"-20 + 2× M3 anti-rotation) ;
       - les 2 bras latéraux dans le plan EXACT de la pièce 3 d'origine
         (bras droit flush sur disque 25T à X = +24,1 mm ; bras gauche à
         X = -31,0 mm -> jeu constant 0,8 mm contre la pièce 2 à -30,2 mm) ;
       - deux évasements progressifs à ≤ 42° (autoportants) raccordant les
         bras à la cassette arrière (centre à 92 mm de l'axe, Z = +14 mm) ;
       - le logement fermé de plaques Onward (77,6 × 20,4 × 39,2 mm, jusqu'à
         6 plaques + mousse EVA) ouvert vers l'arrière (-Y), avec parois
         latérales épaisses de 9 mm intégrant 2 logements d'écrous prisonniers M4.
     Imprimée à plat sur sa face avant (Z=0) : pentes ≤ 42° partout, seul le
     pont central de 55 mm sous la paroi avant de la cassette demande un petit
     support plateau (zéro support dans la cavité).
  2. `cassette_couvercle` : couvercle arrière 3,6 mm à jupe de centrage 2,5 mm,
     vissé par 2× M4×20 dans les écrous prisonniers latéraux. Exporté retourné
     à plat (Z=0), 0 support.

Montage sur la pièce 2 :
  L'ouverture centrale du cadre monobloc mesure 55,1 × 110,8 mm (vs berceau
  pièce 2 + MG996R sans palonnier = 50,9 × 66,8 mm) : la pièce descend
  librement par le haut autour du servo Tilt, puis on glisse le palonnier rond
  25T par la fenêtre, on visse les 4× M3 + vis centrale côté droit et l'axe
  pivot M4 côté gauche.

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
from matplotlib.collections import PolyCollection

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
N_PLATES = 3                                    # nominal (~2,4 kg·cm avec tare monobloc), place pour 6
MAX_PLATES = 6

# Cavité interne de la cassette (ouverte vers l'arrière -Y)
CAV_X = 77.6                                    # +1,4 mm jeu total en X
CAV_Y = 23.0                                    # 6 plaques (19,05) + jupe couvercle (2,5) + 1,45 jeu
CAV_Z = 39.2                                    # +1,1 mm jeu hauteur

# Parois robustes (impression FDM PETG 4 périmètres)
WALL_X = 9.0                                    # parois latérales épaisses (écrous prisonniers M4)
WALL_FRONT = 3.6                                # paroi avant porteuse (pont entre les 2 bras)
WALL_Z = 3.2                                    # parois haute & basse de la cassette
LID_T = 3.6                                     # épaisseur du couvercle arrière
LID_LIP_H = 2.5                                 # jupe d'alignement plongeant dans la cavité
LID_LIP_CLEAR = 0.4                             # jeu latéral de la jupe

SHELL_X = CAV_X + 2.0 * WALL_X                  # 95,6 mm
BODY_Y = CAV_Y + WALL_FRONT                     # 26,6 mm
SHELL_Z = CAV_Z + 2.0 * WALL_Z                  # 45,6 mm

# Géométrie exacte héritée de piece3_support_ulanzi (generate_pan_tilt_mount.py)
ARM_THICK = 6.0
HORN_X = ptm.TILT_HORN_FACE_X                   # +24,1 mm (face interne bras droit sur disque 25T)
IDLER_X = ptm.TILT_BACK_WALL_X - 0.8            # -31,0 mm (jeu 0,8 mm constant vs pièce 2 à -30,2)
RIGHT_ARM_X_OUT = HORN_X + ARM_THICK            # +30,1 mm
LEFT_ARM_X_OUT = IDLER_X - ARM_THICK            # -37,0 mm
ARM_CX = 0.5 * (RIGHT_ARM_X_OUT + LEFT_ARM_X_OUT)  # -3,45 mm (centre exact entre les 2 bras)

# Position fixe optimisée de la cassette monobloc (dégage -66°..+45° avec large marge)
CASSETTE_CENTER = 94.0                          # centre géométrique de la cavité/cassette (mm derrière axe)
CASSETTE_Z = 14.0                               # centre vertical relevé -> dégage -66°..+45° !
FRONT_Y = -CASSETTE_CENTER + BODY_Y / 2.0       # -80,7 mm (face avant externe de la cassette)
REAR_Y = -CASSETTE_CENTER - BODY_Y / 2.0        # -107,3 mm (plan de joint du couvercle arrière)
LID_REAR_Y = REAR_Y - LID_T                     # -110,9 mm (face arrière du couvercle)
CAV_FRONT_Y = FRONT_Y - WALL_FRONT              # -84,3 mm (fond interne avant de la cavité)

# Profil des bras + évasement autoportant (≤ 42°) vers la cassette
ARM_BEAM_H = 22.0                               # hauteur des bras (Z ∈ [+3,0 ; +25,0])
ARM_TOP_Z = CASSETTE_Z + ARM_BEAM_H / 2.0       # +25,0 mm
ARM_BOT_Z = CASSETTE_Z - ARM_BEAM_H / 2.0       # +3,0 mm
FLARE_START_Y = FRONT_Y + 16.0                  # -64,7 mm (évasement de 14,25 mm sur 16 mm -> 41,7° !)
CASS_Z_BOT = CASSETTE_Z - SHELL_Z / 2.0         # -8,8 mm
CASS_Z_TOP = CASSETTE_Z + SHELL_Z / 2.0         # +36,8 mm

# Fixation du couvercle arrière : 2× M4×20 + écrous prisonniers dans les parois latérales 9 mm
LID_BOLT_DX = CAV_X / 2.0 + WALL_X / 2.0        # 43,3 mm de part et d'autre de ARM_CX
LID_BOLT_XS = (ARM_CX - LID_BOLT_DX, ARM_CX + LID_BOLT_DX)
NUT_SLOT_W_Z = 7.3                              # écrou M4 (7,0 mm sur plats + 0,3 mm jeu)
NUT_SLOT_H_Y = 5.2                              # accepte écrou M4 standard (3,2) ET nyloc (5,0)
NUT_SLOT_Y_CENTER = REAR_Y + 11.5               # 8,9 mm de matière pleine derrière l'écrou !

M4_CLEAR_R = 2.25                               # trou de passage M4 Ø4,5 mm


def _box(cx: float, cy: float, cz: float, sx: float, sy: float, sz: float) -> bd.Part:
    return bd.Box(sx, sy, sz).translate((cx, cy, cz))


def _cyl_x(x_min: float, cy: float, cz: float, r: float, length: float) -> bd.Part:
    return (
        bd.Cylinder(radius=r, height=length, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
        .rotate(bd.Axis.Y, 90)
        .translate((x_min, cy, cz))
    )


def _cyl_y(cx: float, y_min: float, cz: float, r: float, length: float) -> bd.Part:
    return (
        bd.Cylinder(radius=r, height=length, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
        .rotate(bd.Axis.X, -90)
        .translate((cx, y_min, cz))
    )


# ---------------------------------------------------------------- pièce 3 monobloc
def build_piece3_monobloc() -> bd.Part:
    """Pièce 3 MONOBLOC : plaque Ulanzi + bras alignés + évasements ≤42° + cassette Onward.

    - Face frontale identique à `piece3_support_ulanzi` (1/4"-20 + 2× M3 anti-rotation).
    - Bras droit (X ∈ [+24,1 ; +30,1]) et gauche (X ∈ [-37,0 ; -31,0]) parfaitement
      alignés (0,8 mm de jeu contre la pièce 2).
    - Évasements autoportants (41,7° en X, 36,6° en Z) vers les flancs de la cassette.
    - Cavité ouverte vers l'arrière (-Y), parois latérales 9 mm avec écrous prisonniers M4.
    - Tous les perçages d'axe Tilt découpés APRÈS fusion complète.
    """
    front_y = ptm.TILT_BACK_CLEAR                 # +38,0 mm
    plate_w = RIGHT_ARM_X_OUT - LEFT_ARM_X_OUT    # 67,1 mm
    plate_h = 42.0
    cass_x_left = ARM_CX - SHELL_X / 2.0          # -51,25 mm
    cass_x_right = ARM_CX + SHELL_X / 2.0         # +44,35 mm

    with bd.BuildPart() as mono:
        # 1) Plaque frontale verticale (appui plat dos de la pince Ulanzi ST-29)
        with bd.BuildSketch(bd.Plane.XZ.offset(-front_y)):
            with bd.Locations((ARM_CX, 0.0)):
                bd.RectangleRounded(plate_w, plate_h, radius=2.5)
        bd.extrude(amount=ARM_THICK, dir=(0, -1, 0))

        # 2) Bras droit continu (X ∈ [+24,1 ; +30,1]) jusqu'à la face avant cassette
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
                (FRONT_Y - 1.5, ARM_TOP_Z),
                (FRONT_Y - 1.5, ARM_BOT_Z),
                (-38.0, ARM_BOT_Z),
            )
        bd.extrude(amount=ARM_THICK)

        # 3) Bras gauche continu (X ∈ [-37,0 ; -31,0]) jusqu'à la face avant cassette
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
                (FRONT_Y - 1.5, ARM_TOP_Z),
                (FRONT_Y - 1.5, ARM_BOT_Z),
                (-38.0, ARM_BOT_Z),
            )
        bd.extrude(amount=-ARM_THICK)

        # 4) Évasements progressifs autoportants (≤ 42°) des 2 bras vers la cassette
        #    Restent strictement HORS de l'espace central [-31,0 ; +24,1] -> 0 collision pièce 2 !
        #    Évasement gauche : de [-37,0 ; -31,0] à [-51,25 ; -31,0] en X, et de [3..25] à [-8,8..+36,8] en Z
        with bd.BuildSketch(bd.Plane.XZ.offset(-FLARE_START_Y)):
            with bd.Locations((0.5 * (LEFT_ARM_X_OUT + IDLER_X), CASSETTE_Z)):
                bd.Rectangle(ARM_THICK, ARM_BEAM_H)
        with bd.BuildSketch(bd.Plane.XZ.offset(-FRONT_Y)):
            with bd.Locations((0.5 * (cass_x_left + IDLER_X), CASSETTE_Z)):
                bd.Rectangle(IDLER_X - cass_x_left, SHELL_Z - 2.0)
        bd.loft()

        #    Évasement droit : de [+24,1 ; +30,1] à [+24,1 ; +44,35] en X
        with bd.BuildSketch(bd.Plane.XZ.offset(-FLARE_START_Y)):
            with bd.Locations((0.5 * (HORN_X + RIGHT_ARM_X_OUT), CASSETTE_Z)):
                bd.Rectangle(ARM_THICK, ARM_BEAM_H)
        with bd.BuildSketch(bd.Plane.XZ.offset(-FRONT_Y)):
            with bd.Locations((0.5 * (HORN_X + cass_x_right), CASSETTE_Z)):
                bd.Rectangle(cass_x_right - HORN_X, SHELL_Z - 2.0)
        bd.loft()

        # 5) Coque de la cassette arrière (Y = FRONT_Y -> REAR_Y, ouverte vers -Y)
        with bd.BuildSketch(bd.Plane.XZ.offset(-FRONT_Y)):
            with bd.Locations((ARM_CX, CASSETTE_Z)):
                bd.RectangleRounded(SHELL_X, SHELL_Z, radius=3.5)
        bd.extrude(amount=BODY_Y, dir=(0, -1, 0))

        # 6) Cavité ouverte vers l'arrière (-Y), paroi avant WALL_FRONT = 3,6 mm conservée
        with bd.BuildSketch(bd.Plane.XZ.offset(-CAV_FRONT_Y)):
            with bd.Locations((ARM_CX, CASSETTE_Z)):
                bd.Rectangle(CAV_X, CAV_Z)
        bd.extrude(amount=CAV_Y + 2.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

        # 7) Fixation couvercle arrière : 2 puits M4 horizontaux (along +Y) + logements d'écrous
        #    prisonniers ouvrant sur les flancs extérieurs (-X et +X)
        for idx, lx in enumerate(LID_BOLT_XS):
            # Puits M4 profondeur 20 mm depuis REAR_Y vers +Y (accepte M4×20 + écrou nyloc)
            with bd.Locations((lx, REAR_Y - 1.0, CASSETTE_Z)):
                with bd.Locations(bd.Rotation(-90, 0, 0)):
                    bd.Cylinder(
                        radius=M4_CLEAR_R, height=21.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )
            # Logement latéral d'écrou M4 (ouvert sur le flanc extérieur de la paroi de 9 mm)
            side = -1 if idx == 0 else 1
            x_outer = ARM_CX + side * (SHELL_X / 2.0)
            slot_x_in = lx - side * 4.1
            slot_x_out = x_outer + side * 1.0
            slot_cx = 0.5 * (slot_x_in + slot_x_out)
            slot_sx = abs(slot_x_out - slot_x_in)
            with bd.Locations((slot_cx, NUT_SLOT_Y_CENTER, CASSETTE_Z)):
                bd.Box(slot_sx, NUT_SLOT_H_Y, NUT_SLOT_W_Z, mode=bd.Mode.SUBTRACT)

        # 8) Trou central 1/4"-20 (Ø6,7 mm) centré à X=0 (axe médian tablette)
        with bd.Locations((0.0, front_y + 1.0, 0.0)):
            with bd.Locations(bd.Rotation(90, 0, 0)):
                bd.Cylinder(
                    radius=3.35, height=ARM_THICK + 4.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

        # 9) 2 trous M3 anti-rotation optionnels sur la plaque frontale (X = ±16 mm)
        for sx in (-1, 1):
            with bd.Locations((sx * 16.0, front_y + 1.0, 0.0)):
                with bd.Locations(bd.Rotation(90, 0, 0)):
                    bd.Cylinder(
                        radius=1.6, height=ARM_THICK + 4.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )

        # 10) Trous du palonnier rond 25T sur le bras droit (100 % débouchants)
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

        # 11) Trou pivot coaxial M4 sur le bras gauche (100 % débouchant)
        with bd.Locations((LEFT_ARM_X_OUT - 1.0, 0.0, 0.0)):
            with bd.Locations(bd.Rotation(0, 90, 0)):
                bd.Cylinder(
                    radius=2.15, height=ARM_THICK + 2.0,
                    align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                    mode=bd.Mode.SUBTRACT,
                )

    solid = mono.part
    solid.label = "piece3_contrepoids_monobloc"
    return solid


def build_cassette_lid() -> bd.Part:
    """Couvercle arrière 3,6 mm + jupe de centrage 2,5 mm + 2 trous M4."""
    lip_x = CAV_X - 2.0 * LID_LIP_CLEAR
    lip_z = CAV_Z - 2.0 * LID_LIP_CLEAR

    with bd.BuildPart() as lid:
        # Plaque arrière (Y = REAR_Y -> LID_REAR_Y)
        with bd.BuildSketch(bd.Plane.XZ.offset(-REAR_Y)):
            with bd.Locations((ARM_CX, CASSETTE_Z)):
                bd.RectangleRounded(SHELL_X, SHELL_Z, radius=3.5)
        bd.extrude(amount=LID_T, dir=(0, -1, 0))

        # Jupe d'alignement plongeant de 2,5 mm vers +Y dans la cavité
        with bd.BuildSketch(bd.Plane.XZ.offset(-REAR_Y)):
            with bd.Locations((ARM_CX, CASSETTE_Z)):
                bd.Rectangle(lip_x, lip_z)
        bd.extrude(amount=LID_LIP_H, dir=(0, +1, 0))

        # 2 trous M4 traversants alignés avec les écrous prisonniers
        for lx in LID_BOLT_XS:
            with bd.Locations((lx, LID_REAR_Y - 1.0, CASSETTE_Z)):
                with bd.Locations(bd.Rotation(-90, 0, 0)):
                    bd.Cylinder(
                        radius=M4_CLEAR_R, height=LID_T + 2.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                        mode=bd.Mode.SUBTRACT,
                    )

    solid = lid.part
    solid.label = "cassette_couvercle"
    return solid


def build_plates(n: int = N_PLATES) -> list[bd.Part]:
    """Pile de plaques Onward plaquée contre la paroi avant de la cavité."""
    plates = []
    for i in range(n):
        cy = CAV_FRONT_Y - 0.15 - PLATE_T / 2.0 - i * PLATE_T
        p = _box(ARM_CX, cy, CASSETTE_Z, PLATE_X, PLATE_T, PLATE_Z)
        p.label = f"plaque_onward_{i + 1}"
        plates.append(p)
    return plates


def build_foam(n: int = N_PLATES) -> bd.Part | None:
    """Mousse EVA de calage derrière la pile (comble le jeu jusqu'à la jupe du couvercle)."""
    stack_rear = CAV_FRONT_Y - 0.15 - n * PLATE_T
    lip_front = REAR_Y + LID_LIP_H + 0.15
    thick = stack_rear - lip_front
    if thick <= 0.3:
        return None
    f = _box(ARM_CX, 0.5 * (stack_rear + lip_front), CASSETTE_Z, PLATE_X, thick, PLATE_Z)
    f.label = "mousse_calage"
    return f


def build_hardware_dummies() -> list[bd.Part]:
    """Gabarits réalistes des 2 seuls boulons nécessaires : 2× M4×20 + écrous nyloc."""
    hw: list[bd.Part] = []
    for idx, lx in enumerate(LID_BOLT_XS):
        head = _cyl_y(lx, LID_REAR_Y - 4.0, CASSETTE_Z, 3.6, 4.0)
        shank = _cyl_y(lx, LID_REAR_Y, CASSETTE_Z, 2.0, 20.0)
        nut = _box(lx, NUT_SLOT_Y_CENTER, CASSETTE_Z, 7.0, 4.8, 7.0)
        b_lid = head + shank + nut
        b_lid.label = f"ref_vis_M4x20_couvercle_{idx + 1}"
        hw.append(b_lid)
    return hw


# ---------------------------------------------------------------- utilitaires
def rotate_pitch(part, angle_deg: float):
    """Rotation autour de l'axe Tilt puis placement dans le repère pièce 2."""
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


def compound(parts, label: str | None = None):
    c = bd.Compound(children=list(parts))
    if label:
        c.label = label
    return c


# ---------------------------------------------------------------- rendu CAO rapide et propre
def tessellate(part, tol: float = 0.45):
    verts, tris = part.tessellate(tol)
    v = np.array([[p.X, p.Y, p.Z] for p in verts], float)
    t = np.array(tris, int)
    return v, t


def subdivide(tri, cols, max_edge: float = 9.0, max_iters: int = 4):
    """Subdivise uniquement les très grands triangles (capé pour rester rapide)."""
    if len(tri) > 6000:
        return tri, cols
    for _ in range(max_iters):
        edges = np.stack([
            np.linalg.norm(tri[:, 1] - tri[:, 0], axis=1),
            np.linalg.norm(tri[:, 2] - tri[:, 1], axis=1),
            np.linalg.norm(tri[:, 0] - tri[:, 2], axis=1),
        ], axis=1)
        big = edges.max(axis=1) > max_edge
        if not big.any() or len(tri) + 3 * int(big.sum()) > 16000:
            break
        small_tri, small_cols = tri[~big], cols[~big]
        b, bc = tri[big], cols[big]
        m01 = (b[:, 0] + b[:, 1]) / 2.0
        m12 = (b[:, 1] + b[:, 2]) / 2.0
        m20 = (b[:, 2] + b[:, 0]) / 2.0
        sub = np.concatenate([
            np.stack([b[:, 0], m01, m20], axis=1),
            np.stack([m01, b[:, 1], m12], axis=1),
            np.stack([m20, m12, b[:, 2]], axis=1),
            np.stack([m01, m12, m20], axis=1),
        ])
        tri = np.concatenate([small_tri, sub])
        cols = np.concatenate([small_cols, np.tile(bc, (4, 1))])
    return tri, cols


def draw(ax, items, azim: float = -52, elev: float = 18, title: str = ""):
    """Projection orthographique avec ombrage Lambertien."""
    az, el = math.radians(azim), math.radians(elev)
    right = np.array([math.cos(az), -math.sin(az), 0.0])
    up = np.array([math.sin(az) * math.sin(el), math.cos(az) * math.sin(el), math.cos(el)])
    view = np.array([math.sin(az) * math.cos(el), math.cos(az) * math.cos(el), -math.sin(el)])
    polys, colors, depths = [], [], []
    light = np.array([0.42, 0.52, 0.74])
    light = light / np.linalg.norm(light)
    for part, color, alpha in items:
        v, t = tessellate(part)
        if len(t) == 0:
            continue
        tri = v[t]
        n = np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0])
        norm = np.linalg.norm(n, axis=1, keepdims=True)
        norm[norm == 0] = 1.0
        n = n / norm
        shade = 0.42 + 0.58 * np.abs(n @ light)
        base = np.array(matplotlib.colors.to_rgb(color))
        cols = np.clip(base[None, :] * shade[:, None], 0.0, 1.0)
        cols = np.concatenate([cols, np.full((len(cols), 1), alpha)], axis=1)
        tri, cols = subdivide(tri, cols)
        proj = np.stack([tri @ right, tri @ up], axis=-1)
        polys.extend(list(proj))
        colors.extend(list(cols))
        depths.extend(list(tri.mean(axis=1) @ view))
    order = np.argsort(depths)[::-1]
    coll = PolyCollection(
        [polys[i] for i in order],
        facecolors=[colors[i] for i in order],
        edgecolors="none",
    )
    ax.add_collection(coll)
    ax.set_aspect("equal")
    ax.axis("off")
    ax.set_title(title, fontsize=11.5, fontweight="bold", color="#e5e7eb", pad=8)
    ax.autoscale_view()


# ---------------------------------------------------------------- vérifications complètes
def verify_all(mono: bd.Part, lid: bd.Part, p2: bd.Part) -> dict[str, float]:
    """Audit exhaustif : perçages, paires internes, montage par le haut, collisions -66°..+45°."""
    results: dict[str, float] = {}

    # 1) Vérification de TOUS les perçages d'axe Tilt (doit être 0,00 mm³)
    print("=== 1. Vérification des perçages d'axe Tilt (doit être 0,00 mm³) ===")
    hole_probes = [
        ("pivot_M4_gauche", _cyl_x(LEFT_ARM_X_OUT - 2.0, 0.0, 0.0, 1.8, ARM_THICK + 4.0)),
        ("palonnier_25T_centre", _cyl_x(HORN_X - 2.0, 0.0, 0.0, 3.8, ARM_THICK + 4.0)),
    ]
    for deg in (0, 90, 180, 270):
        a = math.radians(deg)
        hy, hz = (ptm.HORN_PCD / 2.0) * math.cos(a), (ptm.HORN_PCD / 2.0) * math.sin(a)
        hole_probes.append(
            (f"palonnier_25T_M3_{deg}deg", _cyl_x(HORN_X - 2.0, hy, hz, 1.5, ARM_THICK + 4.0))
        )
    max_hole_block = 0.0
    for name, probe in hole_probes:
        ov = overlap(mono, probe)
        max_hole_block = max(max_hole_block, ov)
        print(f"  {name:28s}: {ov:6.2f} mm³")
    results["max_hole_block"] = max_hole_block

    # 2) Collisions internes (couvercle, 6 plaques max, 3 plaques + mousse, visserie)
    print("\n=== 2. Collisions internes (doit être 0,00 mm³ partout) ===")
    plates_3 = build_plates(N_PLATES)
    foam_3 = build_foam(N_PLATES)
    plates_6 = build_plates(MAX_PLATES)
    hw = build_hardware_dummies()
    pairs = [
        ("monobloc vs couvercle", mono, lid),
        ("monobloc vs 3 plaques", mono, compound(plates_3)),
        ("couvercle vs 3 plaques", lid, compound(plates_3)),
        ("monobloc vs 6 plaques (max)", mono, compound(plates_6)),
        ("couvercle vs 6 plaques (max)", lid, compound(plates_6)),
        ("visserie M4 vs monobloc", compound(hw), mono),
        ("visserie M4 vs couvercle", compound(hw), lid),
    ]
    if foam_3 is not None:
        pairs += [
            ("mousse vs monobloc", foam_3, mono),
            ("mousse vs couvercle", foam_3, lid),
            ("mousse vs plaques", foam_3, compound(plates_3)),
        ]
    max_internal = 0.0
    for pname, a, b in pairs:
        ov = overlap(a, b)
        max_internal = max(max_internal, ov)
        print(f"  {pname:30s}: {ov:6.2f} mm³")
    results["max_internal"] = max_internal

    # 3) Vérification du chemin de montage vertical (descente par le haut sur pièce 2 + MG996R)
    print("\n=== 3. Vérification montage vertical par le haut (sans palonnier 25T) ===")
    mg_tilt = (
        ptm.build_mg996r_dummy()
        .rotate(bd.Axis.Y, 90)
        .translate((ptm.TILT_POCKET_BACK_X, ptm.TILT_Y, ptm.TILT_Z_LOCAL))
    )
    max_drop_ov = 0.0
    for dz in (0.0, 5.0, 10.0, 20.0, 35.0, 50.0):
        m_drop = mono.translate((PIVOT[0], PIVOT[1], PIVOT[2] + dz))
        ov_p2 = overlap(m_drop, p2)
        ov_srv = overlap(m_drop, mg_tilt)
        max_drop_ov = max(max_drop_ov, ov_p2, ov_srv)
    print(f"  Descente Z +50 -> 0 mm vs pièce 2 + MG996R : {max_drop_ov:.2f} mm³")
    results["max_drop_ov"] = max_drop_ov

    # 4) Collisions contre pièce 2 et MG996R Tilt sur TOUTE la course -66° .. +45°
    print("\n=== 4. Collisions vs pièce 2 & MG996R Tilt (-66° .. +45°) ===")
    angles = (-66, -45, -30, 0, 15, 30, 40, 45)
    moving_all = compound([mono, lid] + hw)
    cass_only_probe = _box(ARM_CX, -CASSETTE_CENTER, CASSETTE_Z, SHELL_X, BODY_Y + LID_T, SHELL_Z)
    max_ext = 0.0
    min_gap_p2 = 999.0
    row = []
    for ang in angles:
        m_rot = rotate_pitch(moving_all, ang)
        ov_p2 = overlap(m_rot, p2)
        ov_srv = overlap(m_rot, mg_tilt)
        max_ext = max(max_ext, ov_p2, ov_srv)
        gap = rotate_pitch(cass_only_probe, ang).distance(p2)
        min_gap_p2 = min(min_gap_p2, gap)
        row.append(f"{ang:+d}°={ov_p2 + ov_srv:.1f}")
    print("  " + "  ".join(row))
    print(f"  Jeu minimal cassette <-> pièce 2 sur [-66°..+45°] : {min_gap_p2:.2f} mm")
    results["max_external"] = max_ext
    results["min_gap_p2"] = min_gap_p2

    assert max_hole_block < 0.01, f"Perçage axe Tilt bouché ({max_hole_block:.2f} mm³) !"
    assert max_internal < 0.01, f"Collision interne détectée ({max_internal:.2f} mm³) !"
    assert max_drop_ov < 0.01, f"Montage vertical bloqué ({max_drop_ov:.2f} mm³) !"
    assert max_ext < 0.01, f"Collision vs pièce 2 / MG996R ({max_ext:.2f} mm³) !"
    return results


def write_html(results: dict[str, float]) -> None:
    html = f"""<!DOCTYPE html>
<html lang="fr"><head><meta charset="utf-8">
<title>Patate Tilt — Contrepoids Monobloc Onward (v2.2)</title>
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
<div class="img-wrap"><img src="cad_tilt_cassette_onward_v2_2.png" alt="Patate Tilt contrepoids monobloc Onward v2.2"></div>
<div class="grid">
<div class="card"><h3>Architecture Monobloc</h3>
<div class="kpi"><div><div class="lbl">Pièces 3D</div><div class="val ok">2 pièces</div></div>
<div><div class="lbl">Visserie</div><div class="val ok">2× M4×20</div></div>
<div><div class="lbl">Centre / axe</div><div class="val sky">94 mm</div></div></div>
<ul><li><code>piece3_contrepoids_monobloc</code> : plaque Ulanzi + bras alignés + cassette fusionnée</li>
<li><code>cassette_couvercle</code> : couvercle arrière à jupe de centrage (2,5 mm)</li>
<li>Logement <code>77,6 × 23,0 × 39,2 mm</code> : 3–4 plaques Onward nominales (place pour 6)</li>
<li>Montage direct par le haut sur pièce 2 + MG996R (vérifié <code>0,00 mm³</code>)</li></ul></div>
<div class="card"><h3>Équilibrage &amp; Calibration</h3>
<ul><li>Couple avant (Dell 395 g + Ulanzi ~75 g + avant pièce 3) ≈ <code>2,8 kg·cm</code></li>
<li>Tare arrière monobloc + couvercle + 2× M4 ≈ <code>0,60 kg·cm</code></li>
<li><strong>3 plaques Onward</strong> (~195 g à 94 mm) : <strong>≈ <code>2,43 kg·cm</code></strong> (léger résiduel nez bas ~0,37 kg·cm = idéal !)</li>
<li><strong>4 plaques Onward</strong> (~260 g) : <code>3,04 kg·cm</code> (si micro/accessoires ajoutés)</li>
<li>Réglage fin par rondelles acier + mousse EVA derrière la pile</li></ul></div>
<div class="card"><h3>Impression 3D (PETG conseillé)</h3>
<ul><li><code>piece3_contrepoids_monobloc.stl</code> : à plat sur face avant (<code>Z=0</code>), pentes ≤ 42° — <strong>supports plateau uniquement</strong> sous le pont central 55 mm (0 support dans la cavité)</li>
<li><code>cassette_couvercle.stl</code> : retourné à plat (<code>Z=0</code>) — <strong>0 support</strong></li>
<li>4 périmètres, remplissage 30–35 % gyroïde</li>
<li><strong>0 insert laiton</strong> : 2 logements d'écrous prisonniers M4 intégrés dans les parois de 9 mm</li></ul></div>
<div class="card"><h3>Vérifications CAD (OpenCASCADE)</h3>
<div class="kpi"><div><div class="lbl">Collisions</div><div class="val ok">{results['max_internal'] + results['max_external']:.2f} mm³</div></div>
<div><div class="lbl">Course Tilt</div><div class="val ok">−66°..+45°</div></div>
<div><div class="lbl">Jeu min p2</div><div class="val yel">+{results['min_gap_p2']:.1f} mm</div></div></div>
<ul><li>Perçages d'axe Tilt (25T + 4×M3 + pivot M4) vérifiés libres (<code>0,00 mm³</code>)</li>
<li>Montage vertical par le haut sur pièce 2 + MG996R vérifié (<code>0,00 mm³</code>)</li>
<li>Collisions internes (3 à 6 plaques + mousse + couvercle + vis M4) : <code>0,00 mm³</code></li>
<li>Course complète <code>−66°..+45°</code> contre pièce 2 &amp; MG996R : <code>0,00 mm³</code></li></ul></div>
</div>
<div class="note"><strong>Quincaillerie minimale :</strong> 4 plaques Onward (RONA 35056163 — 3 utilisées + 1 de réserve), <strong>2× vis M4×20 + 2× écrous frein M4</strong>, mousse EVA ~10 mm découpée à <code>76 × 38 mm</code>.</div>
</body></html>"""
    path = HERE / "tilt-cassette-onward-v2_2.html"
    path.write_text(html, encoding="utf-8")
    print("HTML:", path)


def main() -> None:
    p2 = ptm.build_piece2_plateau_bras()
    mono = build_piece3_monobloc()
    lid = build_cassette_lid()
    plates = build_plates(N_PLATES)
    foam = build_foam(N_PLATES)
    hw = build_hardware_dummies()
    tablet, clamp = tablet_dummy(), clamp_dummy()

    # --- audit géométrique complet
    results = verify_all(mono, lid, p2)

    # --- nettoyage d'anciens fichiers de la version 2 pièces / entretoises
    for pattern in ("entretoises_*", "assemblage_cassette_*", "piece3_bras_cassette.*", "cassette_corps.*"):
        for old in OUT.glob(pattern):
            old.unlink()

    # --- exports imprimables (déjà orientés à plat sur Z=0 !)
    # piece3_contrepoids_monobloc : face avant (+Y -> -Z par rot -90° autour X) posée à plat sur Z=0,
    # ouverture de la cassette (-Y -> +Z) dirigée vers le HAUT -> 0 support dans la cavité !
    mono_print = mono.rotate(bd.Axis.X, -90)
    bb_m = mono_print.bounding_box()
    mono_print = mono_print.translate((-ARM_CX, 0.0, -bb_m.min.Z))
    mono_print.label = "piece3_contrepoids_monobloc"

    # cassette_couvercle : face arrière plate (-Y -> -Z par rot +90° autour X) posée sur Z=0,
    # jupe de centrage (+Y -> +Z) dirigée vers le HAUT -> 0 support !
    lid_print = lid.translate((-ARM_CX, -REAR_Y, -CASSETTE_Z)).rotate(bd.Axis.X, 90)
    bb_l = lid_print.bounding_box()
    lid_print = lid_print.translate((0.0, 0.0, -bb_l.min.Z))
    lid_print.label = "cassette_couvercle"

    # Vérification programmatique des orientations d'impression (Z=0 = face plane porteuse)
    # mono_print : face avant Ulanzi (67,1×42) à Z=0, cavité ouverte à Z_max (~145 mm)
    assert abs(mono_print.bounding_box().min.Z) < 0.01
    # lid_print : plaque 3,6 mm à Z=0..3,6, jupe 2,5 mm à Z=3,6..6,1 -> aire à Z=0 > aire à Z=6,1
    assert abs(lid_print.bounding_box().min.Z) < 0.01
    assert abs(lid_print.bounding_box().size.Z - (LID_T + LID_LIP_H)) < 0.05

    print("\n=== 5. Exports imprimables STL / STEP (posés à plat sur Z=0) ===")
    for part, name in [
        (mono_print, "piece3_contrepoids_monobloc"),
        (lid_print, "cassette_couvercle"),
    ]:
        bd.export_stl(part, str(OUT / f"{name}.stl"), tolerance=0.05, angular_tolerance=0.1)
        bd.export_step(part, str(OUT / f"{name}.step"))
        bb = part.bounding_box()
        est_g = part.volume / 1000.0 * 1.27 * 0.58  # PETG 4 périmètres + 35 % gyroïde
        print(
            f"  [OK] {name:28s}: vol={part.volume / 1000.0:5.1f} cm³ (~{est_g:4.0f} g PETG)  "
            f"BB=({bb.size.X:.1f} × {bb.size.Y:.1f} × {bb.size.Z:.1f} mm)  Zmin={bb.min.Z:.2f}"
        )

    # --- sous-assemblage de référence (repère pièce 3)
    sub_children = [mono, lid] + plates + ([foam] if foam is not None else []) + hw
    sub_asm = compound(sub_children, label="assemblage_monobloc_v2_2")
    sub_step = OUT / "assemblage_monobloc_v2_2.step"
    bd.export_step(sub_asm, str(sub_step))
    print(f"  [OK] {sub_step.name}")

    # --- rendu 4 panneaux (thème sombre studio)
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
        (rotate_pitch(mono, rest), "#38bdf8", 1.0),
        (rotate_pitch(lid, rest), "#ef4444", 1.0),
    ] + [(rotate_pitch(h, rest), "#cbd5e1", 1.0) for h in hw]

    # Éclaté : 3 plaques + mousse + couvercle reculés vers -Y
    exploded = [(mono, "#38bdf8", 1.0)]
    shades = ["#64748b", "#475569", "#64748b"]
    for i, (plate, shade) in enumerate(zip(plates, shades)):
        exploded.append((plate.translate((0.0, -32.0 - i * 10.0, 0.0)), shade, 1.0))
    if foam is not None:
        exploded.append((foam.translate((0.0, -32.0 - len(plates) * 10.0 - 4.0, 0.0)), "#facc15", 1.0))
    exploded.append((lid.translate((0.0, -48.0 - len(plates) * 10.0, 0.0)), "#ef4444", 1.0))

    # Vue de côté : course complète -45° / +15° / +45°
    side_items = [(p2, "#94a3b8", 0.65), (mg_tilt, "#374151", 0.7)]
    for ang, alpha in [(-45.0, 0.30), (45.0, 0.35), (rest, 1.0)]:
        side_items += [
            (rotate_pitch(tablet, ang), "#475569", alpha),
            (rotate_pitch(mono, ang), "#38bdf8", alpha),
            (rotate_pitch(lid, ang), "#ef4444", alpha),
        ]

    # Vue orientation impression (à plat sur Z=0 : face Ulanzi en bas, ouverture cassette en haut)
    print_view = [
        (mono_print, "#38bdf8", 1.0),
        (lid_print.translate((115.0, 0.0, 0.0)), "#ef4444", 1.0),
    ]

    fig, axes = plt.subplots(2, 2, figsize=(15, 11))
    fig.patch.set_facecolor("#0e1117")
    for ax in axes.flat:
        ax.set_facecolor("#151a22")
    draw(axes[0, 0], asm_items, azim=-52, elev=16,
         title="Vue 3/4 assemblée — Monobloc repos +15° (centre 94 mm)")
    draw(axes[0, 1], exploded, azim=-50, elev=18,
         title="Éclaté : 3 plaques + mousse + couvercle (place pour 6 plaques)")
    draw(axes[1, 0], side_items, azim=90, elev=0,
         title="Course complète : −45° / +15° / +45° (0,00 mm³ collision)")
    draw(axes[1, 1], print_view, azim=-40, elev=24,
         title="Orientation impression sur plateau Z=0 (2 pièces · 2 vis M4)")

    fig.suptitle(
        "Patate Tilt v2.2 MONOBLOC — Pièce 3 + contrepoids Onward (2 pièces · −66°..+45° · 0 collision)",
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
