import html
import json
import math
import os
import re
import time
from pathlib import Path

import numpy as np
import soundfile as sf
import torch
from faster_qwen3_tts import FasterQwen3TTS

PHRASES = [
    "Ok on arrête le Uno ! On fait quoi d'autre, une devinette ?",
    "Je connais trop les Pokémon — je charge mon jeu pour deviner !",
    "Bien sûr que je connais les Pokémon, je suis trop fort ! Tu veux que je te fasse deviner ou c'est toi qui fais deviner ?",
    "Ouais on les range, on a arrêté ! Du coup c'est toi ou moi qui fait deviner le Pokémon ?",
    "Trop stylé, je vais le trouver direct ! Il vole ou pas ton Pokémon ?",
    "Ok noté, il vole pas ! Il est de quelle couleur ?",
]

OUT_DIR = Path(os.environ["LOCALAPPDATA"]) / "LocalVoiceServer" / "tts-bench"
WAV_DIR = OUT_DIR / "wav"
WAV_DIR.mkdir(parents=True, exist_ok=True)


def resample_linear(samples: np.ndarray, src_rate: int, dst_rate: int) -> np.ndarray:
    if src_rate == dst_rate or len(samples) < 2:
        return samples.astype(np.float32)
    dst_len = max(1, int(round(len(samples) * dst_rate / src_rate)))
    x_old = np.linspace(0.0, len(samples) - 1, num=len(samples), dtype=np.float64)
    x_new = np.linspace(0.0, len(samples) - 1, num=dst_len, dtype=np.float64)
    return np.interp(x_new, x_old, samples).astype(np.float32)


def apply_robot_filter(samples_f32: np.ndarray, sample_rate: int = 24000, pitch_semitones: float = 3.0) -> np.ndarray:
    """Copie exacte de TabletApp.AI.RobotVoiceFilter (+N demi-tons + ring 55 Hz + passe-bande 400-3400 Hz)."""
    pcm = np.clip(np.round(samples_f32 * 32767.0), -32768, 32767).astype(np.float64)
    n = len(pcm)
    if n == 0:
        return np.zeros(0, dtype=np.int16)

    step_pitch = 2.0 ** (max(0.0, min(6.0, pitch_semitones)) / 12.0)
    carrier_step = 2.0 * math.pi * 55.0 / sample_rate
    depth = 0.12
    dt = 1.0 / sample_rate
    hp_alpha = 1.0 / (1.0 + 2.0 * math.pi * 400.0 * dt)
    lp_alpha = dt / (1.0 / (2.0 * math.pi * 3400.0) + dt)

    out_len = int(math.ceil(n / step_pitch)) + 1
    out = np.empty(out_len, dtype=np.int16)

    src = 0.0
    phase = 0.0
    hp_prev_in = 0.0
    hp_prev_out = 0.0
    lp_prev_out = 0.0
    produced = 0

    while True:
        i = int(src)
        if i >= n:
            break
        frac = src - i
        a = pcm[i]
        b = pcm[i + 1] if i + 1 < n else a
        sample = a + (b - a) * frac
        ring = sample * (1.0 - depth + depth * math.sin(phase))
        phase += carrier_step
        if phase > 2.0 * math.pi:
            phase -= 2.0 * math.pi
        hp = hp_alpha * (hp_prev_out + ring - hp_prev_in)
        hp_prev_in = ring
        hp_prev_out = hp
        lp = lp_prev_out + lp_alpha * (hp - lp_prev_out)
        lp_prev_out = lp
        if lp > 32767.0:
            lp = 32767.0
        elif lp < -32768.0:
            lp = -32768.0
        out[produced] = int(lp)
        produced += 1
        src += step_pitch

    return out[:produced]


