# PiServoServer — cou robot (PCA9685)

Serveur TCP du cou : parle le contrat TCP `../Simulator3D/PROTOCOL.md`
(port **9080**, JSON ligne par ligne : `{"yaw":…,"pitch":…,"roll":…}`,
`{"ping":1}`, pistes `{"moves":[…]}`) **et pilote réellement les servos**
via un PCA9685 I2C (`/dev/i2c-1`, adresse 0x40) sous Linux. Hors Linux
(dev Windows), l'I2C est indisponible : le serveur retombe en mode stub
(protocole seul, aucun mouvement).

## Limites de sécurité (cou réel)

| Axe | Limite | Canal PCA9685 actuel | Calibration mesurée au banc |
|---|---|---|---|
| Pan (yaw, gauche/droite) | **±90°** | **1** (MG996R) | 1500 µs = centre, ~11,1 µs/° |
| Tilt (pitch, haut/bas) | **±45°** | **2** (MG996R temporaire ; RDS3218 à remonter ici) | 1500 µs = centre, ~11,1 µs/° (MG) |
| Roll | ±30° | aucun (non affecté pour l'instant) | — |

Le RDS3218 (270°, 500–2500 µs, 7,41 µs/°, vérifié au banc) est pour
l'instant **libre, débranché du PCA9685** (anciennement canal 0). Quand il
sera remonté en Tilt, affecter `tiltCfg` au canal choisi avec
`usPerDeg = 2000/270` et le canal correspondant dans `main.go`.

**Repos automatique** : après **3 minutes sans commande de tête**
(pose ou piste ; le ping ne compte pas), le serveur ramène doucement la
tête au repos actif **Pan 0°, Tilt +20°** et y reste. Le serveur démarre
aussi directement sur ce repos. Le repos « sommeil » (pitch 0°) se
commande explicitement (`head.move` pitch=0 ou le geste `sleep` côté
tablette) — il sera alors remplacé par le repos actif au bout de
3 minutes sans commande, **sauf** si la tablette a signalé le sommeil
avec `{"sleep":true}` : la tête tient alors le repos sommeil
**(Pan 0°, Tilt 0°**, moteur sans couple de maintien relevé) tant que
l'inactivité dure, et `{"sleep":false}` au réveil ramène au repos
actif (Pan 0°, Tilt +20°). La tablette envoie ces commandes
automatiquement quand son visage passe en mode sommeil / se réveille.

## Mouvement doux

Profil trapézoïdal **à jerk limité** (courbe en S) par axe, tick 20 ms
(frame PCA9685 50 Hz) :

- Tilt : accélération max **180°/s²**, jerk max **720°/s³**, vitesse de
  croisière max **45°/s** ; Pan plus lent (**30°/s**, 120°/s², 480°/s³ —
  gros bras de levier tête+tablette, câbles en rotation) ;
- l'accélération elle-même monte progressivement (aucun échelon de
  couple au démarrage), la vitesse visée suit la courbe de freinage
  `sqrt(2·a·distance)` avec marge : décélération progressive jusqu'à
  l'arrêt exact sur la cible, **aucun dépassement**, aucun à-coup ;
- les deux octets d'une impulsion sont écrits en **une seule transaction
  I2C** (mode auto-incrément du PCA9685) ;
- les pistes `moves` sont interpolées entre keyframes et suivies avec
  la même limitation de vitesse.

## Compiler

```powershell
# Dev Windows (mode stub protocole)
go build -o pistub.exe .
go test ./...

# Raspberry Pi 1 (ARMv6, Linux)
$env:GOOS='linux'; $env:GOARCH='arm'; $env:GOARM='6'; go build -o piservo .
```

## Déployer sur le Pi (service systemd)

Le service `piservo` (fichier `piservo.service` inclus) est déjà installé
et activé sur le Pi du robot (`mathias@raspberrypi.local`, binaire
`/home/mathias/piservo`). Mise à jour du binaire :

```powershell
scp piservo mathias@raspberrypi.local:/home/mathias/piservo.new
ssh mathias@raspberrypi.local "sudo systemctl stop piservo; mv ~/piservo.new ~/piservo; chmod +x ~/piservo; sudo systemctl start piservo"
```

Première installation du service :

```sh
sudo cp piservo.service /etc/systemd/system/piservo.service
sudo systemctl daemon-reload
sudo systemctl enable --now piservo
```

Vérification : `systemctl status piservo`, `journalctl -u piservo -f`,
puis un `{"ping":1}` sur le port 9080 (les réponses `state` sont les
poses **clampées** aux limites ci-dessus).

Côté tablette : `HEAD_SIM_HOST` = IP du Pi + `--head-test` (voir
`src/TabletApp/Gestures/HeadTcpClient.cs`).
