package main

import (
	"math"
	"testing"
	"time"
)

func TestAxisLimitsPan90Tilt24_90(t *testing.T) {
	if got := clamp("yaw", 120); got != 90 {
		t.Fatalf("yaw clamp = %v, want 90", got)
	}
	if got := clamp("yaw", -120); got != -90 {
		t.Fatalf("yaw clamp = %v, want -90", got)
	}
	if got := clamp("pitch", 200); got != 90 {
		t.Fatalf("pitch clamp = %v, want 90", got)
	}
	if got := clamp("pitch", -200); got != 24 {
		t.Fatalf("pitch clamp = %v, want 24", got)
	}
}

// Le profil trapézoïdal accélère progressivement (pas de départ sec),
// plafonne à la vitesse max, décélère et s'arrête exactement sur la cible
// sans la dépasser.
func TestStepAxisTrapezoidalNoOvershoot(t *testing.T) {
	pos, vel, accel := 0.0, 0.0, 0.0
	target := 90.0
	dt := tickInterval.Seconds()
	firstStep := 0.0
	maxVelSeen := 0.0
	prev := pos
	prevAccel := accel
	for i := 0; i < 3000; i++ {
		pos, vel, accel = stepAxis(pos, vel, accel, target, dt, maxVelDegPerSec, accelDegPerSec2, jerkDegPerSec3)
		// Le snap terminal (pos==target, vel==0) remet l'accélération interne à 0 :
		// l'écart de position au dernier tick est sub-centésimal en pratique, toléré ici.
		settled := pos == target && vel == 0
		if !settled && math.Abs(accel-prevAccel) > jerkDegPerSec3*dt+1e-9 {
			t.Fatalf("tick %d: jerk dépassée (accel %v -> %v)", i, prevAccel, accel)
		}
		prevAccel = accel
		if i == 0 {
			firstStep = pos
		}
		if pos < prev-1e-9 {
			t.Fatalf("tick %d: position recule (%v -> %v)", i, prev, pos)
		}
		if pos > target+1e-9 {
			t.Fatalf("tick %d: dépassement de la cible (%v > %v)", i, pos, target)
		}
		if math.Abs(vel) > maxVelDegPerSec+1e-9 {
			t.Fatalf("tick %d: vitesse %v au-dessus du plafond", i, vel)
		}
		if math.Abs(vel) > maxVelSeen {
			maxVelSeen = math.Abs(vel)
		}
		prev = pos
	}
	if pos != target || vel != 0 {
		t.Fatalf("arrêt final pos=%v vel=%v, want %v/0", pos, vel, target)
	}
	// Premier tick : l'accélération limitée donne un pas bien plus petit
	// que la vitesse de croisière (démarrage doux, pas d'à-coup).
	if firstStep >= maxVelDegPerSec*dt {
		t.Fatalf("premier pas %v trop grand (pas d'accélération progressive)", firstStep)
	}
	if maxVelSeen < maxVelDegPerSec*0.9 {
		t.Fatalf("vitesse max %v jamais approchée sur un grand déplacement", maxVelSeen)
	}
}

// Petit déplacement : profil triangulaire qui se termine exactement sur la
// cible, et inversion de cible en cours de route sans dépassement.
func TestStepAxisSmallMoveAndReverse(t *testing.T) {
	pos, vel, accel := 0.0, 0.0, 0.0
	dt := tickInterval.Seconds()
	run := func(target float64, ticks int) {
		for i := 0; i < ticks; i++ {
			pos, vel, accel = stepAxis(pos, vel, accel, target, dt, maxVelDegPerSec, accelDegPerSec2, jerkDegPerSec3)
		}
	}
	run(5, 500)
	if pos != 5 || vel != 0 {
		t.Fatalf("petit déplacement: pos=%v vel=%v, want 5/0", pos, vel)
	}
	run(45, 30) // en pleine accélération...
	run(-10, 1000)
	if pos != -10 || vel != 0 {
		t.Fatalf("inversion de cible: pos=%v vel=%v, want -10/0", pos, vel)
	}
}

