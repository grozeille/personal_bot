"""
Générateur CAO paramétrique (build123d / OpenCASCADE) — Berceau glissière + loquet motorisé MG90S
pour la tablette Dell Venue 8 Pro 5830 (MuseTablet).

Principe mécanique (unités : mm, Z vers le haut, +Y = AVANT / écran, -Y = ARRIÈRE / bras Tilt) :
  - La tablette (216 × 130 × 9 mm) glisse verticalement par le haut dans un berceau en U imprimé 3D.
  - Le dos du berceau reprend exactement l'interface de `piece3_support_ulanzi`
    (trou central 1/4"-20 + 2 trous M3 anti-rotation à ±16 mm) : aucun redesign du bras nécessaire !
  - Un micro-servo MG90S (~13 g, engrenages métal, canal 3 du PCA9685) est fixé au coin supérieur droit
    (X = +119 mm, Z = +69 mm), entièrement HORS du couloir de sortie de la tablette (|X| <= 108 mm)
    et loin de la webcam centrée (X = 0).
  - Son loquet en L :
      * VERROUILLÉ (0°)   : bras rabattu au-dessus du coin haut droit + crochet devant le rebord noir
                            (écran et webcam 100 % dégagés).
      * DÉVERROUILLÉ (90°): pivote à la verticale à X >= +110,5 mm -> couloir de sortie vertical
                            100 % libre pour prendre la tablette d'une main !
  - Un ergot manuel permet aussi d'ouvrir le loquet au doigt même si le Raspberry Pi est éteint.

Exécution :
  python hardware/cad/generate_tablet_dock_latch.py
"""

from __future__ import annotations

import math
from pathlib import Path
import build123d as bd

OUT_DIR = Path(__file__).resolve().parent / "out"
OUT_DIR.mkdir(parents=True, exist_ok=True)

# ==============================================================================
# PARAMÈTRES GLOBAUX (mm)
# ==============================================================================

# Tablette Dell Venue 8 Pro 5830
TABLET_W = 216.0
TABLET_H = 130.0
TABLET_T = 9.0
CLR_XY = 0.6          # jeu latéral / fond de glissière par côté
CLR_FRONT = 0.8       # jeu avant (écran -> lèvre de retenue)

# Berceau en U
BACK_T = 6.5          # Y = -6.5 .. 0.0 (logement vis fraisées à fleur derrière la tablette)
RAIL_WALL = 4.0       # épaisseur des montants latéraux
LIP_W = 5.5           # largeur de la lèvre avant retenant la bordure noire
LIP_T = 3.8           # épaisseur avant de la lèvre (Y = 9.8 .. 13.6)
BOTTOM_T = 5.0        # épaisseur de la tablette d'appui basse
RAIL_TOP_Z = 34.0     # les rails latéraux s'arrêtent sous le haut (insertion facile + accès boutons)
BACK_OUTER_W = TABLET_W + 2 * (CLR_XY + RAIL_WALL)   # 225.2 mm
BACK_BOT_Z = -TABLET_H / 2.0 - 0.5 - BOTTOM_T        # -70.5 mm
BACK_TOP_Z = TABLET_H / 2.0 + 0.5                    # +65.5 mm
FRONT_LIP_Y0 = TABLET_T + CLR_FRONT                  # +9.8 mm
FRONT_LIP_Y1 = FRONT_LIP_Y0 + LIP_T                  # +13.6 mm

# Micro-servo MG90S (engrenages métal, ~13 g)
MG90S_BODY_L = 22.8
MG90S_BODY_W = 12.2
MG90S_EAR_SPAN = 32.2
MG90S_EAR_HOLE_SPAN = 27.5
MG90S_EAR_THICK = 2.5
MG90S_BELOW_EAR = 15.5     # bas boîtier -> dessous oreilles
MG90S_ABOVE_EAR = 7.0      # dessous oreilles -> sommet boîtier (inclut ép. oreille)
MG90S_SHAFT_LEN = 6.0      # dépassement d'arbre au-dessus du boîtier
MG90S_SHAFT_OFFSET = 5.9   # distance extrémité boîtier -> centre arbre

