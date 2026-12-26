// Serveur cou du robot : parle le contrat TCP de src/Simulator3D/PROTOCOL.md
// et pilote réellement les servos via un PCA9685 en I2C (/dev/i2c-1, 0x40) sous Linux.
// Hors Linux (dev Windows), l'I2C est indisponible : le serveur reste un stub
// protocole (il journalise et répond comme le simu, sans mouvement physique).
package main

import (
	"bufio"
	"encoding/json"
	"flag"
	"fmt"
	"math"
	"net"
	"os"
	"sync"
	"time"
)

type pose struct {
	Yaw   float64 `json:"yaw"`
	Pitch float64 `json:"pitch"`
	Roll  float64 `json:"roll"`
}

type keyframe struct {
	t    float64
	pose pose
}

type limits struct{ Min, Max float64 }

// Limites de sécurité du cou réel (0° logiciel = 0° physique = horizon, calibré à l'accéléromètre) :
// Pan (gauche/droite) ±90°, Tilt (haut/bas) +24°..+90° (contact table réel ~+21° + 3° de marge ;
// repos actif +45° ; plafond +90°), Roll ±30° (aucun servo de roll affecté pour l'instant).
var axisLimits = map[string]limits{
	"yaw":   {-90, 90},
	"pitch": {24, 90},
	"roll":  {-30, 30},
}

func clamp(axis string, v float64) float64 {
	l := axisLimits[axis]
	if v < l.Min {
		return l.Min
	}
	if v > l.Max {
		return l.Max
	}
	return v
}

// Calibration des axes : impulsion 1500 µs = centre, ~11,11 µs/degré mesurés
// au banc sur les MG996R (500 µs de décalage ≈ 45°).
// Mapping actuel des canaux PCA9685 (vérifié au banc par les sens de rotation) :
// RDS3218 libre = canal 0 (non piloté ici), MG Pan = canal 1, MG Tilt = canal 2.
type axisCfg struct {
	channel  int
	centreUs float64
	usPerDeg float64
	sign     float64
	maxVel   float64 // °/s
	accel    float64 // °/s²
	jerk     float64 // °/s³
}

var (
	// Profil ×2 plus dynamique : maintient le MG996R au-dessus de sa zone morte
	// / friction statique (mouvement plus fluide, moins de micro-crans visibles).
	panCfg  = axisCfg{channel: 1, centreUs: 1500, usPerDeg: 2000.0 / 180.0, sign: 1, maxVel: 110, accel: 440, jerk: 2200}
	// Tilt v1 calibré à l'accéléromètre de la tablette (4 points, résidu < 0,7°) :
	// 0° logiciel = 0° physique (horizon, ~482 µs), +45° ≈ 999 µs, +90° (plafond) ≈ 1515 µs.
	tiltCfg = axisCfg{channel: 2, centreUs: 482.0, usPerDeg: 11.48, sign: 1, maxVel: maxVelDegPerSec, accel: accelDegPerSec2, jerk: jerkDegPerSec3}
	// Roll : aucun servo affecté pour l'instant (MG996R Roll futur ou RDS3218 en Tilt).
)

const (
	tickInterval    = 20 * time.Millisecond // un pas par frame PCA9685 (50 Hz)
	maxVelDegPerSec = 90.0                  // vitesse de croisière max des axes (×2)
	accelDegPerSec2 = 360.0                 // accélération/décélération max (×2)
	jerkDegPerSec3  = 1600.0                // variation max de l'accélération (courbe en S)
	// Suivi de piste (gestes) : ressort amorti critique limité en vitesse,
	// accélération et jerk — fluide sur les inversions de gestes (nod_yes,
	// shake_no) sans écraser les cycles ni claquer aux keyframes.
	trackPanMaxVel   = 120.0 // °/s
	trackPanAccel    = 480.0 // °/s²
	trackPanJerk     = 2600.0
	trackTiltMaxVel  = 140.0 // °/s
	trackTiltAccel   = 560.0 // °/s²
	trackTiltJerk    = 3200.0
	trackRollMaxVel  = 110.0 // °/s
	trackRollAccel   = 440.0 // °/s²
	trackRollJerk    = 2400.0
	trackSpringOmega = 20.0  // rad/s (ζ = 1 : amortissement critique, 0 dépassement)
	frameUs         = 20000.0                // 20 ms par frame à 50 Hz (standard des servos analogiques)
	pcaAddr         = 0x40
	idleRestTimeout = 3 * time.Minute        // en sommeil uniquement : sans commande pendant ce délai -> retour à la pose sommeil
	sleepSettleDelay = 600 * time.Millisecond // pause à la pose basse avant coupure PWM (absorbe l'inertie)
	sleepSettledPitchDeg = 21.0              // angle réel mesuré au contact table après coupure PWM
)

