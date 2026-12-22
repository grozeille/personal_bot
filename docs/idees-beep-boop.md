# Idées inspirées du CircuitMess Beep Boop Bundle pour Patate (MuseTablet)

**Source d'inspiration :** [CircuitMess — Beep Boop Bundle](https://circuitmess.com/ca-en/bundles/beep-boop-bundle)

## 1. Ce qui fait le charme des Beep Boops

Les **Beep Boops** sont 4 petits compagnons numériques de poche façon Tamagotchi, chacun avec une personnalité marquée :
- **Kirin** — l'inventeur / génie tech
- **Mochi** — l'artiste / créatif
- **Tochi** — l'explorateur / aventurier
- **Miao Miao** — le farceur / malicieux

Leurs mécaniques clés : soin d'un compagnon virtuel, mini-jeux rétro rapides, réactions physiques/sonores, collection/progression, et **interactions secrètes (« Better Together »)** lorsqu'on rapproche plusieurs personnages.

Sur **MuseTablet (Dell Venue 8 Pro + Bob/Muse)**, on a déjà beaucoup plus de capacités matérielles et IA : visage EVE vectoriel (SkiaSharp), caméra frontale/arrière + édition IA, 7 capteurs intégrés, WebView2 pour mini-apps, imprimante couleur Epson ET-2980, Chromecast, Spotify et tête motorisée Pi.

---

## 2. Les 5 idées à reprendre et adapter pour Patate

### Idée 1 — Accessoires & déguisements à débloquer sur le visage EVE
*Levier fort : l'effet « collection » et la personnalisation.*

- **Principe** : en discutant, en jouant (Uno, devinettes, chasses au trésor, dessins), Mayssam gagne des **étoiles** qui débloquent des accessoires dessinés directement par-dessus le visage EVE dans SkiaSharp (`MuseCanvasRenderer`).
- **Exemples d'accessoires** : lunettes de soleil, oreilles de chat, couronne, chapeau de sorcière, bonnet de Noël, nœud papillon, bandeau ninja (clin d'œil Demon Slayer), antennes rigolotes.
- **Commande vocale & outil** : *« Patate, mets tes oreilles de chat ! »* → nouvel outil `face.set_accessory(accessory="cat_ears"|"crown"|"sunglasses"|"none")`.
- **Persistance locale** : petit fichier `patate-pet.json` (étoiles, accessoires débloqués, accessoire actif).

---

### Idée 2 — Soin « Tamagotchi » doux + repas montrés à la caméra
*Version bienveillante (jamais punitive : Patate ne « meurt » jamais et ne culpabilise jamais l'enfant).*

- **3 petites jauges discrètes** (consultables à la demande ou via un petit badge) :
  - **Énergie** (se recharge quand Patate dort ou écoute une histoire calme) — **mécanique des icônes éclair** ci-dessous
  - **Miam** (se recharge quand on lui donne à manger)
  - **Bonne humeur** (monte en jouant, en rigolant, en faisant des blagues ou des prouts)
- **Énergie en icônes éclair (décision)** :
  - Affichage : petits éclairs en **bas à gauche** du visage EVE, visibles en permanence.
  - Perte : Patate perd **1 icône par jour** (calculé par dates dans `patate-pet.json`, rattrapage des jours passés tablette éteinte compris).
  - Regain : pour regagner une icône, il faut **lui donner à manger** — lui faire prendre en photo un **dessin de nourriture** (dessin d'enfant devant la caméra frontale ; pas besoin d'un vrai aliment) → réaction « Miam ! » + icône regagnée.
  - Faim : l'icône ne s'affiche **qu'à partir de midi** (le matin, Mayssam se prépare pour l'école) jusqu'au repas du jour ; **toilette 30 min après le repas**.
  - À trancher : nombre max d'icônes (ex. 5 ?), effet à 0 icône (fatigue / dodo plus tôt seulement, jamais punitif), limite de regain par jour (1 dessin = 1 icône ?).
- **Le bonus impossible sur un Beep Boop** : montrer un **vrai goûter, fruit, légume, jouet ou dessin devant la caméra** pour « nourrir » ou offrir un cadeau à Patate !
  - Exemple : Mayssam montre une fraise ou un dessin de gâteau → `camera.capture` → Patate réagit (*« Miam, des fraises ! »* + expression `love`, ou grimace rigolote sur un brocoli + `shocked`) et la jauge *Miam* remonte.