# Position du pivot MG90S (arbre pointant vers +Y avant, tout à droite hors couloir de sortie !)
PIVOT_X = 119.0
PIVOT_Z = 69.0
# Le corps du MG90S est posé verticalement (axe long = Z) pour que tout reste compact en largeur :
# extrémité haute (arbre) à Z = +69.0, corps s'étendant vers le bas (Z = 69 - (22.8 - 5.9) = +52.1 .. +74.9)
SERVO_BODY_TOP_Z = PIVOT_Z + MG90S_SHAFT_OFFSET                 # +74.9 mm
SERVO_BODY_BOT_Z = SERVO_BODY_TOP_Z - MG90S_BODY_L              # +52.1 mm
SERVO_BODY_CZ = 0.5 * (SERVO_BODY_TOP_Z + SERVO_BODY_BOT_Z)     # +63.5 mm
# Face d'appui des oreilles MG90S (le servo s'insère par l'arrière -Y) :
# - corps arrière : Y = -18.0 .. -2.5
# - oreilles : Y = -2.5 .. 0.0
# - sommet boîtier : Y = +4.5
# - bout d'arbre : Y = +10.5 mm (juste devant la face écran Y = +9.0 mm !)
SERVO_EAR_Y = -2.5
SERVO_TOP_Y = SERVO_EAR_Y + MG90S_ABOVE_EAR                     # +4.5 mm
SERVO_SHAFT_TIP_Y = SERVO_TOP_Y + MG90S_SHAFT_LEN               # +10.5 mm

# Angle de déverrouillage (rotation horaire vue de face +Y => bras rabattu à gauche pivote vers +Z)
UNLOCK_ANGLE_DEG = 92.0