// restPose est la posture de repos actif au démarrage / réveil : Pan 0° (face devant),
// Tilt +45°. Une fois éveillée, Patate conserve ensuite sa dernière pose Pan+Tilt jusqu'au sommeil ({"sleep":true}).
var restPose = pose{Yaw: 0, Pitch: 45, Roll: 0}

// sleepTargetPitch est la cible basse atteinte avant la pause puis la coupure PWM (FULL_OFF) en mode sommeil.
func sleepTargetPitch() float64 {
	return clamp("pitch", axisLimits["pitch"].Min)
}

func stateJSON(yaw, pitch, roll float64) string {
	return fmt.Sprintf(`{"yaw": %.1f, "pitch": %.1f, "roll": %.1f}`, yaw, pitch, roll)
}

func log(format string, args ...any) {
	fmt.Printf("[%s] %s\n", time.Now().Format("15:04:05"), fmt.Sprintf(format, args...))
}

// --- État de mouvement global (un seul cou physique) ---

type motionState struct {
	mu         sync.Mutex
	current    pose
	velocity   pose // vitesse courante par axe (°/s), pour le profil trapézoïdal
	accel      pose // accélération courante par axe (°/s²), limitée en jerk (courbe en S)
	target     pose
	track      []keyframe
	trackStart time.Time
	lastCmd        time.Time // dernière pose/piste/commande reçue (le ping ne compte pas)
	sleepMode      bool      // true = Patate endormie : descente à la limite basse, pause puis coupure PWM (FULL_OFF)
	sleepArrivedAt time.Time // instant où la pose sommeil a été atteinte (démarrage du délai avant FULL_OFF)
	relaxed        bool      // true = PWM coupé (moteurs relâchés sur la table)
}

var motion = &motionState{current: restPose, target: restPose}

func snapshotTarget() pose {
	motion.mu.Lock()
	defer motion.mu.Unlock()
	return motion.target
}

func snapshotStatus() (pose, bool) {
	motion.mu.Lock()
	defer motion.mu.Unlock()
	return motion.target, motion.relaxed
}

func (m *motionState) wakeFromRelaxLocked() {
	if !m.relaxed {
		return
	}
	m.current.Pitch = math.Min(m.current.Pitch, sleepSettledPitchDeg)
	m.velocity = pose{}
	m.accel = pose{}
	m.relaxed = false
}

func setPoseTarget(p pose) {
	motion.mu.Lock()
	defer motion.mu.Unlock()
	motion.wakeFromRelaxLocked()
	// Une commande de pose explicite réveille le cou : ne jamais recouper le PWM 600 ms plus tard en plein air.
	motion.sleepMode = false
	motion.sleepArrivedAt = time.Time{}
	motion.target = p
	motion.track = nil
	motion.lastCmd = time.Now()
}

func playTrack(kfs []keyframe) {
	if len(kfs) == 0 {
		return
	}
	motion.mu.Lock()
	defer motion.mu.Unlock()
	motion.wakeFromRelaxLocked()
	// Une piste/geste réveille aussi le cou : interdit toute coupure PWM post-geste.
	motion.sleepMode = false
	motion.sleepArrivedAt = time.Time{}
	prepared := prependLeadInIfNeeded(motion.current, kfs)
	motion.track = prepared
	motion.trackStart = time.Now()
	motion.target = prepared[len(prepared)-1].pose
	motion.lastCmd = motion.trackStart
}

