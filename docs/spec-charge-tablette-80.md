# Spec — charge de la tablette limitée à environ 80 %

Statut : décision du 2027-01-02, pièce à commander, non implémenté.
Objectif : éviter que la Dell Venue 8 Pro reste en permanence à 100 %
branchée dans le pod, sans prise connectée externe encombrante.

## Décision

- Écarté : prise TP-Link HS103. Pilotable en local, mais trop encombrante
  pour l'installation.
- Retenu : module relais Gebildet DC 5 V, 1 canal, optocoupleur,
  déclenchement haut ou bas sélectionnable par cavalier, caché dans
  l'impression 3D du pod.
- Le relais coupe uniquement le **+5 V DC vers la tablette**.
  Le Raspberry Pi, le PCA9685 et les servos restent alimentés en permanence.
- Aucun 120 V AC dans le pod.

Caractéristiques annoncées du module (à confirmer à réception) :
environ 50 × 26 × 18,5 mm, contacts 10 A / 30 V DC, bobine 5 V,
déclenchement haut dès environ 2,5 V, consommation de bobine à budgéter
à 200 mA faute de fiche cohérente.

## Câblage

```text
Alimentation 5 V / 6 A
        |
        +---- Pi, PCA9685, servos, haut-parleurs (toujours alimentés)
        |
        +---- fusible 3 A ---- COM du relais
                               NC ---- +5 V vers la tablette
                               NO ---- non connecté

Masse alimentation --------------------- masse tablette
GPIO du Pi ---------------------------- IN du relais
5 V ----------------------------------- DC+ du module
Masse --------------------------------- DC- du module
```

- Contact **NC** (normalement fermé) : la tablette charge par défaut.
  Le Pi énergise le relais seulement pour arrêter la charge.
  Si le Pi plante, si le module perd son alimentation ou si le fil de
  commande se débranche, la charge reprend au lieu de laisser la
  tablette mourir.
- Cavalier du module en **déclenchement haut** : GPIO haut = relais
  énergisé = charge coupée. GPIO bas ou flottant au démarrage = charge.
- Couper seulement le +5 V. Ne pas couper la masse ni les fils D+/D-
  si le câble actuel s'en sert pour signaler un chargeur rapide.
- Fils de la branche tablette dimensionnés pour 2 A sans chute notable.
  Tension à mesurer côté tablette en charge : viser au moins ~4,75 V.
- Laisser de l'air autour du module dans le pod : la bobine reste
  énergisée tant que la charge est coupée.

## Politique de charge

- Hystérésis : reprise de la charge vers **65 %**, arrêt vers **80 %**.
  Pas de commutation à chaque pourcent.
- Override manuel « charge complète » (sortie, longue session détachée) :
  charge forcée pendant une durée bornée, puis retour à la politique.
- Si la tablette ne répond plus ou si son niveau est inconnu depuis
  longtemps, le Pi force la charge : l'état sûr est « ça charge ».
- Journaliser les transitions avec niveau de batterie et raison.

## Intégration logicielle — point critique

Aujourd'hui, MuseTablet interprète « tablette sur batterie »
(`PowerLineStatus.Offline`) comme « détachée » :

- `MuseHeadController` bloque les commandes servos sur batterie ;
- `MuseDockDetector` marque l'état détaché sur batterie ;
- le balayage de présence refuse de tourner sur batterie faible.

Avec le relais, la tablette dockée passera volontairement sur batterie
entre 80 % et 65 %. Il faut donc distinguer :

- `charger_intentionally_off` : charge coupée par le relais, tablette
  toujours dockée, servos et présence autorisés ;
- `detached` : tablette réellement retirée du socle.

Le Pi est le gardien : il commande le relais, connaît son état et
l'expose à MuseTablet avec le niveau de batterie remonté par la
tablette. La tablette ne doit pas être le seul contrôleur de sa
propre alimentation : à 0 %, elle ne pourrait plus demander la charge.

À implémenter côté Pi (serveur tête) et MuseTablet :

1. État partagé : niveau batterie, charge autorisée/coupée, raison,
   override actif et son expiration.
2. Garde servos et détecteur de dock : ne plus déduire « détachée »
   du seul `PowerLineStatus.Offline` quand la charge est coupée
   intentionnellement.
3. Outil ou commande manuelle : forcer la charge, revenir en auto,
   lire l'état.
4. Tests : seuils, hystérésis, override, perte de communication,
   redémarrage du Pi, redémarrage de la tablette.

## Validation matérielle avant fermeture du pod

- [ ] Mesurer le module reçu et vérifier l'emplacement imprimé.
- [ ] Vérifier le déclenchement par GPIO 3,3 V, cavalier en haut.
- [ ] Vérifier NC fermé au repos, ouvert relais énergisé.
- [ ] Mesurer tension et courant côté tablette en charge.
- [ ] Vérifier que la Dell charge bien (icône + pourcentage qui monte).
- [ ] Laisser le relais énergisé plusieurs heures : température du
      module et du plastique autour.
- [ ] Couper le Pi pendant une coupure de charge : la charge reprend.