func TestPulseConversionCentreEtLimites(t *testing.T) {
	// Centre servo : 1500 µs dans les deux sens (Pan et Tilt), trame 50 Hz.
	if counts := pulseCounts(panCfg, 0); counts != 307 {
		t.Fatalf("pan centre counts=%d, want 307 (1500 µs @50Hz)", counts)
	}
	// Pan +90° : 1500 + 90 * 11,111 ≈ 2500 µs -> 512 counts.
	if counts := pulseCounts(panCfg, 90); counts != 512 {
		t.Fatalf("pan +90 counts=%d, want 512 (2500 µs)", counts)
	}
	// Tilt v1 calibré à l'accéléromètre (0° = horizon ~482 µs, 11,48 µs/°) :
	// +45° ≈ 999 µs -> 205 counts, +90° (plafond) ≈ 1515 µs -> 310 counts.
	if counts := pulseCounts(tiltCfg, 45); counts != 205 {
		t.Fatalf("tilt +45 counts=%d, want 205 (~999 µs)", counts)
	}
	if counts := pulseCounts(tiltCfg, 90); counts != 310 {
		t.Fatalf("tilt +90 counts=%d, want 310 (~1515 µs)", counts)
	}
	_ = time.Millisecond // tickInterval déjà couvert indirectement
}

// Éveillée, la tête conserve sa pose Pan+Tilt indéfiniment (aucun retour auto).
// En sommeil uniquement, après 3 min sans commande, retour vers la pose sommeil (0°, -66°).
func TestIdleKeepsPoseWhileAwake_AndReturnsToZeroOnlyWhenSleeping(t *testing.T) {
	now := time.Now()
	awake := &motionState{
		current: pose{Yaw: 30, Pitch: -10},
		target:  pose{Yaw: 30, Pitch: -10},
		lastCmd: now.Add(-2 * time.Hour),
	}
	if awake.checkIdle(now) {
		t.Fatalf("checkIdle éveillée après 2 h: ne doit pas ramener la tête au repos")
	}
	if awake.target != (pose{Yaw: 30, Pitch: -10}) {
		t.Fatalf("pose éveillée modifiée: %+v, want {Yaw:30 Pitch:-10}", awake.target)
	}

	awake.lastCmd = now.Add(-10 * time.Minute)
	if awake.checkIdle(now) {
		t.Fatalf("checkIdle éveillée après 10 min: ne doit pas déclencher")
	}

	// Déjà éveillée : setSleepMode(false) ne doit pas toucher la pose courante.
	awake.target = pose{Yaw: -35, Pitch: 12}
	awake.setSleepMode(false, now)
	if awake.sleepMode || awake.target != (pose{Yaw: -35, Pitch: 12}) {
		t.Fatalf("setSleepMode(false) alors que déjà éveillée: target=%+v, want {Yaw:-35 Pitch:12}", awake.target)
	}

	// Passage en sommeil : descente vers (0, -66, 0), et checkIdle y ramène après 4 min.
	wantSleep := pose{Yaw: 0, Pitch: sleepTargetPitch(), Roll: 0}
	awake.setSleepMode(true, now)
	if !awake.sleepMode || awake.target != wantSleep {
		t.Fatalf("sleep=true: target=%+v, want %+v", awake.target, wantSleep)
	}
	awake.target = pose{Yaw: 40, Pitch: 25}
	awake.track = []keyframe{{t: 0, pose: pose{Yaw: 40, Pitch: 25}}}
	awake.lastCmd = now.Add(-4 * time.Minute)
	if !awake.checkIdle(now) {
		t.Fatalf("checkIdle en sommeil après 4 min: retour sommeil non déclenché")
	}
	if awake.target != wantSleep || len(awake.track) != 0 {
		t.Fatalf("après idle sommeil: target=%+v track=%d, want %+v sans piste", awake.target, len(awake.track), wantSleep)
	}
	if awake.checkIdle(now) {
		t.Fatalf("second checkIdle immédiat: ne doit pas redéclencher")
	}

	// Réveil depuis le sommeil : replace le Pitch à restPose.Pitch (-45°) en préservant le Yaw.
	awake.setSleepMode(false, now)
	if awake.sleepMode || awake.target != (pose{Yaw: 0, Pitch: restPose.Pitch, Roll: 0}) {
		t.Fatalf("sleep=false (yaw=0): target=%+v, want {0 %v 0}", awake.target, restPose.Pitch)
	}
	awake.setSleepMode(true, now)
	awake.target = pose{Yaw: -25, Pitch: 0}
	awake.setSleepMode(false, now)
	if awake.sleepMode || awake.target != (pose{Yaw: -25, Pitch: restPose.Pitch, Roll: 0}) {
		t.Fatalf("sleep=false (yaw=-25): target=%+v, want {-25 %v 0}", awake.target, restPose.Pitch)
	}
}