// prependLeadInIfNeeded insère une rampe douce depuis la pose réelle courante
// si la première keyframe (t=0) est éloignée (> 2°), évitant tout saut brutal
// au démarrage d'un geste.
func prependLeadInIfNeeded(current pose, kfs []keyframe) []keyframe {
	if len(kfs) == 0 {
		return kfs
	}
	first := kfs[0]
	maxDelta := math.Max(
		math.Abs(first.pose.Yaw-current.Yaw),
		math.Max(math.Abs(first.pose.Pitch-current.Pitch), math.Abs(first.pose.Roll-current.Roll)),
	)
	if first.t > 0 || maxDelta <= 2.0 {
		return kfs
	}
	leadMs := maxDelta / 50.0 * 1000.0
	if leadMs < 180 {
		leadMs = 180
	} else if leadMs > 600 {
		leadMs = 600
	}
	out := make([]keyframe, 0, len(kfs)+1)
	out = append(out, keyframe{t: 0, pose: current})
	for _, kf := range kfs {
		out = append(out, keyframe{t: kf.t + leadMs, pose: kf.pose})
	}
	return out
}

// restPoseLocked est la pose de repos selon le mode courant
// (actif : pitch -45° ; sommeil : limite basse avant coupure PWM).
func (m *motionState) restPoseLocked() pose {
	if m.sleepMode {
		return pose{Yaw: 0, Pitch: sleepTargetPitch(), Roll: 0}
	}
	return restPose
}

// setSleepMode bascule le mode sommeil :
//   - sleep=true  : descente douce vers (Pan 0°, Tilt min = -66°), pause puis FULL_OFF.
//   - sleep=false : seulement au réveil depuis le sommeil, réactive le PWM depuis -69°
//                   (si relâché) et replace le Pitch à restPose.Pitch (-45°)
//                   tout en préservant le Yaw courant (évite d'écraser LookAtSpeaker).
func (m *motionState) setSleepMode(sleep bool, now time.Time) {
	m.mu.Lock()
	defer m.mu.Unlock()
	wasSleeping := m.sleepMode
	m.sleepMode = sleep
	if sleep {
		if wasSleeping && m.relaxed {
			return // déjà posée et PWM coupé
		}
		m.track = nil
		m.target = pose{Yaw: 0, Pitch: sleepTargetPitch(), Roll: 0}
		m.sleepArrivedAt = time.Time{}
		m.lastCmd = now
	} else if wasSleeping {
		m.wakeFromRelaxLocked()
		m.sleepArrivedAt = time.Time{}
		m.track = nil
		m.target.Pitch = restPose.Pitch
		m.lastCmd = now
	}
}

// maybeRelaxLocked vérifie si la tête est arrêtée sur la cible sommeil depuis sleepSettleDelay.
// Retourne true une seule fois lorsque FULL_OFF doit être écrit sur le PCA9685.
func (m *motionState) maybeRelaxLocked(now time.Time) bool {
	if !m.sleepMode || m.relaxed || len(m.track) > 0 {
		m.sleepArrivedAt = time.Time{}
		return false
	}
	// Invariant de sécurité matériel : ne JAMAIS couper le PWM (FULL_OFF) si la tête n'est pas posée à la cible basse.
	if m.target.Pitch > sleepTargetPitch()+0.5 {
		m.sleepArrivedAt = time.Time{}
		return false
	}
	if m.current != m.target || m.velocity != (pose{}) {
		m.sleepArrivedAt = time.Time{}
		return false
	}
	if m.sleepArrivedAt.IsZero() {
		m.sleepArrivedAt = now
		return false
	}
	if now.Sub(m.sleepArrivedAt) >= sleepSettleDelay {
		m.relaxed = true
		return true
	}
	return false
}

