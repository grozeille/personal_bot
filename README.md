# Robot Compagnon Expressif

Tablette Dell Venue 8 Pro transformée en robot compagnon (tête expressive)
+ Raspberry Pi 1 + PCA9685 + 3 servos (cou Pan / Tilt / Roll).

La spécification complète est dans [spec.md](spec.md).

## Structure

- `src/TabletApp/` — application C# .NET 8 (`win-x86`) : yeux SkiaSharp, wake word, Gemini Live, suivi visage, cinématique, client vidéo 3D D3D11VA + capteurs/tactile Muse Charm.
- `src/LocalVoiceServer/` — serveur vocal local .NET 8 (ASP.NET Core WebSockets, VAD + STT + Ollama/hybride + TTS + cerveau proactif Muse Charm `/charm/events` & `/charm/tasks`).
- `src/CharmAvatarServer/` — serveur d'avatar 3D Godot 4.4 (Carapuce + Robot 3D, accessoires modulaires, 14 états émotionnels, lip-sync RMS, streaming H.264 NVENC plein cadre sur UDP `:9061`, contrôle TCP JSON `:9060`).
- `src/PiServoServer/` — serveur Python du Raspberry Pi 1 (pilotage PCA9685).
- `src/Simulator3D/` — projet Godot 4, jumeau numérique 3-DOF.

## Mode Muse Charm (Avatar 3D + Cerveau Proactif)

Voir la spécification complète dans [docs/spec-muse-charm.md](docs/spec-muse-charm.md).

Pour tester toute la boucle en local (`127.0.0.1`) en une commande (PC fixe RTX + Godot 4.4 + `LocalVoiceServer` + `TabletApp`) :

```powershell
.\Lancer-CharmLocal.ps1
```

Raccourcis dev dans `TabletApp` :
- `F3` : HUD debug (FPS écran/vidéo, latence décode D3D11VA, capteurs, état TCP/WS).
- `F6` : simuler une secousse (`shake` → `dizzy`).
- `F7` : simuler le retournement face contre table (`flip` → veille 10 FPS).
- `F8` : simuler branchement / débranchement chargeur.
- `F9` : déclencher un ping proactif (badge cloche + lecture vocale au tap).
- Gestes tactiles *fidget* : tap court (voix / ouvrir ping), caresse glissée (`pet` → amour), 3 taps rapides (`tickle` → rire), swipe bord droit (personnalisation avatar/tenue/thème + tâches actives), swipe bas ou bouton caméra (photo rapide vers la discussion).

## Build (PC de dev)

```powershell
dotnet publish src/TabletApp/TabletApp.csproj -c Release -r win-x86 --self-contained
```