// Mode sommeil : descente à la borne basse (-66°), pause d'inertie puis FULL_OFF,
// et réveil doux depuis -69° vers -45° en préservant le yaw courant.
func TestSleepModeRestPose(t *testing.T) {
	now := time.Now()
	wantSleep := pose{Yaw: 0, Pitch: sleepTargetPitch(), Roll: 0}
	m := &motionState{current: restPose, target: pose{Yaw: 18, Pitch: 28}, lastCmd: now}

	m.setSleepMode(true, now)
	if !m.sleepMode || m.target != wantSleep {
		t.Fatalf("sleep=true: target=%+v, want %+v", m.target, wantSleep)
	}
	// En déplacement : pas de coupure PWM prématurée.
	if m.maybeRelaxLocked(now) {
		t.Fatalf("maybeRelaxLocked ne doit pas couper tant que la cible n'est pas atteinte")
	}
	// Arrivé sur la cible : démarre la pause d'inertie, pas encore coupé à +500 ms.
	m.current = wantSleep
	if m.maybeRelaxLocked(now) {
		t.Fatalf("maybeRelaxLocked ne doit pas couper dès l'arrivée")
	}
	if m.maybeRelaxLocked(now.Add(500 * time.Millisecond)) {
		t.Fatalf("maybeRelaxLocked ne doit pas couper avant sleepSettleDelay")
	}
	if !m.maybeRelaxLocked(now.Add(sleepSettleDelay + 10*time.Millisecond)) || !m.relaxed {
		t.Fatalf("maybeRelaxLocked doit couper le PWM après sleepSettleDelay")
	}
	// Une fois relâchée, checkIdle ne redéclenche rien.
	m.lastCmd = now.Add(-10 * time.Minute)
	if m.checkIdle(now) {
		t.Fatalf("checkIdle ne doit pas redéclencher quand relaxed=true")
	}

	// Réveil : désactive relaxed, part de -69° (contact réel) vers restPose (-45°).
	m.setSleepMode(false, now)
	if m.sleepMode || m.relaxed || m.current.Pitch != sleepSettledPitchDeg || m.target != restPose {
		t.Fatalf("sleep=false: sleep=%v relaxed=%v current=%+v target=%+v", m.sleepMode, m.relaxed, m.current, m.target)
	}
}