// checkIdle ramène la tête vers la pose sommeil après idleRestTimeout uniquement en mode sommeil (et si non relâchée).
// Éveillée, Patate conserve indéfiniment sa dernière pose Pan+Tilt.
// Retourne true si le retour vient d'être déclenché.
func (m *motionState) checkIdle(now time.Time) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	if !m.sleepMode || m.relaxed {
		return false
	}
	if m.lastCmd.IsZero() || now.Sub(m.lastCmd) < idleRestTimeout {
		return false
	}
	rest := m.restPoseLocked()
	if m.target == rest && len(m.track) == 0 {
		return false // déjà au repos (ou en route vers le repos)
	}
	m.target = rest
	m.track = nil
	m.sleepArrivedAt = time.Time{}
	m.lastCmd = now // éviter de redéclencher en boucle tant qu'on y retourne
	return true
}

// desiredLocked calcule la pose visée à l'instant donné (piste en cours ou cible fixe).
// Les keyframes `moves` sont horodatées en millisecondes (PROTOCOL.md).
func (m *motionState) desiredLocked(now time.Time) pose {
	if len(m.track) == 0 {
		return m.target
	}
	elapsed := float64(now.Sub(m.trackStart).Microseconds()) / 1000.0 // ms
	last := m.track[len(m.track)-1]
	if elapsed >= last.t {
		m.track = nil
		return m.target
	}
	prev := m.track[0].pose
	prevT := 0.0
	for _, kf := range m.track {
		if elapsed < kf.t {
			f := 0.0
			if kf.t > prevT {
				f = (elapsed - prevT) / (kf.t - prevT)
				f = f * f * (3 - 2*f) // smoothstep : vitesse nulle aux keyframes, pas d'à-coup aux inversions
			}
			return pose{
				Yaw:   prev.Yaw + (kf.pose.Yaw-prev.Yaw)*f,
				Pitch: prev.Pitch + (kf.pose.Pitch-prev.Pitch)*f,
				Roll:  prev.Roll + (kf.pose.Roll-prev.Roll)*f,
			}
		}
		prev = kf.pose
		prevT = kf.t
	}
	return last.pose
}

func tickLoop() {
	ticker := time.NewTicker(tickInterval)
	defer ticker.Stop()
	for range ticker.C {
		if motion.checkIdle(time.Now()) {
			rest := snapshotTarget()
			log("inactivité %s : retour au repos (Pan %.0f°, Tilt %+.0f°)", idleRestTimeout, rest.Yaw, rest.Pitch)
		}
		stepMotion()
	}
}

// stepMotion avance la pose courante vers la pose visée avec un profil
// trapézoïdal à jerk limité par axe (courbe en S : l'accélération elle-même
// monte progressivement, puis la décélération ramène à l'arrêt exact sur la
// cible sans dépassement) et réécrit les impulsions PCA9685 si la pose a changé.
func stepMotion() {
	now := time.Now()
	motion.mu.Lock()
	if motion.relaxed {
		motion.mu.Unlock()
		return
	}
	trackActive := len(motion.track) > 0
	desired := motion.desiredLocked(now)
	dt := tickInterval.Seconds()
	var ny, vy, ay, np, vp, ap, nr, vr, ar float64
	if trackActive {
		// Piste en cours : ressort amorti critique limité en accélération/jerk
		// (zéro cassure de vitesse aux inversions, continuité exacte avec stepAxis).
		ny, vy, ay = stepTrackAxis(motion.current.Yaw, motion.velocity.Yaw, motion.accel.Yaw, desired.Yaw, dt, trackPanMaxVel, trackPanAccel, trackPanJerk)
		np, vp, ap = stepTrackAxis(motion.current.Pitch, motion.velocity.Pitch, motion.accel.Pitch, desired.Pitch, dt, trackTiltMaxVel, trackTiltAccel, trackTiltJerk)
		nr, vr, ar = stepTrackAxis(motion.current.Roll, motion.velocity.Roll, motion.accel.Roll, desired.Roll, dt, trackRollMaxVel, trackRollAccel, trackRollJerk)
	} else {
		ny, vy, ay = stepAxis(motion.current.Yaw, motion.velocity.Yaw, motion.accel.Yaw, desired.Yaw, dt, panCfg.maxVel, panCfg.accel, panCfg.jerk)
		np, vp, ap = stepAxis(motion.current.Pitch, motion.velocity.Pitch, motion.accel.Pitch, desired.Pitch, dt, tiltCfg.maxVel, tiltCfg.accel, tiltCfg.jerk)
		nr, vr, ar = stepAxis(motion.current.Roll, motion.velocity.Roll, motion.accel.Roll, desired.Roll, dt, maxVelDegPerSec, accelDegPerSec2, jerkDegPerSec3)
	}
	next := pose{Yaw: ny, Pitch: np, Roll: nr}
	changed := next != motion.current
	motion.current = next
	motion.velocity = pose{Yaw: vy, Pitch: vp, Roll: vr}
	motion.accel = pose{Yaw: ay, Pitch: ap, Roll: ar}
	doRelax := motion.maybeRelaxLocked(now)
	motion.mu.Unlock()
	if changed {
		applyPose(next)
	}
	if doRelax {
		relaxPose()
		log("sommeil : pause %s écoulée -> PWM coupé (FULL_OFF sur Pan/Tilt)", sleepSettleDelay)
	}
}