L'exécutable 32 bits auto-contenu est produit dans
`src/TabletApp/bin/Release/net8.0-windows/win-x86/publish/` — copiable tel quel sur la tablette.
(Pas de CI : le build se fait en local, le binaire n'est jamais redistribué.)

## Tests BDD (Reqnroll + xUnit)

Scénarios Gherkin en français dans `tests/TabletApp.Tests/Features/`
(clignement, surveillance, sommeil). Chaque scénario simule le visage en
headless et produit **une capture finale** rendue offscreen.

```powershell
dotnet test tests/TabletApp.Tests/TabletApp.Tests.csproj
```

Le run génère `docs/rapport-tests/rapport.md` + PNG, consultables directement
sur GitHub (pense à les committer). Tâche VS Code : "tests + rapport".

## Contrôles

- `Échap` : quitter (PC de dev).
- Tap dans le coin haut-gauche : visage de confirmation, œil droit (✓) pour quitter (tablette tactile).
- Tap sur le visage : lancer la discussion (comme `D`, sans clavier).
- `S` / `W` : s'endormir / se réveiller (provisoire, en attendant le wake word).
- `1`–`9`, `0` : comme le dessin de référence — neutre, mort, méchant, tournis, joie, fatigue, amour, rire, clin d'œil, dormir. `F11`/`F12` : réflexion, surprise.
- `U` : forcer une vérification de mise à jour (PC de dev).
- `I` : aperçu de l'icône de mise à jour, avec/sans (PC de dev, sans NAS).
- `T` : test voix #5 — dit « Bonjour, je m'appelle Patate ! » (TTS Gemini, bouche grande ouverte pendant la parole), écoute 10 s (STT Gemini), visage cœur 2 s si « bonjour » entendu (mort 2 s si échec : clé, micro, réseau). Idem une fois au démarrage avec `--voice-test`.
- `D` : discussion libre temps réel (Gemini Live : micro streamé, voix jouée, tool natif `set_emotion`, interruptions). Repli unaire si le Live échoue. Fin : 60 s de silence ou `D`. Visage concentré + halo ; journal : console + `%TEMP%\tabletapp-voice.log`. Idem au démarrage avec `--discuter`.
- Écoute always-on « Hey Patate » (sherpa-onnx local, 0 $) : démarre la discussion comme `D` (ignoré en session/dialogue/maj). Modèle embarqué dans l'app (~5 Mo) ; `%LOCALAPPDATA%\TabletApp\models\sherpa-onnx-kws-zipformer-zh-en-3M-2025-12-20` prioritaire si complet (réglages perso). Seuils réglables (section `WakeWord`).

## Mises à jour (Velopack + NAS)

Le robot vérifie `P:\RobotMaj` au démarrage puis toutes les 5 minutes
(silencieux si le NAS est hors-ligne). Si une maj existe, une icône
« flèches circulaires » (`docs/icons/update.svg`) apparaît en haut à droite :
un tap dessus affiche le visage de confirmation (`13-confirm.svg`, regard
figé), œil gauche (X) = annuler, œil droit (✓) = télécharger, installer et
redémarrer. (Pas d'appui long : Windows le promeut en clic droit.)
Le même visage sert à la sortie tactile (depuis le coin haut-gauche) :
l'icône reste visible pendant une confirmation de maj, pas de sortie.

```powershell
# Publier une maj sur le NAS (version croissante obligatoire) :
.\Publier-Maj.ps1 -Version 1.0.1
```

Première install sur la tablette : lancer `P:\RobotMaj\Setup.exe` une fois,
les maj suivantes sont 100 % autonomes. La source et l'intervalle se règlent
dans `appsettings.json` (section `Update`). Scénarios BDD : `Maj.feature`.

## Clé API Gemini (secret — jamais dans le dépôt)

Ne mets **jamais** la clé dans `appsettings.json` (fichier suivi par git) et ne la colle
**jamais** dans le chat. Deux options sûres, à taper toi-même dans ton terminal :

**Option A — User Secrets (recommandé)** : stocké hors dépôt dans
`%APPDATA%\Microsoft\UserSecrets\`, jamais committé.

```powershell
cd src/TabletApp
dotnet user-secrets set "Gemini:ApiKey" "TA_CLÉ"
```

**Option B — variable d'environnement** (visible uniquement de ta session) :

```powershell
$env:GEMINI_API_KEY = 'TA_CLÉ'
```

Le code lira la clé dans l'ordre : variable d'environnement → User Secrets →
`appsettings.json` (câblé dans l'issue #5). Pour vérifier que le secret est
enregistré (à faire toi-même, car la commande affiche la valeur en clair) :
`dotnet user-secrets list`.

**Sur la tablette** (sans SDK donc sans `dotnet user-secrets`) : au premier
lancement sans clé, l'app affiche un dialogue de saisie tactile et stocke la
clé au même endroit. Alternative en ligne de commande (persistant, redémarrer
l'app ensuite) :

```powershell
[Environment]::SetEnvironmentVariable('GEMINI_API_KEY', 'TA_CLÉ', 'User')
```
