"""
Simulation CAO complète d'implantation sur la planche en bois (build123d / OpenCASCADE).

Assemble les gabarits réels :
  1. Robot Pan/Tilt + Dell Venue 8 Pro  (assemblage_complet.step)
  2. Boîtier électronique Pi + PCA9685  (boite_elec_assemblage.step)
  3. Barre de son Jeecoo A30 B0CBMCNC4B (350,0 × 65,0 × 65,0 mm — 13,78 × 2,56 × 2,56 po)
  4. Multiprise TROND B0BL328N5G        (100,1 × 48,0 × 27,9 mm — 3,94 × 1,89 × 1,10 po)
     + gabarits des 2 blocs branchés dessus (gros bloc noir 5 V/4 A + petit cube blanc USB)
  5. Planche en bois ép. 18 mm aux dimensions optimisées

Exporte :
  - hardware/cad/out/planche_complete_assemblage.step  (ouvrable dans FreeCAD)
"""

from __future__ import annotations

import math
from pathlib import Path
import build123d as bd

OUT_DIR = Path(__file__).resolve().parent / "out"

# ==============================================================================
# DIMENSIONS RÉELLES (mm)
# ==============================================================================
BOARD_T = 18.0
MARGIN = 15.0

# Barre de son Jeecoo A30 (13.78 x 2.56 x 2.56 po)
JEECOO_L = 350.0
JEECOO_D = 65.0
JEECOO_H = 65.0

# Multiprise TROND TD-PS-US15 (3.94 x 1.89 x 1.10 po, entraxe prises haut 1.62 po)
TROND_L = 100.1
TROND_W = 48.0
TROND_H = 27.9
TROND_OUTLET_SPAN = 41.1

# Positionnement optimisé (origine X=0, Y=0 = centre de la planche en bois)
#   Avant = +Y (face à l'enfant), Arrière = -Y (câbles), Gauche = -X, Droite = +X
#
#   Rangée avant (+Y) : Jeecoo A30 centrée (350 mm de large)
#   Rangée arrière (-Y) :
#     - Gauche  : Boîtier électronique (168 × 106 mm, arche servos +X face au robot !)
#     - Centre  : Robot Pan/Tilt (base 132 × 132 mm, légèrement décalé à +X pour compenser)
#     - Droite  : TROND tournée 90° (48 × 100 mm), gros bloc noir sur la prise ARRIÈRE (-Y)
#                 pour rester 100 % hors du débattement Yaw ±90° / Pitch ±45° de la tablette !

BOARD_W = 380.0   # 15,0 po (38,0 cm) — Jeecoo 350 mm + 15 mm marge de chaque côté
BOARD_D = 260.0   # 10,2 po (26,0 cm) — Option A : écran à 87 mm / 3,4 po, axe Pan à 140 mm / 5,5 po

# Blocs secteur réels mesurés par l'utilisateur (mm)
# Gros bloc d'alim 5 V / 4 A (33,3 × 48,6 × 80,3 mm)
BRICK_H = 33.3     # hauteur au-dessus de la prise quand posé à plat
BRICK_W = 48.6     # largeur
BRICK_L = 80.3     # longueur

# Chargeur USB supplémentaire (54,7 × 26,7 × 46,7 mm, remplace le petit cube blanc)
USB_CHG_H = 54.7   # hauteur (dépasse vers le haut)
USB_CHG_W = 26.7   # épaisseur le long de Y
USB_CHG_L = 46.7   # largeur le long de X (aligné sur les 48 mm de la TROND !)

BOX_ROT_Z_DEG = -90.0  # -90° horaire : USB + dongle/antenne Wi-Fi à gauche (-X, hors tablette), micro-USB/SD + tous câbles PCA vers +X (robot/TROND)

# Coordonnées des centres sur la planche (Z=0 = dessus de la planche en bois)
JEECOO_CX, JEECOO_CY = 0.0, 92.5          # X ∈ [-175, +175], Y ∈ [+60.0, +125.0] (marges G/D=15 mm, avant=5 mm)
BOX_CX, BOX_CY = -120.0, -36.0            # Boîtier X ∈ [-173, -67], Y ∈ [-120, +48] (marge G=17, arrière=10, jeu 12 mm Jeecoo)
ROBOT_CX, ROBOT_CY = 24.0, -10.0          # Base X ∈ [-42, +90], Y ∈ [-76, +56] (jeu 4 mm semelle↔Jeecoo, +3,6 mm piece2 à Yaw ±45°)
TROND_CX, TROND_CY = 144.3, -14.0         # TROND X ∈ [+120.3, +168.3], Y ∈ [-64.1, +36.1] (jeu 24 mm Jeecoo, Bloc 5V Ar=33,2 mm)


