# TV Samsung & Google TV — détection, allumage automatique et automations

## Méthode recommandée : Paramètres → onglet **TV**

1. Allume ta TV Samsung (Frame/Tizen) et/ou ta Google TV sur le même Wi-Fi/LAN que la tablette.
2. Ouvre **Paramètres → TV** et touche **Détecter les TV**.
   - Les TV **Samsung** sont détectées via `http://<ip>:8001/api/v2/` (nom, modèle, `PowerState`, `wifiMac`).
   - Les **Google TV** sont détectées via mDNS / `eureka_info` (`:8008`).
   - L'**adresse MAC** utilisée pour le Wake-on-LAN est récupérée automatiquement depuis la table ARP locale (avec `wifiMac` en repli si présent).
3. Touche **+ Ajouter** sur chaque TV détectée :
   - **Samsung** : enregistre la TV dans `%LOCALAPPDATA%\MuseTablet\tv-devices.json` et lance l'association (accepte le popup **Autoriser** sur la TV) ; le token est stocké dans un fichier dédié par TV (`samsung-<id>-token.txt`).
   - **Google TV** : enregistre la TV et lance un test ADB (`5555`) qui déclenche une fois l'autorisation de débogage réseau sur la TV.
4. Utilise **Renommer** pour donner un nom simple à Patate (ex. `Samsung Frame`, `Télé du bas`).

## Automations / commandes apprises (à la demande)

Une fois les TV connues par leur nom, tu peux apprendre des raccourcis à Patate à l'oral (`routine.set` avec `trigger="command"` et `triggers="..."`, visibles et testables dans **Paramètres → Routines**) :
- *« Apprends que "démarrer Roblox" veut dire : allumer Samsung Frame et passer sur HDMI1. »*
- *« Apprends que "lancer Crunchyroll" veut dire : allumer Samsung Frame et ouvrir Crunchyroll sur Télé du bas. »*

Outils génériques disponibles :
- `tv.list_devices()` : liste les TV enregistrées dans `tv-devices.json`.
- `tv.switch_input(input, device?, power_on=true)` : allume la TV Samsung ciblée si éteinte/en veille, puis bascule sur `hdmi1..hdmi4`.
- `tv.launch_app(device, app)` / `tv.launch_show(device, url, ...)` : pilote les Google TV enregistrées.

## Allumage automatique avant bascule HDMI

Avant de basculer l'entrée HDMI (`tv.switch_input`, `game.play_roblox`, `game.play_switch`), `MuseSamsungTvClient` vérifie l'état d'alimentation de la TV via `http://<ip>:8001/api/v2/` (`device.PowerState`).

## Comportement

1. **TV déjà allumée (`PowerState: "on"`)** : aucune commande d'allumage n'est envoyée, aucun délai ajouté, bascule HDMI directe (MobileBFF puis repli télécommande).
2. **État inconnu (HTTP 8001 répond sans `PowerState`)** : aucune commande `KEY_POWER` n'est envoyée (évite d'éteindre une TV allumée) et pas d'attente WoL ; bascule HDMI directe.
3. **TV en veille / mode Art (`PowerState: "standby"`)** :
   - Si `mac` est renseignée : envoie un paquet magique **Wake-on-LAN** puis attend brièvement que `PowerState` passe à `"on"`.
   - Si elle reste en veille et qu'un token est déjà présent (`samsung-frame-token.txt`) : envoie une fois `KEY_POWER` (sans déclencher de popup de pairing).
4. **TV injoignable (veille profonde)** :
   - Si `mac` est renseignée : envoie un paquet magique **Wake-on-LAN** (broadcast `255.255.255.255` + broadcast `/24` dérivé de l'IP) puis attend le réveil jusqu'à `wakeTimeoutSeconds`. Si elle sort en mode Art (`standby`) et qu'un token est enregistré, envoie `KEY_POWER`.
   - Si `mac` est vide : aucun WoL envoyé et aucun délai ajouté ; le flux bascule directement vers MobileBFF puis télécommande (avec un rappel pointant vers `samsung-frame.json` en cas d'échec).
5. **Après l'allumage**, l'ordre des canaux de bascule HDMI reste inchangé : canal local `com.samsung.tv.mobilebff` d'abord, puis repli télécommande `KEY_HDMIn`.

## Configuration (`%LOCALAPPDATA%\MuseTablet\samsung-frame.json`)

Fichier optionnel sur la tablette (si absent, `autoPowerOn` est actif avec `KEY_POWER` uniquement sur veille confirmée + token déjà enregistré, et Wake-on-LAN désactivé tant que `mac` est vide) :

```json
{
  "ip": "192.168.0.66",
  "mac": "AA:BB:CC:DD:EE:FF",
  "autoPowerOn": true,
  "wolPort": 9,
  "wakeTimeoutSeconds": 15
}
```

| Champ | Défaut | Rôle |
|---|---|---|
| `ip` | `""` | IP de repli si la Frame en veille profonde ne répond plus à la découverte Cast/mDNS. |
| `mac` | `""` | Adresse MAC (Ethernet ou Wi-Fi) de la Frame (`AA:BB:CC:DD:EE:FF` ou `AA-BB-CC-DD-EE-FF`) pour le Wake-on-LAN. Vide = WoL désactivé. |
| `autoPowerOn` | `true` | Active la vérification d'alimentation et l'allumage automatique avant la bascule HDMI. |
| `wolPort` | `9` | Port UDP du paquet magique Wake-on-LAN (1–65535). |
| `wakeTimeoutSeconds` | `15` | Temps maximal d'attente après réveil (borné entre 2 et 60 s). |

## Réglage requis sur la TV Samsung Frame

Dans les réglages de la Frame :
- Activer **Allumer avec mobile** (*Power On with Mobile*, sous *Général → Réseau → Paramètres avancés*).
- Relever l'**adresse MAC** (Ethernet si câblée, sinon Wi-Fi) dans *Assistance → À propos de cette TV* (ou dans la liste DHCP du routeur) et la renseigner dans `samsung-frame.json` sur la tablette (`%LOCALAPPDATA%\MuseTablet\samsung-frame.json`).
