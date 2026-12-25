#!/usr/bin/env python3
"""Calibration clavier temporaire du Pan/Tilt Patate.

Le programme ne parle pas directement au PCA9685 : il envoie des poses au
PiServoServer existant (TCP 9080, JSON ligne par ligne). Il peut donc tourner
sur le PC Windows de Mathias, sur le Raspberry Pi en SSH, ou ailleurs sur le
réseau local, sans arrêter le service `piservo` et sans conflit I2C.

Exemples :
    python calibrate_tilt_keyboard.py
    python calibrate_tilt_keyboard.py --host 192.168.1.42
    python3 calibrate_tilt_keyboard.py --host 127.0.0.1   # sur le Pi, en SSH
    python calibrate_tilt_keyboard.py --dry-run            # aucun mouvement

Convention du serveur actuel :
    pitch +20° = tête relevée (repos actif), pitch négatif = tête baissée ;
    limites serveur : yaw ±90°, pitch -66°..+45° (contact table -69° + marge 3°) ;
    Pan = canal PCA9685 1, Tilt = canal 2, 1500 µs au centre, ~11,11 µs/°.

Sécurité calibration :
    - aucun mouvement au démarrage : la pose initiale est lue par `ping` ;
    - pas par défaut 1°, répétitions de touche limitées à ~5 commandes/s ;
    - approcher la table par petits pas (0,5° près du contact), main prête
      à soutenir la tablette, en surveillant aussi le câble du bord bas ;
    - Espace marque le contact puis recule automatiquement de la marge ;
    - le contact dépend du yaw (un coin descend plus bas en Pan) : marquer
      à yaw 0 puis, si besoin, aux yaw extrêmes réellement utilisés. La
      limite recommandée retient le cas le plus restrictif.
"""

from __future__ import annotations

import argparse
import json
import os
import socket
import sys
import time
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path

# Calibration actuelle de PiServoServer/main.go.
PAN_CHANNEL = 1
TILT_CHANNEL = 2
CENTRE_US = 1500.0
US_PER_DEG = 2000.0 / 180.0
FRAME_US = 20000.0

SERVER_YAW_MIN, SERVER_YAW_MAX = -90.0, 90.0
SERVER_PITCH_MIN, SERVER_PITCH_MAX = -66.0, 45.0
SERVO_PITCH_MIN, SERVO_PITCH_MAX = -90.0, 90.0
STEP_CHOICES = (0.5, 1.0, 2.0, 5.0)


def clamp(value: float, low: float, high: float) -> float:
    return max(low, min(high, value))


def pulse_us(degrees: float) -> float:
    """Impulsion servo théorique selon la calibration du serveur."""
    return clamp(CENTRE_US + degrees * US_PER_DEG, 500.0, 2500.0)


def pulse_counts(degrees: float) -> int:
    """Counts PCA9685 à 50 Hz, même arrondi que pulseCounts() en Go."""
    return int(pulse_us(degrees) * 4096.0 / FRAME_US + 0.5)


@dataclass
class Mark:
    yaw: float
    contact_pitch: float
    at: str


@dataclass
class Calibration:
    yaw: float
    pitch: float
    step: float = 1.0
    margin: float = 3.0
    marks: list[Mark] = field(default_factory=list)
    last_event: str = "Pose lue au démarrage, aucun mouvement envoyé."

    def recommended_pitch_min(self) -> float | None:
        if not self.marks:
            return None
        # Pitch négatif = bas. Le cas restrictif est le contact le moins
        # négatif (table touchée le plus tôt), plus la marge vers le haut.
        return max(m.contact_pitch for m in self.marks) + self.margin