def build_wood_board() -> bd.Part:
    with bd.BuildPart() as p:
        with bd.BuildSketch(bd.Plane.XY.offset(-BOARD_T)):
            bd.RectangleRounded(BOARD_W, BOARD_D, radius=10.0)
        bd.extrude(amount=BOARD_T)
    p.part.label = f"ref_planche_bois_{int(BOARD_W)}x{int(BOARD_D)}x{int(BOARD_T)}"
    return p.part


def build_jeecoo_a30() -> bd.Part:
    with bd.BuildPart() as p:
        with bd.BuildSketch(bd.Plane.XY):
            bd.RectangleRounded(JEECOO_L, JEECOO_D, radius=10.0)
        bd.extrude(amount=JEECOO_H)
        # Gros cadran de volume en façade droite (+X, +Y)
        with bd.BuildSketch(bd.Plane.XZ.offset(-JEECOO_D / 2.0)):
            with bd.Locations((JEECOO_L / 2.0 - 38.0, JEECOO_H / 2.0)):
                bd.Circle(radius=24.0)
        bd.extrude(amount=6.0)
    part = p.part.translate((JEECOO_CX, JEECOO_CY, 0.0))
    part.label = "ref_jeecoo_a30_350x65x65"
    return part


def build_trond_with_plugs() -> tuple[bd.Part, bd.Part, bd.Part]:
    # Corps principal orienté le long de Y (48 × 100,1 × 27,9 mm)
    with bd.BuildPart() as t:
        with bd.BuildSketch(bd.Plane.XY):
            bd.RectangleRounded(TROND_W, TROND_L, radius=9.0)
        bd.extrude(amount=TROND_H)
    trond = t.part.translate((TROND_CX, TROND_CY, 0.0))
    trond.label = "ref_trond_td_ps_us15"

    # Gros bloc noir 5 V / 4 A mesuré : 33,3 (H) × 48,6 (L) × 80,3 (longueur)
    # Branché sur la prise ARRIÈRE (-Y) du dessus, s'étendant vers l'arrière (-Y)
    # (fiches vers l'extrémité avant à ~18 mm du bord => ~62 mm vers l'arrière)
    rear_outlet_y = TROND_CY - TROND_OUTLET_SPAN / 2.0
    brick_cy = rear_outlet_y - (BRICK_L / 2.0 - 18.0)
    with bd.BuildPart() as b1:
        with bd.BuildSketch(bd.Plane.XY.offset(TROND_H)):
            with bd.Locations((TROND_CX, brick_cy)):
                bd.RectangleRounded(BRICK_W, BRICK_L, radius=6.0)
        bd.extrude(amount=BRICK_H)
    big_brick = b1.part
    big_brick.label = "ref_bloc_5v4a_80x49x33"

    # Chargeur USB supplémentaire mesuré : 54,7 (H) × 26,7 (prof.) × 46,7 (larg.)
    # Branché sur la prise AVANT (+Y) du dessus
    front_outlet_y = TROND_CY + TROND_OUTLET_SPAN / 2.0
    with bd.BuildPart() as b2:
        with bd.BuildSketch(bd.Plane.XY.offset(TROND_H)):
            with bd.Locations((TROND_CX, front_outlet_y)):
                bd.RectangleRounded(USB_CHG_L, USB_CHG_W, radius=4.0)
        bd.extrude(amount=USB_CHG_H)
    usb_charger = b2.part
    usb_charger.label = "ref_chargeur_usb_55x47x27"
    return trond, big_brick, usb_charger


