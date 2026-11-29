# 06 — Mouvements tête (3-DOF), `PiServoServer` & `Simulator3D`

> **En 10 secondes** : la tête du robot possède **3 degrés de liberté** (**Yaw / Pitch / Roll**). `TabletApp` parle un contrat **TCP JSON ligne par ligne** unique sur le port **`9080`** : le même code pilote indifféremment le simulateur 3D Godot sur le PC (`Simulator3D`) ou le vrai Raspberry Pi (`PiServoServer`) en changeant uniquement `Motion:TargetHost`.

---

## Architecture commune (Simu ↔ Hardware)

```mermaid
flowchart LR
    LLM["LLM: move_head / play_gesture"] --> LS["TabletApp (LiveSession)"]
    GL["GestureLibrary (gestures.json)"] --> LS
    LS --> TCP["HeadTcpClient (TCP JSON ligne, port 9080)"]
    TCP -->|"En dev (127.0.0.1:9080)"| SIM["Simulator3D (Godot 4 — RobotArm3DOF.gd)"]
    TCP -->|"Sur robot (IP Raspberry Pi:9080)"| PI["PiServoServer (Go ARMv6 -> PCA9685 + 3 servos)"]
```

---

## Protocole TCP (`src/Simulator3D/PROTOCOL.md`)

Source officielle : [`src/Simulator3D/PROTOCOL.md`](../../src/Simulator3D/PROTOCOL.md).

### 1. Commande de pose directe
```json
{"yaw": 30.0, "pitch": -10.0, "roll": 5.0}
```
- Tous les champs sont optionnels (seuls les axes présents changent).
- **Butées de sécurité appliquées côté récepteur** (valeurs clampées) :
  - `yaw` : `[-90°, +90°]` (`+` = vers la gauche du robot)
  - `pitch` : `[-30°, +45°]` (`+` = tête levée)
  - `roll` : `[-30°, +30°]` (`+` = penchée vers la droite du robot)
- Réponse : `{"ok": true, "state": {"yaw": 30.0, "pitch": -10.0, "roll": 5.0}}`.
- Test de lien : `{"ping": 1}` → `{"ok": true, "pong": true, "state": {...}}`.

### 2. Piste de geste (keyframes horodatées)
C'est **`TabletApp`** qui détient la bibliothèque de gestes ([`src/TabletApp/Gestures/gestures.json`](../../src/TabletApp/Gestures/gestures.json) chargée par [`GestureLibrary.cs`](../../src/TabletApp/Gestures/GestureLibrary.cs)) ; le simulateur ou le Pi ne fait qu'exécuter les keyframes :
```json
{"moves": [
  {"yaw": 0, "pitch": 0, "roll": 0, "t": 0},
  {"yaw": -25, "pitch": 5, "roll": 0, "t": 400},
  {"yaw": 25, "pitch": 5, "roll": 0, "t": 800},
  {"yaw": 0, "pitch": 0, "roll": 0, "t": 1200}
]}
```
- `t` en millisecondes (strictement croissant). Une commande directe `yaw/pitch/roll` annule immédiatement la piste en cours.

---

## Composants

| Composant | Fichiers clés | Détails |
| :--- | :--- | :--- |
| **Client tablette** | [`HeadTcpClient.cs`](../../src/TabletApp/Gestures/HeadTcpClient.cs), [`GestureLibrary.cs`](../../src/TabletApp/Gestures/GestureLibrary.cs), [`MotionOptions.cs`](../../src/TabletApp/Gestures/MotionOptions.cs), [`HeadTest.cs`](../../src/TabletApp/Gestures/HeadTest.cs) | Configure `Motion:TargetHost` (`127.0.0.1` par défaut) et `Motion:Port` (`9080`), ou surcharge via `HEAD_SIM_HOST`. Flag `--head-test` pour valider le lien. |
| **Simulateur 3D (Godot 4)** | [`src/Simulator3D/RobotArm3DOF.gd`](../../src/Simulator3D/RobotArm3DOF.gd) | Écoute sur `TCPServer` port `9080`, lisse vers la cible (`SMOOTH = 8.0`), contrôle caméra souris (orbite + zoom) et flèches clavier debug (`R` = neutre). |
| **Serveur Raspberry Pi** | [`src/PiServoServer/README.md`](../../src/PiServoServer/README.md) | Binaire Go compilable pour Raspberry Pi 1 (`GOOS=linux GOARCH=arm GOARM=6 go build -o piservo .`), parle exactement le même protocole TCP (actuellement stub de validation tuyau avant câblage PCA9685). |