class ServoClient:
    """Client TCP PiServoServer, ou simulateur en --dry-run."""

    def __init__(self, host: str, port: int, dry_run: bool = False,
                 pitch_min: float = SERVER_PITCH_MIN,
                 pitch_max: float = SERVER_PITCH_MAX):
        self.host = host
        self.port = port
        self.dry_run = dry_run
        self.pitch_min = pitch_min
        self.pitch_max = pitch_max
        self.server_pitch_min = SERVER_PITCH_MIN
        self.server_pitch_max = SERVER_PITCH_MAX
        self.sock: socket.socket | None = None
        self.file = None
        self.state = {"yaw": 0.0, "pitch": 20.0, "roll": 0.0}
        if dry_run:
            self.server_pitch_min = pitch_min
            self.server_pitch_max = pitch_max
        else:
            self.sock = socket.create_connection((host, port), timeout=5.0)
            self.sock.settimeout(5.0)
            self.file = self.sock.makefile("rwb", buffering=0)

    def close(self) -> None:
        if self.file is not None:
            self.file.close()
        if self.sock is not None:
            self.sock.close()

    def _request(self, payload: dict) -> dict:
        if self.dry_run:
            if "yaw" in payload:
                self.state["yaw"] = clamp(float(payload["yaw"]),
                                           SERVER_YAW_MIN, SERVER_YAW_MAX)
            if "pitch" in payload:
                self.state["pitch"] = clamp(float(payload["pitch"]),
                                             self.pitch_min, self.pitch_max)
            return {"ok": True, "state": dict(self.state),
                    "limits": {"pitch_min": self.server_pitch_min,
                               "pitch_max": self.server_pitch_max}}
        assert self.file is not None
        self.file.write((json.dumps(payload) + "\n").encode("utf-8"))
        line = self.file.readline()
        if not line:
            raise ConnectionError("PiServoServer a fermé la connexion")
        response = json.loads(line.decode("utf-8"))
        if not response.get("ok", False):
            raise RuntimeError(f"Réponse serveur : {response}")
        state = response.get("state") or {}
        self.state = {
            "yaw": float(state.get("yaw", self.state["yaw"])),
            "pitch": float(state.get("pitch", self.state["pitch"])),
            "roll": float(state.get("roll", self.state["roll"])),
        }
        return response

    def ping(self) -> dict:
        resp = self._request({"ping": 1})
        limits = resp.get("limits")
        if isinstance(limits, dict):
            self.server_pitch_min = float(limits.get("pitch_min", self.server_pitch_min))
            self.server_pitch_max = float(limits.get("pitch_max", self.server_pitch_max))
        return resp["state"]

    def move(self, yaw: float, pitch: float) -> dict:
        return self._request({"yaw": round(yaw, 2), "pitch": round(pitch, 2)})["state"]


# ------------------------------------------------------------------ clavier
class KeyReader:
    """Lecture d'une touche : flèches Windows / Unix / entrée redirigée."""

    def __init__(self) -> None:
        self.is_tty = sys.stdin.isatty()
        self._old_termios = None
        if self.is_tty and os.name != "nt":
            import termios
            import tty

            self._old_termios = termios.tcgetattr(sys.stdin.fileno())
            tty.setcbreak(sys.stdin.fileno())

    def close(self) -> None:
        if self._old_termios is not None:
            import termios

            termios.tcsetattr(sys.stdin.fileno(), termios.TCSADRAIN,
                              self._old_termios)
            self._old_termios = None

    def read_key(self) -> str:
        if os.name == "nt" and self.is_tty:
            import msvcrt

            ch = msvcrt.getwch()
            if ch in ("\x00", "\xe0"):
                code = msvcrt.getwch()
                return {"H": "up", "P": "down", "K": "left", "M": "right"}.get(
                    code, "unknown")
            return self._normalise(ch)

        raw = os.read(sys.stdin.fileno(), 1)
        if not raw:
            return "quit"
        ch = raw.decode("utf-8", errors="ignore")
        if ch == "\x1b":
            seq = self._read_escape_tail()
            return {
                "[A": "up", "[B": "down", "[C": "right", "[D": "left",
                "OA": "up", "OB": "down", "OC": "right", "OD": "left",
            }.get(seq, "quit" if seq == "" else "unknown")
        return self._normalise(ch)

    def _read_escape_tail(self) -> str:
        if not self.is_tty:
            # Entrée redirigée (tests) : les octets sont déjà dans le pipe.
            tail = os.read(sys.stdin.fileno(), 2)
            return tail.decode("utf-8", errors="ignore")
        import select

        out = b""
        while len(out) < 2:
            ready, _, _ = select.select([sys.stdin], [], [], 0.05)
            if not ready:
                break
            out += os.read(sys.stdin.fileno(), 1)
        return out.decode("utf-8", errors="ignore")

    @staticmethod
    def _normalise(ch: str) -> str:
        if ch in ("\x03", "\x04"):       # Ctrl-C / Ctrl-D
            return "quit"
        if ch == " ":
            return "space"
        if ch in ("\r", "\n"):
            return "enter"
        return ch.lower()


