"""Assemblage complet Patate v2.2 (2 pièces 0 support + attaches ressorts M3) pour FreeCAD.

v1   : montage sans impression 3D (équerres métal).
v2   : Pod Nest imprimé 3D (generate_nest_pod.py).
v2.2 : v2 + pièce 3 à bras + cassette amovible ouverture haut + trous ressorts M3.

Sorties dans `out/` :
  - assemblage_complet_v2_2.step  (à ouvrir dans FreeCAD — tous les nœuds nommés proprement !)
  - assemblage_complet_v2_2.png   (rendu Z-buffer 2× haute précision)

Usage :
    python generate_assemblage_complet_v2_2.py [--pitch 15] [--center 96]
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

import build123d as bd
import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt

HERE = Path(__file__).resolve().parent
_CANDIDATES = [
    HERE.parent,
    HERE,
    Path.home() / "workspace/personal-bot-github/hardware/cad",
]
for _candidate in _CANDIDATES:
    if (_candidate / "generate_nest_pod.py").is_file():
        sys.path.insert(0, str(_candidate))
        break
sys.path.insert(0, str(HERE))

import generate_cassette_onward_v2_2 as cw  # noqa: E402
import generate_nest_pod as pod  # noqa: E402
import generate_pan_tilt_mount as ptm  # noqa: E402

OUT = HERE / "out"
OUT.mkdir(parents=True, exist_ok=True)


def labelled(part, label: str):
    part.label = label
    return part


def build_complete(pitch: float = 15.0, center: float = cw.NOMINAL_CENTER):
    """Retourne (assemblage STEP, pièces pour le rendu de contrôle, checks)."""
    z_ls_top = pod.Z_LS_TOP

    base = labelled(pod.build_pod_base(), "pod_nest_base")
    lid = labelled(pod.build_pod_lid(), "pod_nest_couvercle")
    dummies = {d.label: d for d in pod.build_dummies()}

    piece2 = labelled(
        ptm.build_piece2_plateau_bras().translate((0, 0, z_ls_top)),
        "piece2_plateau_bras",
    )
    mg_tilt = labelled(
        ptm.build_mg996r_dummy()
        .rotate(bd.Axis.Y, 90)
        .translate((ptm.TILT_POCKET_BACK_X, ptm.TILT_Y, z_ls_top + ptm.TILT_Z_LOCAL)),
        "ref_MG996R_tilt",
    )

    def rotor(part, label: str):
        return labelled(cw.rotate_pitch(part, pitch).translate((0, 0, z_ls_top)), label)

    arms = rotor(cw.build_piece3_arms(), "piece3_bras_cassette")
    body = rotor(cw.build_cassette_body(center), "cassette_corps")
    cassette_lid = rotor(cw.build_cassette_lid(center), "cassette_couvercle")
    hw = [rotor(h, h.label) for h in cw.build_hardware_dummies(center)]
    plates = [rotor(p, p.label) for p in cw.build_plates(center)]
    foam_part = cw.build_foam(center)
    foam = [rotor(foam_part, "mousse_calage")] if foam_part is not None else []
    clamp = rotor(cw.clamp_dummy(), "ref_pince_ulanzi_st29")
    tablet = rotor(cw.tablet_dummy(), "ref_dell_venue_8_pro")

    grp_base = bd.Compound(label="1_IMPRESSION_BASE_POD", children=[base, lid])
    grp_tete = bd.Compound(
        label="2_IMPRESSION_TETE_V2_2",
        children=[piece2, arms, body, cassette_lid],
    )
    grp_contrepoids = bd.Compound(
        label="3_CONTREPOIDS_PLAQUES_ONWARD", children=plates + foam + hw
    )
    grp_meca = bd.Compound(
        label="4_MECANIQUE",
        children=[dummies["ref_lazy_susan_4po"], dummies["ref_MG996R_pan"], mg_tilt],
    )
    grp_elec = bd.Compound(
        label="5_ELECTRONIQUE_PINCE_TABLETTE",
        children=[
            dummies["ref_raspberry_pi_1B_rev2"],
            dummies["ref_pca9685_16ch"],
            dummies["ref_mini_ups_1200mAh_98x28x28"],
            dummies["ref_gelrhonr_speaker_40mm_gauche"],
            dummies["ref_gelrhonr_speaker_40mm_droit"],
            dummies["ref_wago_221_415_plus5v"],
            dummies["ref_wago_221_415_gnd"],
            dummies["ref_wifi_dongle_antenne"],
            clamp,
            tablet,
        ],
    )
    assembly = bd.Compound(
        label=f"Patate_v2_2_pitch{pitch:+.0f}_centre{center:.0f}",
        children=[grp_base, grp_tete, grp_contrepoids, grp_meca, grp_elec],
    )

    # IMPORTANT : utiliser des copies pour les tests booléens afin de ne PAS re-parenter
    # les nœuds anytree hors de leurs groupes STEP !
    moving = bd.Compound(children=[s for p in ([arms, body, cassette_lid] + hw) for s in p.solids()])
    wifi = dummies["ref_wifi_dongle_antenne"]
    checks = {
        "bras vs cassette": cw.overlap(arms, body),
        "bras vs couvercle": cw.overlap(arms, cassette_lid),
        "cassette vs couvercle": cw.overlap(body, cassette_lid),
        "rotor vs piece2": cw.overlap(moving, piece2),
        "rotor vs MG996R_tilt": cw.overlap(moving, mg_tilt),
        "rotor vs couvercle pod": cw.overlap(moving, lid),
        "rotor vs base pod": cw.overlap(moving, base),
        "rotor vs antenne Wi-Fi": cw.overlap(moving, wifi),
        "tablette vs couvercle pod": cw.overlap(tablet, lid),
    }

    render_items = [
        (base, "#7c899e", 1.0),
        (lid, "#9aa7bd", 1.0),
        (dummies["ref_lazy_susan_4po"], "#4b5563", 1.0),
        (wifi, "#334155", 1.0),
        (piece2, "#8a96ab", 1.0),
        (mg_tilt, "#374151", 1.0),
        (arms, "#38bdf8", 1.0),
        (body, "#f59e0b", 1.0),
        (cassette_lid, "#ef4444", 1.0),
        (clamp, "#64748b", 1.0),
        (tablet, "#334155", 1.0),
    ] + [(h, "#e2e8f0", 1.0) for h in hw]
    return assembly, render_items, checks


def build_spring_complete(pitch: float = 0.0):
    """Assemblage complet v2.2 en MODE RESSORTS ARRIÈRE (même piece2 + piece3 génériques, sans cassette)."""
    z_ls_top = pod.Z_LS_TOP

    base = labelled(pod.build_pod_base(), "pod_nest_base")
    lid = labelled(pod.build_pod_lid(), "pod_nest_couvercle")
    dummies = {d.label: d for d in pod.build_dummies()}

    piece2 = labelled(
        ptm.build_piece2_plateau_bras().translate((0, 0, z_ls_top)),
        "piece2_plateau_bras",
    )
    mg_tilt = labelled(
        ptm.build_mg996r_dummy()
        .rotate(bd.Axis.Y, 90)
        .translate((ptm.TILT_POCKET_BACK_X, ptm.TILT_Y, z_ls_top + ptm.TILT_Z_LOCAL)),
        "ref_MG996R_tilt",
    )

    def rotor(part, label: str):
        return labelled(cw.rotate_pitch(part, pitch).translate((0, 0, z_ls_top)), label)

    arms = rotor(cw.build_piece3_arms(), "piece3_bras_cassette")
    clamp = rotor(cw.clamp_dummy(), "ref_pince_ulanzi_st29")
    tablet = rotor(cw.tablet_dummy(), "ref_dell_venue_8_pro")
    spr_hw = [labelled(h.translate((0, 0, z_ls_top)), h.label) for h in cw.build_spring_hardware_dummies(pitch)]
    springs = [labelled(s.translate((0, 0, z_ls_top)), s.label) for s in cw.build_spring_dummies(pitch)]

    grp_base = bd.Compound(label="1_IMPRESSION_BASE_POD", children=[base, lid])
    grp_tete = bd.Compound(label="2_IMPRESSION_TETE_GENERIQUE_V2_2", children=[piece2, arms])
    grp_ressorts = bd.Compound(label="3_RESSORTS_ARRIERE_ET_AXES", children=springs + spr_hw)
    grp_meca = bd.Compound(
        label="4_MECANIQUE",
        children=[dummies["ref_lazy_susan_4po"], dummies["ref_MG996R_pan"], mg_tilt],
    )
    grp_elec = bd.Compound(
        label="5_ELECTRONIQUE_PINCE_TABLETTE",
        children=[
            dummies["ref_raspberry_pi_1B_rev2"],
            dummies["ref_pca9685_16ch"],
            dummies["ref_mini_ups_1200mAh_98x28x28"],
            dummies["ref_gelrhonr_speaker_40mm_gauche"],
            dummies["ref_gelrhonr_speaker_40mm_droit"],
            dummies["ref_wago_221_415_plus5v"],
            dummies["ref_wago_221_415_gnd"],
            dummies["ref_wifi_dongle_antenne"],
            clamp,
            tablet,
        ],
    )
    assembly = bd.Compound(
        label=f"Patate_v2_2_ressorts_arriere_pitch{pitch:+.0f}",
        children=[grp_base, grp_tete, grp_ressorts, grp_meca, grp_elec],
    )

    rod_c = bd.Compound(children=[s for p in spr_hw[:2] for s in p.solids()])
    m3_c = bd.Compound(children=[s for p in spr_hw[2:] for s in p.solids()])
    spr_c = bd.Compound(children=[s for p in springs for s in p.solids()])
    wifi = dummies["ref_wifi_dongle_antenne"]
    checks = {
        "bras vs piece2": cw.overlap(arms, piece2),
        "bras vs MG996R_tilt": cw.overlap(arms, mg_tilt),
        "tige M4 vs bras": cw.overlap(rod_c, arms),
        "tige M4 vs tablette": cw.overlap(rod_c, tablet),
        "vis M3 vs piece2": cw.overlap(m3_c, piece2),
        "ressorts vs piece2": cw.overlap(spr_c, piece2),
        "ressorts vs bras": cw.overlap(spr_c, arms),
        "ressorts vs MG996R_tilt": cw.overlap(spr_c, mg_tilt),
        "ressorts vs couvercle pod": cw.overlap(spr_c, lid),
        "ressorts vs antenne Wi-Fi": cw.overlap(spr_c, wifi),
    }

    render_items = (
        [
            (base, "#7c899e", 1.0),
            (lid, "#9aa7bd", 1.0),
            (dummies["ref_lazy_susan_4po"], "#4b5563", 1.0),
            (wifi, "#334155", 1.0),
            (piece2, "#8a96ab", 1.0),
            (mg_tilt, "#374151", 1.0),
            (arms, "#38bdf8", 1.0),
            (clamp, "#64748b", 1.0),
            (tablet, "#334155", 1.0),
        ]
        + [(h, "#e2e8f0", 1.0) for h in spr_hw]
        + [(s, "#4ade80", 1.0) for s in springs]
    )
    return assembly, render_items, checks


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pitch", type=float, default=15.0,
                        help="angle Tilt exporté, + = tête relevée (défaut +15)")
    parser.add_argument("--center", type=float, default=cw.NOMINAL_CENTER,
                        choices=cw.CENTERS,
                        help="centre cassette derrière l'axe, en mm (défaut 96)")
    args = parser.parse_args()

    assembly, render_items, checks = build_complete(args.pitch, args.center)
    any_fail = False
    for label, vol in checks.items():
        status = "OK" if vol < 0.01 else "COLLISION"
        if status != "OK":
            any_fail = True
        print(f"OVERLAP {label:28s}: {vol:7.2f} mm³  [{status}]")
    if any_fail:
        raise SystemExit("Collision détectée dans l'assemblage complet !")

    z_ls_top = pod.Z_LS_TOP
    dummies = {d.label: d for d in pod.build_dummies()}
    wifi = dummies["ref_wifi_dongle_antenne"]
    pod_lid = pod.build_pod_lid()
    rotor_raw = bd.Compound(children=[
        s for p in (cw.build_piece3_arms(), cw.build_cassette_body(args.center), cw.build_cassette_lid(args.center))
        for s in p.solids()
    ])
    min_z_world = 999.0
    max_yaw_ov = 0.0
    for pitch_ang in (-66.0, -45.0, 0.0, 30.0, 45.0):
        r_p = cw.rotate_pitch(rotor_raw, pitch_ang).translate((0, 0, z_ls_top))
        for yaw_ang in (-90.0, -45.0, 0.0, 45.0, 90.0):
            r_y = r_p.rotate(bd.Axis.Z, yaw_ang)
            min_z_world = min(min_z_world, r_y.bounding_box().min.Z)
            max_yaw_ov = max(max_yaw_ov, cw.overlap(r_y, wifi), cw.overlap(r_y, pod_lid))
    print(
        f"[SWEEP Yaw ±90° / Pitch -66°..+45°] max overlap Pod/Wi-Fi = {max_yaw_ov:.2f} mm³  "
        f"min Z = {min_z_world:.1f} mm (dessus pod = {pod.Z_POD_TOP:.1f} mm -> marge +{min_z_world - pod.Z_POD_TOP:.1f} mm)"
    )
    assert max_yaw_ov < 0.01, f"Collision Yaw/Pitch vs Pod/Wi-Fi ({max_yaw_ov:.2f} mm³) !"

    step_path = OUT / "assemblage_complet_v2_2.step"
    bd.export_step(assembly, str(step_path))
    bb = assembly.bounding_box()
    print(f"[OK] {step_path} ({step_path.stat().st_size // 1024} Ko)")
    print(
        f"     BB monde : X {bb.min.X:.1f}..{bb.max.X:.1f}  "
        f"Y {bb.min.Y:.1f}..{bb.max.Y:.1f}  Z {bb.min.Z:.1f}..{bb.max.Z:.1f} mm"
    )

    # Vérification stricte : zéro label par défaut OpenCASCADE !
    step_text = step_path.read_text(encoding="utf-8", errors="ignore")
    assert "Open CASCADE STEP translator" not in step_text, "Label OCCT par défaut détecté dans le STEP !"
    print("     [OK] Tous les PRODUCT STEP ont un nom explicite !")

    fig, axes = plt.subplots(1, 2, figsize=(15, 7))
    fig.patch.set_facecolor("#0e1117")
    for ax in axes.flat:
        ax.set_facecolor("#131820")
    cw.draw(
        axes[0], render_items, azim=-52, elev=16, width=900, height=700,
        title=f"Patate v2.2 complet — pitch {args.pitch:+.0f}°, centre {args.center:.0f} mm",
    )
    cw.draw(
        axes[1], render_items, azim=90, elev=0, width=900, height=700,
        title="Profil latéral (2 pièces 0 support + attaches ressorts M3)",
    )
    fig.suptitle(
        "Assemblage complet v2.2 : Pod Nest v2 + pièce générique + cassette Onward (Z-buffer 2×)",
        fontsize=13.5, fontweight="bold", color="#f3f4f6",
    )
    fig.tight_layout(rect=[0, 0, 1, 0.94])
    png_path = OUT / "assemblage_complet_v2_2.png"
    fig.savefig(png_path, dpi=150, facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] {png_path}")

    # --- 2e assemblage STEP : même pièce générique en MODE RESSORTS ARRIÈRE (sans cassette)
    print("\n=== Mode ressorts arrière (même piece2 + piece3_bras_cassette, pitch 0°) ===")
    spr_asm, spr_render, spr_checks = build_spring_complete(pitch=0.0)
    spr_fail = False
    for label, vol in spr_checks.items():
        status = "OK" if vol < 0.01 else "COLLISION"
        if status != "OK":
            spr_fail = True
        print(f"OVERLAP [ressorts] {label:28s}: {vol:7.2f} mm³  [{status}]")
    if spr_fail:
        raise SystemExit("Collision détectée dans l'assemblage ressorts arrière !")

    spr_step = OUT / "assemblage_ressorts_v2_2.step"
    bd.export_step(spr_asm, str(spr_step))
    spr_text = spr_step.read_text(encoding="utf-8", errors="ignore")
    assert "Open CASCADE STEP translator" not in spr_text, "Label OCCT par défaut détecté dans le STEP ressorts !"
    print(f"[OK] {spr_step} ({spr_step.stat().st_size // 1024} Ko) — tous les PRODUCT STEP nommés !")

    fig, axes = plt.subplots(1, 2, figsize=(15, 7))
    fig.patch.set_facecolor("#0e1117")
    for ax in axes.flat:
        ax.set_facecolor("#131820")
    cw.draw(
        axes[0], spr_render, azim=-52, elev=16, width=900, height=700,
        title="Mode ressorts arrière — iso (pitch 0°, Z_p2=36, Y_p3=−28)",
    )
    cw.draw(
        axes[1], spr_render, azim=90, elev=0, width=900, height=700,
        title="Profil latéral ressorts arrière (0 pliure, course −45°..+90°)",
    )
    fig.suptitle(
        "Assemblage v2.2 mode ressorts arrière : même piece2 + piece3 génériques (Z-buffer 2×)",
        fontsize=13.5, fontweight="bold", color="#f3f4f6",
    )
    fig.tight_layout(rect=[0, 0, 1, 0.94])
    spr_png = OUT / "assemblage_ressorts_v2_2.png"
    fig.savefig(spr_png, dpi=150, facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] {spr_png}")


if __name__ == "__main__":
    main()