- **Routine douce optionnelle** : une fois dans la journée (mode `queue` / boîte à notifications), Patate peut laisser un petit message *« J'ai un petit creux, tu me montres ton goûter ? »*.

---

### Idée 3 — Les 4 « modes / costumes » de Patate
*Adaptation directe des 4 personnages Beep Boop sans avoir besoin de 4 appareils.*

Chaque mode change temporairement la **couleur des yeux EVE**, un **accessoire signature** et un **mini-playbook de comportement** (parfait avec notre architecture Progressive Disclosure) :

| Mode Patate | Inspiration Beep Boop | Style visuel EVE | Activités signature |
| :--- | :--- | :--- | :--- |
| **Farceur** | Miao Miao | Yeux orange/jaune + sourire malicieux | Blagues, devinettes pièges, `sound.play(sound="prout")`, faux défis rigolos |
| **Artiste** | Mochi | Yeux rose/violet + béret | Défis dessin, capture photo + nettoyage IA, génération de coloriages à imprimer sur l'Epson |
| **Explorateur** | Tochi | Yeux vert/turquoise + chapeau d'aventurier | Chasses au trésor dans la maison (*« Trouve un objet bleu et montre-le à la caméra ! »*), quiz nature/animaux |
| **Inventeur** | Kirin | Yeux bleu électrique + lunettes | Anecdotes science/espace, petits défis logiques, mini-apps WebView2 sur mesure |

---

### Idée 4 — Réactions secrètes & mini-jeux physiques via les capteurs de la Dell
*Exploiter les capteurs déjà présents dans la tablette (aujourd'hui sous-utilisés) pour des surprises tactiles et physiques.*

- **Tablette à l'envers (`Inclinometer` / `Accelerometer`)** : Patate passe en expression `dizzy` et réagit (*« Hé, j'ai la tête à l'envers ! »*).
- **Coucou-caché (`LightSensor`)** : poser la main devant le capteur de luminosité puis l'enlever déclenche un *« Coucou ! »* surpris/rieur (`shocked` → `laugh` + son `giggle`).
- **Mini-jeux « penche la tablette » dans WebView2** : exposer l'inclinaison `(pitch, roll)` via `window.patate.sensors` pour que Bob puisse créer en `ui.show_html` des jeux de bille, de labyrinthe ou de vaisseau pilotés en penchant la tablette.
- **Album de badges / secrets découverts** : chaque secret trouvé (ex. *« Tête à l'envers »*, *« Coucou-caché »*, *« 1er dessin amélioré »*, *« Champion de Uno »*) débloque un badge dans un album visualisable à l'écran et **imprimable sur l'imprimante Epson** (en couleur ou en version coloriage N&B !).

---

### Idée 5 — « Visite d'un ami » à l'écran (adaptation 1 tablette de *Better Together*)
*Reproduire la magie des rencontres entre Beep Boops sur un seul écran.*

- De temps en temps (ou sur demande : *« Invite un copain ! »*), un **2e petit visage EVE** d'une autre couleur/style glisse sur le côté de l'écran pour rendre visite à Patate (ex. *« Mini-Mochi »* ou *« Bip-Bip »*).
- Déclenche un court mini-sketch drôle entre les deux personnages (2–3 répliques courtes, jeu de regards entre les deux visages) ou un petit défi/quiz à deux avant que l'ami ne reparte en faisant coucou.

---

## 3. Synthèse & priorisation recommandée

| # | Idée | Effet « waouh » (7 ans) | Complexité | Briques déjà existantes | Priorité |
| :-: | :--- | :---: | :---: | :--- | :---: |
| 1 | **Accessoires EVE à débloquer** | Très élevé | Faible–Moyenne | `MuseCanvasRenderer` (SkiaSharp) | **P1** |
| 4 | **Capteurs physiques (coucou-caché, tête à l'envers, tilt WebView2)** | Très élevé | Faible | `SensorMonitor` déjà dans `MuseTablet` | **P1** |
| 2 | **Tamagotchi doux + goûter/objets à la caméra** | Élevé | Moyenne | `camera.capture` + `inbox` + routines | **P2** |
| 3 | **4 modes / costumes (Farceur, Artiste, Explorateur, Inventeur)** | Élevé | Faible (si #1 fait) | Progressive Disclosure + `face.*` | **P2** |
| 5 | **Visite d'un ami EVE à l'écran** | Moyen–Élevé | Moyenne | `MuseCanvasRenderer` | **P3** |
