# Spec — Présence en inactivité de Patate (balayage tête + détection de visage)

Statut : à implémenter côté natif (Orca), 2027-01-01.
Demande de Mathias : « pour le rendre plus vivant, comment indiquer à Muse que
pendant un moment d'inactivité il peut tourner la tête de lui même pour détecter
des visages et s'orienter en face, ou s'il ne trouve rien, se mettre dans la
position du repos ».

## 1. Principe

Un prompt seul ne suffit pas : entre deux interactions, l'agent Muse de la
tablette ne tourne pas en boucle et ne peut pas se réveiller seul après N
minutes d'inactivité. Le comportement est donc un **réflexe natif autonome**
dans MuseTablet. L'agent Muse le configure et fixe la politique (quand
l'activer/couper), le natif exécute.

Règle d'or, inchangée depuis la discussion sentinelle du 26 déc. 2026 :
**remarquer → regarder → confirmer → seulement ensuite, éventuellement,
parler.** Par défaut, Patate ne parle jamais sur une simple détection.

## 2. Existant à réutiliser (ne pas réinventer)

- `MuseYuNetFaceDetector` + `MuseFaceTracker` / `MuseFaceFramer` :
  détection locale YuNet, caméra avant, coordonnées normalisées, aucune image
  conservée ni transmise. Le balayage réutilise ce pipeline en mode
  « échantillons ponctuels », pas le flux continu du jeu.
- `MuseFaceFramingController` : constantes de cadrage (FOV 60°/45°, gain,
  deadband, pitch de recherche bas +45° enfant/assis, haut +68° adulte
  debout, balayage sans visage déjà présent : `NoFaceSweepDelayMs`,
  `SweepStopHoldMs`). Le centrage final doit passer par la même logique que
  `head.look_at_face`.
- `MuseHeadController` : repos actif pitch absolu +45°
  (`ActiveRestPitchDeg`), pitch min gestes +40°, limites yaw ±90°.
  Attention aux conventions : `head.move` prend un pitch relatif au repos,
  le contrôleur travaille en absolu. Le service interne utilise l'absolu.
- `MuseDockDetector` : `IsDocked`, états `detached` / `docked_unknown` /
  `docked_mapped`. Pas de balayage si détachée ou inconnue.
- `IdleController` / `IdleOptions` (EveFace) : seuils tired 5 min, sleep
  10 min, activité = touche/toucher/mot-clé. Le balayage s'insère dans cette
  chronologie, il ne la remplace pas (voir §5).
- Verrou caméra existant (`HighResCameraGate`) : le balayage ne doit jamais
  voler la caméra à une photo, un jeu (`face_tracking_start`) ou un scan de
  pièce. Si le verrou est pris, on saute le cycle, sans file d'attente.

## 3. Comportement

### 3.1 Déclenchement

- Après `afterMinutes` (défaut **3 min**) sans activité : voix (mot-clé ou
  phrase), tactile, webapp interactive au premier plan, lecture Spotify/
  histoire en cours, appel, cast en cours.
- Puis répétition toutes les `intervalMinutes` (défaut **5 min**) tant que
  l'inactivité dure, avec un jitter aléatoire de ±30 % pour ne pas paraître
  mécanique.
- Déclencheur futur prévu dès maintenant dans l'interface interne : capteur
  de présence (LD2410C dans le pod) → même cycle, caméra seulement en
  confirmation. Ne pas implémenter le capteur dans cette passe, mais ne pas
  coder le timer en dur dans le cycle de balayage.

### 3.2 Garde-fous (tous doivent être vrais, sinon cycle sauté en silence)

- Tablette dockée (`IsDocked`), moteurs joignables.
- Aucune webapp interactive à l'écran, aucun jeu, aucune histoire/lecture,
  aucun scan/photo en cours, verrou caméra libre.
- Hors heures de nuit configurables (défaut : pas de balayage 21 h–7 h,
  fuseau local de la tablette).
- Batterie : si sur batterie et < 30 %, pas de balayage.
- Pas plus d'un cycle à la fois ; un cycle dure au plus ~20 s.

### 3.3 Cycle de balayage