// stepTrackAxis suit une trajectoire de geste via un ressort amorti critique
// (ζ = 1 : a = ω²·(cible − pos) − 2·ω·v) plafonné en accélération, jerk et vitesse.
// Contrairement à une simple limite de vitesse, les démarrages et inversions de
// sens restent C² continus sans à-coup mécanique.
func stepTrackAxis(pos, vel, accel, target, dt, maxVel, accelMax, jerkMax float64) (float64, float64, float64) {
	if dt <= 0 {
		return pos, vel, accel
	}
	wn := trackSpringOmega
	aNeeded := wn*wn*(target-pos) - 2.0*wn*vel
	if aNeeded > accelMax {
		aNeeded = accelMax
	} else if aNeeded < -accelMax {
		aNeeded = -accelMax
	}
	maxDAcc := jerkMax * dt
	if aNeeded > accel+maxDAcc {
		accel += maxDAcc
	} else if aNeeded < accel-maxDAcc {
		accel -= maxDAcc
	} else {
		accel = aNeeded
	}
	vel += accel * dt
	if vel > maxVel {
		vel = maxVel
	} else if vel < -maxVel {
		vel = -maxVel
	}
	pos += vel * dt
	return pos, vel, accel
}

// stepAxis fait avancer un axe d'un tick de profil à jerk limité :
// la vitesse visée suit la courbe de freinage sqrt(2·a·distance) avec une
// marge de sécurité, l'accélération nécessaire est plafonnée, puis
// l'accélération réelle ne peut varier que de jerk·dt par tick — le couple
// monte et redescend progressivement, sans à-coups au départ ni claquement à l'arrêt.
func stepAxis(pos, vel, accel, target, dt, maxVel, accelMax, jerkMax float64) (float64, float64, float64) {
	dist := target - pos
	absDist := math.Abs(dist)
	desiredVel := 0.0
	if absDist > 0 {
		// Anticipation de la rampe de jerk : si on est encore en train d'accélérer
		// vers la cible, on soustrait la distance parcourue pendant le retour
		// d'accélération à 0 (t = |a|/jerk) pour amorcer le freinage à temps même
		// sur les déplacements courts (ex. 20–30°).
		effDist := absDist
		if vel*dist > 0 && accel*dist > 0 && jerkMax > 0 {
			tUnwind := math.Abs(accel) / jerkMax
			dUnwind := math.Abs(vel)*tUnwind + 0.5*math.Abs(accel)*tUnwind*tUnwind
			effDist = math.Max(0, absDist-dUnwind)
		}
		// Enveloppe de freinage lisse : courbe sqrt loin de la cible, puis rampe
		// linéaire amortie (k=4,2 s⁻¹) sur l'approche finale pour que vitesse ET
		// accélération redescendent proprement vers 0 (zéro butée sèche).
		vSqrt := 0.50 * math.Sqrt(2*accelMax*effDist)
		vLin := 4.2 * effDist
		mag := maxVel
		if vSqrt < mag {
			mag = vSqrt
		}
		if vLin < mag {
			mag = vLin
		}
		desiredVel = math.Copysign(mag, dist)
	}
	// Accélération proportionnelle à l'erreur de vitesse, plafonnée, puis limitée en jerk.
	aNeeded := 12.0 * (desiredVel - vel)
	if aNeeded > accelMax {
		aNeeded = accelMax
	} else if aNeeded < -accelMax {
		aNeeded = -accelMax
	}
	maxDAcc := jerkMax * dt
	if aNeeded > accel+maxDAcc {
		accel += maxDAcc
	} else if aNeeded < accel-maxDAcc {
		accel -= maxDAcc
	} else {
		accel = aNeeded
	}
	vel += accel * dt
	if vel > maxVel {
		vel = maxVel
	} else if vel < -maxVel {
		vel = -maxVel
	}
	pos += vel * dt
	// Pas de dépassement : si on a atteint ou franchi la cible, arrêt dessus.
	if (dist > 0 && pos >= target) || (dist < 0 && pos <= target) {
		return target, 0, 0
	}
	// Capture finale sous le pas PWM du PCA9685 (0,25° < 0,44°/cran) et vitesse quasi nulle.
	if math.Abs(target-pos) < 0.25 && math.Abs(vel) < 6.0 {
		return target, 0, 0
	}
	return pos, vel, accel
}

