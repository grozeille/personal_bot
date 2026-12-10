# MuseTablet — Client Windows natif (`win-x86`) pour Meta Muse

Client autonome C#/.NET 8 (`win-x86`, single-file, **zéro Python sur la tablette**) qui implémente nativement le protocole du SDK open-source [`facebookincubator/muse-gadget-sdk`](https://github.com/facebookincubator/muse-gadget-sdk) afin de transformer votre **Dell Venue 8 Pro** (ou tout PC Windows) en compagnon **Meta Muse** utilisant directement votre **compte Muse personnel et votre quota hebdomadaire** (y compris le palier gratuit, sans clé API Muse Spark payante).

> Ce sous-projet est totalement indépendant de `src/TabletApp/` et `src/LocalVoiceServer/` : il ne modifie aucun fichier du projet existant.

---

## Architecture

- **Chiffrement & transport 100 % natif managé** (zéro DLL native x64) :
  - `Protocol/X25519.cs` : RFC 7748 Curve25519 pur C# + rejet des points d'ordre faible.
  - `Protocol/NoiseXX.cs` : `Noise_XX_25519_AESGCM_SHA256` (AEAD `System.Security.Cryptography.AesGcm` + `SHA256`).
  - `Protocol/NoiseProto.cs` & `Protocol/NoiseTransport.cs` : encodage/décodage Protobuf des enveloppes Muse + fragmentation/multiplexage des flux.
- **Session Meta Muse** :
  - `Muse/MuseCredentials.cs` : charge `identity.json`, `pairing.json` et `sdk_token` depuis `%LOCALAPPDATA%\MuseTablet\` (100 % compatible avec le format `/var/lib/musegadget/`).
  - `Muse/MuseApiClient.cs` : `GET https://api.muse.ai/fetch_vms` + renouvellement automatique `POST /device_token/refresh` sur `401`.
  - `Muse/MuseNoiseSession.cs` : WebSocket chiffré Noise_XX vers `wss://hatch.metaaivm.com/v1/noise?vm_id=...&app_id=hatch-web`.
  - `Muse/MuseAvatarSync.cs` : synchronise automatiquement votre avatar Muse personnel via `GET /api/gadget/identity` (service `ServiceGadget = 6`, mise en cache locale sur `updated_ms`).
  - `Muse/MuseVoiceCall.cs` & `Muse/MuseAudioDevices.cs` : appel vocal temps réel `POST /voice/realtime` en PCM16LE mono 24 kHz (NAudio), sous-titres en direct, mode half-duplex anti-écho ou full-duplex, interruption instantanée (*barge-in* `response.cancel`).
- **Interface & capteurs tablette** :
  - `UI/MuseCanvasRenderer.cs` & `UI/MuseTabletForm.cs` : affichage plein écran SkiaSharp 60 FPS (avatar Muse synchronisé + halo réactif RMS + orbe Muse de repli + sous-titres + guide d'appairage intégré).
  - `UI/MuseTabletSensors.cs` : accéléromètre WinRT (secousse = réaction) et capteur d'orientation (retourner face contre table = mise en sourdine).

---

## Démarrage rapide (3 étapes)

### 1. Obtenir un jeton SDK Muse (gratuit)

1. Connectez-vous sur [https://gadgets.muse.ai/settings/sdk-tokens](https://gadgets.muse.ai/settings/sdk-tokens).
2. Créez un jeton SDK (`mgst_...`).
3. Dans l'application mobile **Meta Muse** : *Settings → Devices → Developer mode → Allow community devices*.

### 2. Appairage BLE unique via WSL2 (PC fixe)

Windows (WinRT GATT) ne permettant pas d'annoncer le nom BLE `MuseGadgetXXXXXX` requis pour l'appairage initial, l'opération unique (~60 secondes) passe par WSL2 + `usbipd-win` :

```powershell
# Si usbipd-win n'est pas encore installé (une seule fois, terminal Admin) :
winget install --exact dorssel.usbipd-win

# Lancer l'appairage (rend automatiquement le dongle Bluetooth à Windows à la fin) :
.\Appairer-MuseWsl.ps1 -SdkToken "mgst_VOTRE_TOKEN"
```

Le script copie automatiquement `identity.json` et `pairing.json` dans `%LOCALAPPDATA%\MuseTablet\`.
**Après cette étape, ni WSL2 ni Bluetooth ne sont plus utilisés.**

### 3. Lancer sur le PC ou déployer sur la Dell Venue 8 Pro (`win-x86`)

#### Test immédiat sur votre PC (fenêtre 1280×800)

```powershell
dotnet run --project src\MuseTablet\MuseTablet.csproj -- --size 1280x800
```

#### Compilation autonome pour la Dell Venue 8 Pro (Windows 10 32-bit)

```powershell
dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o .\publish-musetablet
```

Copiez sur la tablette :
1. `.\publish-musetablet\MuseTablet.exe` (exécutable unique autonome, aucune installation .NET ou Python requise).
2. Les fichiers `%LOCALAPPDATA%\MuseTablet\identity.json` et `pairing.json` dans `%LOCALAPPDATA%\MuseTablet\` de la tablette (ou passez `--state-dir <dossier>`).

---

## Contrôles & options CLI

| Interaction / Touche | Action |
|---|---|
| **Tap court** ou `Espace` | Lancer un appel vocal / interrompre Muse (*barge-in*) / raccrocher |
| **Glisser le doigt** | Caresser l'avatar (particules lumineuses) |
| **Secouer la tablette** ou `F6` | Réaction tactile |
| **Retourner face contre table** ou `F7` | Couper / réactiver le micro |
| `D` ou bouton `Half / Full` | Basculer Half-duplex (anti-écho tablette) ↔ Full-duplex |
| `R` ou bouton `Sync` | Resynchroniser l'avatar et reconnecter la session |
| `F` | Basculer plein écran ↔ fenêtré |
| `Échap` | Quitter |

Options CLI :
- `--info` : affiche le dossier d'état, le statut d'appairage (`Paired` / `Non appairé`), le `device_id` et quitte.
- `--state-dir <chemin>` : surcharge `%LOCALAPPDATA%\MuseTablet`.
- `--vm-id <id>` : force un `vm_id` spécifique au lieu de la VM active.
- `--size 1280x800` : lance en fenêtre redimensionnable (mode dev).
- `--full-duplex` : active le mode full-duplex dès le démarrage (recommandé avec écouteurs).