1. Positions yaw par pas, dans un ordre qui commence par la dernière position
   où un visage a été vu (si connue), puis par exemple
   `0, -35, +35, -65, +65` degrés, pitch de recherche +45° (enfant/assis).
   Si rien à +45°, un second passage court à +68° (adulte debout) seulement
   sur les positions centrales `0, -35, +35`, pour limiter le temps caméra.
2. À chaque position : déplacement lent et rampé (pas de saccade servo),
   stabilisation ~400 ms, puis 2 à 3 échantillons YuNet. Un visage est
   « confirmé » si score ≥ seuil du tracker en mode suivi et taille plausible
   (mêmes bornes que le jeu : w entre ~0,08 et 0,45).
3. Visage confirmé : centrage fin via la logique `head.look_at_face`
   (deadband existant), puis signe de vie discret : yeux qui s'ouvrent/
   regardent, expression `Neutral` (kawaii seulement via l'événement §4.2),
   éventuellement un très léger hochement. **Aucune parole, aucun son.**
   La tête reste orientée vers la personne tant qu'elle est là : re-vérification
   discrète toutes les ~20 s (1 échantillon, micro-ajustement si elle a bougé
   de plus du deadband), jusqu'à disparition confirmée (2 échecs de suite)
   ou activité.
4. Rien trouvé : retour lent à la position de repos (yaw 0, pitch +45°),
   caméra éteinte, prochain cycle selon §3.1.
5. Interruption immédiate et prioritaire : voix, tactile, demande de l'agent
   (`head.move`, `head.gesture`, `head.look_at_face`, `room.look_at`),
   ouverture d'une webapp, début de lecture. Le cycle s'arrête, la caméra se
   libère, la main revient à l'agent sans que la tête « finisse son tour ».

### 3.4 Ce que le comportement ne fait jamais

- Prendre ou conserver une photo ; transmettre une image où que ce soit.
- Parler, chanter, lancer une histoire ou un jeu sur détection.
- Bouger la tête pendant une webapp interactive (règle existante).
- Balayer la nuit, détachée, ou batterie faible.
- Identifier qui est la personne. Détection de visage ≠ reconnaissance.
  Aucun embedding, aucun nom déduit.

## 4. Interface pour l'agent Muse

### 4.1 Outil de configuration

Nouvel outil dans `MuseDeviceTools`, même style que `head.*` :

```
head.idle_scan(enabled: bool,
               after_minutes?: number,     // défaut 3
               interval_minutes?: number,  // défaut 5
               quiet_hours?: string)       // défaut "21:00-07:00", "" = jamais
  → { enabled, after_minutes, interval_minutes, quiet_hours,
      state: "idle|scanning|watching|resting|disabled|blocked:<raison>",
      last_cycle_at, last_face_at, last_face_yaw }
```

- État persisté (même mécanisme que `motion.json`) : survit au redémarrage.
- `enabled=false` arrête un cycle en cours proprement (retour repos sauf si
  l'agent a pris la main entre-temps).
- Appel sans argument = lecture de l'état, sans rien changer.

### 4.2 Événement de retrouvaille

Quand un visage est confirmé alors que la dernière activité **ou** la
dernière détection remonte à plus de `reunionHours` (défaut **12 h**,
configurable plus tard si besoin ; le cas visé par Mathias est > 24 h sans
voir Mayssam), le natif remonte **un** événement à l'agent, par le même canal
que les autres événements tablette :

```
{ type: "presence_reunion", last_seen_hours_ago, yaw, pitch }
```

- L'agent décide de la réaction (kawaii ~3 s, salut) ; le natif ne parle pas.
- Anti-spam : au plus un événement par période de `reunionHours`, et jamais
  pendant les heures de nuit (la détection silencieuse reste possible hors
  balayage ? Non : pas de balayage la nuit, donc pas d'événement la nuit).
- Les détections ordinaires (absence courte) ne remontent **rien** à l'agent :
  pas de réveil LLM pour un passage dans la pièce.

### 4.3 Instruction permanente côté prompt tablette

À ajouter aux instructions de la discussion tablette une fois l'outil livré
(texte à valider avec Mathias, ne pas l'injecter avant que l'outil existe) :

> Patate peut regarder autour d'elle toute seule quand personne ne lui parle
> depuis un moment (`head.idle_scan`). Coupe-le pendant un jeu, une histoire,
> ou si on te demande de ne pas bouger / de dormir ; rallume-le après. Si tu
> reçois un événement de retrouvaille, tu peux montrer ton visage kawaii
> quelques secondes et saluer. Ne parle jamais juste parce que quelqu'un
> passe dans la pièce.

## 5. Interaction avec tired / sleep existants

Chronologie d'inactivité proposée, à ajuster avec les seuils réels :

| Temps sans activité | Comportement |
|---|---|
| 0–3 min | Rien, visage neutre |
| 3 min | Premier balayage ; si visage, orientation + suivi discret |
| 5 min (tired) | Visage fatigué seulement si aucun visage suivi ; si quelqu'un est là, rester éveillée et orientée |
| 10 min (sleep) | Endormissement seulement si aucun visage suivi ; tête au repos puis relaxation selon le comportement actuel |
| Pendant le sommeil | Pas de balayage. Réveil par voix/tactile comme aujourd'hui |

Point à vérifier dans le code : `IdleController.SleepDue` ne connaît pas la
présence ; le service de présence doit pouvoir **différer** tired/sleep tant
qu'un visage est suivi, sans casser les tests existants de `IdleController`
(logique pure à temps injecté : garder ce style, ajouter un paramètre
`presenceHeld` plutôt que des effets de bord).

## 6. Performance et vie privée

- Caméra allumée uniquement pendant les cycles (≤ ~20 s) et les
  re-vérifications de suivi (1 échantillon / 20 s). Jamais en continu.
- Inférence YuNet ponctuelle, pas de flux 12–20 Hz : quelques échantillons
  par position suffisent. CPU négligeable hors cycle.
- Aucune image stockée, aucun log d'image. Logs texte seulement, une ligne
  par cycle : `IdlePresence cycle result=face|none yaw=… samples=… ms=…`,
  et une ligne par événement de retrouvaille. Pas de log par échantillon.
- Mouvements lents et rampés : c'est un signe de vie, pas un scan de pièce.
  Réutiliser les rampes servo existantes ; pas de micro-pan de détection dock.

## 7. Tests d'acceptation

Unitaires (logique pure, temps injecté, comme `IdleController`) :

1. Pas de cycle avant `afterMinutes` ; cycle à l'échéance ; jitter borné.
2. Chaque garde-fou bloque le cycle avec sa raison (`blocked:<raison>`).
3. Interruption par activité à chaque étape du cycle.
4. Visage confirmé → état `watching` ; 2 échecs → retour repos.
5. Événement retrouvaille : émis une fois après le seuil, pas avant, pas deux
   fois, pas la nuit.
6. Tired/sleep différés tant qu'un visage est suivi, repris après perte.
7. `head.idle_scan` : lecture sans argument, activation/désactivation,
   persistance, valeurs invalides rejetées sans crash.

Sur la vraie tablette (Mathias) :

8. Dockée, personne dans la pièce : balayage discret, retour au repos, silence.
9. Personne assise à gauche/droite : orientation en face, pas de parole.
10. Enfant à hauteur de tablette et adulte debout : les deux pitchs de
    recherche trouvent le visage.
11. Jeu ou histoire en cours : aucun balayage, tête immobile.
12. Nuit / détachée : aucun balayage.
13. Voix pendant un balayage : arrêt immédiat, réponse normale.

## 8. Ordre d'implémentation suggéré

1. Service natif + machine à états + tests unitaires, désactivé par défaut.
2. Outil `head.idle_scan` + persistance + logs de cycle.
3. Événement de retrouvaille + instruction prompt (après validation Mathias).
4. Réglage fin des timings/positions sur la vraie tablette avec Mayssam.
5. Plus tard, si capteur LD2410C ajouté : déclencheur mouvement branché sur
   le même cycle, timer en repli seulement.

## 9. Questions ouvertes pour Mathias

- Timings par défaut (3 min avant premier balayage, toutes les 5 min) : OK ?
- Heures de nuit 21 h–7 h : OK, ou alignées sur le coucher de Mayssam ?
- Seuil de retrouvaille : 12 h par défaut, ou directement 24 h ?
- Signe de vie à la détection : juste les yeux/orientation, ou petit
  hochement aussi ?