func applyPose(p pose) {
	setPulseFor(panCfg, p.Yaw)
	setPulseFor(tiltCfg, p.Pitch)
	// Roll : aucun canal affecté pour l'instant.
}

func relaxPose() {
	relaxChannel(panCfg.channel)
	relaxChannel(tiltCfg.channel)
}

func relaxChannel(channel int) {
	if channel < 0 || channel >= len(lastCounts) {
		return
	}
	lastCounts[channel] = -1 // force la réécriture complète PWM au réveil
	if pca == nil {
		return
	}
	reg := byte(0x06 + 4*channel) // LEDn_ON_L
	// Bit 4 de LEDn_OFF_H (0x10) = FULL_OFF : coupe totalement le signal PWM (moteur relâché).
	data := []byte{reg, 0x00, 0x00, 0x00, 0x10}
	if err := pca.writeBytes(data); err != nil {
		log("PCA9685 relax canal %d: %v", channel, err)
	}
}

func setPulseFor(cfg axisCfg, degrees float64) {
	if cfg.channel < 0 {
		return
	}
	setChannelPulse(cfg.channel, pulseCounts(cfg, degrees))
}

// pulseCounts convertit un angle d'axe en counts PCA9685 (0..4095 sur la frame),
// avec l'impulsion clampée à [500, 2500] µs.
func pulseCounts(cfg axisCfg, degrees float64) int {
	us := cfg.centreUs + cfg.sign*degrees*cfg.usPerDeg
	if us < 500 {
		us = 500
	} else if us > 2500 {
		us = 2500
	}
	return int(us*4096.0/frameUs + 0.5)
}

// --- PCA9685 (I2C) ---

var (
	pca        *pcaDevice
	lastCounts = [16]int{-1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1}
)

func initPCA() {
	dev, err := openPCA()
	if err != nil {
		log("PCA9685 indisponible (%v) : mode stub (protocole seul, aucun mouvement)", err)
		return
	}
	pca = dev
	if err := pcaWriteReg(0x00, 0x10); err != nil { // MODE1: SLEEP, pour régler le prescale
		log("PCA9685 init: %v", err)
		return
	}
	if err := pcaWriteReg(0xFE, 121); err != nil { // PRE_SCALE : 25 MHz / (4096*50 Hz) - 1 ≈ 121
		log("PCA9685 init prescale: %v", err)
		return
	}
	time.Sleep(10 * time.Millisecond)
	if err := pcaWriteReg(0x00, 0x80); err != nil { // MODE1: RESTART
		log("PCA9685 init restart: %v", err)
		return
	}
	time.Sleep(2 * time.Millisecond)
	if err := pcaWriteReg(0x00, 0x21); err != nil { // MODE1: AI (auto-incrément) + ALLCALL
		log("PCA9685 init AI: %v", err)
		return
	}
	if err := pcaWriteReg(0x01, 0x04); err != nil { // MODE2: OUTDRV (sorties totem-pole)
		log("PCA9685 init mode2: %v", err)
		return
	}
	for i := range lastCounts {
		lastCounts[i] = -1
	}
	applyPose(restPose)
	log("PCA9685 prêt sur /dev/i2c-1 (0x%02X), 50 Hz, Pan canal %d, Tilt canal %d", pcaAddr, panCfg.channel, tiltCfg.channel)
}