def check_tablet_sweep_clearance(big_brick: bd.Part, white_cube: bd.Part, trond: bd.Part, jeecoo: bd.Part, wifi_dongle: bd.Part | None = None) -> None:
    """Vérifie le débattement complet de la Dell Venue 8 Pro (Yaw ±90°, Pitch ±45°)."""
    # Pivot Tilt dans le repère de assemblage_complet.step : (0, 0, 183 mm)
    # Face avant de la tablette : y_local ∈ [44, 53], z_local ∈ [-65, +65] autour de z=183, x_local ∈ [-108, +108]
    tilt_z = 183.0
    tablet_corners = [
        (x, y, z)
        for x in (-108.0, 108.0)
        for y in (44.0, 53.0)
        for z in (-65.0, 65.0)
    ]

    min_z_over_jeecoo = 9999.0
    min_xy_to_brick = 9999.0
    min_xy_to_wifi = 9999.0
    brick_bb = big_brick.bounding_box()
    trond_bb = trond.bounding_box()
    jeecoo_bb = jeecoo.bounding_box()
    wifi_bb = wifi_dongle.bounding_box() if wifi_dongle is not None else None

    # Aussi calcul exact de la boîte englobante en Z de la tablette en rotation
    min_tablet_z = 9999.0
    min_tablet_z_over_brick_xy = 9999.0
    for yaw_deg in range(-90, 91, 5):
        cy, sy = math.cos(math.radians(yaw_deg)), math.sin(math.radians(yaw_deg))
        for pitch_deg in range(-45, 46, 5):
            cp, sp = math.cos(math.radians(pitch_deg)), math.sin(math.radians(pitch_deg))
            for (lx, ly, lz) in tablet_corners:
                # Pitch autour de X (+pitch = regarde en haut => top recule en Y, bottom avance)
                py = ly * cp - lz * sp
                pz = ly * sp + lz * cp
                # Yaw autour de Z
                wx = ROBOT_CX + lx * cy - py * sy
                wy = ROBOT_CY + lx * sy + py * cy
                wz = tilt_z + pz
                min_tablet_z = min(min_tablet_z, wz)
                # Distance au bloc Jeecoo (si au-dessus en XY)
                if (jeecoo_bb.min.X <= wx <= jeecoo_bb.max.X) and (jeecoo_bb.min.Y <= wy <= jeecoo_bb.max.Y):
                    min_z_over_jeecoo = min(min_z_over_jeecoo, wz - jeecoo_bb.max.Z)
                # Distance 2D horizontale au gros bloc noir (qui monte jusqu'à Z=100 mm)
                dx = max(brick_bb.min.X - wx, 0.0, wx - brick_bb.max.X)
                dy = max(brick_bb.min.Y - wy, 0.0, wy - brick_bb.max.Y)
                dist_xy = math.hypot(dx, dy)
                min_xy_to_brick = min(min_xy_to_brick, dist_xy)
                if dist_xy <= 0.1:
                    min_tablet_z_over_brick_xy = min(min_tablet_z_over_brick_xy, wz - brick_bb.max.Z)
                if wifi_bb is not None:
                    wdx = max(wifi_bb.min.X - wx, 0.0, wx - wifi_bb.max.X)
                    wdy = max(wifi_bb.min.Y - wy, 0.0, wy - wifi_bb.max.Y)
                    min_xy_to_wifi = min(min_xy_to_wifi, math.hypot(wdx, wdy))

    print(f"Planche en bois : {BOARD_W:.0f} × {BOARD_D:.0f} × {BOARD_T:.0f} mm  ({BOARD_W/25.4:.1f} × {BOARD_D/25.4:.1f} po)")
    print(f"Tablet min Z (pire cas Pitch ±45°) : {min_tablet_z:.1f} mm")
    print(f"Marge verticale tablette <-> Jeecoo A30 (H=65) : {min_z_over_jeecoo:+.1f} mm")
    print(f"Marge verticale tablette <-> Boîtier élec (H=42) : {min_tablet_z - 42.0:+.1f} mm")
    print(f"Marge verticale tablette <-> TROND (H=28) : {min_tablet_z - trond_bb.max.Z:+.1f} mm")
    print(f"Gros bloc noir Z_max={brick_bb.max.Z:.1f} mm | Marge XY tablette<->bloc : {min_xy_to_brick:.1f} mm | Marge Z si survol : {min_tablet_z_over_brick_xy:+.1f} mm")
    uc_bb = white_cube.bounding_box()
    print(f"Chargeur USB Z_max={uc_bb.max.Z:.1f} mm | Marge verticale tablette<->chargeur : {min_tablet_z - uc_bb.max.Z:+.1f} mm")
    print(f"Écart entre les 2 blocs sur la TROND (Y) : {uc_bb.min.Y - brick_bb.max.Y:.1f} mm")
    if wifi_bb is not None:
        print(f"Dongle/antenne Wi-Fi Z_max={wifi_bb.max.Z:.1f} mm | Marge XY tablette<->antenne (hors balayage) : {min_xy_to_wifi:+.1f} mm")


