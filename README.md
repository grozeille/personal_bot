# Patate — Robot Compagnon Meta Muse (`MuseTablet`)

Tablette **Dell Venue 8 Pro** (Windows 10 32 bits `win-x86`, Intel Atom, 2 Go RAM) transformée en robot compagnon vocal et tactile propulsé par **Meta Muse**, avec base motorisée Pan/Tilt (**Raspberry Pi 1 + PCA9685 + 2× MG996R**).

> L’ancienne version à IA locale (`TabletApp`, `LocalVoiceServer`, `CharmAvatarServer`, `TtsBench`) est archivée sur la branche **`old_version`**.

## Structure du dépôt

- `src/MuseTablet/` — application Windows native C#/.NET 8 (`win-x86`, single-file) : protocole `Noise_XX` Meta Muse, visage EVE SkiaSharp (`EveFace/`), wake word ONNX *« Hey Patate »*, STT hybride, Spotify lecture seule, WebApps interactives & pont vocal bidirectionnel, caméra, impression, Chromecast/Google TV ADB, routines, garde batterie servos, OTA Velopack.
- `tests/MuseTablet.Tests/` — tests unitaires xUnit de `MuseTablet`.
- `src/MuseSttServer/` — serveur STT local optionnel (PC fixe Windows, Whisper CUDA + WebSocket LAN, archive 24 h).
- `src/PiServoServer/` — serveur Python du Raspberry Pi 1 (pilotage PCA9685 pan/tilt).
- `src/Simulator3D/` — simulateur 3D Godot 4 de la cinématique bras/tête 2 axes (`tete_2axes.glb`).
- `hardware/cad/` — CAO FreeCAD/build123d du **Pod Nest Pan/Tilt v2**, STL, rendus HTML et guide ([POD_NEST_V2_GUIDE.md](hardware/cad/POD_NEST_V2_GUIDE.md)).
- `webapps/` — sources des WebApps `patate-*` (`patate-uno`, `patate-runner`, `patate-magic-recipe`, `patate-oiseaux-en-colere`).
- `docs/` — documentation technique, ADRs, specs WebApps et assets SVG.

## Documentation principale

- [Architecture, décisions d'implantation (ADR) et suivi](docs/muse-tablet-architecture-et-suivi.md)
- [Guide d'utilisation & invariants UX](docs/muse-tablet-guide-utilisation.md)
- [README technique `MuseTablet`](src/MuseTablet/README.md)
- [Specs des WebApps & pont vocal générique](docs/webapps/spec-pont-vocal-webapp.md)
- [Guide matériel & montage Pod Nest v2](hardware/cad/POD_NEST_V2_GUIDE.md)

## Commandes courantes

```powershell
# Tests unitaires ciblés MuseTablet
dotnet test tests\MuseTablet.Tests\MuseTablet.Tests.csproj --filter "FullyQualifiedName~MuseFaceFramingTests|FullyQualifiedName~MuseProtocolAndClientTests"

# Build single-file autonome win-x86
dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o .\publish-musetablet

# Déployer en SSH sur la tablette Dell (192.168.0.52)
.\Deploy-MuseTablet.ps1

# Publier une mise à jour Velopack sur le NAS (P:\MuseMaj)
.\Publier-MuseMaj.ps1 -Version 1.0.1

# Lancer le serveur STT Whisper CUDA sur le PC fixe
.\Lancer-MuseSttServer.ps1
```
