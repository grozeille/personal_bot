"""
Générateur CAO paramétrique (build123d / OpenCASCADE) pour le boîtier électronique séparé
du robot MuseTablet (Option A : vissé sur la planche lourde à côté de la Pièce 1).

Contenu (côte à côte, zéro empilement, flux d'air passif) :
  - Raspberry Pi 1 Model B Rev 2 (85 × 56 mm, 2 trous M2,5 exacts + 2 plots d'appui)
      -> Ports Ethernet + 2× USB-A (dongle Wi-Fi) à l'ARRIÈRE (-Y)
      -> Port micro-USB alim + carte SD accessibles à l'AVANT (+Y)
      -> Header GPIO (26 broches) tourné vers le PCA9685 (+X) : fils Dupont ultra-courts !
  - PCA9685 16 canaux (62,5 × 25,4 mm, 4 trous M2,5 exacts 55,88 × 19,05 mm)
      -> Zone dégagée autour pour le condensateur 1000 µF, le bornier 5V/4A et les fils servos
      -> Sortie câbles servos en arche 45° côté +X (face au robot) + sortie alim à l'arrière (-Y)

Pièces exportées (prêtes à imprimer au FabLab, 0 support) :
  1. boite_elec_base.stl / .step
  2. boite_elec_couvercle.stl / .step  (exporté retourné à plat sur Z=0)
  3. boite_elec_assemblage.step        (inclut les gabarits Pi 1 B Rev 2 et PCA9685)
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
WALL = 3.0
FLOOR = 3.0
INNER_L = 132.0         # X (gauche -> droite)
INNER_W = 100.0         # Y (arrière -Y -> avant +Y)
INNER_H = 36.0          # Z (clearance confortable pour USB + condo 1000 µF + Dupont)
OUTER_R = 6.0

STANDOFF_H = 6.0        # Laisse passer la carte SD pleine taille & les soudures sous le Pi
STANDOFF_D = 6.4
PILOT_M25_R = 1.15      # Ø2,3 mm auto-taraudant M2,5

LID_T = 3.0
LID_LIP_H = 4.0
LID_LIP_CLEAR = 0.35

# Placement interne (coordonnées centre boîte X=0, Y=0)
# Raspberry Pi 1 B Rev 2 tourné -90° :
#   local X_pi (0..85, alim -> USB)  => global Y (+42.5 -> -42.5)
#   local Y_pi (0..56, HDMI -> GPIO)  => global X (pi_x0 .. pi_x0 + 56)
PI_X0 = -56.0           # bord RCA/audio à X = -56, bord GPIO à X = 0
PI_Y_TOP = 42.5         # bord micro-USB / carte SD à Y = +42.5 (devant)
PI_PCB_L = 85.0
PI_PCB_W = 56.0

# PCA9685 à droite du Pi (header I2C en face du GPIO du Pi !)
PCA_CX = 33.0           # X ∈ [20.3 .. 45.7] — laisse place large entre Pi (X=0) et paroi (+66)
PCA_CY = -2.0           # Y ∈ [-33.25 .. +29.25]
PCA_L = 62.5            # le long de Y
PCA_W = 25.4            # le long de X
PCA_HOLE_L = 55.88      # entraxe Y (2.20")
PCA_HOLE_W = 19.05      # entraxe X (0.75")

# 4 colonnettes M3 de fermeture du couvercle aux coins internes
BOSS_D = 9.0
BOSS_OFF_X = INNER_L / 2.0 - 4.8
BOSS_OFF_Y = INNER_W / 2.0 - 4.8


def pi_to_world(x_pi: float, y_pi: float) -> tuple[float, float]:
    """Convertit les coordonnées officielles Pi 1 B Rev 2 (mm) vers le repère du boîtier."""
    return (PI_X0 + y_pi, PI_Y_TOP - x_pi)


def build_base() -> bd.Part:
    outer_l = INNER_L + 2.0 * WALL
    outer_w = INNER_W + 2.0 * WALL
    total_h = FLOOR + INNER_H

    with bd.BuildPart() as b:
        # 1) Coque extérieure + 4 pattes de fixation bois intégrées (à plat Z=0)
        with bd.BuildSketch(bd.Plane.XY):
            bd.RectangleRounded(outer_l, outer_w, radius=OUTER_R)
        bd.extrude(amount=total_h)

        # 4 oreilles externes basses (ép. 5 mm) pour visser sur la table en bois
        tab_len = 16.0
        tab_w = 18.0
        tab_h = 5.0
        for sx in (-1, 1):
            for sy in (-1, 1):
                tx = sx * (outer_l / 2.0 + tab_len / 2.0 - 3.0)
                ty = sy * (outer_w / 2.0 - 20.0)
                with bd.BuildSketch(bd.Plane.XY):
                    with bd.Locations((tx, ty)):
                        bd.RectangleRounded(tab_len + 4.0, tab_w, radius=4.0)
                bd.extrude(amount=tab_h)
                # Trou vis bois Ø4,8 mm + petit chanfrein haut
                hx = sx * (outer_l / 2.0 + tab_len / 2.0 - 1.0)
                with bd.Locations((hx, ty, -1.0)):
                    bd.Cylinder(radius=2.4, height=tab_h + 2.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 2) Cavité intérieure
        with bd.BuildSketch(bd.Plane.XY.offset(FLOOR)):
            bd.RectangleRounded(INNER_L, INNER_W, radius=max(2.0, OUTER_R - WALL))
        bd.extrude(amount=INNER_H + 1.0, mode=bd.Mode.SUBTRACT)

        # 3) 4 colonnettes M3 d'angle (pour fermer le couvercle)
        for sx in (-1, 1):
            for sy in (-1, 1):
                bx, by = sx * BOSS_OFF_X, sy * BOSS_OFF_Y
                with bd.Locations((bx, by, FLOOR)):
                    bd.Cylinder(radius=BOSS_D / 2.0, height=INNER_H,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
                with bd.Locations((bx, by, total_h - 16.0)):
                    bd.Cylinder(radius=1.35, height=17.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 4) Plots de montage exacts — Raspberry Pi 1 Model B Rev 2
        #    2 trous officiels M2.5 : (25.5, 18.0) et (80.1, 43.6)
        pi_holes = [(25.5, 18.0), (80.1, 43.6)]
        for xp, yp in pi_holes:
            wx, wy = pi_to_world(xp, yp)
            with bd.Locations((wx, wy, FLOOR)):
                bd.Cylinder(radius=STANDOFF_D / 2.0, height=STANDOFF_H,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
            with bd.Locations((wx, wy, FLOOR + 0.8)):
                bd.Cylinder(radius=PILOT_M25_R, height=STANDOFF_H + 0.5,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                            mode=bd.Mode.SUBTRACT)

        # 2 petits plots d'appui plats aux 2 autres coins du Pi (hors soudures GPIO)
        for xp, yp in [(6.0, 46.0), (79.0, 6.0)]:
            wx, wy = pi_to_world(xp, yp)
            with bd.Locations((wx, wy, FLOOR)):
                bd.Cylinder(radius=2.8, height=STANDOFF_H,
                            align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))

        # 5) 4 plots de montage exacts — PCA9685 (55,88 × 19,05 mm)
        for sx in (-1, 1):
            for sy in (-1, 1):
                wx = PCA_CX + sx * (PCA_HOLE_W / 2.0)
                wy = PCA_CY + sy * (PCA_HOLE_L / 2.0)
                with bd.Locations((wx, wy, FLOOR)):
                    bd.Cylinder(radius=STANDOFF_D / 2.0 - 0.3, height=STANDOFF_H,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
                with bd.Locations((wx, wy, FLOOR + 0.8)):
                    bd.Cylinder(radius=PILOT_M25_R, height=STANDOFF_H + 0.5,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 6) Découpes de ports — FACE -Y (extérieur gauche après rotation -90° sur la planche) :
        #    Ethernet + 2× USB-A (dongle Wi-Fi + antenne 86 mm vers l'extérieur, hors tablette !)
        pi_rear_cx = -29.0   # couvre X ∈ [-55, -3] avec 1,7 mm plein avant la colonnette M3 (-56,7)
        with bd.BuildSketch(bd.Plane.XZ.offset(INNER_W / 2.0 - 1.0)):
            with bd.Locations((pi_rear_cx, FLOOR + STANDOFF_H + 10.5)):
                bd.RectangleRounded(52.0, 21.0, radius=2.5)
        bd.extrude(amount=WALL + 4.0, dir=(0, -1, 0), mode=bd.Mode.SUBTRACT)

        # 7) FACE +Y (tournée vers Robot/TROND après rotation -90° sur la planche) :
        #    a) Micro-USB alim Pi (y_pi ≈ 4..12) + carte SD (y_pi ≈ 17..41) => X ∈ [-54,5 ; -10,5]
        with bd.BuildSketch(bd.Plane.XZ.offset(-INNER_W / 2.0 + 1.0)):
            with bd.Locations((-32.5, FLOOR + STANDOFF_H + 2.5)):
                bd.RectangleRounded(44.0, 15.0, radius=2.5)
        bd.extrude(amount=WALL + 4.0, dir=(0, +1, 0), mode=bd.Mode.SUBTRACT)

        #    b) Arche unifiée câbles servos PCA9685 + alim 5V/4A (larg. 32 mm, toit 45° sans support)
        #       centrée sur X = PCA_CX (+33,0 mm), X ∈ [+17, +49], murs Z=3..13, faîtage Z=29 mm
        with bd.BuildSketch(bd.Plane.XZ.offset(-INNER_W / 2.0 + 1.0)):
            with bd.Locations((PCA_CX, 0.0)):
                bd.Polygon((-16.0, FLOOR), (16.0, FLOOR), (16.0, 13.0), (0.0, 29.0), (-16.0, 13.0))
        bd.extrude(amount=WALL + 4.0, dir=(0, +1, 0), mode=bd.Mode.SUBTRACT)

        # 8) Fentes d'aération côté DROIT (+X, flux d'air traversant -X <-> +X)
        for i in range(5):
            vy = -26.0 + i * 13.0
            with bd.BuildSketch(bd.Plane.YZ.offset(INNER_L / 2.0 - 1.0)):
                with bd.Locations((vy, FLOOR + 18.0)):
                    bd.SlotOverall(20.0, 4.0, rotation=90)
            bd.extrude(amount=WALL + 4.0, dir=(+1, 0, 0), mode=bd.Mode.SUBTRACT)

        # 9) Fentes d'aération latérales propres (côté gauche -X, près du Pi)
        for i in range(5):
            vy = -26.0 + i * 13.0
            with bd.BuildSketch(bd.Plane.YZ.offset(-INNER_L / 2.0 + 1.0)):
                with bd.Locations((vy, FLOOR + 18.0)):
                    bd.SlotOverall(20.0, 4.0, rotation=90)
            bd.extrude(amount=WALL + 4.0, dir=(-1, 0, 0), mode=bd.Mode.SUBTRACT)

    return b.part


def build_lid() -> bd.Part:
    outer_l = INNER_L + 2.0 * WALL
    outer_w = INNER_W + 2.0 * WALL
    lip_l = INNER_L - 2.0 * LID_LIP_CLEAR
    lip_w = INNER_W - 2.0 * LID_LIP_CLEAR

    with bd.BuildPart() as lid:
        # Plaque supérieure à plat (face visible à Z=0 quand exportée pour l'impression)
        with bd.BuildSketch(bd.Plane.XY):
            bd.RectangleRounded(outer_l, outer_w, radius=OUTER_R)
        bd.extrude(amount=LID_T)

        # Petit chanfrein sur le pourtour extérieur (face Z=0)
        bot_edges = lid.edges().filter_by(lambda e: abs(e.center().Z) < 0.05)
        try:
            bd.chamfer(bot_edges, length=0.8)
        except Exception:
            pass

        # Jupe interne d'alignement (laisse de la place pour les 4 colonnettes d'angle)
        with bd.BuildSketch(bd.Plane.XY.offset(LID_T)):
            bd.RectangleRounded(lip_l, lip_w, radius=max(2.0, OUTER_R - WALL))
            bd.RectangleRounded(lip_l - 4.0, lip_w - 4.0, radius=max(1.5, OUTER_R - WALL - 2.0),
                                mode=bd.Mode.SUBTRACT)
        bd.extrude(amount=LID_LIP_H)

        # Évidement des 4 coins de la jupe autour des colonnettes M3
        for sx in (-1, 1):
            for sy in (-1, 1):
                with bd.Locations((sx * BOSS_OFF_X, sy * BOSS_OFF_Y, LID_T - 0.1)):
                    bd.Cylinder(radius=BOSS_D / 2.0 + 1.0, height=LID_LIP_H + 1.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # 4 trous M3 fraisés / lamés pour fermer le couvercle
        for sx in (-1, 1):
            for sy in (-1, 1):
                bx, by = sx * BOSS_OFF_X, sy * BOSS_OFF_Y
                with bd.Locations((bx, by, -1.0)):
                    bd.Cylinder(radius=1.7, height=LID_T + 2.0,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)
                with bd.Locations((bx, by, -0.1)):
                    bd.Cylinder(radius=3.2, height=1.7,
                                align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN),
                                mode=bd.Mode.SUBTRACT)

        # Grille d'aération au-dessus du Pi CPU (gauche) et du PCA9685 (droite)
        for i in range(6):
            sy = -28.0 + i * 11.2
            with bd.BuildSketch(bd.Plane.XY.offset(-1.0)):
                with bd.Locations((-28.0, sy)):
                    bd.SlotOverall(38.0, 4.2)
            bd.extrude(amount=LID_T + 2.0, mode=bd.Mode.SUBTRACT)

        for i in range(5):
            sy = -22.0 + i * 11.0
            with bd.BuildSketch(bd.Plane.XY.offset(-1.0)):
                with bd.Locations((33.0, sy)):
                    bd.SlotOverall(28.0, 4.2)
            bd.extrude(amount=LID_T + 2.0, mode=bd.Mode.SUBTRACT)

    return lid.part


def build_dummy_electronics() -> tuple[bd.Part, bd.Part, bd.Part]:
    """Gabarits de référence Pi 1 B Rev 2, PCA9685 et dongle Wi-Fi + antenne 86 mm (contrôle FreeCAD)."""
    z0 = FLOOR + STANDOFF_H
    with bd.BuildPart() as pi:
        with bd.BuildSketch(bd.Plane.XY.offset(z0)):
            with bd.Locations((PI_X0 + PI_PCB_W / 2.0, PI_Y_TOP - PI_PCB_L / 2.0)):
                bd.RectangleRounded(PI_PCB_W, PI_PCB_L, radius=3.0)
        bd.extrude(amount=1.6)
        # Bloc Ethernet RJ45 (y_pi ≈ 1..17) + 2× USB-A (y_pi ≈ 24..40) au bord arrière (-Y)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PI_X0 + 9.0, PI_Y_TOP - PI_PCB_L + 10.0)):
                bd.Rectangle(16.0, 21.0)
        bd.extrude(amount=14.0)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PI_X0 + 32.0, PI_Y_TOP - PI_PCB_L + 9.0)):
                bd.Rectangle(15.0, 18.0)
        bd.extrude(amount=16.0)
        # Micro-USB alim (dessus, y_pi ≈ 8) + fente carte SD pleine taille (dessous, y_pi ≈ 28) au bord avant (+Y)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PI_X0 + 8.0, PI_Y_TOP - 2.0)):
                bd.Rectangle(8.0, 6.0)
        bd.extrude(amount=3.2)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 - 2.8)):
            with bd.Locations((PI_X0 + 28.3, PI_Y_TOP + 2.0)):
                bd.Rectangle(24.0, 10.0)
        bd.extrude(amount=2.6)
        # Header GPIO 26 broches (bord +X côté PCA9685)
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PI_X0 + PI_PCB_W - 4.0, PI_Y_TOP - 19.0)):
                bd.Rectangle(5.0, 33.0)
        bd.extrude(amount=8.5)
    pi.part.label = "ref_raspberry_pi_1B_rev2"

    with bd.BuildPart() as pca:
        with bd.BuildSketch(bd.Plane.XY.offset(z0)):
            with bd.Locations((PCA_CX, PCA_CY)):
                bd.Rectangle(PCA_W, PCA_L)
        bd.extrude(amount=1.6)
        # Condensateur 1000 µF + bornier vert en haut
        with bd.Locations((PCA_CX - 3.0, PCA_CY - 22.0, z0 + 1.6)):
            bd.Cylinder(radius=5.0, height=16.0,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
        with bd.BuildSketch(bd.Plane.XY.offset(z0 + 1.6)):
            with bd.Locations((PCA_CX, PCA_CY + 24.0)):
                bd.Rectangle(14.0, 9.0)
        bd.extrude(amount=10.0)
    pca.part.label = "ref_pca9685_16ch"

    # Dongle Wi-Fi USB (40 mm de long hors boîtier) + antenne cylindrique pliée 90° (Ø10 × H=86 mm)
    outer_y_neg = -(INNER_W / 2.0 + WALL)  # -53.0 mm
    dongle_x = PI_X0 + 32.0                # -24.0 mm (aligné sur les ports USB-A du Pi)
    dongle_len = 40.0
    ant_r = 5.0                            # Ø10 mm (+10 mm longueur totale => Y_min = -103 mm)
    ant_h = 86.0
    dongle_z_bot = z0 + 6.5                # = 15.5 mm (dans l'ouverture USB-A)
    with bd.BuildPart() as wf:
        with bd.Locations((dongle_x, outer_y_neg - dongle_len / 2.0, dongle_z_bot + 5.0)):
            bd.Box(16.0, dongle_len, 10.0)
        with bd.Locations((dongle_x, outer_y_neg - dongle_len - ant_r, dongle_z_bot)):
            bd.Cylinder(radius=ant_r, height=ant_h,
                        align=(bd.Align.CENTER, bd.Align.CENTER, bd.Align.MIN))
    wf.part.label = "ref_dongle_wifi"
    return pi.part, pca.part, wf.part


def export_part(part: bd.Part, name: str) -> None:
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
    base = build_base()
    base.label = "boite_elec_base"
    export_part(base, "boite_elec_base")

    lid = build_lid()
    lid.label = "boite_elec_couvercle"
    export_part(lid, "boite_elec_couvercle")

    pi, pca, wifi = build_dummy_electronics()

    # Contrôle booléen d'interférence !
    lid_asm = lid.rotate(bd.Axis.X, 180).translate((0, 0, FLOOR + INNER_H + LID_T))
    lid_asm.label = "boite_elec_couvercle"
    for name, a, b in [
        ("Pi vs Base", pi, base),
        ("PCA vs Base", pca, base),
        ("Pi vs PCA", pi, pca),
        ("Pi vs Lid", pi, lid_asm),
        ("PCA vs Lid", pca, lid_asm),
        ("Wifi vs Base", wifi, base),
        ("Wifi vs Lid", wifi, lid_asm),
        ("Lid vs Base", lid_asm, base),
    ]:
        inter = a & b
        vol = sum(s.volume for s in inter.solids()) if inter else 0.0
        print(f"OVERLAP {name}: {vol:.2f} mm^3")

    asm = bd.Compound(children=[base, pi, pca, wifi, lid_asm])
    bd.export_step(asm, str(OUT_DIR / "boite_elec_assemblage.step"))
    print(f"[OK] boite_elec_assemblage.step exported ({(OUT_DIR / 'boite_elec_assemblage.step').stat().st_size // 1024} Ko)")


if __name__ == "__main__":
    main()