def main() -> None:
    board = build_wood_board()
    jeecoo = build_jeecoo_a30()
    trond, big_brick, white_cube = build_trond_with_plugs()

    robot_raw = bd.import_step(str(OUT_DIR / "assemblage_complet.step"))
    raw_p2 = next((ch for ch in robot_raw.children if getattr(ch, "label", "") == "piece2_plateau_bras"), None)
    robot = robot_raw.translate((ROBOT_CX, ROBOT_CY, 0.0))
    robot.label = "robot_pan_tilt_assemblage"

    elec_raw = bd.import_step(str(OUT_DIR / "boite_elec_assemblage.step"))
    elec_box = elec_raw.rotate(bd.Axis.Z, BOX_ROT_Z_DEG).translate((BOX_CX, BOX_CY, 0.0))
    elec_box.label = "boitier_electronique_assemblage"

    raw_base = next((ch for ch in elec_raw.children if getattr(ch, "label", "") == "boite_elec_base"), elec_raw)
    elec_base_only = raw_base.rotate(bd.Axis.Z, BOX_ROT_Z_DEG).translate((BOX_CX, BOX_CY, 0.0))
    raw_wifi = next((ch for ch in elec_raw.children if getattr(ch, "label", "") == "ref_dongle_wifi"), None)
    wifi_dongle = raw_wifi.rotate(bd.Axis.Z, BOX_ROT_Z_DEG).translate((BOX_CX, BOX_CY, 0.0)) if raw_wifi is not None else None

    check_tablet_sweep_clearance(big_brick, white_cube, trond, jeecoo, wifi_dongle)
    y_front = BOARD_D / 2.0
    pan_dist = y_front - ROBOT_CY
    screen_dist = y_front - (ROBOT_CY + 53.0)
    print(f"Bord avant (Y={y_front:.1f}) -> Axe Pan : {pan_dist:.1f} mm ({pan_dist/25.4:.1f} po) | Écran : {screen_dist:.1f} mm ({screen_dist/25.4:.1f} po)")
    if raw_p2 is not None:
        p2_world = raw_p2.translate((ROBOT_CX, ROBOT_CY, 0.0))
        pivot = bd.Axis((ROBOT_CX, ROBOT_CY, 0.0), (0.0, 0.0, 1.0))
        j_bb = jeecoo.bounding_box()
        min_gap_y = 9999.0
        max_ov_45 = 0.0
        for yaw in (-45.0, 45.0):
            p2_rot = p2_world.rotate(pivot, yaw)
            min_gap_y = min(min_gap_y, j_bb.min.Y - p2_rot.bounding_box().max.Y)
            inter45 = p2_rot & jeecoo
            vol45 = sum(s.volume for s in inter45.solids()) if inter45 else 0.0
            max_ov_45 = max(max_ov_45, vol45)
        print(f"YAW ±45° piece2 vs Jeecoo : gap Y={min_gap_y:+.1f} mm | overlap={max_ov_45:.2f} mm^3")

    # Contrôle booléen des empreintes posées sur la planche
    items = [
        ("Jeecoo", jeecoo),
        ("Robot", robot),
        ("BoiteElec", elec_box),
        ("TROND", trond),
        ("Bloc5V", big_brick),
        ("ChargeurUSB", white_cube),
    ]
    for i in range(len(items)):
        for j in range(i + 1, len(items)):
            n1, p1 = items[i]
            n2, p2 = items[j]
            inter = p1 & p2
            vol = sum(s.volume for s in inter.solids()) if inter else 0.0
            if vol > 0.01 or (n1, n2) in {("Jeecoo", "Robot"), ("Robot", "BoiteElec"), ("Robot", "TROND"), ("TROND", "Bloc5V")}:
                print(f"OVERLAP {n1} vs {n2}: {vol:.2f} mm^3")

    # Vérifier que tout tient sur la planche (corps BoiteElec séparé du débordement antenne Wi-Fi)
    bbb = board.bounding_box()
    margin_items = [
        ("Jeecoo", jeecoo),
        ("Robot", robot),
        ("BoiteElec", elec_base_only),
        ("TROND", trond),
        ("Bloc5V", big_brick),
        ("ChargeurUSB", white_cube),
    ]
    for name, part in margin_items:
        pb = part.bounding_box()
        ml = pb.min.X - bbb.min.X
        mr = bbb.max.X - pb.max.X
        mb = pb.min.Y - bbb.min.Y
        mf = bbb.max.Y - pb.max.Y
        print(f"MARGES {name:11s}: gauche={ml:5.1f}  droite={mr:5.1f}  arrière={mb:5.1f}  avant={mf:5.1f} mm")
    if wifi_dongle is not None:
        wb = wifi_dongle.bounding_box()
        print(
            f"WIFI_ANTENNE: X=[{wb.min.X:.1f}, {wb.max.X:.1f}] "
            f"débord gauche={max(0.0, bbb.min.X - wb.min.X):.1f} mm  "
            f"Z=[{wb.min.Z:.1f}, {wb.max.Z:.1f}] mm"
        )

    asm = bd.Compound(children=[board, jeecoo, robot, elec_box, trond, big_brick, white_cube])
    out_step = OUT_DIR / "planche_complete_assemblage.step"
    bd.export_step(asm, str(out_step))
    print(f"[OK] {out_step.name} ({out_step.stat().st_size // 1024} Ko)")


if __name__ == "__main__":
    main()