# ------------------------------------------------------------------ affichage
def render(cal: Calibration, args: argparse.Namespace, clear: bool,
           server_pitch_min: float = SERVER_PITCH_MIN,
           server_pitch_max: float = SERVER_PITCH_MAX) -> None:
    if clear:
        print("\033[2J\033[H", end="")
    recommended = cal.recommended_pitch_min()
    mode = "DRY-RUN (aucun mouvement)" if args.dry_run else f"{args.host}:{args.port}"
    print("Patate — calibration Pan/Tilt au clavier")
    print(f"Serveur : {mode}    Pas : {cal.step:g}°    Marge contact : {cal.margin:g}°")
    print()
    print(f"  YAW   (Pan, canal {PAN_CHANNEL})  : {cal.yaw:+7.2f}°   "
          f"{pulse_us(cal.yaw):7.1f} µs   {pulse_counts(cal.yaw):4d} counts")
    print(f"  PITCH (Tilt, canal {TILT_CHANNEL}) : {cal.pitch:+7.2f}°   "
          f"{pulse_us(cal.pitch):7.1f} µs   {pulse_counts(cal.pitch):4d} counts"
          "   (+ = tête relevée, - = baissée)")
    print(f"  Limites programme : yaw {args.yaw_min:g}..{args.yaw_max:g}°, "
          f"pitch {args.pitch_min:g}..{args.pitch_max:g}° "
          f"(serveur : pitch {server_pitch_min:g}..{server_pitch_max:g}°)")
    if recommended is None:
        print("  Contact table : aucun marquage pour l'instant")
    else:
        print(f"  Limite basse recommandée : pitch >= {recommended:+.2f}° "
              f"({pulse_us(recommended):.1f} µs, {pulse_counts(recommended)} counts)")
        for i, mark in enumerate(cal.marks, 1):
            print(f"    contact {i} : yaw {mark.yaw:+.2f}°, "
                  f"pitch {mark.contact_pitch:+.2f}° à {mark.at}")
    print()
    print(f"  {cal.last_event}")
    print()
    print("  Flèches : bouger    +/- : pas 0,5/1/2/5°    [ ] : marge")
    print("  Espace : marquer le contact + reculer de la marge")
    print("  M : marquer sans reculer    R : repos (0,-45)    C : centre (0,0)")
    print("  Q / Échap : quitter sans bouger")
    sys.stdout.flush()


