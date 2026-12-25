"""Assemblage complet Patate v2.2 MONOBLOC pour FreeCAD.

v1   : montage sans impression 3D (équerres métal).
v2   : Pod Nest imprimé 3D (generate_nest_pod.py).
v2.2 : v2 + contrepoids monobloc à plaques Onward (ce dossier).

Ce script compose l'assemblage COMPLET :
  - Pod v2 (base, couvercle, électronique de référence, Lazy Susan, servos Pan & Tilt)
  - Pièce 2 + pièce 3 monobloc contrepoids + couvercle arrière
  - 3 plaques Onward nominales (place pour 6) + mousse EVA + 2× M4×20
  - Gabarits pince Ulanzi ST-29 et tablette Dell Venue 8 Pro

Sorties dans `out/` :
  - assemblage_complet_v2_2.step  (à ouvrir dans FreeCAD)
  - assemblage_complet_v2_2.png   (rendu de contrôle)

Usage :
    python generate_assemblage_complet_v2_2.py [--pitch 15]

Repère monde : Z=0 dessus de table, +Y avant/écran, comme generate_nest_pod.
Pitch positif = tête relevée. Défaut : repos +15°.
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


def build_complete(pitch: float = 15.0):
    """Retourne (assemblage STEP, pièces pour le rendu de contrôle, checks)."""
    z_ls_top = pod.Z_LS_TOP

    # --- Pod v2 : base, couvercle, électronique et mécanique de référence
    base = labelled(pod.build_pod_base(), "pod_nest_base")
    lid = labelled(pod.build_pod_lid(), "pod_nest_couvercle")
    dummies = {d.label: d for d in pod.build_dummies()}

    # --- Tête v2 : pièce 2 + servo Tilt (stator, ne tangue pas)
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

    # --- Rotor Tilt v2.2 MONOBLOC : pièce 3 monobloc + couvercle + plaques + visserie + tablette
    def rotor(part, label: str):
        return labelled(cw.rotate_pitch(part, pitch).translate((0, 0, z_ls_top)), label)

    mono = rotor(cw.build_piece3_monobloc(), "piece3_contrepoids_monobloc")
    cassette_lid = rotor(cw.build_cassette_lid(), "cassette_couvercle")
    hw = [rotor(h, h.label) for h in cw.build_hardware_dummies()]
    plates = [rotor(p, p.label) for p in cw.build_plates()]
    foam_part = cw.build_foam()
    foam = [rotor(foam_part, "mousse_calage")] if foam_part is not None else []
    clamp = rotor(cw.clamp_dummy(), "ref_pince_ulanzi_st29")
    tablet = rotor(cw.tablet_dummy(), "ref_dell_venue_8_pro")

    grp_base = bd.Compound(label="1_IMPRESSION_BASE_POD", children=[base, lid])
    grp_tete = bd.Compound(
        label="2_IMPRESSION_TETE_V2_2_MONOBLOC",
        children=[piece2, mono, cassette_lid],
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
        label=f"Patate_v2_2_monobloc_pitch{pitch:+.0f}",
        children=[grp_base, grp_tete, grp_contrepoids, grp_meca, grp_elec],
    )

    moving = bd.Compound(children=[mono, cassette_lid] + hw)
    wifi = dummies["ref_wifi_dongle_antenne"]
    checks = {
        "monobloc vs couvercle": cw.overlap(mono, cassette_lid),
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
        (mono, "#38bdf8", 1.0),
        (cassette_lid, "#ef4444", 1.0),
        (clamp, "#64748b", 1.0),
        (tablet, "#334155", 1.0),
    ] + [(h, "#cbd5e1", 1.0) for h in hw]
    return assembly, render_items, checks


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--pitch", type=float, default=15.0,
        help="angle Tilt exporté, + = tête relevée (défaut +15)",
    )
    args = parser.parse_args()

    assembly, render_items, checks = build_complete(args.pitch)
    any_fail = False
    for label, vol in checks.items():
        status = "OK" if vol < 0.01 else "COLLISION"
        if status != "OK":
            any_fail = True
        print(f"OVERLAP {label:28s}: {vol:7.2f} mm³  [{status}]")
    if any_fail:
        raise SystemExit("Collision détectée dans l'assemblage complet !")

    # Contrôle balayage Yaw ±90° / Pitch -66°..+45° vs Pod & antenne Wi-Fi
    z_ls_top = pod.Z_LS_TOP
    dummies = {d.label: d for d in pod.build_dummies()}
    wifi = dummies["ref_wifi_dongle_antenne"]
    pod_lid = pod.build_pod_lid()
    mono_raw = cw.build_piece3_monobloc()
    clid_raw = cw.build_cassette_lid()
    rotor_raw = bd.Compound(children=[mono_raw, clid_raw])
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

    fig, axes = plt.subplots(1, 2, figsize=(15, 7))
    fig.patch.set_facecolor("#0e1117")
    for ax in axes.flat:
        ax.set_facecolor("#151a22")
    cw.draw(
        axes[0], render_items, azim=-52, elev=16,
        title=f"Patate v2.2 MONOBLOC — pitch {args.pitch:+.0f}° (centre 94 mm)",
    )
    cw.draw(
        axes[1], render_items, azim=90, elev=0,
        title="Profil latéral (dégagement large au-dessus du pod et du Wi-Fi)",
    )
    fig.suptitle(
        "Assemblage complet v2.2 MONOBLOC : Pod Nest v2 + pièce 3 contrepoids Onward",
        fontsize=14, fontweight="bold", color="#f3f4f6",
    )
    fig.tight_layout(rect=[0, 0, 1, 0.94])
    png_path = OUT / "assemblage_complet_v2_2.png"
    fig.savefig(png_path, dpi=150, facecolor=fig.get_facecolor())
    plt.close(fig)
    print(f"[OK] {png_path}")


if __name__ == "__main__":
    main()