func TestPoseAndTrackWakeFromSleep_AndMaybeRelaxOnlyAtSleepPitch(t *testing.T) {
	saved := motion
	defer func() { motion = saved }()

	now := time.Now()
	// Scénario réel du 26/12/2026 : PiServoServer endormi (FULL_OFF), la tablette redémarre et envoie une pose (SpeakerLook).
	motion = &motionState{
		current:   pose{Yaw: 0, Pitch: sleepTargetPitch(), Roll: 0},
		target:    pose{Yaw: 0, Pitch: sleepTargetPitch(), Roll: 0},
		sleepMode: true,
		relaxed:   true,
	}
	setPoseTarget(pose{Yaw: 40, Pitch: 45, Roll: 0})
	if motion.sleepMode || motion.relaxed {
		t.Fatalf("setPoseTarget doit réveiller le cou : sleepMode=%v relaxed=%v", motion.sleepMode, motion.relaxed)
	}
	motion.current = motion.target
	if motion.maybeRelaxLocked(now) || motion.maybeRelaxLocked(now.Add(2*time.Second)) {
		t.Fatalf("maybeRelaxLocked ne doit jamais couper le PWM après setPoseTarget")
	}

	// Même invariant de sécurité : même si sleepMode restait true par erreur à pitch=45°, FULL_OFF est refusé.
	motion.sleepMode = true
	motion.sleepArrivedAt = time.Time{}
	if motion.maybeRelaxLocked(now) || motion.maybeRelaxLocked(now.Add(2*time.Second)) {
		t.Fatalf("maybeRelaxLocked ne doit jamais couper le PWM hors pose basse (pitch=%.1f)", motion.target.Pitch)
	}

	// Même réveil automatique pour une piste de geste (playTrack).
	motion.sleepMode = true
	motion.relaxed = true
	playTrack([]keyframe{{t: 0, pose: pose{Yaw: 0, Pitch: 45}}, {t: 300, pose: pose{Yaw: 0, Pitch: 52}}})
	if motion.sleepMode || motion.relaxed {
		t.Fatalf("playTrack doit réveiller le cou : sleepMode=%v relaxed=%v", motion.sleepMode, motion.relaxed)
	}
}

// Les pistes `moves` sont horodatées en millisecondes (PROTOCOL.md) :
// à 150 ms d'un geste « oui » (pitch 0 -> 20 en 300 ms), la pose visée
// doit être à mi-chemin (~10°), pas à 0,05°.
func TestTrackTimingMilliseconds(t *testing.T) {
	m := &motionState{target: pose{}}
	m.track = []keyframe{
		{t: 0, pose: pose{Yaw: 0, Pitch: 0}},
		{t: 300, pose: pose{Yaw: 0, Pitch: 20}},
		{t: 800, pose: pose{Yaw: 0, Pitch: 0}},
	}
	m.trackStart = time.Now().Add(-150 * time.Millisecond)
	got := m.desiredLocked(time.Now())
	if math.Abs(got.Pitch-10) > 1.5 {
		t.Fatalf("pitch interpolé à 150 ms = %v, want ~10", got.Pitch)
	}
}

// Interpolation smoothstep + suivi ressort amorti critique limité en jerk :
// départ doux (zéro saut instantané), jamais au-dessus de maxVel ni accelMax.
func TestTrackSmoothstepAndSpringTracker(t *testing.T) {
	m := &motionState{target: pose{}}
	m.track = []keyframe{
		{t: 0, pose: pose{Pitch: 0}},
		{t: 300, pose: pose{Pitch: 20}},
	}
	m.trackStart = time.Now().Add(-75 * time.Millisecond)
	got := m.desiredLocked(time.Now())
	if math.Abs(got.Pitch-3.1) > 1.5 {
		t.Fatalf("pitch smoothstep à 75 ms = %v, want ~3.1", got.Pitch)
	}
	pos, vel, acc := stepTrackAxis(0, 0, 0, 20, 0.02, trackTiltMaxVel, trackTiltAccel, trackTiltJerk)
	if pos <= 0 || pos >= 0.5 {
		t.Fatalf("premier tick ressort trop brutal : pos=%v vel=%v acc=%v", pos, vel, acc)
	}
	if math.Abs(acc) > trackTiltJerk*0.02+1e-9 {
		t.Fatalf("jerk dépassé au 1er tick : acc=%v", acc)
	}
}