func pcaWriteReg(reg, val byte) error {
	if pca == nil {
		return nil
	}
	return pca.writeBytes([]byte{reg, val})
}

// setChannelPulse écrit ON=0 / OFF=counts pour un canal, en une seule transaction
// (bloc auto-incrémenté : les deux octets de OFF partent ensemble, aucun à-coup).
// Évite les écritures I2C redondantes si la valeur quantifiée n'a pas changé.
func setChannelPulse(channel, counts int) {
	if pca == nil || channel < 0 || channel >= len(lastCounts) {
		return
	}
	if lastCounts[channel] == counts {
		return
	}
	reg := byte(0x06 + 4*channel) // LEDn_ON_L
	data := []byte{reg, 0x00, 0x00, byte(counts & 0xFF), byte((counts >> 8) & 0xFF)}
	if err := pca.writeBytes(data); err != nil {
		log("PCA9685 canal %d: %v", channel, err)
		return
	}
	lastCounts[channel] = counts
}

func main() {
	port := flag.Int("port", 9080, "port TCP")
	pitchMin := flag.Float64("pitch-min", axisLimits["pitch"].Min, "limite basse temporaire du pitch en degrés (-90..45, défaut +24)")
	pitchMax := flag.Float64("pitch-max", axisLimits["pitch"].Max, "limite haute temporaire du pitch en degrés (-45..90, défaut +90 plafond)")
	flag.Parse()
	pMin := math.Max(-90, math.Min(45, *pitchMin))
	pMax := math.Max(pMin, math.Min(90, *pitchMax))
	axisLimits["pitch"] = limits{Min: pMin, Max: pMax}
	motion.mu.Lock()
	motion.lastCmd = time.Now()
	motion.mu.Unlock()
	initPCA()
	go tickLoop()
	addr := fmt.Sprintf("0.0.0.0:%d", *port)
	ln, err := net.Listen("tcp", addr)
	if err != nil {
		fmt.Fprintln(os.Stderr, "listen:", err)
		os.Exit(1)
	}
	log("SERVO prêt sur tcp://%s (Pan ±90°, Tilt %.0f°..%+.0f°, Ctrl+C pour arrêter)", addr, pMin, pMax)
	for {
		conn, err := ln.Accept()
		if err != nil {
			log("accept: %v", err)
			continue
		}
		go handle(conn)
	}
}