def main() -> None:
    model_id = "Qwen/Qwen3-TTS-12Hz-0.6B-CustomVoice"
    print(f"Chargement de {model_id} via FasterQwen3TTS (CUDA Graphs, bfloat16)...")
    torch.cuda.reset_peak_memory_stats()
    t_load = time.perf_counter()
    model = FasterQwen3TTS.from_pretrained(
        model_id,
        device="cuda",
        dtype=torch.bfloat16,
        attn_implementation="sdpa",
    )
    load_sec = time.perf_counter() - t_load
    vram_loaded_mb = torch.cuda.memory_allocated() / (1024 * 1024)
    print(f"Chargé en {load_sec:.1f} s | VRAM allouée={vram_loaded_mb:.0f} Mo")

    # Warmup (capture des CUDA Graphs)
    t_warm = time.perf_counter()
    _ = model.generate_custom_voice(
        text="Bonjour !",
        speaker="serena",
        language="French",
        instruct="Parle d'une voix joyeuse, expressive et naturelle.",
    )
    torch.cuda.synchronize()
    print(f"Warmup CUDA Graphs terminé en {time.perf_counter() - t_warm:.2f} s")

    # On génère chaque voix une seule fois, puis on produit les variantes de filtre robot adaptées :
    # - Serena (déjà aiguë) : robot 0 demi-ton (grain EVE pur, vitesse normale) ET robot +1 demi-ton
    # - Ryan (masculin)     : robot +2 demi-tons ET robot +3 demi-tons
    # - Aiden (jeune)       : robot +1 demi-ton
    voice_specs = [
        {
            "speaker": "serena",
            "instruct": "Parle d'une voix joyeuse, expressive et naturelle.",
            "variants": [
                ("faster-qwen3-serena-p0", "Faster-Qwen3 0.6B — Serena (robot 0 demi-ton, grain pur)", 0.0),
                ("faster-qwen3-serena-p1", "Faster-Qwen3 0.6B — Serena (robot +1 demi-ton)", 1.0),
            ],
        },
        {
            "speaker": "ryan",
            "instruct": "Parle d'une voix joyeuse, dynamique et naturelle.",
            "variants": [
                ("faster-qwen3-ryan-p2", "Faster-Qwen3 0.6B — Ryan (robot +2 demi-tons)", 2.0),
            ],
        },
        {
            "speaker": "aiden",
            "instruct": "Parle d'une voix enjouée, amicale et naturelle.",
            "variants": [
                ("faster-qwen3-aiden-p1", "Faster-Qwen3 0.6B — Aiden (robot +1 demi-ton)", 1.0),
            ],
        },
    ]

    all_entries = []
    for spec in voice_specs:
        spk = spec["speaker"]
        instruct = spec["instruct"]
        print(f"\n=== Faster-Qwen3 0.6B — speaker={spk} ===")

        raw_audios: list[tuple[int, np.ndarray, float]] = []
        for idx, phrase in enumerate(PHRASES):
            t0 = time.perf_counter()
            wavs, sr = model.generate_custom_voice(
                text=phrase,
                speaker=spk,
                language="French",
                instruct=instruct,
            )
            torch.cuda.synchronize()
            synth_ms = int(round((time.perf_counter() - t0) * 1000))

            audio = np.asarray(wavs[0], dtype=np.float32)
            if audio.ndim > 1:
                audio = audio.mean(axis=-1)
            audio_24k = resample_linear(audio, sr, 24000)
            raw_dur = len(audio_24k) / 24000.0
            print(f"  P{idx + 1}: {synth_ms:5d} ms | brut={raw_dur:.2f}s | RTF={raw_dur / max(0.001, synth_ms / 1000.0):.2f}x")
            raw_audios.append((synth_ms, audio_24k, raw_dur))

        for eng_id, label, pitch in spec["variants"]:
            samples_meta = []
            for idx, (synth_ms, audio_24k, raw_dur) in enumerate(raw_audios):
                raw_file = f"{eng_id}_p{idx + 1}_raw.wav"
                robot_file = f"{eng_id}_p{idx + 1}_robot.wav"
                sf.write(str(WAV_DIR / raw_file), audio_24k, 24000, subtype="PCM_16")
                robot_i16 = apply_robot_filter(audio_24k, 24000, pitch_semitones=pitch)
                sf.write(str(WAV_DIR / robot_file), robot_i16, 24000, subtype="PCM_16")
                robot_dur = len(robot_i16) / 24000.0
                samples_meta.append(
                    {
                        "phraseIdx": idx,
                        "synthMs": synth_ms,
                        "rawDurationSec": round(raw_dur, 3),
                        "robotDurationSec": round(robot_dur, 3),
                        "rawFile": raw_file,
                        "robotFile": robot_file,
                        "pitch": pitch,
                    }
                )
            all_entries.append(
                {
                    "id": eng_id,
                    "label": label,
                    "speaker": spk,
                    "badge": f"Faster-Qwen3 GPU (pitch +{pitch:g})",
                    "config": f"FasterQwen3TTS 0.6B (speaker={spk}, PitchSemitones={pitch:g})",
                    "samples": samples_meta,
                }
            )

    peak_alloc_mb = torch.cuda.max_memory_allocated() / (1024 * 1024)
    peak_res_mb = torch.cuda.max_memory_reserved() / (1024 * 1024)
    summary = {
        "model": model_id,
        "backend": "faster-qwen3-tts (CUDA Graphs)",
        "loadSec": round(load_sec, 2),
        "vramLoadedMb": round(vram_loaded_mb),
        "vramPeakAllocatedMb": round(peak_alloc_mb),
        "vramPeakReservedMb": round(peak_res_mb),
        "engines": all_entries,
    }
    (OUT_DIR / "qwen3-results.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"\nVRAM pic allouée : {peak_alloc_mb:.0f} Mo | VRAM pic réservée : {peak_res_mb:.0f} Mo")

    inject_into_html(OUT_DIR / "index.html", summary)
    print(f"Page HTML mise à jour : {OUT_DIR / 'index.html'}")


def inject_into_html(html_path: Path, summary: dict) -> None:
    if not html_path.exists():
        return
    doc = html_path.read_text(encoding="utf-8")

    doc = re.sub(r"<!-- QWEN3_ROW_START -->.*?<!-- QWEN3_ROW_END -->", "", doc, flags=re.S)
    doc = re.sub(r"<!-- QWEN3_CARD_START -->.*?<!-- QWEN3_CARD_END -->", "", doc, flags=re.S)

    rows_html = ["<!-- QWEN3_ROW_START -->"]
    vram_txt = f"{summary['vramPeakReservedMb']} Mo VRAM"
    for eng in summary["engines"]:
        samples = eng["samples"]
        avg_ms = sum(s["synthMs"] for s in samples) / len(samples)
        avg_raw = sum(s["rawDurationSec"] for s in samples) / len(samples)
        avg_rob = sum(s["robotDurationSec"] for s in samples) / len(samples)
        rows_html.append(
            f"<tr><td><strong>{html.escape(eng['label'])}</strong></td>"
            f"<td><span class='badge'>{html.escape(eng['badge'])} • {vram_txt}</span></td>"
            f"<td>{avg_ms:.0f} ms</td><td>{avg_raw:.2f} s</td><td>{avg_rob:.2f} s</td>"
            f"<td><code>{html.escape(eng['config'])}</code></td></tr>"
        )
    rows_html.append("<!-- QWEN3_ROW_END -->")
    doc = doc.replace("</tbody>", "\n".join(rows_html) + "\n</tbody>", 1)

    parts = doc.split("<div class='phrase-card'>")
    if len(parts) - 1 == len(PHRASES):
        rebuilt = [parts[0]]
        for p_idx in range(len(PHRASES)):
            block = parts[p_idx + 1]
            cards_html = ["<!-- QWEN3_CARD_START -->"]
            for eng in summary["engines"]:
                s = eng["samples"][p_idx]
                cards_html.append(
                    "<div class='sample'>"
                    f"<div class='sample-head'><span>{html.escape(eng['label'])}</span>"
                    f"<span class='badge'>{html.escape(eng['badge'])}</span></div>"
                    f"<div class='meta'>Synthèse : <strong>{s['synthMs']} ms</strong> • "
                    f"Brut : {s['rawDurationSec']:.2f} s • Robot : {s['robotDurationSec']:.2f} s</div>"
                    f"<audio controls preload='none' data-robot='wav/{s['robotFile']}' "
                    f"data-raw='wav/{s['rawFile']}' src='wav/{s['robotFile']}'></audio>"
                    "</div>"
                )
            cards_html.append("<!-- QWEN3_CARD_END -->")
            idx_close = block.rfind("</div></div>")
            if idx_close >= 0:
                block = block[:idx_close] + "\n" + "\n".join(cards_html) + block[idx_close:]
            rebuilt.append(block)
        doc = "<div class='phrase-card'>".join(rebuilt)

    html_path.write_text(doc, encoding="utf-8")


if __name__ == "__main__":
    main()