def build_ref_tablet() -> bd.Part:
    """Gabarit visuel Dell Venue 8 Pro 5830 (216 × 130 × 9 mm) + repère webcam centrée."""
    with bd.BuildPart() as tab:
        with bd.BuildSketch(bd.Plane.XZ):
            bd.RectangleRounded(TABLET_W, TABLET_H, radius=6.0)
        bd.extrude(amount=TABLET_T, dir=(0, 1, 0))
        # Repère webcam frontale en haut au centre (X=0, Z=+59 mm)
        with bd.Locations((0, TABLET_T + 0.1, TABLET_H / 2.0 - 6.0)):
            with bd.Locations(bd.Rotation(-90, 0, 0)):
                bd.Cylinder(radius=3.0, height=0.8, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
    return tab.part


def build_ref_mg90s() -> bd.Part:
    """Gabarit réaliste du micro-servo MG90S à la position exacte d'assemblage."""
    ear_total_z = MG90S_EAR_SPAN
    ear_hole_dz = MG90S_EAR_HOLE_SPAN / 2.0

    with bd.BuildPart() as s:
        # Boîtier principal (Y = SERVO_EAR_Y - 15.5 .. SERVO_TOP_Y)
        with bd.BuildSketch(bd.Plane.XZ.offset(-SERVO_TOP_Y)):
            with bd.Locations((PIVOT_X, SERVO_BODY_CZ)):
                bd.Rectangle(MG90S_BODY_W, MG90S_BODY_L)
        bd.extrude(amount=MG90S_BELOW_EAR + MG90S_ABOVE_EAR, dir=(0, -1, 0))

        # Oreilles de fixation (Y = SERVO_EAR_Y .. SERVO_EAR_Y + 2.5)
        with bd.BuildSketch(bd.Plane.XZ.offset(-SERVO_EAR_Y)):
            with bd.Locations((PIVOT_X, SERVO_BODY_CZ)):
                bd.Rectangle(MG90S_BODY_W, ear_total_z)
        bd.extrude(amount=MG90S_EAR_THICK, dir=(0, 1, 0))

        # Trous Ø2,2 mm des oreilles
        for sz in (-1, 1):
            with bd.Locations((PIVOT_X, SERVO_EAR_Y - 0.5, SERVO_BODY_CZ + sz * ear_hole_dz)):
                with bd.Locations(bd.Rotation(-90, 0, 0)):
                    bd.Cylinder(radius=1.1, height=MG90S_EAR_THICK + 1.5,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # Bossage rond d'engrenage + arbre de sortie Ø4,8 mm pointant vers +Y
        with bd.Locations((PIVOT_X, SERVO_TOP_Y, PIVOT_Z)):
            with bd.Locations(bd.Rotation(-90, 0, 0)):
                bd.Cylinder(radius=5.6, height=1.5, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
                bd.Cylinder(radius=2.4, height=MG90S_SHAFT_LEN, align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
    return s.part


def build_dock_cradle() -> bd.Part:
    """Pièce 1 — Berceau glissière imprimable 3D avec interface piece3 + support latéral MG90S."""
    back_h = BACK_TOP_Z - BACK_BOT_Z
    back_cz = 0.5 * (BACK_TOP_Z + BACK_BOT_Z)
    inner_half_x = TABLET_W / 2.0 + CLR_XY  # 108.6 mm
    outer_half_x = BACK_OUTER_W / 2.0       # 112.6 mm

    with bd.BuildPart() as cradle:
        # 1) Plaque dorsale plane (Y = -BACK_T .. 0.0)
        with bd.BuildSketch(bd.Plane.XZ):
            with bd.Locations((0, back_cz)):
                bd.RectangleRounded(BACK_OUTER_W, back_h, radius=8.0)
        bd.extrude(amount=BACK_T, dir=(0, -1, 0))

        # 2) Évidements d'allègement symétriques traversants (conservent une colonne centrale rigide pour piece3)
        for sx in (-1, 1):
            with bd.BuildSketch(bd.Plane.XZ.offset(-1.0)):
                with bd.Locations((sx * 63.0, -2.0)):
                    bd.RectangleRounded(64.0, 86.0, radius=8.0)
            bd.extrude(amount=BACK_T + 3.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

        # 3) Étagère basse + lèvre avant de retenue
        with bd.BuildSketch(bd.Plane.XY.offset(BACK_BOT_Z)):
            with bd.Locations((0, 0.5 * (FRONT_LIP_Y1 - BACK_T))):
                bd.Rectangle(BACK_OUTER_W, FRONT_LIP_Y1 + BACK_T)
        bd.extrude(amount=BOTTOM_T)
        with bd.BuildSketch(bd.Plane.XY.offset(BACK_BOT_Z + BOTTOM_T)):
            with bd.Locations((0, 0.5 * (FRONT_LIP_Y0 + FRONT_LIP_Y1))):
                bd.Rectangle(BACK_OUTER_W - 2.0, LIP_T)
        bd.extrude(amount=6.0)

        # 4) Glissières latérales en C (droite & gauche, ouvertes en haut pour glisser la tablette)
        rail_h = RAIL_TOP_Z - BACK_BOT_Z
        rail_cz = 0.5 * (RAIL_TOP_Z + BACK_BOT_Z)
        for sx in (-1, 1):
            wx = sx * (inner_half_x + RAIL_WALL / 2.0)
            # Flanc latéral
            with bd.BuildSketch(bd.Plane.XZ.offset(-FRONT_LIP_Y1)):
                with bd.Locations((wx, rail_cz)):
                    bd.Rectangle(RAIL_WALL, rail_h)
            bd.extrude(amount=FRONT_LIP_Y1 + BACK_T, dir=(0, -1, 0))
            # Lèvre avant (couvre la bordure noire)
            lx = sx * (inner_half_x - LIP_W / 2.0 + RAIL_WALL)
            with bd.BuildSketch(bd.Plane.XZ.offset(-FRONT_LIP_Y1)):
                with bd.Locations((lx, rail_cz)):
                    bd.Rectangle(LIP_W + RAIL_WALL, rail_h)
            bd.extrude(amount=LIP_T, dir=(0, -1, 0))

        # 5) Interface exacte `piece3_support_ulanzi` au centre (X=0, Z=0)
        #    Trou central 1/4"-20 (Ø6,7 mm) + 2× M3 anti-rotation (±16 mm) + lamages affleurants côté tablette
        with bd.Locations((0, 1.0, 0)):
            with bd.Locations(bd.Rotation(90, 0, 0)):
                bd.Cylinder(radius=3.35, height=BACK_T + 2.0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN), mode=bd.Mode.SUBTRACT)
        with bd.Locations((0, 0.5, 0)):
            with bd.Locations(bd.Rotation(90, 0, 0)):
                bd.Cylinder(radius=5.8, height=3.8,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN), mode=bd.Mode.SUBTRACT)
        for sx in (-1, 1):
            with bd.Locations((sx * 16.0, 1.0, 0)):
                with bd.Locations(bd.Rotation(90, 0, 0)):
                    bd.Cylinder(radius=1.65, height=BACK_T + 2.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN), mode=bd.Mode.SUBTRACT)
            with bd.Locations((sx * 16.0, 0.5, 0)):
                with bd.Locations(bd.Rotation(90, 0, 0)):
                    bd.Cylinder(radius=3.2, height=3.2,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN), mode=bd.Mode.SUBTRACT)

        # 6) Support latéral droit du micro-servo MG90S (100 % à X >= +109.2 mm -> couloir vertical libre !)
        #    Relié au rail droit et à la plaque dorsale via un gousset rigide.
        mount_x0 = 109.2
        mount_x1 = PIVOT_X + MG90S_BODY_W / 2.0 + 4.5   # 129.6 mm
        mount_w = mount_x1 - mount_x0
        mount_cx = 0.5 * (mount_x0 + mount_x1)
        mount_z0 = SERVO_BODY_BOT_Z - 9.0               # +43.1 mm
        mount_z1 = SERVO_BODY_TOP_Z + 8.5               # +83.4 mm
        mount_h = mount_z1 - mount_z0
        mount_cz = 0.5 * (mount_z0 + mount_z1)
        # Bride de fixation des oreilles (Y = SERVO_EAR_Y .. +2.5 mm, ép. 5 mm)
        with bd.BuildSketch(bd.Plane.XZ.offset(-SERVO_EAR_Y)):
            with bd.Locations((mount_cx, mount_cz)):
                bd.RectangleRounded(mount_w, mount_h, radius=4.0)
        bd.extrude(amount=5.0, dir=(0, 1, 0))

        # Pont arrière reliant la bride MG90S au dos du berceau (Y = -BACK_T .. SERVO_EAR_Y)
        with bd.BuildSketch(bd.Plane.XZ.offset(-SERVO_EAR_Y)):
            with bd.Locations((111.2, 51.0)):
                bd.Rectangle(5.0, 22.0)
        bd.extrude(amount=BACK_T + SERVO_EAR_Y, dir=(0, -1, 0))

        # Renfort entre la glissière droite et le support MG90S (Z = 28..50)
        with bd.BuildSketch(bd.Plane.XZ.offset(-SERVO_EAR_Y)):
            bd.Polygon(
                (inner_half_x + 0.6, RAIL_TOP_Z - 6.0),
                (mount_x1, mount_z0 + 1.0),
                (mount_x0, mount_z0 + 1.0),
                (inner_half_x + 0.6, RAIL_TOP_Z),
            )
        bd.extrude(amount=5.0, dir=(0, 1, 0))
        with bd.BuildSketch(bd.Plane.XZ.offset(-SERVO_EAR_Y)):
            bd.Polygon(
                (inner_half_x + 0.6, RAIL_TOP_Z - 6.0),
                (mount_x0 + 3.0, mount_z0 + 1.0),
                (inner_half_x + 0.6, mount_z0 + 1.0),
            )
        bd.extrude(amount=BACK_T + SERVO_EAR_Y, dir=(0, -1, 0))

        # Poche traversante pour le boîtier MG90S (jeu 0,4 mm)
        with bd.BuildSketch(bd.Plane.XZ.offset(10.0)):
            with bd.Locations((PIVOT_X, SERVO_BODY_CZ)):
                bd.Rectangle(MG90S_BODY_W + 0.8, MG90S_BODY_L + 0.8)
        bd.extrude(amount=22.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

        # 2 trous pilotes M2 (Ø1,8 mm) aux oreilles du MG90S (entraxe 27,5 mm)
        ear_hole_dz = MG90S_EAR_HOLE_SPAN / 2.0
        for sz in (-1, 1):
            with bd.Locations((PIVOT_X, SERVO_EAR_Y - 0.5, SERVO_BODY_CZ + sz * ear_hole_dz)):
                with bd.Locations(bd.Rotation(-90, 0, 0)):
                    bd.Cylinder(radius=0.9, height=7.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN), mode=bd.Mode.SUBTRACT)

    return cradle.part


def build_latch_part() -> bd.Part:
    """
    Pièce 2 — Loquet came en L imprimable 3D (centré sur l'axe du MG90S (PIVOT_X, PIVOT_Z)).
    Position 0° (VERROUILLÉ) :
      - Bras vers -X passant au-dessus du coin haut droit (Z = +65,9..+73,5 mm, Y = +0,2..+14,0 mm)
      - Crochet avant retombant devant la bordure noire (X = +72..+88 mm, Z = +59,0..+66,2 mm, Y = +9,8..+14,0 mm)
      - Ergot manuel vers +X pour ouverture au doigt même sans courant !
    """
    hub_y0 = SERVO_TOP_Y + 0.8        # +5.3 mm (jeu 0,8 mm devant le boîtier servo)
    hub_y1 = FRONT_LIP_Y1 + 0.8       # +14.4 mm
    hook_y0 = FRONT_LIP_Y0            # +9.8 mm (0,8 mm devant l'écran à +9,0 mm)
    arm_y0 = 0.2                      # au-dessus de la tablette (Y = 0..+9,0)

    with bd.BuildPart() as latch:
        # 1) Moyeu cylindrique sur l'axe MG90S (Ø14 mm)
        with bd.Locations((PIVOT_X, hub_y0, PIVOT_Z)):
            with bd.Locations(bd.Rotation(-90, 0, 0)):
                bd.Cylinder(radius=7.0, height=hub_y1 - hub_y0,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))

        # 2) Bras horizontal de retenue au-dessus du bord haut de la tablette (X = +71 .. PIVOT_X)
        #    Dessous à Z = +65,9 mm (0,9 mm au-dessus du haut tablette +65,0 mm)
        arm_len = PIVOT_X - 71.0
        with bd.BuildSketch(bd.Plane.XZ.offset(-hub_y1)):
            with bd.Locations((71.0 + arm_len / 2.0, 69.7)):
                bd.RectangleRounded(arm_len, 7.6, radius=2.5)
        bd.extrude(amount=hub_y1 - arm_y0, dir=(0, -1, 0))

        # 3) Crochet avant descendant devant la bordure noire supérieure (Z = 59.0 .. 67.5)
        with bd.BuildSketch(bd.Plane.XZ.offset(-hub_y1)):
            with bd.Locations((79.5, 63.2)):
                bd.RectangleRounded(17.0, 8.6, radius=2.2)
        bd.extrude(amount=hub_y1 - hook_y0, dir=(0, -1, 0))

        # 4) Ergot de déverrouillage manuel côté droit (+X) : utilisable au doigt hors tension
        with bd.BuildSketch(bd.Plane.XZ.offset(-hub_y1)):
            with bd.Locations((PIVOT_X + 12.5, PIVOT_Z)):
                bd.RectangleRounded(20.0, 6.4, radius=2.5)
        bd.extrude(amount=hub_y1 - hub_y0, dir=(0, -1, 0))

        # 5) Empreinte d'arbre / vis centrale M2 (Ø2,6 mm traversant + poche palonnier MG90S à l'arrière)
        with bd.Locations((PIVOT_X, hub_y0 - 0.5, PIVOT_Z)):
            with bd.Locations(bd.Rotation(-90, 0, 0)):
                bd.Cylinder(radius=1.3, height=(hub_y1 - hub_y0) + 1.5,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN), mode=bd.Mode.SUBTRACT)
                bd.Cylinder(radius=3.5, height=3.2,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN), mode=bd.Mode.SUBTRACT)
        # Fente palonnier plastique MG90S côté -Y
        with bd.BuildSketch(bd.Plane.XZ.offset(-hub_y0 + 0.5)):
            with bd.Locations((PIVOT_X - 6.0, PIVOT_Z)):
                bd.SlotOverall(16.0, 4.4)
        bd.extrude(amount=2.8, dir=(0, 1, 0), mode=bd.Mode.SUBTRACT)

    return latch.part