func handle(conn net.Conn) {
	defer conn.Close()
	remote := conn.RemoteAddr().String()
	log("client connecté : %s", remote)
	scan := bufio.NewScanner(conn)
	scan.Buffer(make([]byte, 64*1024), 64*1024)
	for scan.Scan() {
		line := scan.Text()
		var msg map[string]any
		if err := json.Unmarshal([]byte(line), &msg); err != nil {
			log("<- %s : JSON invalide (%v)", remote, err)
			reply(conn, `{"ok": false, "error": "JSON objet attendu"}`)
			continue
		}
		if _, ok := msg["relax"]; ok {
			motion.mu.Lock()
			motion.relaxed = true
			motion.sleepArrivedAt = time.Time{}
			motion.track = nil
			motion.velocity = pose{}
			motion.accel = pose{}
			st := motion.target
			motion.mu.Unlock()
			relaxPose()
			log("<- %s : relax (PWM coupé manuellement)", remote)
			reply(conn, fmt.Sprintf(`{"ok": true, "relaxed": true, "state": %s}`, stateJSON(st.Yaw, st.Pitch, st.Roll)))
			continue
		}
		if rawSleep, ok := msg["sleep"]; ok {
			sleeping, isBool := rawSleep.(bool)
			if !isBool {
				reply(conn, `{"ok": false, "error": "sleep doit être un booléen"}`)
				continue
			}
			motion.setSleepMode(sleeping, time.Now())
			st, relaxed := snapshotStatus()
			log("<- %s : sleep=%v (cible pitch %.0f°, relaxed=%t)", remote, sleeping, st.Pitch, relaxed)
			reply(conn, fmt.Sprintf(`{"ok": true, "sleep": %t, "relaxed": %t, "state": %s}`, sleeping, relaxed, stateJSON(st.Yaw, st.Pitch, st.Roll)))
			continue
		}
		if _, ok := msg["ping"]; ok {
			st, relaxed := snapshotStatus()
			pl := axisLimits["pitch"]
			log("<- %s : ping", remote)
			reply(conn, fmt.Sprintf(`{"ok": true, "pong": true, "relaxed": %t, "state": %s, "limits": {"pitch_min": %.1f, "pitch_max": %.1f}}`, relaxed, stateJSON(st.Yaw, st.Pitch, st.Roll), pl.Min, pl.Max))
			continue
		}
		applied := false
		target := snapshotTarget()
		for _, axis := range []string{"yaw", "pitch", "roll"} {
			if v, ok := num(msg[axis]); ok {
				setAxis(&target, axis, clamp(axis, v))
				applied = true
			}
		}
		if applied {
			setPoseTarget(target)
			log("<- %s : pose yaw=%.1f pitch=%.1f roll=%.1f", remote, target.Yaw, target.Pitch, target.Roll)
			reply(conn, `{"ok": true, "state": `+stateJSON(target.Yaw, target.Pitch, target.Roll)+`}`)
			continue
		}
		if raw, ok := msg["moves"]; ok {
			kfs, errMsg := parseTrack(raw, snapshotTarget())
			if errMsg == "" {
				playTrack(kfs)
				final := kfs[len(kfs)-1].pose
				log("<- %s : piste %d keyframes", remote, len(kfs))
				reply(conn, fmt.Sprintf(`{"ok": true, "track_accepted": %d, "state": %s}`, len(kfs), stateJSON(final.Yaw, final.Pitch, final.Roll)))
			} else {
				log("<- %s : piste invalide (%s)", remote, errMsg)
				reply(conn, `{"ok": false, "error": "piste invalide (liste de {yaw?,pitch?,roll?,t} avec t croissant)"}`)
			}
			continue
		}
		log("<- %s : rien à appliquer", remote)
		reply(conn, `{"ok": false, "error": "rien a appliquer (yaw/pitch/roll/moves ?)"}`)
	}
	log("client parti : %s", remote)
}

func num(v any) (float64, bool) {
	f, ok := v.(float64)
	return f, ok
}

func setAxis(p *pose, axis string, v float64) {
	switch axis {
	case "yaw":
		p.Yaw = v
	case "pitch":
		p.Pitch = v
	case "roll":
		p.Roll = v
	}
}

// parseTrack valide la piste et la convertit en poses complètes
// (les axes absents conservent la valeur précédente, base = pose courante visée).
func parseTrack(raw any, base pose) ([]keyframe, string) {
	list, ok := raw.([]any)
	if !ok || len(list) == 0 {
		return nil, "pas une liste"
	}
	out := make([]keyframe, 0, len(list))
	cur := base
	last := -1.0
	for _, k := range list {
		m, ok := k.(map[string]any)
		if !ok {
			return nil, "keyframe non objet"
		}
		t, ok := num(m["t"])
		if !ok {
			return nil, "keyframe sans t"
		}
		if t < last {
			return nil, "t non croissant"
		}
		last = t
		for _, axis := range []string{"yaw", "pitch", "roll"} {
			if v, ok := num(m[axis]); ok {
				setAxis(&cur, axis, clamp(axis, v))
			}
		}
		out = append(out, keyframe{t: t, pose: cur})
	}
	return out, ""
}

func reply(conn net.Conn, payload string) {
	fmt.Fprintln(conn, payload)
}