// Rampe d'entrée douce quand un geste démarre loin de la pose courante.
func TestPrependLeadInFromOffsetPose(t *testing.T) {
	cur := pose{Yaw: 45, Pitch: -15}
	kfs := []keyframe{
		{t: 0, pose: pose{Yaw: 0, Pitch: 20}},
		{t: 320, pose: pose{Yaw: 0, Pitch: 0}},
	}
	out := prependLeadInIfNeeded(cur, kfs)
	if len(out) != 3 {
		t.Fatalf("want 3 keyframes avec lead-in, got %d", len(out))
	}
	if out[0].t != 0 || out[0].pose != cur {
		t.Fatalf("keyframe 0 doit partir de la pose courante: %+v", out[0])
	}
	if out[1].t < 180 || out[1].t > 600 || out[1].pose != kfs[0].pose {
		t.Fatalf("keyframe 1 lead-in inattendue: %+v", out[1])
	}
}

// Rotations complètes +max -> -max -> +max sur chaque axe (Yaw ±90°, Pitch -66°..+45°, Roll ±30°) :
// zéro dépassement des limites, jerk strictement borné, pas de claquement final (> 0,5°).
func TestFullSweepMaxToMinMaxAllAxes(t *testing.T) {
	dt := tickInterval.Seconds()
	axes := []struct {
		name     string
		min, max float64
		maxVel   float64
		accel    float64
		jerk     float64
	}{
		{"yaw", axisLimits["yaw"].Min, axisLimits["yaw"].Max, panCfg.maxVel, panCfg.accel, panCfg.jerk},
		{"pitch", axisLimits["pitch"].Min, axisLimits["pitch"].Max, tiltCfg.maxVel, tiltCfg.accel, tiltCfg.jerk},
		{"roll", axisLimits["roll"].Min, axisLimits["roll"].Max, maxVelDegPerSec, accelDegPerSec2, jerkDegPerSec3},
	}

	for _, ax := range axes {
		pos, vel, acc := 0.5*(ax.min+ax.max), 0.0, 0.0
		waypoints := []float64{ax.max, ax.min, ax.max, pos}
		for _, target := range waypoints {
			prevPos := pos
			prevVel := vel
			prevAcc := acc
			ticks := 0
			for ticks < 1500 {
				pos, vel, acc = stepAxis(pos, vel, acc, target, dt, ax.maxVel, ax.accel, ax.jerk)
				ticks++
				if pos < ax.min-1e-9 || pos > ax.max+1e-9 {
					t.Fatalf("%s -> %v: hors limites (%v)", ax.name, target, pos)
				}
				settled := pos == target && vel == 0
				if settled && (math.Abs(pos-prevPos) > 0.45 || math.Abs(prevVel) > 8.0) {
					t.Fatalf("%s -> %v: freinage trop sec à l'arrivée (Δ=%.2f°, v_prev=%.1f°/s)", ax.name, target, math.Abs(pos-prevPos), prevVel)
				}
				if !settled && math.Abs(acc-prevAcc) > ax.jerk*dt+1e-9 {
					t.Fatalf("%s -> %v tick %d: jerk dépassé (%v -> %v)", ax.name, target, ticks, prevAcc, acc)
				}
				if math.Abs(vel) > ax.maxVel+1e-9 {
					t.Fatalf("%s -> %v tick %d: vitesse %v > %v", ax.name, target, ticks, vel, ax.maxVel)
				}
				prevPos = pos
				prevVel = vel
				prevAcc = acc
				if settled {
					break
				}
			}
			if pos != target || vel != 0 {
				t.Fatalf("%s -> %v: non stabilisé après %d ticks (pos=%v vel=%v)", ax.name, target, ticks, pos, vel)
			}
			t.Logf("%s -> %+5.1f° : stabilisé en %.2f s (%d ticks)", ax.name, target, float64(ticks)*dt, ticks)
		}
	}
}