def rotate_latch_about_pivot(part: bd.Part, angle_deg: float) -> bd.Part:
    """Fait pivoter le loquet autour de l'axe Y passant par (PIVOT_X, 0, PIVOT_Z)."""
    axis = bd.Axis((PIVOT_X, 0.0, PIVOT_Z), (0.0, 1.0, 0.0))
    return part.rotate(axis, angle_deg)


def build_all():
    cradle = build_dock_cradle()
    latch_locked = build_latch_part()
    latch_unlocked = rotate_latch_about_pivot(latch_locked, UNLOCK_ANGLE_DEG)
    mg90s = build_ref_mg90s()
    tablet = build_ref_tablet()

    # Vérification mathématique du couloir vertical libre en position déverrouillée !
    unlocked_bb = latch_unlocked.bounding_box()
    print(f"Cradle bbox   : X=[{cradle.bounding_box().min.X:.1f}, {cradle.bounding_box().max.X:.1f}] "
          f"Y=[{cradle.bounding_box().min.Y:.1f}, {cradle.bounding_box().max.Y:.1f}] "
          f"Z=[{cradle.bounding_box().min.Z:.1f}, {cradle.bounding_box().max.Z:.1f}] "
          f"vol={cradle.volume / 1000.0:.1f} cm3")
    print(f"Latch locked  : X=[{latch_locked.bounding_box().min.X:.1f}, {latch_locked.bounding_box().max.X:.1f}] "
          f"Y=[{latch_locked.bounding_box().min.Y:.1f}, {latch_locked.bounding_box().max.Y:.1f}] "
          f"Z=[{latch_locked.bounding_box().min.Z:.1f}, {latch_locked.bounding_box().max.Z:.1f}] "
          f"vol={latch_locked.volume / 1000.0:.1f} cm3")
    print(f"Latch unlocked ({UNLOCK_ANGLE_DEG:.0f} deg): X_min={unlocked_bb.min.X:.1f} mm "
          f"(tablet max X = +{TABLET_W/2:.1f} mm -> marge = {unlocked_bb.min.X - TABLET_W/2:.1f} mm)")

    # Poids estimé PLA (30% remplissage ≈ densité effective ~0.55 g/cm3)
    est_g = (cradle.volume + latch_locked.volume) / 1000.0 * 0.55 + 13.4
    print(f"Poids estime berceau + loquet + MG90S : ~{est_g:.0f} g")

    if unlocked_bb.min.X <= TABLET_W / 2.0 + 0.5:
        raise RuntimeError(f"Collision couloir vertical ! unlocked min X={unlocked_bb.min.X:.1f} <= {TABLET_W/2 + 0.5:.1f}")

    # Export STL à plat + STEP
    cradle_stl = cradle.rotate(bd.Axis.X, -90)
    cradle_stl = cradle_stl.translate((0, 0, -cradle_stl.bounding_box().min.Z))
    bd.export_stl(cradle_stl, str(OUT_DIR / "dock_berceau_tablette.stl"))
    bd.export_step(cradle, str(OUT_DIR / "dock_berceau_tablette.step"))

    latch_stl = latch_locked.rotate(bd.Axis.X, -90)
    latch_stl = latch_stl.translate((-PIVOT_X, -PIVOT_Z, -latch_stl.bounding_box().min.Z))
    bd.export_stl(latch_stl, str(OUT_DIR / "dock_loquet_mg90s.stl"))
    bd.export_step(latch_locked, str(OUT_DIR / "dock_loquet_mg90s.step"))

    assembly = bd.Compound(
        label="dock_loquet_assemblage",
        children=[
            bd.Compound(label="dock_berceau_tablette", children=[cradle]),
            bd.Compound(label="dock_loquet_mg90s", children=[latch_locked]),
            bd.Compound(label="ref_servo_mg90s", children=[mg90s]),
            bd.Compound(label="ref_tablette_dell_venue8", children=[tablet]),
        ],
    )
    bd.export_step(assembly, str(OUT_DIR / "dock_loquet_assemblage.step"))
    print(f"Exported to {OUT_DIR}")

    return cradle, latch_locked, latch_unlocked, mg90s, tablet


if __name__ == "__main__":
    build_all()