def save_calibration(cal: Calibration, args: argparse.Namespace) -> Path | None:
    recommended = cal.recommended_pitch_min()
    if recommended is None:
        return None
    data = {
        "saved_at": datetime.now().astimezone().isoformat(timespec="seconds"),
        "host": None if args.dry_run else args.host,
        "port": args.port,
        "margin_deg": cal.margin,
        "marks": [
            {
                "yaw_deg": mark.yaw,
                "contact_pitch_deg": mark.contact_pitch,
                "contact_pulse_us": round(pulse_us(mark.contact_pitch), 1),
                "contact_pulse_counts": pulse_counts(mark.contact_pitch),
                "at": mark.at,
            }
            for mark in cal.marks
        ],
        "recommended_pitch_min_deg": round(recommended, 2),
        "recommended_pulse_us": round(pulse_us(recommended), 1),
        "recommended_pulse_counts": pulse_counts(recommended),
        "go_axis_limits_pitch": f'"pitch": {{{recommended:.1f}, 45}},',
        "note": "Pitch négatif = tête baissée. Limite = contact le plus "
                "restrictif + marge vers le haut.",
    }
    path = Path(args.output)
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n",
                    encoding="utf-8")
    return path


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Pilote Pan/Tilt aux flèches via PiServoServer et "
                    "calibre le pitch bas maximal avant contact avec la table.")
    parser.add_argument("--host", default="raspberrypi.local",
                        help="hôte du Pi (défaut : raspberrypi.local)")
    parser.add_argument("--port", type=int, default=9080)
    parser.add_argument("--step", type=float, default=1.0,
                        choices=STEP_CHOICES, help="pas initial en degrés")
    parser.add_argument("--margin", type=float, default=3.0,
                        help="marge de sécurité au-dessus du contact (défaut 3°)")
    parser.add_argument("--pitch-min", type=float, default=SERVER_PITCH_MIN)
    parser.add_argument("--pitch-max", type=float, default=SERVER_PITCH_MAX)
    parser.add_argument("--yaw-min", type=float, default=SERVER_YAW_MIN)
    parser.add_argument("--yaw-max", type=float, default=SERVER_YAW_MAX)
    parser.add_argument("--invert-pitch", action="store_true",
                        help="inverse flèche haut/bas si le montage répond à l'envers")
    parser.add_argument("--invert-yaw", action="store_true",
                        help="inverse flèche gauche/droite")
    parser.add_argument("--rate-ms", type=int, default=180,
                        help="intervalle minimal entre commandes de mouvement")
    parser.add_argument("--output", default="patate-tilt-calibration.json",
                        help="fichier JSON de calibration")
    parser.add_argument("--dry-run", action="store_true",
                        help="simule le serveur, aucun mouvement réel")
    parser.add_argument("--no-clear", action="store_true",
                        help="n'efface pas l'écran à chaque touche")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    args.pitch_min = clamp(args.pitch_min, SERVO_PITCH_MIN, SERVO_PITCH_MAX)
    args.pitch_max = clamp(args.pitch_max, SERVO_PITCH_MIN, SERVO_PITCH_MAX)
    args.yaw_min = clamp(args.yaw_min, SERVER_YAW_MIN, SERVER_YAW_MAX)
    args.yaw_max = clamp(args.yaw_max, SERVER_YAW_MIN, SERVER_YAW_MAX)

    try:
        client = ServoClient(args.host, args.port, dry_run=args.dry_run,
                             pitch_min=args.pitch_min, pitch_max=args.pitch_max)
        state = client.ping()
    except (OSError, ConnectionError, RuntimeError, json.JSONDecodeError) as exc:
        print(f"Impossible de joindre PiServoServer sur {args.host}:{args.port} : {exc}",
              file=sys.stderr)
        print("Vérifie que le Pi est allumé, le service piservo actif, et "
              "essaie --host avec son adresse IP. --dry-run teste sans moteur.",
              file=sys.stderr)
        return 2

    cal = Calibration(yaw=float(state["yaw"]), pitch=float(state["pitch"]),
                      step=args.step, margin=clamp(args.margin, 0.0, 10.0))
    step_index = STEP_CHOICES.index(args.step)
    reader = KeyReader()
    clear = sys.stdout.isatty() and not args.no_clear
    if os.name == "nt":
        os.system("")  # active les séquences ANSI dans les terminaux Windows récents
    last_move_at = 0.0

    def send(yaw: float, pitch: float, event: str) -> None:
        yaw = clamp(yaw, args.yaw_min, args.yaw_max)
        pitch = clamp(pitch, args.pitch_min, args.pitch_max)
        new_state = client.move(yaw, pitch)
        cal.yaw = float(new_state["yaw"])
        cal.pitch = float(new_state["pitch"])
        cal.last_event = event

    try:
        render(cal, args, clear, client.server_pitch_min, client.server_pitch_max)
        while True:
            key = reader.read_key()
            now = time.monotonic()

            if key in ("quit", "q"):
                break

            if key in ("up", "down", "left", "right"):
                if (now - last_move_at) * 1000.0 < args.rate_ms:
                    cal.last_event = ("Répétition de touche ignorée "
                                      "(anti-emballement, relâche la flèche).")
                    render(cal, args, clear, client.server_pitch_min, client.server_pitch_max)
                    continue
                last_move_at = now
                dyaw = dpitch = 0.0
                if key == "up":
                    dpitch = -cal.step if args.invert_pitch else cal.step
                elif key == "down":
                    dpitch = cal.step if args.invert_pitch else -cal.step
                elif key == "left":
                    dyaw = cal.step if args.invert_yaw else -cal.step
                elif key == "right":
                    dyaw = -cal.step if args.invert_yaw else cal.step
                send(cal.yaw + dyaw, cal.pitch + dpitch,
                     f"Cible envoyée : yaw {cal.yaw + dyaw:+.2f}°, "
                     f"pitch {cal.pitch + dpitch:+.2f}°. "
                     "Attends l'arrêt complet avant de juger le contact.")
            elif key in ("+", "="):
                step_index = min(step_index + 1, len(STEP_CHOICES) - 1)
                cal.step = STEP_CHOICES[step_index]
                cal.last_event = f"Pas = {cal.step:g}°."
            elif key in ("-", "_"):
                step_index = max(step_index - 1, 0)
                cal.step = STEP_CHOICES[step_index]
                cal.last_event = f"Pas = {cal.step:g}°."
            elif key == "[":
                cal.margin = clamp(cal.margin - 0.5, 0.0, 10.0)
                cal.last_event = f"Marge de sécurité = {cal.margin:g}°."
            elif key == "]":
                cal.margin = clamp(cal.margin + 0.5, 0.0, 10.0)
                cal.last_event = f"Marge de sécurité = {cal.margin:g}°."
            elif key in ("space", "m"):
                mark = Mark(yaw=cal.yaw, contact_pitch=cal.pitch,
                            at=datetime.now().strftime("%H:%M:%S"))
                cal.marks.append(mark)
                recommended = cal.recommended_pitch_min()
                path = save_calibration(cal, args)
                if key == "space" and recommended is not None:
                    retreat = clamp(recommended, args.pitch_min, args.pitch_max)
                    send(cal.yaw, retreat,
                         f"Contact marqué à pitch {mark.contact_pitch:+.2f}° "
                         f"(yaw {mark.yaw:+.2f}°), recul automatique à "
                         f"{retreat:+.2f}°. Sauvé dans {path}.")
                    last_move_at = time.monotonic()
                else:
                    cal.last_event = (
                        f"Contact marqué à pitch {mark.contact_pitch:+.2f}° "
                        f"(yaw {mark.yaw:+.2f}°), sans recul. "
                        f"Limite recommandée : {recommended:+.2f}°. Sauvé dans {path}.")
            elif key == "r":
                send(0.0, -45.0, "Retour au repos actif : yaw 0°, pitch -45°.")
                last_move_at = time.monotonic()
            elif key == "c":
                send(0.0, 0.0, "Centre : yaw 0°, pitch 0°.")
                last_move_at = time.monotonic()
            elif key == "enter":
                cal.last_event = ("Astuce : Espace marque le contact et recule "
                                  "automatiquement de la marge.")
            else:
                cal.last_event = f"Touche ignorée : {key!r}."
            render(cal, args, clear, client.server_pitch_min, client.server_pitch_max)
    except KeyboardInterrupt:
        pass
    finally:
        reader.close()
        client.close()

    print()
    recommended = cal.recommended_pitch_min()
    if recommended is None:
        print(f"Fin sans marquage. Dernière cible : yaw {cal.yaw:+.2f}°, "
              f"pitch {cal.pitch:+.2f}°.")
    else:
        path = save_calibration(cal, args)
        print(f"Limite basse recommandée : pitch >= {recommended:+.2f}° "
              f"(marge {cal.margin:g}° au-dessus du contact le plus restrictif).")
        print(f"Dans PiServoServer/main.go, axisLimits deviendrait : "
              f'"pitch": {{{recommended:.1f}, 45}},')
        print(f"Calibration sauvée dans {path}.")
    print("Aucun mouvement envoyé à la sortie du programme.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
